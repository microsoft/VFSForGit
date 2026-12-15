using GVFS.Common;
using GVFS.Common.Database;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.NamedPipes;
using GVFS.Common.Sparse;
using GVFS.Common.Tracing;
using GVFS.Virtualization.Background;
using GVFS.Virtualization.BlobSize;
using GVFS.Virtualization.FileSystem;
using GVFS.Virtualization.Projection;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GVFS.Virtualization
{
    public class FileSystemCallbacks : IDisposable, IHeartBeatMetadataProvider
    {
        private const string EtwArea = nameof(FileSystemCallbacks);
        private const int NumberOfRetriesCheckingForDeleted = 10;
        private const int MillisecondsToSleepBeforeCheckingForDeleted = 1;

        // AllowDirtyData discards the bytes on disk, so it is used only for a file whose bytes
        // are proven to be the blob (see TryDehydrateCleanFile).
        private const UpdatePlaceholderType CleanFileDehydrateFlags =
            UpdatePlaceholderType.AllowDirtyMetadata |
            UpdatePlaceholderType.AllowReadOnly |
            UpdatePlaceholderType.AllowDirtyData;

        private const int ErrorSharingViolation = 32;
        private const int ErrorLockViolation = 33;

        // The attributes that a clean file keeps when it becomes a placeholder.
        private const FileAttributes KeptFileAttributes =
            FileAttributes.ReadOnly |
            FileAttributes.Hidden |
            FileAttributes.System |
            FileAttributes.Archive |
            FileAttributes.NotContentIndexed;

        private static readonly GitCommandLineParser.Verbs LeavesProjectionUnchangedVerbs =
            GitCommandLineParser.Verbs.AddOrStage |
            GitCommandLineParser.Verbs.Commit |
            GitCommandLineParser.Verbs.Status |
            GitCommandLineParser.Verbs.UpdateIndex;

        private readonly string logsHeadPath;
        private readonly object logsHeadFilePropertiesLock = new object();

        private GVFSContext context;
        private IPlaceholderCollection placeholderDatabase;
        private ModifiedPathsDatabase modifiedPaths;
        private ConcurrentHashSet<string> newlyCreatedFileAndFolderPaths;

        // Files that TryDehydrateCleanFile made placeholders. The projection can lack such a file
        // until Git writes the index and the projection is parsed again, so the first conversion
        // to a full file must make the file a modified path without the projection.
        private ConcurrentHashSet<string> dehydratedPlaceholders;
        private ConcurrentDictionary<string, PlaceHolderCreateCounter> filePlaceHolderCreationCount;
        private ConcurrentDictionary<string, PlaceHolderCreateCounter> folderPlaceHolderCreationCount;
        private ConcurrentDictionary<string, PlaceHolderCreateCounter> fileHydrationCount;
        private long placeholderCreationBlockedForGitCount;
        private BackgroundFileSystemTaskRunner backgroundFileSystemTaskRunner;
        private FileSystemVirtualizer fileSystemVirtualizer;
        private FileProperties logsHeadFileProperties;
        private FileSystemWatcher logsHeadWatcher;

        private GitStatusCache gitStatusCache;
        private bool enableGitStatusCache;

        // Receives the working-tree changes, or null. See SetWorkingDirectoryChangeObserver.
        private IWorkingDirectoryChangeObserver workingDirectoryChangeObserver;

        public FileSystemCallbacks(
            GVFSContext context,
            GVFSGitObjects gitObjects,
            RepoMetadata repoMetadata,
            BlobSizes blobSizes,
            GitIndexProjection gitIndexProjection,
            BackgroundFileSystemTaskRunner backgroundFileSystemTaskRunner,
            FileSystemVirtualizer fileSystemVirtualizer,
            IPlaceholderCollection placeholderDatabase,
            ISparseCollection sparseCollection,
            GitStatusCache gitStatusCache = null)
        {
            this.logsHeadFileProperties = null;

            this.context = context;
            this.fileSystemVirtualizer = fileSystemVirtualizer;

            this.filePlaceHolderCreationCount = new ConcurrentDictionary<string, PlaceHolderCreateCounter>(GVFSPlatform.Instance.Constants.PathComparer);
            this.folderPlaceHolderCreationCount = new ConcurrentDictionary<string, PlaceHolderCreateCounter>(GVFSPlatform.Instance.Constants.PathComparer);
            this.fileHydrationCount = new ConcurrentDictionary<string, PlaceHolderCreateCounter>(GVFSPlatform.Instance.Constants.PathComparer);
            this.newlyCreatedFileAndFolderPaths = new ConcurrentHashSet<string>(GVFSPlatform.Instance.Constants.PathComparer);
            this.dehydratedPlaceholders = new ConcurrentHashSet<string>(GVFSPlatform.Instance.Constants.PathComparer);

            string error;
            if (!ModifiedPathsDatabase.TryLoadOrCreate(
                this.context.Tracer,
                Path.Combine(this.context.Enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.Databases.ModifiedPaths),
                this.context.FileSystem,
                out this.modifiedPaths,
                out error))
            {
                throw new InvalidRepoException(error);
            }

            this.BlobSizes = blobSizes ?? new BlobSizes(context.Enlistment.BlobSizesRoot, context.FileSystem, context.Tracer);
            this.BlobSizes.Initialize();

            this.placeholderDatabase = placeholderDatabase;
            this.GitIndexProjection = gitIndexProjection ?? new GitIndexProjection(
                context,
                gitObjects,
                this.BlobSizes,
                repoMetadata,
                fileSystemVirtualizer,
                this.placeholderDatabase,
                sparseCollection,
                this.modifiedPaths);

            if (backgroundFileSystemTaskRunner != null)
            {
                this.backgroundFileSystemTaskRunner = backgroundFileSystemTaskRunner;
                this.backgroundFileSystemTaskRunner.SetCallbacks(
                    this.PreBackgroundOperation,
                    this.ExecuteBackgroundOperation,
                    this.PostBackgroundOperation);
            }
            else
            {
                this.backgroundFileSystemTaskRunner = new BackgroundFileSystemTaskRunner(
                    this.context,
                    this.PreBackgroundOperation,
                    this.ExecuteBackgroundOperation,
                    this.PostBackgroundOperation,
                    Path.Combine(context.Enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.Databases.BackgroundFileSystemTasks));
            }

            this.enableGitStatusCache = gitStatusCache != null;

            // If the status cache is not enabled, create a dummy GitStatusCache that will never be initialized
            // This lets us from having to add null checks to callsites into GitStatusCache.
            this.gitStatusCache = gitStatusCache ?? new GitStatusCache(context, TimeSpan.Zero);
            this.gitStatusCache.SetProjectedFolderCountProvider(
                () => this.GitIndexProjection.GetProjectedFolderCount());
            this.gitStatusCache.SetProjectedFileCountProvider(
                () => this.GitIndexProjection.GetProjectedFileCountIfSparseIndex());
            this.gitStatusCache.SetModifiedPathsProvider(this.GetAllModifiedPaths);

            this.logsHeadPath = this.context.Enlistment.GitHeadLogPath;
            if (this.context.Enlistment.IsWorktree)
            {
                this.logsHeadWatcher = this.CreateWorktreeLogsHeadWatcher();
            }

            EventMetadata metadata = new EventMetadata();
            metadata.Add("placeholders.Count", this.placeholderDatabase.GetCount());
            metadata.Add("background.Count", this.backgroundFileSystemTaskRunner.Count);
            metadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(FileSystemCallbacks)} created");
            this.context.Tracer.RelatedEvent(EventLevel.Informational, $"{nameof(FileSystemCallbacks)}_Constructor", metadata);
        }

        public IProfilerOnlyIndexProjection GitIndexProjectionProfiler
        {
            get { return this.GitIndexProjection; }
        }

        /// <summary>
        /// Gets the count of tasks in the background operation queue
        /// </summary>
        /// <remarks>
        /// This is an expensive call on .net core and you should avoid calling
        /// in performance critical paths.
        /// </remarks>
        public int BackgroundOperationCount
        {
            get { return this.backgroundFileSystemTaskRunner.Count; }
        }

        public BlobSizes BlobSizes { get; private set; }

        public GitIndexProjection GitIndexProjection { get; private set; }

        /// <summary>
        /// Returns true for paths that begin with ".git\" (regardless of case)
        /// </summary>
        public static bool IsPathInsideDotGit(string relativePath)
        {
            return relativePath.StartsWith(GVFSConstants.DotGit.Root + Path.DirectorySeparatorChar, GVFSPlatform.Instance.Constants.PathComparison);
        }

        public bool TryStart(out string error)
        {
            this.fileSystemVirtualizer.Initialize(this);
            this.modifiedPaths.RemoveEntriesWithParentFolderEntry(this.context.Tracer);
            this.modifiedPaths.WriteAllEntriesAndFlush();

            this.GitIndexProjection.Initialize(this.backgroundFileSystemTaskRunner);

            if (this.enableGitStatusCache)
            {
                this.gitStatusCache.Initialize();
            }

            this.backgroundFileSystemTaskRunner.Start();

            if (!this.fileSystemVirtualizer.TryStart(out error))
            {
                return false;
            }

            return true;
        }

        public void Stop()
        {
            if (this.logsHeadWatcher != null)
            {
                this.logsHeadWatcher.EnableRaisingEvents = false;
            }

            // Shutdown the GitStatusCache before other
            // components that it depends on.
            this.gitStatusCache.Shutdown();

            this.fileSystemVirtualizer.PrepareToStop();
            this.backgroundFileSystemTaskRunner.Shutdown();
            this.GitIndexProjection.Shutdown();
            this.BlobSizes.Shutdown();
            this.fileSystemVirtualizer.Stop();
        }

        public void Dispose()
        {
            if (this.logsHeadWatcher != null)
            {
                this.logsHeadWatcher.EnableRaisingEvents = false;
                this.logsHeadWatcher.Dispose();
                this.logsHeadWatcher = null;
            }

            if (this.BlobSizes != null)
            {
                this.BlobSizes.Dispose();
                this.BlobSizes = null;
            }

            if (this.fileSystemVirtualizer != null)
            {
                this.fileSystemVirtualizer.Dispose();
                this.fileSystemVirtualizer = null;
            }

            if (this.GitIndexProjection != null)
            {
                this.GitIndexProjection.Dispose();
                this.GitIndexProjection = null;
            }

            if (this.modifiedPaths != null)
            {
                this.modifiedPaths.Dispose();
                this.modifiedPaths = null;
            }

            if (this.gitStatusCache != null)
            {
                this.gitStatusCache.Dispose();
                this.gitStatusCache = null;
            }

            if (this.backgroundFileSystemTaskRunner != null)
            {
                this.backgroundFileSystemTaskRunner.Dispose();
                this.backgroundFileSystemTaskRunner = null;
            }
        }

        public bool IsReadyForExternalAcquireLockRequests(NamedPipeMessages.LockData requester, out string denyMessage)
        {
            if (!this.backgroundFileSystemTaskRunner.IsEmpty)
            {
                denyMessage = "Waiting for GVFS to release the lock";
                return false;
            }

            if (!this.GitIndexProjection.IsProjectionParseComplete())
            {
                denyMessage = "Waiting for GVFS to parse index and update placeholder files";
                return false;
            }

            if (!this.gitStatusCache.IsReadyForExternalAcquireLockRequests(requester, out denyMessage))
            {
                return false;
            }

            // Even though we're returning true and saying it's safe to ask for the lock
            // there is no guarantee that the lock will be acquired, because GVFS itself
            // could obtain the lock before the external holder gets it. Setting up an
            // appropriate error message in case that happens
            denyMessage = "Waiting for GVFS to release the lock";

            return true;
        }

        public EventMetadata GetAndResetHeartBeatMetadata(out bool logToFile)
        {
            logToFile = false;
            EventMetadata metadata = new EventMetadata();

            metadata.Add(
                "FilePlaceholderCreation",
                this.GetProcessInteractionData(this.GetAndResetProcessCountMetadata(ref this.filePlaceHolderCreationCount), ref logToFile));
            metadata.Add(
                "FolderPlaceholderCreation",
                this.GetProcessInteractionData(this.GetAndResetProcessCountMetadata(ref this.folderPlaceHolderCreationCount), ref logToFile));
            metadata.Add(
                "FilePlaceholdersHydrated",
                this.GetProcessInteractionData(this.GetAndResetProcessCountMetadata(ref this.fileHydrationCount), ref logToFile));

            long blockedForGitCount = Interlocked.Exchange(ref this.placeholderCreationBlockedForGitCount, 0);
            metadata.Add("FilePlaceholderCreationBlockedForGit", blockedForGitCount);
            if (blockedForGitCount > 0)
            {
                logToFile = true;
            }

            metadata.Add("ModifiedPathsCount", this.modifiedPaths.Count);
            metadata.Add("FilePlaceholderCount", this.placeholderDatabase.GetFilePlaceholdersCount());
            metadata.Add("FolderPlaceholderCount", this.placeholderDatabase.GetFolderPlaceholdersCount());

            this.fileSystemVirtualizer?.AddHeartbeatMetadata(metadata);

            if (this.gitStatusCache.WriteTelemetryandReset(metadata))
            {
                logToFile = true;
            }

            metadata.Add(nameof(RepoMetadata.Instance.EnlistmentId), RepoMetadata.Instance.EnlistmentId);
            metadata.Add(
                "PhysicalDiskInfo",
                GVFSPlatform.Instance.GetPhysicalDiskInfo(
                    this.context.Enlistment.WorkingDirectoryBackingRoot,
                    sizeStatsOnly: true));

            // True/false means "HttpRequestor is/isn't attaching an Authorization
            // header to outgoing requests" (see HttpRequestor.cs), so a mount stuck
            // reporting true for long stretches against a server that requires auth
            // is the signature of the anonymous-auth-latch bug this field detects.
            metadata.Add("IsSendingAnonymousRequests", this.context.Enlistment.Authentication.IsSendingAnonymousRequests);

            return metadata;
        }

        public bool TryDehydrateFolder(string relativePath, out string errorMessage)
        {
            List<IPlaceholderData> removedPlaceholders = null;
            List<string> removedModifiedPaths = null;
            errorMessage = string.Empty;

            try
            {
                relativePath = GVFSDatabase.NormalizePath(relativePath);
                removedPlaceholders = this.placeholderDatabase.RemoveAllEntriesForFolder(relativePath);
                removedModifiedPaths = this.modifiedPaths.RemoveAllEntriesForFolder(relativePath);
                FileSystemResult result = this.fileSystemVirtualizer.DehydrateFolder(relativePath);
                if (result.Result != FSResult.Ok)
                {
                    errorMessage = $"{nameof(this.TryDehydrateFolder)} failed with {result.Result}";
                    this.context.Tracer.RelatedError(errorMessage);
                }
            }
            catch (Exception ex)
            {
                errorMessage = $"{nameof(this.TryDehydrateFolder)} threw an exception - {ex.Message}";
                EventMetadata metadata = this.CreateEventMetadata(relativePath, ex);
                this.context.Tracer.RelatedError(metadata, errorMessage);
            }

            if (!string.IsNullOrEmpty(errorMessage))
            {
                if (removedPlaceholders != null)
                {
                    foreach (IPlaceholderData data in removedPlaceholders)
                    {
                        try
                        {
                            this.placeholderDatabase.AddPlaceholderData(data);
                        }
                        catch (Exception ex)
                        {
                            EventMetadata metadata = this.CreateEventMetadata(data.Path, ex);
                            this.context.Tracer.RelatedError(metadata, $"{nameof(FileSystemCallbacks)}.{nameof(this.TryDehydrateFolder)} failed to add '{data.Path}' back into PlaceholderDatabase");
                        }
                    }
                }

                if (removedModifiedPaths != null)
                {
                    foreach (string modifiedPath in removedModifiedPaths)
                    {
                        if (!this.modifiedPaths.TryAdd(modifiedPath, isFolder: modifiedPath.EndsWith(GVFSConstants.GitPathSeparatorString), isRetryable: out bool isRetryable))
                        {
                            this.context.Tracer.RelatedError($"{nameof(FileSystemCallbacks)}.{nameof(this.TryDehydrateFolder)}: failed to add '{modifiedPath}' back into ModifiedPaths");
                        }
                    }
                }
            }

            return string.IsNullOrEmpty(errorMessage);
        }

        /// <summary>
        /// Return a modified file that has the content of <paramref name="blob"/> to a placeholder
        /// for that blob, and remove it from ModifiedPaths.
        /// </summary>
        /// <remarks>
        /// A full file that is not a modified path loses later in-place and memory-mapped writes:
        /// the file system reports no event that makes it a modified path again, so Git does not
        /// see the write. A placeholder becomes a modified path at its first write (see
        /// <see cref="IsDehydratedPlaceholder"/>). The conversion discards the bytes on disk, so
        /// this method first proves that they are exactly the blob: it opens the file without
        /// write sharing, compares the size, and hashes the bytes as Git hashes a blob. While that
        /// handle is open, no process can open the file for writing, and the open fails if a
        /// process already has it open for writing. The handle shares delete access, because the
        /// virtualization layer needs it to convert the file. So, just before the conversion,
        /// this method checks that the path still names the hashed file and that no delete of
        /// the file is pending. A rename over the path between that check and the conversion is
        /// not detected.
        /// <para>
        /// Order: (1) convert the file, (2) add the placeholder, (3) remove the modified path. The
        /// file has the content of the blob after each step, so a stop between two steps loses
        /// nothing. A path that is not a modified path while its index entry has no skip-worktree
        /// bit becomes a modified path again at the next validation of the modified paths.
        /// </para>
        /// <para>
        /// The caller must hold the GVFS lock for a Git command that waits, and must make Git
        /// write the index afterwards, so that Git sets the skip-worktree bit of the file.
        /// </para>
        /// </remarks>
        /// <param name="gitPath">The path relative to the working-tree root, with forward slashes.</param>
        /// <param name="blob">The blob that the index entry and HEAD have for the path.</param>
        public CleanFileDehydrateResult TryDehydrateCleanFile(string gitPath, HeadBlob blob)
        {
            ArgumentException.ThrowIfNullOrEmpty(gitPath);
            string platformPath = gitPath.Replace(GVFSConstants.GitPathSeparator, Path.DirectorySeparatorChar);
            if (ModifiedPathsDatabase.IsAlwaysModifiedPath(platformPath))
            {
                return CleanFileDehydrateResult.AlwaysModifiedPath;
            }

            if (!this.modifiedPaths.Contains(platformPath, isFolder: false))
            {
                return CleanFileDehydrateResult.NotModifiedPath;
            }

            string fullPath = Path.Combine(this.context.Enlistment.WorkingDirectoryBackingRoot, platformPath);
            bool converted = false;
            try
            {
                using (Stream stream = this.context.FileSystem.OpenFileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete,
                    FileOptions.SequentialScan,
                    callFlushFileBuffers: false))
                {
                    if (stream.Length != blob.Size || !HasBlobContent(stream, blob))
                    {
                        return CleanFileDehydrateResult.ContentDiffers;
                    }

                    FileProperties properties = this.context.FileSystem.GetFileProperties(fullPath);
                    FileAttributes attributes = properties.FileAttributes & KeptFileAttributes;
                    DateTime now = DateTime.UtcNow;

                    // Add the path before the conversion: a write right after the conversion
                    // must find it.
                    this.dehydratedPlaceholders.Add(platformPath);
                    if (!this.context.FileSystem.IsOpenFileAtPath(stream, fullPath))
                    {
                        this.dehydratedPlaceholders.TryRemove(platformPath);
                        return CleanFileDehydrateResult.Replaced;
                    }

                    FileSystemResult result = this.fileSystemVirtualizer.UpdatePlaceholderIfNeeded(
                        platformPath,
                        creationTime: FileTimeOrNow(properties.CreationTimeUTC, now),
                        lastAccessTime: FileTimeOrNow(properties.LastAccessTimeUTC, now),
                        lastWriteTime: FileTimeOrNow(properties.LastWriteTimeUTC, now),
                        changeTime: FileTimeOrNow(properties.LastWriteTimeUTC, now),
                        fileAttributes: attributes == 0 ? FileAttributes.Archive : attributes,
                        endOfFile: blob.Size,
                        shaContentId: blob.Sha,
                        updateFlags: CleanFileDehydrateFlags,
                        failureReason: out UpdateFailureReason failureReason);
                    if (result.Result != FSResult.Ok)
                    {
                        EventMetadata metadata = this.CreateEventMetadata(platformPath);
                        metadata.Add("Result", result.Result.ToString());
                        metadata.Add("RawResult", result.RawResult);
                        metadata.Add("FailureReason", failureReason.ToString());
                        this.context.Tracer.RelatedEvent(EventLevel.Informational, nameof(this.TryDehydrateCleanFile) + "_UpdateFailed", metadata);
                        return CleanFileDehydrateResult.PlaceholderUpdateFailed;
                    }

                    converted = true;

                    // The handle stays open until the modified path is gone, so that no process
                    // can open the placeholder for writing before then. A write after that
                    // converts the placeholder again and makes it a modified path.
                    return this.FinishCleanFileDehydrate(platformPath, blob);
                }
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return CleanFileDehydrateResult.NotFound;
            }
            catch (IOException e) when (IsSharingViolation(e))
            {
                return CleanFileDehydrateResult.InUse;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                EventMetadata metadata = this.CreateEventMetadata(platformPath, e);
                this.context.Tracer.RelatedWarning(metadata, nameof(this.TryDehydrateCleanFile) + ": the file could not be checked");
                return CleanFileDehydrateResult.Failed;
            }
            finally
            {
                if (!converted)
                {
                    this.dehydratedPlaceholders.TryRemove(platformPath);
                }
            }
        }

        /// <summary>
        /// Return true when <see cref="TryDehydrateCleanFile"/> made <paramref name="relativePath"/>
        /// a placeholder, and the file did not become full since then. Forget the path, so the
        /// caller must make the file a modified path when it converts to full.
        /// </summary>
        public bool IsDehydratedPlaceholder(string relativePath)
        {
            return this.dehydratedPlaceholders.TryRemove(relativePath);
        }

        // Steps (2) and (3) of TryDehydrateCleanFile, after the conversion.
        private CleanFileDehydrateResult FinishCleanFileDehydrate(string platformPath, HeadBlob blob)
        {
            try
            {
                this.placeholderDatabase.AddFile(platformPath, blob.Sha);
            }
            catch (GVFSDatabaseException e)
            {
                // The file is a placeholder with the content of the blob, and it stays a modified
                // path, so Git still sees it.
                EventMetadata metadata = this.CreateEventMetadata(platformPath, e);
                this.context.Tracer.RelatedWarning(metadata, nameof(this.TryDehydrateCleanFile) + ": the placeholder could not be added");
                return CleanFileDehydrateResult.Failed;
            }

            // TryRemove can fail after it removed the entry from memory, and before it wrote the
            // removal to disk. Git then does not see the file, as after a removal.
            if (!this.modifiedPaths.TryRemove(platformPath, isFolder: false, isRetryable: out _) &&
                this.modifiedPaths.Contains(platformPath, isFolder: false))
            {
                this.TryRemoveFromPlaceholderList(platformPath);
                return CleanFileDehydrateResult.ModifiedPathNotRemoved;
            }

            return CleanFileDehydrateResult.Dehydrated;
        }

        /// <summary>
        /// Add a file that <see cref="TryDehydrateCleanFile"/> removed back to ModifiedPaths.
        /// </summary>
        /// <param name="gitPath">The path relative to the working-tree root, with forward slashes.</param>
        public bool TryRestoreModifiedPath(string gitPath)
        {
            ArgumentException.ThrowIfNullOrEmpty(gitPath);
            string platformPath = gitPath.Replace(GVFSConstants.GitPathSeparator, Path.DirectorySeparatorChar);
            return this.modifiedPaths.TryAdd(platformPath, isFolder: false, isRetryable: out _) &&
                this.TryRemoveFromPlaceholderList(platformPath);
        }

        /// <summary>
        /// Remove a modified path from the placeholder list, as the validation of the modified
        /// paths does. A projection build deletes a placeholder of the list that the projection
        /// does not have, and the projection does not have a file without the skip-worktree bit.
        /// The file stays a placeholder on disk with the content of its blob.
        /// </summary>
        private bool TryRemoveFromPlaceholderList(string platformPath)
        {
            try
            {
                this.placeholderDatabase.Remove(platformPath);
                return true;
            }
            catch (GVFSDatabaseException e)
            {
                EventMetadata metadata = this.CreateEventMetadata(platformPath, e);
                this.context.Tracer.RelatedWarning(metadata, nameof(this.TryRemoveFromPlaceholderList) + ": the placeholder could not be removed");
                return false;
            }
        }

        /// <summary>
        /// Return true when <paramref name="stream"/> has the bytes of <paramref name="blob"/>:
        /// the SHA-1 of "blob &lt;size&gt;\0" and the bytes is the object id.
        /// </summary>
        internal static bool HasBlobContent(Stream stream, HeadBlob blob)
        {
            using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
            {
                hash.AppendData(Encoding.ASCII.GetBytes("blob " + blob.Size.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0"));
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > blob.Size)
                    {
                        return false;
                    }

                    hash.AppendData(buffer, 0, read);
                }

                return total == blob.Size &&
                    string.Equals(SHA1Util.HexStringFromBytes(hash.GetHashAndReset()), blob.Sha, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static bool IsSharingViolation(IOException e)
        {
            int win32Error = e.HResult & 0xFFFF;
            return win32Error == ErrorSharingViolation || win32Error == ErrorLockViolation;
        }

        // A file time cannot be earlier than 1601.
        private static DateTime FileTimeOrNow(DateTime time, DateTime now)
        {
            return time.Year >= 1601 ? time : now;
        }

        public void ForceIndexProjectionUpdate(bool invalidateProjection, bool invalidateModifiedPaths)
        {
            this.InvalidateState(invalidateProjection, invalidateModifiedPaths);
            this.GitIndexProjection.WaitForProjectionUpdate();
        }

        public NamedPipeMessages.ReleaseLock.Response TryReleaseExternalLock(int pid)
        {
            // Clear cached properties before the lock becomes available to another Git process.
            this.OnLogsHeadChange();
            return this.GitIndexProjection.TryReleaseExternalLock(pid);
        }

        public IEnumerable<string> GetAllModifiedPaths()
        {
            return this.modifiedPaths.GetAllModifiedPaths();
        }

        /// <summary>
        /// Checks whether the given folder path, or any of its parent folders,
        /// is in the ModifiedPaths database. Used to determine if git/user has
        /// taken ownership of a directory tree.
        /// </summary>
        public bool IsPathOrParentInModifiedPaths(string path, bool isFolder)
        {
            return this.modifiedPaths.Contains(path, isFolder) ||
                   this.modifiedPaths.ContainsParentFolder(path, out _);
        }

        /// <summary>
        /// Finds index entries that are staged (differ from HEAD) matching the given
        /// pathspec, and adds them to ModifiedPaths. This prepares for an unstage operation
        /// (e.g., restore --staged) by ensuring git will clear skip-worktree for these
        /// entries so it can detect their working tree state correctly. Each path is also
        /// reported to the working-tree change observer (see
        /// <see cref="TryAddStagedFileToModifiedPaths"/>).
        /// Files that were added (not in HEAD) and were not modified paths yet are also
        /// written to disk from the git object store as full files, so they persist after
        /// projection changes.
        /// </summary>
        /// <param name="messageBody">
        /// IPC message body. Formats:
        ///   null/empty           — all staged files
        ///   "path1\0path2"       — inline pathspecs (null-separated)
        ///   "\nF\n{filepath}"    — --pathspec-from-file (forwarded to git)
        ///   "\nFZ\n{filepath}"   — --pathspec-from-file with --pathspec-file-nul
        /// File-reference bodies may include inline pathspecs after a 4th \n field.
        /// </param>
        /// <param name="addedCount">Number of paths added to ModifiedPaths.</param>
        /// <returns>True if all operations succeeded, false if any failed.</returns>
        public bool AddStagedFilesToModifiedPaths(string messageBody, out int addedCount)
        {
            addedCount = 0;
            bool success = true;

            // Use a dedicated GitProcess instance to avoid serialization with other
            // concurrent pipe message handlers that may also be running git commands.
            GitProcess gitProcess = new GitProcess(this.context.Enlistment);

            // Parse message body to extract pathspec arguments for git diff --cached
            string[] pathspecs = null;
            string pathspecFromFile = null;
            bool pathspecFileNul = false;

            if (!string.IsNullOrEmpty(messageBody))
            {
                if (messageBody.StartsWith("\n"))
                {
                    // File-reference format: "\n{F|FZ}\n<filepath>[\n<inline-pathspecs>]"
                    string[] fields = messageBody.Split(new[] { '\n' }, 4, StringSplitOptions.None);
                    if (fields.Length >= 3)
                    {
                        pathspecFileNul = fields[1] == "FZ";
                        pathspecFromFile = fields[2];

                        if (fields.Length >= 4 && !string.IsNullOrEmpty(fields[3]))
                        {
                            pathspecs = fields[3].Split('\0');
                        }
                    }
                }
                else
                {
                    pathspecs = messageBody.Split('\0');
                }
            }

            // Query all staged files in one call using --name-status -z. Records arrive in pairs: a
            // status token ("A", "M", "D", ...) followed by a path token. By default we stream the
            // records so we never buffer the entire (potentially huge) staged file list in memory; the
            // gvfs.stream-git-status-output=false kill switch restores the bounded-capture path with its
            // truncation fail-safe.
            List<string> addedFilePaths = new List<string>();
            int added = 0;

            // Record a single (status, path) pair into ModifiedPaths / the hydration list. Shared by the
            // streaming and buffered paths so both behave identically per record.
            Action<string, string> handleRecord = (status, gitPath) =>
            {
                if (string.IsNullOrEmpty(gitPath))
                {
                    return;
                }

                if (this.TryAddStagedFileToModifiedPaths(gitPath, out bool wasModifiedPath))
                {
                    added++;
                }

                // Added files (in index but not in HEAD) are ProjFS placeholders that
                // would vanish when the projection reverts to HEAD. Collect them for
                // hydration below. A path that already was a modified path is a file that
                // the user or Git owns in the working tree, and it can have unstaged
                // changes, so it is not overwritten with the staged content.
                if (!wasModifiedPath && status.StartsWith("A"))
                {
                    addedFilePaths.Add(gitPath);
                }
            };

            bool streamOutput = gitProcess.GetConfigBoolOrDefault(
                GVFSConstants.GitConfig.StreamGitStatusOutput,
                GVFSConstants.GitConfig.StreamGitStatusOutputDefault);

            GitProcess.Result result;
            if (streamOutput)
            {
                int seconds = gitProcess.GetConfigIntOrDefault(
                    GVFSConstants.GitConfig.GitStatusStreamTimeoutSeconds,
                    GVFSConstants.GitConfig.GitStatusStreamTimeoutSecondsDefault);
                int timeoutMs = (seconds > 0 && seconds <= int.MaxValue / 1000) ? seconds * 1000 : -1;

                // Collect the (status, path) records as they stream in, but do NOT mutate ModifiedPaths
                // yet: the callback runs while git is still executing and before the exit code is known,
                // so applying records eagerly would leave a partial ModifiedPaths update behind if git
                // later fails. Buffer the parsed records instead and apply them only after success below.
                // Holding the records as many small strings (rather than git's whole stdout blob in one
                // contiguous buffer) still avoids the large-array allocation that caused the OOM.
                List<KeyValuePair<string, string>> pendingRecords = new List<KeyValuePair<string, string>>();
                string pendingStatus = null;
                result = gitProcess.DiffCachedNameStatus(
                    token =>
                    {
                        if (pendingStatus == null)
                        {
                            pendingStatus = token;
                            return;
                        }

                        string status = pendingStatus;
                        pendingStatus = null;
                        pendingRecords.Add(new KeyValuePair<string, string>(status, token));
                    },
                    pathspecs,
                    pathspecFromFile,
                    pathspecFileNul,
                    timeoutMs);

                if (result.ExitCodeIsSuccess && pendingStatus != null)
                {
                    // The -z stream ended on a status token with no matching path, so the staged-file
                    // list is incomplete (e.g. git was killed mid-write). Acting on a partial list would
                    // leave staged files out of ModifiedPaths, so fail and let the caller retry rather
                    // than silently dropping the last entry.
                    EventMetadata incompleteMetadata = new EventMetadata();
                    incompleteMetadata.Add("ExitCode", result.ExitCode);
                    this.context.Tracer.RelatedError(
                        incompleteMetadata,
                        nameof(this.AddStagedFilesToModifiedPaths) + ": git diff --cached output ended on an unpaired status token; refusing to act on an incomplete staged-file list");
                    return false;
                }

                // Apply the buffered records only now that git exited successfully, so a mid-stream
                // failure never leaves a partial ModifiedPaths mutation behind.
                if (result.ExitCodeIsSuccess)
                {
                    foreach (KeyValuePair<string, string> record in pendingRecords)
                    {
                        handleRecord(record.Key, record.Value);
                    }
                }

                addedCount = added;
            }
            else
            {
                result = gitProcess.DiffCachedNameStatus(pathspecs, pathspecFromFile, pathspecFileNul);

                if (result.OutputTruncated)
                {
                    // The staged-file list exceeded the capture buffer. Acting on a partial list would
                    // leave some staged files out of ModifiedPaths (skip-worktree not cleared, stale
                    // placeholders), which is worse than failing. Fail safe and let the caller retry.
                    EventMetadata truncatedMetadata = new EventMetadata();
                    truncatedMetadata.Add("ExitCode", result.ExitCode);
                    this.context.Tracer.RelatedError(
                        truncatedMetadata,
                        nameof(this.AddStagedFilesToModifiedPaths) + ": git diff --cached output was truncated; refusing to update ModifiedPaths from a partial staged-file list");
                    return false;
                }

                if (result.ExitCodeIsSuccess && !string.IsNullOrEmpty(result.Output))
                {
                    string[] parts = result.Output.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);

                    // Parts alternate: status, path, status, path, ...
                    for (int i = 0; i + 1 < parts.Length; i += 2)
                    {
                        handleRecord(parts[i], parts[i + 1]);
                    }
                }

                addedCount = added;
            }

            if (result.ExitCodeIsSuccess)
            {
                // Write added files from the git object store to disk as full files
                // so they persist across projection changes. Batched into as few git
                // process invocations as possible.
                if (addedFilePaths.Count > 0)
                {
                    if (!this.WriteStagedFilesToWorkingDirectory(gitProcess, addedFilePaths))
                    {
                        success = false;
                    }
                }
            }
            else
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("ExitCode", result.ExitCode);
                metadata.Add("Errors", result.Errors ?? string.Empty);
                this.context.Tracer.RelatedError(
                    metadata,
                    nameof(this.AddStagedFilesToModifiedPaths) + ": git diff --cached failed");
                success = false;
            }

            return success;
        }

        /// <summary>
        /// Add one staged file to ModifiedPaths, and report it to the working-tree change
        /// observer.
        /// </summary>
        /// <remarks>
        /// <c>git reset --soft</c> changes which files are staged without a file system write, so
        /// no callback reports these paths. With a sparse index, Git clears skip-worktree only for
        /// a path that has its own index entry, so the cone must include the path before Git
        /// unstages it. The observer makes a cone change pending when the cone does not include
        /// the path.
        /// </remarks>
        /// <param name="gitPath">The path relative to the working-tree root, with forward slashes.</param>
        /// <param name="wasModifiedPath">
        /// True when ModifiedPaths already had the path or one of its parent folders before this call.
        /// </param>
        /// <returns>True when ModifiedPaths has the path or one of its parent folders.</returns>
        internal bool TryAddStagedFileToModifiedPaths(string gitPath, out bool wasModifiedPath)
        {
            wasModifiedPath = false;
            if (string.IsNullOrEmpty(gitPath))
            {
                return false;
            }

            string platformPath = gitPath.Replace(GVFSConstants.GitPathSeparator, Path.DirectorySeparatorChar);
            wasModifiedPath = this.IsPathOrParentInModifiedPaths(platformPath, isFolder: false);
            if (!this.modifiedPaths.TryAdd(platformPath, isFolder: false, isRetryable: out _))
            {
                return false;
            }

            this.NotifyWorkingDirectoryChange(platformPath, isFolder: false);
            return true;
        }

        /// <summary>
        /// Writes the staged (index) versions of files to the working directory as
        /// full files, bypassing ProjFS. Uses "git checkout-index --force" with
        /// batched paths to minimize process invocations.
        /// Returns true if all batches succeeded, false if any failed.
        /// </summary>
        private bool WriteStagedFilesToWorkingDirectory(GitProcess gitProcess, List<string> gitPaths)
        {
            bool allSucceeded = true;
            try
            {
                List<GitProcess.Result> results = gitProcess.CheckoutIndexForFiles(gitPaths);
                foreach (GitProcess.Result result in results)
                {
                    if (!result.ExitCodeIsSuccess)
                    {
                        allSucceeded = false;
                        EventMetadata metadata = new EventMetadata();
                        metadata.Add("pathCount", gitPaths.Count);
                        metadata.Add("error", result.Errors);
                        this.context.Tracer.RelatedWarning(
                            metadata,
                            nameof(this.WriteStagedFilesToWorkingDirectory) + ": git checkout-index failed");
                    }
                }
            }
            catch (Exception e)
            {
                allSucceeded = false;
                EventMetadata metadata = new EventMetadata();
                metadata.Add("pathCount", gitPaths.Count);
                metadata.Add("Exception", e.ToString());
                this.context.Tracer.RelatedWarning(metadata, nameof(this.WriteStagedFilesToWorkingDirectory) + ": Failed to write files");
            }

            return allSucceeded;
        }

        public virtual void OnIndexFileChange()
        {
            string lockedGitCommand = this.context.Repository.GVFSLock.GetLockedGitCommand();
            GitCommandLineParser gitCommand = new GitCommandLineParser(lockedGitCommand);
            if (!gitCommand.IsValidGitCommand)
            {
                // Something wrote to the index without holding the GVFS lock, so we invalidate the projection
                this.InvalidateState(invalidateProjection: true, invalidateModifiedPaths: false);

                // But this isn't something we expect to see, so log a warning
                EventMetadata metadata = new EventMetadata
                {
                    { "Area", EtwArea },
                    { TracingConstants.MessageKey.WarningMessage, "Index modified without git holding GVFS lock" },
                };

                this.context.Tracer.RelatedEvent(EventLevel.Warning, $"{nameof(this.OnIndexFileChange)}_NoLock", metadata);
            }
        }

        public void InvalidateGitStatusCache()
        {
            this.gitStatusCache.Invalidate();

            // If there are background tasks queued up, then it will be
            // refreshed after they have been processed.
            if (this.backgroundFileSystemTaskRunner.IsEmpty)
            {
                this.gitStatusCache.RefreshAsynchronously();
            }
        }

        public EnlistmentHydrationSummary GetCachedHydrationSummary(out NamedPipeMessages.HydrationStatus.CacheInfo info)
        {
            return this.gitStatusCache.GetCachedHydrationSummary(out info);
        }

        public int GetProjectedFolderCount()
        {
            return this.GitIndexProjection.GetProjectedFolderCount();
        }

        public virtual void OnLogsHeadChange()
        {
            // Don't open the .git\logs\HEAD file here to check its attributes as we're in a callback for the .git folder
            lock (this.logsHeadFilePropertiesLock)
            {
                this.logsHeadFileProperties = null;
            }
        }

        public void OnHeadOrRefChanged()
        {
            this.InvalidateGitStatusCache();
        }

        /// <summary>
        /// This method signals that the repository git exclude file
        /// has been modified (i.e. .git/info/exclude)
        /// </summary>
        public void OnExcludeFileChanged()
        {
            this.InvalidateGitStatusCache();
        }

        /// <summary>
        /// The sparse-checkout file (.git/info/sparse-checkout) was written, replaced, or deleted.
        /// </summary>
        public virtual void OnSparseCheckoutFileChanged()
        {
            Volatile.Read(ref this.workingDirectoryChangeObserver)?.OnSparseCheckoutFileChanged();
        }

        /// <summary>
        /// Set the receiver of working-tree changes, or null to stop the notifications. The
        /// receiver runs in file system callbacks.
        /// </summary>
        public void SetWorkingDirectoryChangeObserver(IWorkingDirectoryChangeObserver observer)
        {
            Volatile.Write(ref this.workingDirectoryChangeObserver, observer);
        }

        /// <summary>
        /// A handle to a file that was written was closed. This happens for every change, also
        /// for a file that already is a full file.
        /// </summary>
        public void OnFileModified(string relativePath)
        {
            this.InvalidateGitStatusCache();
            this.NotifyWorkingDirectoryChange(relativePath, isFolder: false);
        }

        public void OnFileCreated(string relativePath)
        {
            this.AddToNewlyCreatedList(relativePath, isFolder: false);
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFileCreated(relativePath));
            this.NotifyWorkingDirectoryChange(relativePath, isFolder: false);
        }

        public void OnFileOverwritten(string relativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFileOverwritten(relativePath));
            this.NotifyWorkingDirectoryChange(relativePath, isFolder: false);
        }

        public void OnFileSuperseded(string relativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFileSuperseded(relativePath));
            this.NotifyWorkingDirectoryChange(relativePath, isFolder: false);
        }

        public void OnFileConvertedToFull(string relativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFileConvertedToFull(relativePath));
            this.NotifyWorkingDirectoryChange(relativePath, isFolder: false);
        }

        public void OnFailedFileHydration(string relativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFailedFileHydration(relativePath));
        }

        public virtual void OnFileRenamed(string oldRelativePath, string newRelativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFileRenamed(oldRelativePath, newRelativePath));
            this.NotifyWorkingDirectoryChange(oldRelativePath, isFolder: false);
            this.NotifyWorkingDirectoryChange(newRelativePath, isFolder: false);
        }

        public virtual void OnFileHardLinkCreated(string newLinkRelativePath, string existingRelativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFileHardLinkCreated(newLinkRelativePath, existingRelativePath));
            this.NotifyWorkingDirectoryChange(newLinkRelativePath, isFolder: false);
        }

        public virtual void OnFileSymLinkCreated(string newLinkRelativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFileSymLinkCreated(newLinkRelativePath));
            this.NotifyWorkingDirectoryChange(newLinkRelativePath, isFolder: false);
        }

        public void OnFileDeleted(string relativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFileDeleted(relativePath));
            this.NotifyWorkingDirectoryChange(relativePath, isFolder: false);
        }

        public void OnFilePreDelete(string relativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFilePreDelete(relativePath));
        }

        /// <summary>
        /// Called to indicate a folder was created
        /// </summary>
        /// <param name="relativePath">The relative path to the newly created folder</param>
        /// <param name="sparseFoldersUpdated">
        /// true when the folder is successfully added to the sparse list because it is in the projection but currently excluded.
        /// false when the folder was not excluded or there was a failure adding to the sparse list.
        /// </param>
        public void OnFolderCreated(string relativePath, out bool sparseFoldersUpdated)
        {
            sparseFoldersUpdated = false;
            GitIndexProjection.PathSparseState pathProjectionState = this.GitIndexProjection.GetFolderPathSparseState(relativePath);
            if (pathProjectionState == GitIndexProjection.PathSparseState.Excluded)
            {
                if (this.GitIndexProjection.TryAddSparseFolder(relativePath))
                {
                    sparseFoldersUpdated = true;
                    return;
                }
            }

            this.AddToNewlyCreatedList(relativePath, isFolder: true);
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFolderCreated(relativePath));
            this.NotifyWorkingDirectoryChange(relativePath, isFolder: true);
        }

        public virtual void OnFolderRenamed(string oldRelativePath, string newRelativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFolderRenamed(oldRelativePath, newRelativePath));
            this.NotifyWorkingDirectoryChange(oldRelativePath, isFolder: true);
            this.NotifyWorkingDirectoryChange(newRelativePath, isFolder: true);
        }

        public void OnFolderDeleted(string relativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFolderDeleted(relativePath));
            this.NotifyWorkingDirectoryChange(relativePath, isFolder: true);
        }

        public void OnPossibleTombstoneFolderCreated(string relativePath)
        {
            this.GitIndexProjection.OnPossibleTombstoneFolderCreated(relativePath);
        }

        public void OnFolderPreDelete(string relativePath)
        {
            this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnFolderPreDelete(relativePath));
        }

        private void NotifyWorkingDirectoryChange(string relativePath, bool isFolder)
        {
            IWorkingDirectoryChangeObserver observer = Volatile.Read(ref this.workingDirectoryChangeObserver);
            if (observer != null && !string.IsNullOrEmpty(relativePath) && !IsPathInsideDotGit(relativePath))
            {
                observer.OnWorkingDirectoryPathChanged(relativePath, isFolder);
            }
        }

        public void OnPlaceholderFileCreated(string relativePath, string sha, string triggeringProcessImageFileName)
        {
            this.GitIndexProjection.OnPlaceholderFileCreated(relativePath, sha);

            // Note: Because OnPlaceholderFileCreated is not synchronized on all platforms it is possible that GVFS will double count
            // the creation of file placeholders if multiple requests for the same file are received at the same time on different
            // threads.
            //
            // triggeringProcessImageFileName can be null when ProjFS reports a triggering process ID of 0 (e.g. kernel or
            // system-level operations). The ProjFS managed API may pass null for the image file name in AOT builds.
            // ConcurrentDictionary does not allow null keys, so fall back to a sentinel value.
            this.filePlaceHolderCreationCount.AddOrUpdate(
                triggeringProcessImageFileName ?? string.Empty,
                (imageName) => { return new PlaceHolderCreateCounter(); },
                (key, oldCount) => { oldCount.Increment(); return oldCount; });
        }

        public void OnPlaceholderCreateBlockedForGit()
        {
            Interlocked.Increment(ref this.placeholderCreationBlockedForGitCount);
            this.GitIndexProjection.OnPlaceholderCreateBlockedForGit();
        }

        public void OnPlaceholderFolderCreated(string relativePath, string triggeringProcessImageFileName)
        {
            this.GitIndexProjection.OnPlaceholderFolderCreated(relativePath);

            this.folderPlaceHolderCreationCount.AddOrUpdate(
                triggeringProcessImageFileName ?? string.Empty,
                (imageName) => { return new PlaceHolderCreateCounter(); },
                (key, oldCount) => { oldCount.Increment(); return oldCount; });
        }

        public void OnPlaceholderFolderExpanded(string relativePath)
        {
            this.GitIndexProjection.OnPlaceholderFolderExpanded(relativePath);
        }

        public void OnPlaceholderFileHydrated(string triggeringProcessImageFileName)
        {
            this.fileHydrationCount.AddOrUpdate(
                triggeringProcessImageFileName ?? string.Empty,
                (imageName) => { return new PlaceHolderCreateCounter(); },
                (key, oldCount) => { oldCount.Increment(); return oldCount; });
        }

        public FileProperties GetLogsHeadFileProperties()
        {
            lock (this.logsHeadFilePropertiesLock)
            {
                if (this.logsHeadFileProperties == null)
                {
                    try
                    {
                        this.logsHeadFileProperties = this.context.FileSystem.GetFileProperties(this.logsHeadPath);
                    }
                    catch (Exception e)
                    {
                        EventMetadata metadata = this.CreateEventMetadata(relativePath: null, exception: e);
                        this.context.Tracer.RelatedWarning(metadata, "GetLogsHeadFileProperties: Exception thrown from GetFileProperties", Keywords.Telemetry);

                        return FileProperties.DefaultFile;
                    }
                }

                return this.logsHeadFileProperties;
            }
        }

        private FileSystemWatcher CreateWorktreeLogsHeadWatcher()
        {
            FileSystemWatcher watcher = new FileSystemWatcher(
                this.context.Enlistment.Worktree.WorktreeGitDir,
                GVFSConstants.DotGit.Logs.HeadName);
            watcher.IncludeSubdirectories = true;
            watcher.NotifyFilter =
                NotifyFilters.CreationTime |
                NotifyFilters.FileName |
                NotifyFilters.LastWrite |
                NotifyFilters.Size;
            watcher.Changed += this.OnWorktreeGitFileChanged;
            watcher.Created += this.OnWorktreeGitFileChanged;
            watcher.Deleted += this.OnWorktreeGitFileChanged;
            watcher.Renamed += this.OnWorktreeGitFileRenamed;
            watcher.Error += this.OnWorktreeGitWatcherError;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }

        private void OnWorktreeGitFileChanged(object sender, FileSystemEventArgs args)
        {
            if (args.FullPath.Equals(this.logsHeadPath, GVFSPlatform.Instance.Constants.PathComparison))
            {
                this.OnLogsHeadChange();
            }
        }

        private void OnWorktreeGitFileRenamed(object sender, RenamedEventArgs args)
        {
            if (args.FullPath.Equals(this.logsHeadPath, GVFSPlatform.Instance.Constants.PathComparison) ||
                args.OldFullPath.Equals(this.logsHeadPath, GVFSPlatform.Instance.Constants.PathComparison))
            {
                this.OnLogsHeadChange();
            }
        }

        private void OnWorktreeGitWatcherError(object sender, ErrorEventArgs args)
        {
            EventMetadata metadata = this.CreateEventMetadata(relativePath: null, exception: args.GetException());
            this.context.Tracer.RelatedWarning(metadata, "Worktree HEAD reflog watcher reported an error", Keywords.Telemetry);
            this.OnLogsHeadChange();
        }

        private static bool CheckConditionWithRetry(Func<bool> predicate, int retries, int millisecondsToSleep)
        {
            bool result = predicate();
            while (!result && retries > 0)
            {
                Thread.Sleep(millisecondsToSleep);
                result = predicate();
                --retries;
            }

            return result;
        }

        private EventMetadata GetProcessInteractionData(ConcurrentDictionary<string, PlaceHolderCreateCounter> collectedData, ref bool logToFile)
        {
            EventMetadata metadata = new EventMetadata();

            if (collectedData.Count > 0)
            {
                int count = 0;
                foreach (KeyValuePair<string, PlaceHolderCreateCounter> processCount in
                collectedData.OrderByDescending((KeyValuePair<string, PlaceHolderCreateCounter> kvp) => kvp.Value.Count).Take(10))
                {
                    ++count;
                    metadata.Add("ProcessName" + count, processCount.Key);
                    metadata.Add("ProcessCount" + count, processCount.Value.Count);
                }

                logToFile = true;
            }

            return metadata;
        }

        // Captures the current state of dictionary, and resets it
        // This approach is optimal for our use case to preserve all entries while avoiding additional locking
        private ConcurrentDictionary<string, PlaceHolderCreateCounter> GetAndResetProcessCountMetadata(ref ConcurrentDictionary<string, PlaceHolderCreateCounter> collectedData)
        {
            ConcurrentDictionary<string, PlaceHolderCreateCounter> localData = collectedData;
            collectedData = new ConcurrentDictionary<string, PlaceHolderCreateCounter>(GVFSPlatform.Instance.Constants.PathComparer);
            return localData;
        }

        private void InvalidateState(bool invalidateProjection, bool invalidateModifiedPaths)
        {
            if (invalidateProjection)
            {
                this.GitIndexProjection.InvalidateProjection();
            }

            if (invalidateModifiedPaths)
            {
                this.GitIndexProjection.InvalidateModifiedFiles();
                this.backgroundFileSystemTaskRunner.Enqueue(FileSystemTask.OnIndexWriteRequiringModifiedPathsValidation());
            }

            this.InvalidateGitStatusCache();
            this.newlyCreatedFileAndFolderPaths.Clear();
        }

        private bool GitCommandLeavesProjectionUnchanged(GitCommandLineParser gitCommand)
        {
            return
                gitCommand.IsVerb(LeavesProjectionUnchangedVerbs) ||
                gitCommand.IsResetSoftOrMixed() ||
                gitCommand.IsCheckoutWithFilePaths();
        }

        private bool GitCommandRequiresModifiedPathValidationAfterIndexChange(GitCommandLineParser gitCommand)
        {
            return
                gitCommand.IsVerb(GitCommandLineParser.Verbs.UpdateIndex) ||
                gitCommand.IsResetMixed();
        }

        private FileSystemTaskResult PreBackgroundOperation()
        {
            return this.GitIndexProjection.OpenIndexForRead();
        }

        private FileSystemTaskResult ExecuteBackgroundOperation(FileSystemTask gitUpdate)
        {
            EventMetadata metadata = new EventMetadata();

            FileSystemTaskResult result;

            switch (gitUpdate.Operation)
            {
                case FileSystemTask.OperationType.OnFileCreated:
                case FileSystemTask.OperationType.OnFailedPlaceholderDelete:
                case FileSystemTask.OperationType.OnFileSymLinkCreated:
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);
                    result = this.AddModifiedPathAndRemoveFromPlaceholderList(gitUpdate.VirtualPath);
                    break;

                case FileSystemTask.OperationType.OnFileHardLinkCreated:
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);
                    metadata.Add("oldVirtualPath", gitUpdate.OldVirtualPath);
                    result = FileSystemTaskResult.Success;
                    if (!string.IsNullOrEmpty(gitUpdate.OldVirtualPath) && !IsPathInsideDotGit(gitUpdate.OldVirtualPath))
                    {
                        result = this.AddModifiedPathAndRemoveFromPlaceholderList(gitUpdate.OldVirtualPath);
                    }

                    if ((result == FileSystemTaskResult.Success) &&
                        !string.IsNullOrEmpty(gitUpdate.VirtualPath) && !IsPathInsideDotGit(gitUpdate.VirtualPath))
                    {
                        result = this.AddModifiedPathAndRemoveFromPlaceholderList(gitUpdate.VirtualPath);
                    }

                    break;

                case FileSystemTask.OperationType.OnFileRenamed:
                    metadata.Add("oldVirtualPath", gitUpdate.OldVirtualPath);
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);
                    result = FileSystemTaskResult.Success;
                    if (!string.IsNullOrEmpty(gitUpdate.OldVirtualPath) && !IsPathInsideDotGit(gitUpdate.OldVirtualPath))
                    {
                        if (this.newlyCreatedFileAndFolderPaths.Contains(gitUpdate.OldVirtualPath))
                        {
                            result = this.TryRemoveModifiedPath(gitUpdate.OldVirtualPath, isFolder: false);
                        }
                        else
                        {
                            result = this.AddModifiedPathAndRemoveFromPlaceholderList(gitUpdate.OldVirtualPath);
                        }
                    }

                    if (result == FileSystemTaskResult.Success &&
                        !string.IsNullOrEmpty(gitUpdate.VirtualPath) &&
                        !IsPathInsideDotGit(gitUpdate.VirtualPath))
                    {
                        result = this.AddModifiedPathAndRemoveFromPlaceholderList(gitUpdate.VirtualPath);
                    }

                    break;

                case FileSystemTask.OperationType.OnFilePreDelete:
                    // This code assumes that the current implementations of FileSystemVirtualizer will call either
                    // the PreDelete or the Delete not both so if a new implementation starts calling both
                    // this will need to be cleaned up to not duplicate the work that is being done.
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);
                    if (this.newlyCreatedFileAndFolderPaths.Contains(gitUpdate.VirtualPath))
                    {
                        string fullPathToFile = Path.Combine(this.context.Enlistment.WorkingDirectoryRoot, gitUpdate.VirtualPath);

                        // Because this is a predelete message the file could still be on disk when we make this check
                        // so we retry for a limited time before deciding the delete didn't happen
                        bool fileDeleted = CheckConditionWithRetry(() => !this.context.FileSystem.FileExists(fullPathToFile), NumberOfRetriesCheckingForDeleted, MillisecondsToSleepBeforeCheckingForDeleted);
                        if (fileDeleted)
                        {
                            result = this.TryRemoveModifiedPath(gitUpdate.VirtualPath, isFolder: false);
                        }
                        else
                        {
                            result = FileSystemTaskResult.Success;
                        }
                    }
                    else
                    {
                        result = this.AddModifiedPathAndRemoveFromPlaceholderList(gitUpdate.VirtualPath);
                    }

                    break;

                case FileSystemTask.OperationType.OnFileDeleted:
                    // This code assumes that the current implementations of FileSystemVirtualizer will call either
                    // the PreDelete or the Delete not both so if a new implementation starts calling both
                    // this will need to be cleaned up to not duplicate the work that is being done.
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);
                    if (this.newlyCreatedFileAndFolderPaths.Contains(gitUpdate.VirtualPath))
                    {
                        result = this.TryRemoveModifiedPath(gitUpdate.VirtualPath, isFolder: false);
                    }
                    else
                    {
                        result = this.AddModifiedPathAndRemoveFromPlaceholderList(gitUpdate.VirtualPath);
                    }

                    break;

                case FileSystemTask.OperationType.OnFileOverwritten:
                case FileSystemTask.OperationType.OnFileSuperseded:
                case FileSystemTask.OperationType.OnFileConvertedToFull:
                case FileSystemTask.OperationType.OnFailedPlaceholderUpdate:
                case FileSystemTask.OperationType.OnFailedFileHydration:
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);
                    result = this.AddModifiedPathAndRemoveFromPlaceholderList(gitUpdate.VirtualPath);
                    break;

                case FileSystemTask.OperationType.OnFolderCreated:
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);
                    result = this.TryAddModifiedPath(gitUpdate.VirtualPath, isFolder: true);

                    break;

                case FileSystemTask.OperationType.OnFolderRenamed:
                    result = FileSystemTaskResult.Success;
                    metadata.Add("oldVirtualPath", gitUpdate.OldVirtualPath);
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);

                    if (!string.IsNullOrEmpty(gitUpdate.OldVirtualPath) &&
                        this.newlyCreatedFileAndFolderPaths.Contains(gitUpdate.OldVirtualPath))
                    {
                        result = this.TryRemoveModifiedPath(gitUpdate.OldVirtualPath, isFolder: true);
                    }

                    // An empty destination path means the folder was renamed to somewhere outside of the repo
                    // Note that only full folders can be moved\renamed, and so there will already be a recursive
                    // sparse-checkout entry for the virtualPath of the folder being moved (meaning that no
                    // additional work is needed for any files\folders inside the folder being moved)
                    if (result == FileSystemTaskResult.Success && !string.IsNullOrEmpty(gitUpdate.VirtualPath))
                    {
                        this.AddToNewlyCreatedList(gitUpdate.VirtualPath, isFolder: true);
                        result = this.TryAddModifiedPath(gitUpdate.VirtualPath, isFolder: true);
                        if (result == FileSystemTaskResult.Success)
                        {
                            Queue<string> relativeFolderPaths = new Queue<string>();
                            relativeFolderPaths.Enqueue(gitUpdate.VirtualPath);

                            // Remove old paths from modified paths if in the newly created list
                            while (relativeFolderPaths.Count > 0)
                            {
                                string folderPath = relativeFolderPaths.Dequeue();
                                if (result == FileSystemTaskResult.Success)
                                {
                                    try
                                    {
                                        foreach (DirectoryItemInfo itemInfo in this.context.FileSystem.ItemsInDirectory(Path.Combine(this.context.Enlistment.WorkingDirectoryRoot, folderPath)))
                                        {
                                            string itemVirtualPath = Path.Combine(folderPath, itemInfo.Name);
                                            string oldItemVirtualPath = gitUpdate.OldVirtualPath + itemVirtualPath.Substring(gitUpdate.VirtualPath.Length);

                                            this.AddToNewlyCreatedList(itemVirtualPath, isFolder: itemInfo.IsDirectory);
                                            if (this.newlyCreatedFileAndFolderPaths.Contains(oldItemVirtualPath))
                                            {
                                                result = this.TryRemoveModifiedPath(oldItemVirtualPath, isFolder: itemInfo.IsDirectory);
                                            }

                                            if (itemInfo.IsDirectory)
                                            {
                                                relativeFolderPaths.Enqueue(itemVirtualPath);
                                            }
                                        }
                                    }
                                    catch (DirectoryNotFoundException)
                                    {
                                        // DirectoryNotFoundException can occur when the renamed folder (or one of its children) is
                                        // deleted prior to the background thread running
                                        EventMetadata exceptionMetadata = new EventMetadata();
                                        exceptionMetadata.Add("Area", "ExecuteBackgroundOperation");
                                        exceptionMetadata.Add("Operation", gitUpdate.Operation.ToString());
                                        exceptionMetadata.Add("oldVirtualPath", gitUpdate.OldVirtualPath);
                                        exceptionMetadata.Add("virtualPath", gitUpdate.VirtualPath);
                                        exceptionMetadata.Add(TracingConstants.MessageKey.InfoMessage, "DirectoryNotFoundException while traversing folder path");
                                        exceptionMetadata.Add("folderPath", folderPath);
                                        this.context.Tracer.RelatedEvent(EventLevel.Informational, "DirectoryNotFoundWhileUpdatingModifiedPaths", exceptionMetadata);
                                    }
                                    catch (IOException e)
                                    {
                                        metadata.Add("Details", "IOException while traversing folder path");
                                        metadata.Add("folderPath", folderPath);
                                        metadata.Add("Exception", e.ToString());
                                        result = FileSystemTaskResult.RetryableError;
                                        break;
                                    }
                                    catch (UnauthorizedAccessException e)
                                    {
                                        metadata.Add("Details", "UnauthorizedAccessException while traversing folder path");
                                        metadata.Add("folderPath", folderPath);
                                        metadata.Add("Exception", e.ToString());
                                        result = FileSystemTaskResult.RetryableError;
                                        break;
                                    }
                                }
                                else
                                {
                                    break;
                                }
                            }
                        }
                    }

                    break;

                case FileSystemTask.OperationType.OnFolderPreDelete:
                    // This code assumes that the current implementations of FileSystemVirtualizer will call either
                    // the PreDelete or the Delete not both so if a new implementation starts calling both
                    // this will need to be cleaned up to not duplicate the work that is being done.
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);
                    if (this.newlyCreatedFileAndFolderPaths.Contains(gitUpdate.VirtualPath))
                    {
                        string fullPathToFolder = Path.Combine(this.context.Enlistment.WorkingDirectoryRoot, gitUpdate.VirtualPath);

                        // Because this is a predelete message the file could still be on disk when we make this check
                        // so we retry for a limited time before deciding the delete didn't happen
                        bool folderDeleted = CheckConditionWithRetry(() => !this.context.FileSystem.DirectoryExists(fullPathToFolder), NumberOfRetriesCheckingForDeleted, MillisecondsToSleepBeforeCheckingForDeleted);
                        if (folderDeleted)
                        {
                            result = this.TryRemoveModifiedPath(gitUpdate.VirtualPath, isFolder: true);
                        }
                        else
                        {
                            result = FileSystemTaskResult.Success;
                        }
                    }
                    else
                    {
                        result = this.TryAddModifiedPath(gitUpdate.VirtualPath, isFolder: true);
                    }

                    break;

                case FileSystemTask.OperationType.OnFolderDeleted:
                    // This code assumes that the current implementations of FileSystemVirtualizer will call either
                    // the PreDelete or the Delete not both so if a new implementation starts calling both
                    // this will need to be cleaned up to not duplicate the work that is being done.
                    metadata.Add("virtualPath", gitUpdate.VirtualPath);
                    if (this.newlyCreatedFileAndFolderPaths.Contains(gitUpdate.VirtualPath))
                    {
                        result = this.TryRemoveModifiedPath(gitUpdate.VirtualPath, isFolder: true);
                    }
                    else
                    {
                        result = this.TryAddModifiedPath(gitUpdate.VirtualPath, isFolder: true);
                    }

                    break;

                case FileSystemTask.OperationType.OnFolderFirstWrite:
                    result = FileSystemTaskResult.Success;
                    break;

                case FileSystemTask.OperationType.OnIndexWriteRequiringModifiedPathsValidation:
                    result = this.GitIndexProjection.AddMissingModifiedFiles();
                    break;

                case FileSystemTask.OperationType.OnPlaceholderCreationsBlockedForGit:
                    this.GitIndexProjection.ClearNegativePathCacheIfPollutedByGit();
                    result = FileSystemTaskResult.Success;
                    break;

                default:
                    throw new InvalidOperationException("Invalid background operation");
            }

            if (result != FileSystemTaskResult.Success)
            {
                metadata.Add("Area", "ExecuteBackgroundOperation");
                metadata.Add("Operation", gitUpdate.Operation.ToString());
                metadata.Add(TracingConstants.MessageKey.WarningMessage, "Background operation failed");
                metadata.Add(nameof(result), result.ToString());
                this.context.Tracer.RelatedEvent(EventLevel.Warning, "FailedBackgroundOperation", metadata);
            }

            return result;
        }

        private void AddToNewlyCreatedList(string virtualPath, bool isFolder)
        {
            if (!this.modifiedPaths.Contains(virtualPath, isFolder))
            {
                this.newlyCreatedFileAndFolderPaths.Add(virtualPath);
            }
        }

        private FileSystemTaskResult TryRemoveModifiedPath(string virtualPath, bool isFolder)
        {
            if (!this.modifiedPaths.TryRemove(virtualPath, isFolder, out bool isRetryable))
            {
                return isRetryable ? FileSystemTaskResult.RetryableError : FileSystemTaskResult.FatalError;
            }

            this.newlyCreatedFileAndFolderPaths.TryRemove(virtualPath);

            this.InvalidateGitStatusCache();
            return FileSystemTaskResult.Success;
        }

        private FileSystemTaskResult TryAddModifiedPath(string virtualPath, bool isFolder)
        {
            if (!this.modifiedPaths.TryAdd(virtualPath, isFolder, out bool isRetryable))
            {
                return isRetryable ? FileSystemTaskResult.RetryableError : FileSystemTaskResult.FatalError;
            }

            this.InvalidateGitStatusCache();
            return FileSystemTaskResult.Success;
        }

        private FileSystemTaskResult AddModifiedPathAndRemoveFromPlaceholderList(string virtualPath)
        {
            FileSystemTaskResult result = this.TryAddModifiedPath(virtualPath, isFolder: false);
            if (result != FileSystemTaskResult.Success)
            {
                return result;
            }

            bool isFolder;
            string fileName;

            // We don't want to fill the placeholder list with deletes for files that are
            // not in the projection so we make sure it is in the projection before removing.
            if (this.GitIndexProjection.IsPathProjected(virtualPath, out fileName, out isFolder))
            {
                this.GitIndexProjection.RemoveFromPlaceholderList(virtualPath);
            }

            return result;
        }

        private FileSystemTaskResult PostBackgroundOperation()
        {
            this.modifiedPaths.WriteAllEntriesAndFlush();
            this.gitStatusCache.RefreshAsynchronously();
            return this.GitIndexProjection.CloseIndex();
        }

        private EventMetadata CreateEventMetadata(
            string relativePath = null,
            Exception exception = null)
        {
            EventMetadata metadata = new EventMetadata();
            metadata.Add("Area", EtwArea);

            if (relativePath != null)
            {
                metadata.Add(nameof(relativePath), relativePath);
            }

            if (exception != null)
            {
                metadata.Add("Exception", exception.ToString());
            }

            return metadata;
        }

        private class PlaceHolderCreateCounter
        {
            private long count;

            public PlaceHolderCreateCounter()
            {
                this.count = 1;
            }

            public long Count
            {
                get { return this.count; }
            }

            public void Increment()
            {
                Interlocked.Increment(ref this.count);
            }
        }
    }
}
