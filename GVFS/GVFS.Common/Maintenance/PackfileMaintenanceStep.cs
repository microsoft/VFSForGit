using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace GVFS.Common.Maintenance
{
    /// <summary>
    /// This step maintains the packfiles in the object cache.
    ///
    /// This is done in two steps:
    ///
    /// git multi-pack-index expire: This deletes the pack-files whose objects
    /// appear in newer pack-files. The multi-pack-index prevents git from
    /// looking at these packs. Rewrites the multi-pack-index to no longer
    /// refer to these (deleted) packs.
    ///
    /// git multi-pack-index repack --batch-size= inspects packs covered by the
    /// multi-pack-index in modified-time order(ascending). Greedily selects a
    /// batch of packs whose file sizes are all less than "size", but that sum
    /// up to at least "size". Then generate a new pack-file containing the
    /// objects that are uniquely referenced by the multi-pack-index.
    /// </summary>
    public class PackfileMaintenanceStep : GitMaintenanceStep
    {
        public const string PackfileLastRunFileName = "pack-maintenance.time";
        public const string DefaultBatchSize = "2g";
        private const string MultiPackIndexLock = "multi-pack-index.lock";
        private readonly bool forceRun;
        private readonly string batchSize;
        private readonly Action requestPrefetch;

        // Set once corrupt packs have been detected and reported with recovery disabled. Recovery leaves
        // the corrupt packs in place, so 'git multi-pack-index write/verify' keeps failing on them for
        // the rest of this maintenance run - once reported, skip re-verifying every pack on each
        // subsequent failure in the same run rather than repeating an identical, already-known result.
        private bool reportedCorruptPacksWithRecoveryDisabled;
        private bool independentRecoveryBlocked;

        public PackfileMaintenanceStep(
            GVFSContext context,
            bool requireObjectCacheLock = true,
            bool forceRun = false,
            string batchSize = DefaultBatchSize,
            GitProcessChecker gitProcessChecker = null,
            Action requestPrefetch = null)
            : base(context, requireObjectCacheLock, gitProcessChecker)
        {
            this.forceRun = forceRun;
            this.batchSize = batchSize;
            this.requestPrefetch = requestPrefetch;
        }

        public override string Area => nameof(PackfileMaintenanceStep);
        protected override string LastRunTimeFilePath => Path.Combine(this.Context.Enlistment.GitObjectsRoot, "info", PackfileLastRunFileName);
        protected override TimeSpan TimeBetweenRuns => TimeSpan.FromDays(1);

        // public only for unit tests
        public List<string> CleanStaleIdxFiles(out int numDeletionBlocked)
        {
            List<DirectoryItemInfo> packDirContents = this.Context
                                                          .FileSystem
                                                          .ItemsInDirectory(this.Context.Enlistment.GitPackRoot)
                                                          .ToList();

            numDeletionBlocked = 0;
            List<string> deletedIdxFiles = new List<string>();

            // If something (probably VFS for Git) has a handle open to a ".idx" file, then
            // the 'git multi-pack-index expire' command cannot delete it. We should come in
            // later and try to clean these up. Count those that we are able to delete and
            // those we still can't.

            foreach (DirectoryItemInfo info in packDirContents)
            {
                if (string.Equals(Path.GetExtension(info.Name), ".idx", GVFSPlatform.Instance.Constants.PathComparison))
                {
                    string pairedPack = Path.ChangeExtension(info.FullName, ".pack");

                    if (!this.Context.FileSystem.FileExists(pairedPack))
                    {
                        if (this.Context.FileSystem.TryDeleteFile(info.FullName))
                        {
                            deletedIdxFiles.Add(info.Name);
                        }
                        else
                        {
                            numDeletionBlocked++;
                        }
                    }
                }
            }

            return deletedIdxFiles;
        }

        protected override void PerformMaintenance()
        {
            this.independentRecoveryBlocked = false;
            using (ITracer activity = this.Context.Tracer.StartActivity(10243, this.Area, EventLevel.Informational, Keywords.Telemetry, metadata: null))
            {
                // forceRun is only currently true for functional tests
                if (!this.forceRun)
                {
                    if (!this.EnoughTimeBetweenRuns())
                    {
                        activity.RelatedWarning(10244, $"Skipping {nameof(PackfileMaintenanceStep)} due to not enough time between runs");
                        return;
                    }

                    IEnumerable<int> processIds = this.GitProcessChecker.GetRunningGitProcessIds();
                    if (processIds.Any())
                    {
                        activity.RelatedWarning(10245, $"Skipping {nameof(PackfileMaintenanceStep)} due to git pids {string.Join(",", processIds)}", Keywords.Telemetry);
                        return;
                    }
                }

                this.GetPackFilesInfo(out int beforeCount, out long beforeSize, out bool hasKeep);
                bool detectionEnabled = this.IsPackIndexDetectionEnabled();
                bool recoveryEnabled = (hasKeep || detectionEnabled)
                    ? this.IsPackfileRecoveryEnabled() : GVFSConstants.GitConfig.EnablePackfileRecoveryDefault;

                if (!hasKeep)
                {
                    if (detectionEnabled)
                    {
                        this.ScanAndReportIndexFailure(activity, null, recoveryEnabled, includeLegacyScan: true);
                    }

                    activity.RelatedWarning(10246, this.CreateEventMetadata(), "Skipping pack maintenance due to no .keep file.");
                    return;
                }

                string multiPackIndexLockPath = Path.Combine(this.Context.Enlistment.GitPackRoot, MultiPackIndexLock);
                this.Context.FileSystem.TryDeleteFile(multiPackIndexLockPath);

                // A corrupt or truncated packfile in the shared object cache (e.g. introduced by a
                // disk-full event) makes 'git multi-pack-index write' fail with "could not load pack N".
                // The existing self-heal only ran after a later verify failed - but the write is first,
                // so recover on the write path too rather than pressing on with a broken cache.
                GitProcess.Result writeResult = this.RunGitCommand((process) => process.WriteMultiPackIndex(this.Context.Enlistment.GitObjectsRoot), nameof(GitProcess.WriteMultiPackIndex));

                if (detectionEnabled && this.ScanAndReportIndexFailure(
                    activity, writeResult, recoveryEnabled, includeLegacyScan: true, allowLegacyRecovery: true))
                {
                    return;
                }

                if (!this.Stopping && writeResult.ExitCodeIsFailure)
                {
                    if (this.RepairMultiPackIndex(activity, writeResult, recoveryEnabled, detectionEnabled))
                    {
                        return;
                    }
                }

                // If a LibGit2Repo is active, then it may hold handles to the .idx and .pack files we want
                // to delete during the 'git multi-pack-index expire' step. If one starts during the step,
                // then it can still block those deletions, but we will clean them up in the next run. By
                // running CloseActiveRepos() here, we ensure that we do not run twice with the same
                // LibGit2Repo active across two calls. A "new" repo should not hold handles to .idx files
                // that do not have corresponding .pack files, so we will clean them up in CleanStaleIdxFiles().
                this.Context.Repository.CloseActiveRepo();

                GitProcess.Result expireResult = this.RunGitCommand((process) => process.MultiPackIndexExpire(this.Context.Enlistment.GitObjectsRoot), nameof(GitProcess.MultiPackIndexExpire));

                this.Context.Repository.OpenRepo();

                if (detectionEnabled && this.ScanAndReportIndexFailure(activity, expireResult, recoveryEnabled))
                {
                    return;
                }

                List<string> staleIdxFiles = this.CleanStaleIdxFiles(out int numDeletionBlocked);
                this.GetPackFilesInfo(out int expireCount, out long expireSize, out hasKeep);

                GitProcess.Result verifyAfterExpire = this.RunGitCommand((process) => process.VerifyMultiPackIndex(this.Context.Enlistment.GitObjectsRoot), nameof(GitProcess.VerifyMultiPackIndex));

                if (detectionEnabled && this.ScanAndReportIndexFailure(activity, verifyAfterExpire, recoveryEnabled, allowLegacyRecovery: true))
                {
                    return;
                }

                if (!this.Stopping && verifyAfterExpire.ExitCodeIsFailure)
                {
                    if (this.RepairMultiPackIndex(activity, verifyAfterExpire, recoveryEnabled, detectionEnabled))
                    {
                        return;
                    }
                }

                GitProcess.Result repackResult = this.RunGitCommand((process) => process.MultiPackIndexRepack(this.Context.Enlistment.GitObjectsRoot, this.batchSize), nameof(GitProcess.MultiPackIndexRepack));
                if (detectionEnabled && this.ScanAndReportIndexFailure(activity, repackResult, recoveryEnabled))
                {
                    return;
                }
                this.GetPackFilesInfo(out int afterCount, out long afterSize, out hasKeep);

                GitProcess.Result verifyAfterRepack = this.RunGitCommand((process) => process.VerifyMultiPackIndex(this.Context.Enlistment.GitObjectsRoot), nameof(GitProcess.VerifyMultiPackIndex));

                if (detectionEnabled && this.ScanAndReportIndexFailure(activity, verifyAfterRepack, recoveryEnabled, allowLegacyRecovery: true))
                {
                    return;
                }

                if (!this.Stopping && verifyAfterRepack.ExitCodeIsFailure)
                {
                    if (this.RepairMultiPackIndex(activity, verifyAfterRepack, recoveryEnabled, detectionEnabled))
                    {
                        return;
                    }
                }

                EventMetadata metadata = new EventMetadata();
                metadata.Add("GitObjectsRoot", this.Context.Enlistment.GitObjectsRoot);
                metadata.Add("BatchSize", this.batchSize);
                metadata.Add(nameof(beforeCount), beforeCount);
                metadata.Add(nameof(beforeSize), beforeSize);
                metadata.Add(nameof(expireCount), expireCount);
                metadata.Add(nameof(expireSize), expireSize);
                metadata.Add(nameof(afterCount), afterCount);
                metadata.Add(nameof(afterSize), afterSize);
                metadata.Add("VerifyAfterExpireExitCode", verifyAfterExpire.ExitCode);
                metadata.Add("VerifyAfterRepackExitCode", verifyAfterRepack.ExitCode);
                metadata.Add("NumStaleIdxFiles", staleIdxFiles.Count);
                metadata.Add("NumIdxDeletionsBlocked", numDeletionBlocked);
                metadata.Add("PackIndexDetectionEnabled", detectionEnabled);
                metadata.Add("PackfileRecoveryEnabled", recoveryEnabled);
                metadata.Add("AutomaticIndexRepairEnabled", false);
                activity.RelatedEvent(10247, EventLevel.Informational, $"{this.Area}_{nameof(this.PerformMaintenance)}", metadata, Keywords.Telemetry);

                this.SaveLastRunTimeToFile();
            }
        }

        private bool ScanAndReportIndexFailure(
            ITracer activity, GitProcess.Result result, bool recoveryEnabled,
            bool includeLegacyScan = false, bool allowLegacyRecovery = false)
        {
            IEnumerable<string> candidates = string.IsNullOrEmpty(result?.Errors)
                ? Enumerable.Empty<string>()
                : CorruptPackFileNamePattern.Matches(result.Errors).Cast<Match>()
                    .Select(match => Path.ChangeExtension(match.Value, ".idx"))
                    .Where(name => name.StartsWith("pack-", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith(GVFSConstants.PrefetchPackPrefix + "-", StringComparison.OrdinalIgnoreCase))
                    .Distinct(GVFSPlatform.Instance.Constants.PathComparer)
                    .Take(PackIndexDiagnostics.MaximumChecks + 1)
                    .Select(name => Path.Combine(this.Context.Enlistment.GitPackRoot, name));
            ExistingPackIndexDiagnosis diagnosis = this.Context.PackIndexDiagnostics.Scan(
                this.Context.Enlistment.GitPackRoot, candidates, includeLegacyScan || result?.ErrorsTruncated == true, this.PackIndexDetectionToken);
            if (result?.ErrorsTruncated == true && diagnosis?.IsAdvisory == true && diagnosis.Status == ExistingPackIndexStatus.Deferred)
            {
                diagnosis = new ExistingPackIndexDiagnosis(this.Context.Enlistment.GitPackRoot, ExistingPackIndexStatus.Deferred,
                    PackIndexValidationLevel.Checksum, "Git diagnostics were truncated and fallback coverage is incomplete.",
                    source: PackIndexDiagnosisSource.GitDiagnostic);
            }
            if (diagnosis == null)
            {
                return false;
            }

            bool existingPackRecovery = allowLegacyRecovery && result?.ExitCodeIsFailure == true
                && ResultIndicatesCorruptPack(result) && diagnosis.Status == ExistingPackIndexStatus.InvalidPack;
            bool stop = !diagnosis.IsAdvisory && !existingPackRecovery;
            diagnosis.Report(activity, diagnosis.Source, result?.ExitCode, recoveryEnabled,
                operationStopped: stop, gitErrorsTruncated: result?.ErrorsTruncated == true);
            return stop;
        }

        private static bool ResultIndicatesCorruptPack(GitProcess.Result result)        {
            string errors = result?.Errors;
            if (string.IsNullOrEmpty(errors))
            {
                return false;
            }

            // Keep the existing pack-load recovery trigger separate from independent file diagnosis.
            return errors.IndexOf("could not load pack", StringComparison.OrdinalIgnoreCase) >= 0
                || errors.IndexOf("failed to load pack", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Returns the prefetch timestamp encoded in a prefetch pack file name
        /// (prefetch-&lt;timestamp&gt;-&lt;uniqueId&gt;.pack), or null if the file is not a prefetch pack.
        /// </summary>
        internal static long? GetPrefetchTimestamp(string packFileName)
        {
            if (!packFileName.StartsWith(GVFSConstants.PrefetchPackPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string[] parts = packFileName.Split('-');
            if (parts.Length > 1 && long.TryParse(parts[1], out long timestamp))
            {
                return timestamp;
            }

            return null;
        }

        /// <summary>
        /// Handles failed MIDX writes or verification. The recovery control gates existing pack deletion.
        /// Detection mode requires independent malformed-pack evidence before that path.
        /// The existing failed-command MIDX rewrite remains eligible when pack recovery is blocked.
        /// </summary>
        /// <returns>True when independent diagnosis blocks further pack maintenance.</returns>
        private bool RepairMultiPackIndex(ITracer activity, GitProcess.Result failure, bool recoveryEnabled, bool independentlyValidateFailures)
        {
            bool prefetchRestoreNeeded = false;

            if (!this.Stopping && ResultIndicatesCorruptPack(failure))
            {
                this.DetectAndRemoveCorruptPacks(
                    activity, recoveryEnabled, out prefetchRestoreNeeded, failure.Errors, independentlyValidateFailures);
            }

            // Delete the (now stale) multi-pack-index and rebuild it from the packs that remain. This is
            // non-destructive and runs regardless of the recovery kill switch.
            GitProcess.Result rewriteResult = this.LogErrorAndRewriteMultiPackIndex(activity);
            if (independentlyValidateFailures && this.ScanAndReportIndexFailure(activity, rewriteResult, recoveryEnabled))
            {
                this.independentRecoveryBlocked = true;
            }

            if (prefetchRestoreNeeded && !this.Stopping && !this.independentRecoveryBlocked)
            {
                this.RequestPrefetchRestore(activity);
            }

            return this.independentRecoveryBlocked;
        }

        /// <summary>
        /// Verifies each packfile in the object cache with 'git verify-pack' and reports every unreadable
        /// pack via telemetry (this detection runs even when recovery is disabled). When
        /// <paramref name="recoveryEnabled"/> is true, also removes each corrupt pack's files
        /// (.pack/.idx/.keep/.rev). A corrupt <em>prefetch</em> pack additionally forces removal of every
        /// later (higher-timestamp) prefetch pack and sets <paramref name="prefetchRestoreNeeded"/>,
        /// because prefetch packs are incremental - leaving a hole would let the newest surviving
        /// timestamp advance past it so a later prefetch never backfills the gap.
        /// Detection mode blocks all deletion if any failed verification lacks independent malformed-pack evidence.
        /// </summary>
        // public only for unit tests
        public void DetectAndRemoveCorruptPacks(
            ITracer activity, bool recoveryEnabled, out bool prefetchRestoreNeeded, string failureErrors = null,
            bool independentlyValidateFailures = false)
        {
            prefetchRestoreNeeded = false;

            if (!recoveryEnabled && this.reportedCorruptPacksWithRecoveryDisabled)
            {
                // Already verified every pack and reported the corrupt ones earlier in this maintenance
                // run. Recovery is disabled, so nothing has changed on disk - skip the redundant rescan.
                return;
            }

            List<DirectoryItemInfo> packDirContents = this.Context
                                                          .FileSystem
                                                          .ItemsInDirectory(this.Context.Enlistment.GitPackRoot)
                                                          .ToList();

            // Phase 1 - detection (read-only, always runs). git's own 'multi-pack-index verify' failure
            // text usually already names the specific unreadable pack (e.g. "packfile pack-1234.pack does
            // not match index"), so try verifying just those named packs first - much faster than
            // verify-pack'ing every pack in the object cache. Fall back to the full scan whenever no
            // candidate can be parsed, or when every candidate turns out to verify successfully (the
            // write/verify failure that got us here must then be explained by some other pack).
            HashSet<string> candidateIdxPaths = this.ExtractCandidateCorruptIdxPaths(failureErrors);
            List<DirectoryItemInfo> idxItemsToVerify = candidateIdxPaths.Count > 0
                ? packDirContents.Where(info => candidateIdxPaths.Contains(info.FullName)).ToList()
                : packDirContents;

            long? minCorruptPrefetchTimestamp;
            List<string> corruptNonPrefetchIdxPaths;
            HashSet<string> corruptIdxPaths = this.VerifyPacksAndReportCorruption(
                activity,
                recoveryEnabled,
                idxItemsToVerify,
                independentlyValidateFailures,
                out corruptNonPrefetchIdxPaths,
                out minCorruptPrefetchTimestamp);

            if (this.Stopping)
            {
                return;
            }

            if (this.independentRecoveryBlocked)
            {
                return;
            }

            if (corruptIdxPaths.Count == 0 && idxItemsToVerify != packDirContents)
            {
                // The candidate(s) parsed from the failure text turned out to be healthy - fall back to
                // verifying every pack so a real corruption elsewhere is not missed.
                corruptIdxPaths = this.VerifyPacksAndReportCorruption(
                    activity,
                    recoveryEnabled,
                    packDirContents,
                    independentlyValidateFailures,
                    out corruptNonPrefetchIdxPaths,
                    out minCorruptPrefetchTimestamp);

                if (this.Stopping)
                {
                    return;
                }
            }

            if (corruptIdxPaths.Count == 0)
            {
                return;
            }

            if (!recoveryEnabled)
            {
                EventMetadata skippedMetadata = this.CreateEventMetadata();
                skippedMetadata["Operation"] = "CorruptPackRecoverySkipped";
                skippedMetadata["CorruptPackCount"] = corruptIdxPaths.Count;
                activity.RelatedWarning(10248,
                    skippedMetadata,
                    $"Found {corruptIdxPaths.Count} corrupt packfile(s) but {GVFSConstants.GitConfig.EnablePackfileRecovery} is disabled; leaving packs in place.",
                    Keywords.Telemetry);
                this.reportedCorruptPacksWithRecoveryDisabled = true;
                return;
            }

            // Phase 2 - deletion (gated). Build the set of prefetch packs to remove: the corrupt one and
            // every later (>= timestamp) prefetch pack, whether or not those later packs are themselves
            // corrupt, because prefetch packs are incremental.
            List<string> laterPrefetchIdxPaths = new List<string>();
            if (minCorruptPrefetchTimestamp.HasValue)
            {
                foreach (DirectoryItemInfo info in packDirContents)
                {
                    if (!string.Equals(Path.GetExtension(info.Name), ".pack", GVFSPlatform.Instance.Constants.PathComparison))
                    {
                        continue;
                    }

                    long? prefetchTimestamp = GetPrefetchTimestamp(info.Name);
                    if (prefetchTimestamp.HasValue && prefetchTimestamp.Value >= minCorruptPrefetchTimestamp.Value)
                    {
                        laterPrefetchIdxPaths.Add(Path.ChangeExtension(info.FullName, ".idx"));
                    }
                }
            }

            // Only request a prefetch restore once a corrupt prefetch pack is actually removed. If
            // deletion is blocked (e.g. a handle is still open), the corrupt pack is still present, so
            // running the restore now would just re-download around a cache that is still broken.
            bool corruptPrefetchPackRemoved = false;

            if (independentlyValidateFailures)
            {
                ExistingPackIndexDiagnosis observation = this.Context.PackIndexDiagnostics.BeginLegacyRecovery(
                    this.Context.Enlistment.GitPackRoot, corruptNonPrefetchIdxPaths.Concat(laterPrefetchIdxPaths),
                    minCorruptPrefetchTimestamp);
                if (observation != null)
                {
                    this.independentRecoveryBlocked = true;
                    observation.Report(activity, PackIndexDiagnosisSource.RecoveryVerification, recoveryEnabled: recoveryEnabled);
                    return;
                }
            }

            // Close the LibGit2 repo so the .idx files can be deleted, then remove each pack set.
            this.Context.Repository.CloseActiveRepo();
            try
            {
                foreach (string idxPath in corruptNonPrefetchIdxPaths)
                {
                    if (this.Stopping)
                    {
                        return;
                    }

                    this.RemovePackFileSet(activity, idxPath, "DeletedCorruptPack", $"Deleted corrupt packfile {Path.GetFileName(Path.ChangeExtension(idxPath, ".pack"))} during pack maintenance recovery.");
                }

                foreach (string idxPath in laterPrefetchIdxPaths)
                {
                    if (this.Stopping)
                    {
                        return;
                    }

                    if (corruptIdxPaths.Contains(idxPath))
                    {
                        bool removed = this.RemovePackFileSet(activity, idxPath, "DeletedCorruptPack", $"Deleted corrupt prefetch packfile {Path.GetFileName(Path.ChangeExtension(idxPath, ".pack"))} during pack maintenance recovery.");
                        corruptPrefetchPackRemoved = corruptPrefetchPackRemoved || removed;
                    }
                    else
                    {
                        this.RemovePackFileSet(activity, idxPath, "DeletedHealthyPrefetchPack", $"Deleted healthy prefetch packfile {Path.GetFileName(Path.ChangeExtension(idxPath, ".pack"))} because an earlier prefetch pack was corrupt; incremental prefetch packs after the corruption must be removed and re-fetched.");
                    }
                }
            }
            finally
            {
                this.Context.Repository.OpenRepo();
            }

            ExistingPackIndexDiagnosis remainingFailure = independentlyValidateFailures
                ? this.Context.PackIndexDiagnostics.ObserveLegacyRecovery(this.PackIndexDetectionToken)
                : null;
            remainingFailure?.Report(activity, PackIndexDiagnosisSource.RecoveryVerification, recoveryEnabled: recoveryEnabled);
            if (remainingFailure != null)
            {
                this.independentRecoveryBlocked = true;
            }
            prefetchRestoreNeeded = corruptPrefetchPackRemoved && remainingFailure == null;
        }

        /// <summary>
        /// Matches pack/idx file names (e.g. "pack-&lt;hash&gt;.pack", "prefetch-123-abc.idx") as they
        /// appear embedded in git's own error text - see packfile.c's "packfile %s does not match
        /// index" / "packfile %s index unavailable" and "wrong index v2 file size in %s" messages. Pack
        /// file names only ever contain word characters, hyphens, and dots, so this is precise and won't
        /// pick up unrelated substrings.
        /// </summary>
        private static readonly Regex CorruptPackFileNamePattern = new Regex(@"[\w\-]+\.(?:pack|idx)", RegexOptions.Compiled);

        /// <summary>
        /// Parses candidate corrupt pack file names directly out of a 'multi-pack-index write/verify'
        /// failure's stderr, returning their .idx paths under <see cref="GVFSEnlistment.GitPackRoot"/>.
        /// Git's own error text usually already names the specific unreadable packfile, so this lets the
        /// caller skip a full verify-pack scan of every pack in the object cache. Only paths that
        /// actually exist on disk are returned, since the parsed text could (rarely) reference a pack
        /// from a different object-dir or a message format this pattern doesn't recognize (e.g. the
        /// ordinal-only "could not load pack N" from the write path, which names no file at all).
        /// </summary>
        private HashSet<string> ExtractCandidateCorruptIdxPaths(string failureErrors)
        {
            HashSet<string> idxPaths = new HashSet<string>(GVFSPlatform.Instance.Constants.PathComparer);
            if (string.IsNullOrEmpty(failureErrors))
            {
                return idxPaths;
            }

            string packRoot = this.Context.Enlistment.GitPackRoot;
            foreach (Match match in CorruptPackFileNamePattern.Matches(failureErrors))
            {
                string idxFileName = Path.GetFileNameWithoutExtension(match.Value) + ".idx";
                string idxPath = Path.Combine(packRoot, idxFileName);
                if (this.Context.FileSystem.FileExists(idxPath))
                {
                    idxPaths.Add(idxPath);
                }
            }

            return idxPaths;
        }

        /// <summary>
        /// Runs 'git verify-pack' against each .idx in <paramref name="idxItemsToVerify"/> that has a
        /// matching .pack on disk, and reports (via telemetry) every one that fails to verify. verify-pack
        /// is an external git process, so it is safe to run with the LibGit2 repo open.
        /// </summary>
        private HashSet<string> VerifyPacksAndReportCorruption(
            ITracer activity,
            bool recoveryEnabled,
            List<DirectoryItemInfo> idxItemsToVerify,
            bool independentlyValidateFailures,
            out List<string> corruptNonPrefetchIdxPaths,
            out long? minCorruptPrefetchTimestamp)
        {
            minCorruptPrefetchTimestamp = null;
            corruptNonPrefetchIdxPaths = new List<string>();
            HashSet<string> corruptIdxPaths = new HashSet<string>(GVFSPlatform.Instance.Constants.PathComparer);

            foreach (DirectoryItemInfo info in idxItemsToVerify)
            {
                if (this.Stopping)
                {
                    return corruptIdxPaths;
                }

                if (!string.Equals(Path.GetExtension(info.Name), ".idx", GVFSPlatform.Instance.Constants.PathComparison))
                {
                    continue;
                }

                string idxPath = info.FullName;
                string packPath = Path.ChangeExtension(idxPath, ".pack");

                // A dangling .idx with no matching .pack is handled by CleanStaleIdxFiles; here we only
                // care about packs that exist on disk but cannot be read.
                if (!this.Context.FileSystem.FileExists(packPath))
                {
                    continue;
                }

                GitProcess.Result verifyPackResult = this.RunGitCommand((process) => process.VerifyPack(idxPath), nameof(GitProcess.VerifyPack));

                if (this.Stopping)
                {
                    return corruptIdxPaths;
                }

                if (verifyPackResult.ExitCodeIsSuccess)
                {
                    continue;
                }

                if (independentlyValidateFailures)
                {
                    ExistingPackIndexDiagnosis diagnosis = this.Context.PackIndexDiagnostics.CheckCandidate(idxPath, this.PackIndexDetectionToken);
                    if (diagnosis.Status != ExistingPackIndexStatus.InvalidPack)
                    {
                        this.independentRecoveryBlocked = true;
                        if (diagnosis.IsValid)
                        {
                            diagnosis = new ExistingPackIndexDiagnosis(idxPath, ExistingPackIndexStatus.UnverifiedPackFailure,
                                PackIndexValidationLevel.Checksum,
                                "Git verification failed, but the read-only checks do not establish malformed pack bytes.");
                        }
                        diagnosis.Report(activity, PackIndexDiagnosisSource.RecoveryVerification,
                            verifyPackResult.ExitCode, recoveryEnabled);
                        return new HashSet<string>(GVFSPlatform.Instance.Constants.PathComparer);
                    }
                }

                long? prefetchTimestamp = GetPrefetchTimestamp(info.Name);
                bool isPrefetchPack = prefetchTimestamp.HasValue;
                corruptIdxPaths.Add(idxPath);

                EventMetadata foundMetadata = this.CreateEventMetadata();
                foundMetadata["Operation"] = "FoundCorruptPack";
                foundMetadata["Pack"] = info.Name;
                foundMetadata["IsPrefetchPack"] = isPrefetchPack;
                foundMetadata["RecoveryEnabled"] = recoveryEnabled;
                activity.RelatedWarning(10249, foundMetadata, $"Found corrupt packfile {info.Name} during pack maintenance.", Keywords.Telemetry);

                if (isPrefetchPack)
                {
                    if (!minCorruptPrefetchTimestamp.HasValue || prefetchTimestamp.Value < minCorruptPrefetchTimestamp.Value)
                    {
                        minCorruptPrefetchTimestamp = prefetchTimestamp.Value;
                    }
                }
                else
                {
                    corruptNonPrefetchIdxPaths.Add(idxPath);
                }
            }

            return corruptIdxPaths;
        }

        /// <returns>
        /// True if the packfile itself was deleted. The .pack file is what actually contains the corrupt
        /// (or, for a later prefetch pack, stale) data, so its deletion result - not the sidecar
        /// .idx/.keep/.rev files - is what determines whether recovery for this pack set succeeded.
        /// </returns>
        private bool RemovePackFileSet(ITracer activity, string idxPath, string operation, string message)
        {
            string packPath = Path.ChangeExtension(idxPath, ".pack");
            bool packDeleted = this.Context.FileSystem.TryDeleteFile(packPath);

            EventMetadata metadata = this.CreateEventMetadata();
            metadata["Operation"] = operation;
            metadata["Pack"] = Path.GetFileName(packPath);
            metadata["DeletePackResult"] = packDeleted;
            metadata["DeleteIdxResult"] = this.Context.FileSystem.TryDeleteFile(idxPath);
            metadata["DeleteKeepResult"] = this.Context.FileSystem.TryDeleteFile(Path.ChangeExtension(idxPath, ".keep"));
            metadata["DeleteRevResult"] = this.Context.FileSystem.TryDeleteFile(Path.ChangeExtension(idxPath, ".rev"));
            activity.RelatedWarning(10250, metadata, message, Keywords.Telemetry);

            return packDeleted;
        }

        private void RequestPrefetchRestore(ITracer activity)
        {
            if (this.requestPrefetch == null)
            {
                // No prefetch is available (e.g. not using a cache server). The removed prefetch packs'
                // objects will be re-fetched on demand through normal virtualization.
                EventMetadata metadata = this.CreateEventMetadata();
                metadata["Operation"] = "PrefetchRestoreUnavailable";
                activity.RelatedWarning(10251,
                    metadata,
                    "Removed prefetch pack(s) but no prefetch restore is available. Missing objects will be re-fetched on demand.",
                    Keywords.Telemetry);
                return;
            }

            activity.RelatedInfo(10252, "Requesting a prefetch to restore removed prefetch packs and rebuild the commit-graph.");
            this.requestPrefetch();
        }
    }
}
