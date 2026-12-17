using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.Common.Maintenance
{
    public class PrefetchStep : GitMaintenanceStep
    {
        private const int IoFailureRetryDelayMS = 50;
        private const int LockWaitTimeMs = 100;
        private const int WaitingOnLockLogThreshold = 50;
        private const string PrefetchCommitsAndTreesLock = "prefetch-commits-trees.lock";
        private const int NoExistingPrefetchPacks = -1;
        private readonly TimeSpan timeBetweenPrefetches = TimeSpan.FromMinutes(70);

        private readonly Action<List<string>> postFetchCallback;

        public PrefetchStep(GVFSContext context, GitObjects gitObjects, bool requireCacheLock = true)
            : this(context, gitObjects, requireCacheLock, postFetchCallback: null)
        {
        }

        public PrefetchStep(GVFSContext context, GitObjects gitObjects, bool requireCacheLock, Action<List<string>> postFetchCallback)
            : base(context, requireCacheLock)
        {
            this.GitObjects = gitObjects;
            this.postFetchCallback = postFetchCallback;
        }

        public override string Area => "PrefetchStep";

        protected GitObjects GitObjects { get; }

        public static long? GetPrefetchPackTimestamp(string packName)
        {
            string filename = Path.GetFileName(packName);
            if (!filename.StartsWith(GVFSConstants.PrefetchPackPrefix))
            {
                return null;
            }

            string[] parts = filename.Split('-');
            long parsed;
            if (parts.Length > 1 && long.TryParse(parts[1], out parsed))
            {
                return parsed;
            }

            return null;
        }

        public static bool HasCompletedPrefetchPacks(ITracer tracer, PhysicalFileSystem fileSystem, string gitPackRoot, bool requireOldestPackIndex = false)
        {
            try
            {
                if (!fileSystem.DirectoryExists(gitPackRoot))
                {
                    return false;
                }

                foreach (string pack in fileSystem.GetFiles(gitPackRoot, GVFSConstants.PrefetchPackPrefix + "-*.pack")
                    .Where(pack => GetPrefetchPackTimestamp(pack).HasValue)
                    .OrderBy(pack => GetPrefetchPackTimestamp(pack).Value))
                {
                    if (HasInProgressMarker(fileSystem, pack))
                    {
                        continue;
                    }

                    bool hasIndex = fileSystem.FileExists(Path.ChangeExtension(pack, ".idx"));
                    if (hasIndex || requireOldestPackIndex)
                    {
                        return hasIndex;
                    }
                }

                return false;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                tracer.RelatedWarning(10256,
                    new EventMetadata
                    {
                        { nameof(gitPackRoot), gitPackRoot },
                        { "Exception", ex.ToString() },
                    },
                    "Could not check for completed prefetch packs. Using initial-prefetch behavior.");
                return false;
            }
        }

        public bool TryPrefetchCommitsAndTrees(out string error, GitProcess gitProcess = null)
        {
            return this.TryPrefetchCommitsAndTrees(out error, out _, offloaded: false, gitProcess);
        }

        public bool TryPrefetchCommitsAndTreesForOffload(out string error, out bool offloadDeclined)
        {
            return this.TryPrefetchCommitsAndTrees(out error, out offloadDeclined, offloaded: true, gitProcess: null);
        }

        private bool TryPrefetchCommitsAndTrees(out string error, out bool offloadDeclined, bool offloaded, GitProcess gitProcess)
        {
            error = null;
            offloadDeclined = false;
            if (gitProcess == null)
            {
                gitProcess = new GitProcess(this.Context.Enlistment);
            }

            List<string> packIndexes;
            bool detectInvalidIndexes = this.IsPackIndexDetectionEnabled();
            bool? recoveryEnabled = detectInvalidIndexes ? this.IsPackfileRecoveryEnabled() : null;

            // We take our own lock here to keep background and foreground prefetches
            // from running at the same time.
            using (FileBasedLock prefetchLock = GVFSPlatform.Instance.CreateFileBasedLock(
                this.Context.FileSystem,
                this.Context.Tracer,
                Path.Combine(this.Context.Enlistment.GitPackRoot, PrefetchCommitsAndTreesLock)))
            {
                if (offloaded)
                {
                    if (!prefetchLock.TryAcquireLock() ||
                        (!detectInvalidIndexes && !HasCompletedPrefetchPacks(this.Context.Tracer, this.Context.FileSystem, this.Context.Enlistment.GitPackRoot, requireOldestPackIndex: true)))
                    {
                        offloadDeclined = true;
                        return false;
                    }
                }
                else
                {
                    WaitUntilLockIsAcquired(this.Context.Tracer, prefetchLock);
                }

                long maxGoodTimeStamp;

                if (!detectInvalidIndexes)
                {
                    this.GitObjects.DeleteStaleTempPrefetchPackAndIdxs();
                    this.GitObjects.DeleteTemporaryFiles();
                }

                if (!this.TryGetMaxGoodPrefetchTimestamp(out maxGoodTimeStamp, out error, detectInvalidIndexes, recoveryEnabled))
                {
                    return false;
                }

                if (offloaded && maxGoodTimeStamp == NoExistingPrefetchPacks)
                {
                    offloadDeclined = true;
                    return false;
                }

                if (detectInvalidIndexes)
                {
                    this.GitObjects.DeleteStaleTempPrefetchPackAndIdxs();
                    this.GitObjects.DeleteTemporaryFiles();
                }

                var trustPackIndexes = this.Context.Repository.LibGit2RepoInvoker.GetConfigBoolOrDefault(GVFSConstants.GitConfig.TrustPackIndexes, GVFSConstants.GitConfig.TrustPackIndexesDefault);
                bool validatePackContents = this.Context.Repository.LibGit2RepoInvoker.GetConfigBoolOrDefault(
                    GVFSConstants.GitConfig.ValidatePrefetchPacks, GVFSConstants.GitConfig.ValidatePrefetchPacksDefault);

                if (!this.GitObjects.TryDownloadPrefetchPacks(gitProcess, maxGoodTimeStamp, trustPackIndexes, out packIndexes, validatePackContents))
                {
                    error = "Failed to download prefetch packs";
                    return false;
                }

                this.UpdateKeepPacks();
            }

            this.SchedulePostFetchJob(packIndexes);

            return true;
        }

        private static bool HasInProgressMarker(PhysicalFileSystem fileSystem, string packPath)
        {
            try
            {
                fileSystem.GetAttributes(Path.ChangeExtension(packPath, GVFSConstants.InProgressPrefetchMarkerExtension));
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        protected override void PerformMaintenance()
        {
            long last;
            string error = null;
            bool detectInvalidIndexes = this.IsPackIndexDetectionEnabled();

            if (!this.TryGetMaxGoodPrefetchTimestamp(out last, out error, detectInvalidIndexes))
            {
                if (!detectInvalidIndexes)
                {
                    this.Context.Tracer.RelatedError(10257, error);
                }
                return;
            }

            if (last == NoExistingPrefetchPacks)
            {
                /* If there are no existing prefetch packs, that means that either the
                 * first prefetch is still in progress or the clone was run with "--no-prefetch".
                 * In either case, we should not run prefetch as a maintenance task.
                 * If users want to prefetch after cloning with "--no-prefetch", they can run
                 * "gvfs prefetch" manually. Also, "git pull" and "git fetch" will run prefetch
                 * as a pre-command hook. */
                this.Context.Tracer.RelatedInfo(10258, this.Area + ": Skipping prefetch since there are no existing prefetch packs");
                return;
            }

            DateTime lastDateTime = EpochConverter.FromUnixEpochSeconds(last);
            DateTime now = DateTime.UtcNow;

            if (now - lastDateTime <= this.timeBetweenPrefetches)
            {
                this.Context.Tracer.RelatedInfo(10259, this.Area + ": Skipping prefetch since most-recent prefetch ({0}) is too close to now ({1})", lastDateTime, now);
                return;
            }

            this.RunGitCommand(
                process =>
                {
                    this.TryPrefetchCommitsAndTrees(out error, process);
                    return null;
                },
                nameof(this.TryPrefetchCommitsAndTrees));

            if (!string.IsNullOrEmpty(error))
            {
                this.Context.Tracer.RelatedWarning(10260,
                    metadata: this.CreateEventMetadata(),
                    message: $"{nameof(this.TryPrefetchCommitsAndTrees)} failed with error '{error}'",
                    keywords: Keywords.Telemetry);
            }
        }

        private static void WaitUntilLockIsAcquired(ITracer tracer, FileBasedLock fileBasedLock)
        {
            int attempt = 0;
            while (!fileBasedLock.TryAcquireLock())
            {
                Thread.Sleep(LockWaitTimeMs);
                ++attempt;
                if (attempt == WaitingOnLockLogThreshold)
                {
                    attempt = 0;
                    tracer.RelatedInfo(10261, "WaitUntilLockIsAcquired: Waiting to acquire prefetch lock");
                }
            }
        }

        private bool TryGetMaxGoodPrefetchTimestamp(
            out long maxGoodTimestamp, out string error, bool? detectInvalidIndexes = null, bool? recoveryEnabled = null)
        {
            this.Context.FileSystem.CreateDirectory(this.Context.Enlistment.GitPackRoot);

            if (detectInvalidIndexes ?? this.IsPackIndexDetectionEnabled())
            {
                return this.TryGetDetectedPrefetchTimestamp(out maxGoodTimestamp, out error, recoveryEnabled ?? this.IsPackfileRecoveryEnabled());
            }

            string[] packs = this.GitObjects.ReadPackFileNames(this.Context.Enlistment.GitPackRoot, GVFSConstants.PrefetchPackPrefix);
            List<PrefetchPackInfo> orderedPacks = packs
                .Where(pack => GetPrefetchPackTimestamp(pack).HasValue
                    && !this.Context.FileSystem.FileExists(
                        Path.ChangeExtension(pack, GVFSConstants.InProgressPrefetchMarkerExtension)))
                .Select(pack => new PrefetchPackInfo(GetPrefetchPackTimestamp(pack).Value, pack))
                .OrderBy(packInfo => packInfo.Timestamp)
                .ToList();

            maxGoodTimestamp = NoExistingPrefetchPacks;

            int firstBadPack = -1;
            for (int i = 0; i < orderedPacks.Count; ++i)
            {
                long timestamp = orderedPacks[i].Timestamp;
                string packPath = orderedPacks[i].Path;
                string idxPath = Path.ChangeExtension(packPath, ".idx");
                if (!this.Context.FileSystem.FileExists(idxPath))
                {
                    EventMetadata metadata = this.CreateEventMetadata();
                    metadata.Add("pack", packPath);
                    metadata.Add("idxPath", idxPath);
                    metadata.Add("timestamp", timestamp);
                    GitProcess.Result indexResult = this.RunGitCommand(process => this.GitObjects.IndexPackFile(packPath, process), nameof(this.GitObjects.IndexPackFile));

                    if (indexResult.ExitCodeIsFailure)
                    {
                        if (indexResult.FailureException != null)
                        {
                            metadata.Add("Exception", indexResult.FailureException.ToString());
                        }
                        this.Context.Tracer.RelatedWarning(10262, metadata, $"{nameof(this.TryGetMaxGoodPrefetchTimestamp)}: Found pack file that's missing idx file, and failed to regenerate idx");
                        if (FileWriteException.IsLocalFailure(indexResult.FailureException))
                        {
                            error = $"Unable to complete index '{idxPath}': {FileWriteException.GetFailureDescription(indexResult.FailureException)}";
                            return false;
                        }

                        firstBadPack = i;
                        break;
                    }
                    else
                    {
                        maxGoodTimestamp = timestamp;

                        metadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(this.TryGetMaxGoodPrefetchTimestamp)}: Found pack file that's missing idx file, and regenerated idx");
                        this.Context.Tracer.RelatedEvent(10263, EventLevel.Informational, $"{nameof(this.TryGetMaxGoodPrefetchTimestamp)}_RebuildIdx", metadata);
                    }
                }
                else
                {
                    maxGoodTimestamp = timestamp;
                }
            }

            if (this.Stopping)
            {
                throw new StoppingException();
            }

            if (firstBadPack != -1)
            {
                const int MaxDeleteRetries = 200; // 200 * IoFailureRetryDelayMS (50ms) = 10 seconds
                const int RetryLoggingThreshold = 40; // 40 * IoFailureRetryDelayMS (50ms) = 2 seconds

                // Before we delete _any_ pack-files, we need to delete the multi-pack-index, which
                // may refer to those packs.

                EventMetadata metadata = this.CreateEventMetadata();
                string midxPath = Path.Combine(this.Context.Enlistment.GitPackRoot, "multi-pack-index");
                metadata.Add("path", midxPath);
                metadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(this.TryGetMaxGoodPrefetchTimestamp)} deleting multi-pack-index");
                this.Context.Tracer.RelatedEvent(10264, EventLevel.Informational, $"{nameof(this.TryGetMaxGoodPrefetchTimestamp)}_DeleteMultiPack_index", metadata);

                if (!this.Context.FileSystem.TryWaitForDelete(this.Context.Tracer, midxPath, IoFailureRetryDelayMS, MaxDeleteRetries, RetryLoggingThreshold))
                {
                    error = $"Unable to delete {midxPath}";
                    return false;
                }

                // Delete packs and indexes in reverse order so that if prefetch is killed, subseqeuent prefetch commands will
                // find the right starting spot.
                for (int i = orderedPacks.Count - 1; i >= firstBadPack; --i)
                {
                    if (this.Stopping)
                    {
                        throw new StoppingException();
                    }

                    string packPath = orderedPacks[i].Path;
                    string idxPath = Path.ChangeExtension(packPath, ".idx");

                    metadata = this.CreateEventMetadata();
                    metadata.Add("path", idxPath);
                    metadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(this.TryGetMaxGoodPrefetchTimestamp)} deleting bad idx file");
                    this.Context.Tracer.RelatedEvent(10265, EventLevel.Informational, $"{nameof(this.TryGetMaxGoodPrefetchTimestamp)}_DeleteBadIdx", metadata);

                    // We need to close the LibGit2 repo data in order to delete .idx files.
                    // Close inside the loop to only close if necessary, reopen outside the loop
                    // to minimize initializations.
                    this.Context.Repository.CloseActiveRepo();

                    if (!this.Context.FileSystem.TryWaitForDelete(this.Context.Tracer, idxPath, IoFailureRetryDelayMS, MaxDeleteRetries, RetryLoggingThreshold))
                    {
                        error = $"Unable to delete {idxPath}";
                        return false;
                    }

                    metadata = this.CreateEventMetadata();
                    metadata.Add("path", packPath);
                    metadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(this.TryGetMaxGoodPrefetchTimestamp)} deleting bad pack file");
                    this.Context.Tracer.RelatedEvent(10266, EventLevel.Informational, $"{nameof(this.TryGetMaxGoodPrefetchTimestamp)}_DeleteBadPack", metadata);

                    if (!this.Context.FileSystem.TryWaitForDelete(this.Context.Tracer, packPath, IoFailureRetryDelayMS, MaxDeleteRetries, RetryLoggingThreshold))
                    {
                        error = $"Unable to delete {packPath}";
                        return false;
                    }
                }

                this.Context.Repository.OpenRepo();
            }

            error = null;
            return true;
        }

        private bool TryGetDetectedPrefetchTimestamp(out long maxGoodTimestamp, out string error, bool recoveryEnabled)
        {
            PrefetchCheckpointDiagnosis checkpoint = this.Context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(
                this.Context.Enlistment.GitPackRoot, this.PackIndexDetectionToken);
            maxGoodTimestamp = checkpoint.Timestamp;
            if (this.Stopping)
            {
                throw new StoppingException();
            }

            if (checkpoint.Status == PrefetchCheckpointStatus.Blocked)
            {
                checkpoint.Failure.Report(this.Context.Tracer, PackIndexDiagnosisSource.PrefetchCheckpoint, recoveryEnabled: recoveryEnabled);
                error = checkpoint.Failure.Description;
                return false;
            }

            error = null;
            return true;
        }

        private void SchedulePostFetchJob(List<string> packIndexes)
        {
            if (packIndexes.Count == 0)
            {
                return;
            }

            // When running inside the mount process, use the injected callback to
            // enqueue the post-fetch step directly (avoids re-entrant named pipe IPC).
            if (this.postFetchCallback != null)
            {
                this.postFetchCallback(packIndexes);
                return;
            }

            // We make a best-effort request to run MIDX and commit-graph writes
            using (NamedPipeClient pipeClient = new NamedPipeClient(this.Context.Enlistment.NamedPipeName))
            {
                if (!pipeClient.Connect())
                {
                    this.Context.Tracer.RelatedWarning(10267,
                        metadata: this.CreateEventMetadata(),
                        message: "Failed to connect to GVFS.Mount process. Skipping post-fetch job request.",
                        keywords: Keywords.Telemetry);
                    return;
                }

                NamedPipeMessages.RunPostFetchJob.Request request = new NamedPipeMessages.RunPostFetchJob.Request(packIndexes);
                if (pipeClient.TrySendRequest(request.CreateMessage()))
                {
                    NamedPipeMessages.Message response;

                    if (pipeClient.TryReadResponse(out response))
                    {
                        this.Context.Tracer.RelatedInfo(10268, "Requested post-fetch job with resonse '{0}'", response.Header);
                    }
                    else
                    {
                        this.Context.Tracer.RelatedWarning(10269,
                            metadata: this.CreateEventMetadata(),
                            message: "Requested post-fetch job failed to respond",
                            keywords: Keywords.Telemetry);
                    }
                }
                else
                {
                    this.Context.Tracer.RelatedWarning(10270,
                        metadata: this.CreateEventMetadata(),
                        message: "Message to named pipe failed to send, skipping post-fetch job request.",
                        keywords: Keywords.Telemetry);
                }
            }
        }

        /// <summary>
        /// Ensure the prefetch pack with most-recent timestamp has an associated
        /// ".keep" file. This prevents any Git command from deleting the pack.
        ///
        /// Delete the previous ".keep" file(s) so that pack can be deleted when they
        /// are not the most-recent pack.
        /// </summary>
        private void UpdateKeepPacks()
        {
            if (!this.TryGetMaxGoodPrefetchTimestamp(out long maxGoodTimeStamp, out string error))
            {
                return;
            }

            string prefix = $"prefetch-{maxGoodTimeStamp}-";

            DirectoryItemInfo info = this.Context
                                         .FileSystem
                                         .ItemsInDirectory(this.Context.Enlistment.GitPackRoot)
                                         .Where(item => item.Name.StartsWith(prefix)
                                                        && string.Equals(Path.GetExtension(item.Name), ".pack", GVFSPlatform.Instance.Constants.PathComparison))
                                         .FirstOrDefault();
            if (info == null)
            {
                this.Context.Tracer.RelatedWarning(10271, this.CreateEventMetadata(), $"Could not find latest prefetch pack, starting with {prefix}");
                return;
            }

            string newKeepFile = Path.ChangeExtension(info.FullName, ".keep");

            if (!this.Context.FileSystem.TryWriteAllText(newKeepFile, string.Empty))
            {
                this.Context.Tracer.RelatedWarning(10272, this.CreateEventMetadata(), $"Failed to create .keep file at {newKeepFile}");
                return;
            }

            foreach (string keepFile in this.Context
                                     .FileSystem
                                     .ItemsInDirectory(this.Context.Enlistment.GitPackRoot)
                                     .Where(item => item.Name.EndsWith(".keep"))
                                     .Select(item => item.FullName))
            {
                if (!keepFile.Equals(newKeepFile))
                {
                    this.Context.FileSystem.TryDeleteFile(keepFile);
                }
            }
        }

        private class PrefetchPackInfo
        {
            public PrefetchPackInfo(long timestamp, string path)
            {
                this.Timestamp = timestamp;
                this.Path = path;
            }

            public long Timestamp { get; }
            public string Path { get; }
        }
    }
}
