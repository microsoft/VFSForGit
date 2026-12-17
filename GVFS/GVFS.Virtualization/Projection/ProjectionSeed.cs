using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Sparse;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.Virtualization.Projection
{
    /// <summary>
    /// A full index that the mount writes while it starts. The first projection of the mount
    /// parses this index instead of reading the trees of the sparse-directory entries.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With the sparse index, the projection expands each sparse-directory entry from its trees.
    /// That is slow when the trees are not in the file cache. A Git process can make a full index
    /// from the same trees while the mount does work that does not need the projection:
    /// authentication, the local checks, and the hooks update. The projection then parses a full
    /// index, as for an enlistment without the sparse index.
    /// </para>
    /// <para>
    /// The seed is an optimization. After every failure, the seed is deleted and the projection
    /// expands the sparse-directory entries, as it does without a seed.
    /// </para>
    /// <para>
    /// The source of the seed is the file that <see cref="GitIndexProjection.Initialize"/> parses:
    /// the projection backup when it is valid, or else the index, which Initialize copies to the
    /// backup. The mount copies the source, and <see cref="GitProcess.WriteProjectionSeed"/> makes
    /// the copy full. Git keeps the IDs, the skip-worktree bits, and the merge stages of the other
    /// entries, and it sets the skip-worktree bit on the files of each sparse-directory entry. So
    /// the normal parse reads the seed. For the files of a sparse directory, the projection also
    /// skips the modified paths, as the expansion does. When Git cannot read a tree, it drops the
    /// files of that tree and exits with 0, but it writes an error, so a seed is used only when Git
    /// wrote nothing to standard error.
    /// </para>
    /// <para>
    /// The seed records the SHA-256 of its source. The projection uses the seed only if the file
    /// that it parses has the same hash, so a change of that file after the copy discards the
    /// seed. After the checks, the seed stays open with no write or delete sharing until the
    /// projection parses it. Only the first Initialize of a mount process can use a seed. At that
    /// time the mount answers only status requests, so no Git command holds the GVFS lock. The
    /// projection deletes the seed after Initialize. The backup is always a copy of the index,
    /// never the seed.
    /// </para>
    /// </remarks>
    public class ProjectionSeed
    {
        /// <summary>The start of the seed file name in the .gvfs folder. Each mount adds a unique suffix.</summary>
        public const string FileNamePrefix = "GVFS_projection_seed";

        /// <summary>
        /// The longest time that the seed Git command runs. Then Git is stopped and the projection
        /// expands the sparse-directory entries. Git needs about ten seconds for an index with about
        /// 2.2 million entries when the trees are in the file cache.
        /// </summary>
        public static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

        private const int IndexHeaderLength = 12;
        private const int MaxReasonLength = 1000;
        private const string LockFileSuffix = ".lock";

        // The names that TryStart gives a seed and that Git gives its lock file. A leftover is
        // deleted only when it has one of these names.
        private static readonly Regex SeedFileName = new Regex(
            "^" + Regex.Escape(FileNamePrefix) + @"\.[0-9a-f]{32}(\.lock)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly ITracer tracer;
        private readonly object stateLock = new object();
        private Task<string> writeTask;
        private Exception writeException;

        // True when the source has no sparse-directory entries, so no seed is needed.
        private bool sourceIsFull;

        // The seed after its checks, open with no write or delete sharing. Guarded by stateLock.
        private FileStream seedStream;

        // True after Delete. The writer then stops and deletes its files. Guarded by stateLock.
        private bool deleted;

        private ProjectionSeed(ITracer tracer, string seedPath, string source)
        {
            this.tracer = tracer;
            this.SeedPath = seedPath;
            this.Source = source;
        }

        /// <summary>The path of the seed file.</summary>
        public string SeedPath { get; }

        /// <summary>"index" or "backup": the file that the seed was copied from.</summary>
        public string Source { get; }

        /// <summary>How long <see cref="WaitUntilWritten(TimeSpan)"/> waited: the time that the seed added to the mount.</summary>
        public long WaitMilliseconds { get; private set; }

        internal long SourceLength { get; private set; }

        internal uint SourceEntryCount { get; private set; }

        internal uint SeedEntryCount { get; private set; }

        /// <summary>The sparse-directory paths of the source, in git format without the trailing '/'.</summary>
        internal IReadOnlyList<string> SourceSparseDirectories { get; private set; }

        internal long CopyMilliseconds { get; private set; }

        internal long GitMilliseconds { get; private set; }

        private byte[] SourceHash { get; set; }

        /// <summary>
        /// Start to write a seed, if the enlistment uses the sparse index. Return null when the
        /// mount does not need a seed or cannot write one.
        /// </summary>
        /// <param name="writeSeed">
        /// Makes the index copy at the path full, in the time limit in milliseconds. The mount uses
        /// <see cref="GitProcess.WriteProjectionSeed"/> with a new <see cref="GitProcess"/>, because
        /// a <see cref="GitProcess"/> can run only one command at a time.
        /// </param>
        public static ProjectionSeed TryStart(
            ITracer tracer,
            GVFSEnlistment enlistment,
            RepoMetadata repoMetadata,
            Func<string, int, GitProcess.Result> writeSeed)
        {
            ArgumentNullException.ThrowIfNull(tracer);
            ArgumentNullException.ThrowIfNull(enlistment);
            ArgumentNullException.ThrowIfNull(repoMetadata);
            ArgumentNullException.ThrowIfNull(writeSeed);

            // Only the primary enlistment uses the sparse index.
            if (enlistment.IsWorktree)
            {
                return null;
            }

            try
            {
                DeleteLeftovers(tracer, enlistment.DotGVFSRoot);

                // The state file, not the Git config, as for the projection and the hooks.
                if (SparseIndexState.ReadRecordFile(enlistment.PrimaryDotGVFSRoot) != SparseIndexMode.On)
                {
                    return null;
                }

                // A Git command that does not use the GVFS lock is writing the index.
                string indexLockPath = enlistment.GitIndexPath + LockFileSuffix;
                if (File.Exists(indexLockPath))
                {
                    EventMetadata metadata = CreateEventMetadata();
                    metadata.Add("Reason", indexLockPath + " exists");
                    tracer.RelatedEvent(EventLevel.Informational, "ProjectionSeed_NotStarted", metadata);
                    return null;
                }

                // The condition of GitIndexProjection.Initialize.
                string backupPath = Path.Combine(enlistment.DotGVFSRoot, GitIndexProjection.ProjectionIndexBackupName);
                bool parsesIndex = !File.Exists(backupPath) || repoMetadata.GetProjectionInvalid();
                string sourcePath = parsesIndex ? enlistment.GitIndexPath : backupPath;
                string seedPath = Path.Combine(enlistment.DotGVFSRoot, FileNamePrefix + "." + Guid.NewGuid().ToString("N"));

                ProjectionSeed seed = new ProjectionSeed(tracer, seedPath, parsesIndex ? "index" : "backup");
                EventMetadata startMetadata = CreateEventMetadata();
                startMetadata.Add("SeedPath", seedPath);
                startMetadata.Add("Source", seed.Source);
                tracer.RelatedEvent(EventLevel.Informational, "ProjectionSeed_Started", startMetadata);

                // Its own thread: the copy and the Git command can take minutes.
                seed.writeTask = Task.Factory.StartNew(
                    () => seed.Write(sourcePath, writeSeed),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                return seed;
            }
            catch (Exception e)
            {
                EventMetadata metadata = CreateEventMetadata(e);
                tracer.RelatedWarning(metadata, "Cannot start the projection seed. The projection expands the sparse-directory entries.");
                return null;
            }
        }

        /// <summary>
        /// Wait until the seed is written, at most a little longer than <see cref="GitTimeout"/>.
        /// Return true if the projection can use the seed. Otherwise delete the seed.
        /// </summary>
        public bool WaitUntilWritten()
        {
            return this.WaitUntilWritten(GitTimeout + TimeSpan.FromSeconds(30));
        }

        /// <summary>
        /// Wait until the seed is written, at most <paramref name="timeout"/>. Return true if the
        /// projection can use the seed. Otherwise delete the seed.
        /// </summary>
        public bool WaitUntilWritten(TimeSpan timeout)
        {
            Stopwatch wait = Stopwatch.StartNew();
            bool completed = this.writeTask.Wait(timeout);
            this.WaitMilliseconds = wait.ElapsedMilliseconds;
            if (this.IsDeleted())
            {
                return false;
            }

            string failure = completed
                ? this.writeTask.Result
                : $"The seed was not written in {timeout.TotalSeconds} s";
            if (failure != null)
            {
                EventMetadata metadata = CreateEventMetadata(this.writeException);
                this.AddMetadata(metadata);
                metadata.Add("Reason", Truncate(failure));
                if (completed && this.sourceIsFull)
                {
                    // The state file is on, but the projection parses a full index, for example
                    // before the first collapse. That is not a failure.
                    this.tracer.RelatedEvent(EventLevel.Informational, "ProjectionSeed_NotNeeded", metadata, Keywords.Telemetry);
                }
                else
                {
                    metadata.Add(TracingConstants.MessageKey.WarningMessage, "Cannot use the projection seed. The projection expands the sparse-directory entries.");
                    this.tracer.RelatedEvent(EventLevel.Warning, "ProjectionSeed_Failed", metadata, Keywords.Telemetry);
                }

                this.Delete();
                return false;
            }

            EventMetadata writtenMetadata = CreateEventMetadata();
            this.AddMetadata(writtenMetadata);
            this.tracer.RelatedEvent(EventLevel.Informational, "ProjectionSeed_Written", writtenMetadata, Keywords.Telemetry);
            return true;
        }

        /// <summary>
        /// Delete the seed file and the lock file of Git. A writer that still runs stops before Git,
        /// or deletes its files after Git. A file that cannot be deleted stays until the next mount.
        /// </summary>
        public void Delete()
        {
            lock (this.stateLock)
            {
                this.deleted = true;
                this.seedStream?.Dispose();
                this.seedStream = null;
            }

            this.DeleteFiles();
        }

        internal void AddMetadata(EventMetadata metadata)
        {
            metadata.Add("SeedSource", this.Source);
            metadata.Add("SeedSourceLength", this.SourceLength);
            metadata.Add("SeedSourceEntryCount", this.SourceEntryCount);
            metadata.Add("SeedSourceSparseDirectoryCount", this.SourceSparseDirectories?.Count ?? 0);
            metadata.Add("SeedEntryCount", this.SeedEntryCount);
            metadata.Add("SeedCopyMilliseconds", this.CopyMilliseconds);
            metadata.Add("SeedGitMilliseconds", this.GitMilliseconds);
            metadata.Add("SeedWaitMilliseconds", this.WaitMilliseconds);
        }

        /// <summary>
        /// Take the open seed, positioned at its start. The caller disposes it. Null after
        /// <see cref="Delete"/> or when the seed was not written.
        /// </summary>
        internal Stream TakeSeedStream()
        {
            lock (this.stateLock)
            {
                FileStream stream = this.seedStream;
                this.seedStream = null;
                if (stream != null)
                {
                    stream.Position = 0;
                }

                return stream;
            }
        }

        /// <summary>
        /// True if the file at <paramref name="path"/> has the content that the seed was made from.
        /// </summary>
        internal bool SourceMatches(string path, out string reason)
        {
            FileInfo file = new FileInfo(path);
            if (!file.Exists)
            {
                reason = path + " does not exist";
                return false;
            }

            if (file.Length != this.SourceLength)
            {
                reason = $"{path} has {file.Length} bytes, the source of the seed had {this.SourceLength}";
                return false;
            }

            byte[] hash;
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                hash = SHA256.HashData(stream);
            }

            if (!hash.SequenceEqual(this.SourceHash))
            {
                reason = path + " changed after the seed was made";
                return false;
            }

            reason = null;
            return true;
        }

        private static EventMetadata CreateEventMetadata(Exception e = null)
        {
            EventMetadata metadata = new EventMetadata();
            metadata.Add("Area", nameof(ProjectionSeed));
            if (e != null)
            {
                metadata.Add("Exception", e.ToString());
            }

            return metadata;
        }

        private static void DeleteLeftovers(ITracer tracer, string dotGVFSRoot)
        {
            if (!Directory.Exists(dotGVFSRoot))
            {
                return;
            }

            // A mount that stopped before its projection was built leaves its seed.
            foreach (string path in Directory.EnumerateFiles(dotGVFSRoot, FileNamePrefix + ".*"))
            {
                if (SeedFileName.IsMatch(Path.GetFileName(path)))
                {
                    TryDelete(tracer, path);
                }
            }
        }

        private static void TryDelete(ITracer tracer, string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                EventMetadata metadata = CreateEventMetadata(e);
                metadata.Add("Path", path);
                tracer.RelatedEvent(EventLevel.Informational, "ProjectionSeed_DeleteFailed", metadata);
            }
        }

        /// <summary>
        /// Read the entry count from the header of the seed. A full parse of the seed is the
        /// projection's work, so this reads only the header.
        /// </summary>
        private static uint ReadHeaderEntryCount(Stream stream, string path)
        {
            byte[] header = new byte[IndexHeaderLength];
            int length = stream.ReadAtLeast(header, IndexHeaderLength, throwOnEndOfStream: false);
            if (length < IndexHeaderLength ||
                header[0] != 'D' || header[1] != 'I' || header[2] != 'R' || header[3] != 'C')
            {
                throw new InvalidDataException(path + " does not start with an index header");
            }

            uint version = (uint)(header[4] << 24 | header[5] << 16 | header[6] << 8 | header[7]);
            if (version != 4)
            {
                throw new InvalidDataException($"{path} has the index version {version}, not 4");
            }

            return (uint)(header[8] << 24 | header[9] << 16 | header[10] << 8 | header[11]);
        }

        private static string Truncate(string value)
        {
            return value.Length <= MaxReasonLength ? value : value.Substring(0, MaxReasonLength) + "...";
        }

        private bool IsDeleted()
        {
            lock (this.stateLock)
            {
                return this.deleted;
            }
        }

        private void DeleteFiles()
        {
            TryDelete(this.tracer, this.SeedPath);
            TryDelete(this.tracer, this.SeedPath + LockFileSuffix);
        }

        /// <summary>
        /// Copy the source and make the copy full. Return null if the projection can use the seed,
        /// or else the reason, after the seed files are deleted. Does not throw.
        /// </summary>
        private string Write(string sourcePath, Func<string, int, GitProcess.Result> writeSeed)
        {
            FileStream stream = null;
            string failure;
            try
            {
                failure = this.TryWrite(sourcePath, writeSeed, out stream);
            }
            catch (Exception e)
            {
                this.writeException = e;
                failure = e.GetType().Name + ": " + e.Message;
            }

            if (failure == null)
            {
                lock (this.stateLock)
                {
                    if (!this.deleted)
                    {
                        this.seedStream = stream;
                        return null;
                    }
                }

                failure = "The mount stopped waiting for the seed";
            }

            stream?.Dispose();
            this.DeleteFiles();
            return failure;
        }

        private string TryWrite(string sourcePath, Func<string, int, GitProcess.Result> writeSeed, out FileStream stream)
        {
            stream = null;

            // A full index needs no seed, so read the source before the copy.
            if (!GitIndexSummary.TryRead(sourcePath, collectTopLevelDirectories: false, out GitIndexSummary source, out string error))
            {
                return "Cannot read the source of the seed: " + error;
            }

            if (source.Version != 4)
            {
                return $"The source of the seed has the index version {source.Version}, not 4";
            }

            if (!source.IsSparse)
            {
                this.sourceIsFull = true;
                return "The source of the seed has no sparse-directory entries";
            }

            Stopwatch stopwatch = Stopwatch.StartNew();
            this.CopySource(sourcePath);
            this.CopyMilliseconds = stopwatch.ElapsedMilliseconds;

            // The copy, not the source, is what the hash describes.
            if (!GitIndexSummary.TryRead(this.SeedPath, collectTopLevelDirectories: false, out GitIndexSummary copy, out error))
            {
                return "Cannot read the copy of the source: " + error;
            }

            this.SourceEntryCount = copy.EntryCount;
            this.SourceSparseDirectories = copy.SparseDirectories.Select(directory => directory.Path.TrimEnd(GVFSConstants.GitPathSeparator)).ToList();
            if (this.IsDeleted())
            {
                return "The mount stopped waiting for the seed";
            }

            stopwatch.Restart();
            GitProcess.Result result = writeSeed(this.SeedPath, (int)GitTimeout.TotalMilliseconds);
            this.GitMilliseconds = stopwatch.ElapsedMilliseconds;

            if (result.ExitCodeIsFailure)
            {
                return $"Git failed with exit code {result.ExitCode}: {result.Errors}";
            }

            if (!string.IsNullOrWhiteSpace(result.Errors))
            {
                return "Git wrote an error: " + result.Errors;
            }

            if (File.Exists(this.SeedPath + LockFileSuffix))
            {
                return "Git did not rename " + this.SeedPath + LockFileSuffix;
            }

            // No write or delete sharing, so that the projection parses these bytes.
            stream = new FileStream(this.SeedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            this.SeedEntryCount = ReadHeaderEntryCount(stream, this.SeedPath);
            if (this.SeedEntryCount <= this.SourceEntryCount)
            {
                return $"The seed has {this.SeedEntryCount} entries and its source has {this.SourceEntryCount}, so the seed is not larger";
            }

            return null;
        }

        /// <summary>Copy the source to the seed path, and record its length and hash.</summary>
        private void CopySource(string sourcePath)
        {
            long length = 0;

            // Do not stop Git from replacing the index while the copy reads it.
            using (FileStream source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (FileStream target = new FileStream(this.SeedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = new byte[128 * 1024];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    target.Write(buffer, 0, read);
                    length += read;
                }

                this.SourceHash = hash.GetHashAndReset();
            }

            this.SourceLength = length;
        }
    }
}
