using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Virtualization;
using GVFS.Virtualization.BlobSize;
using GVFS.Virtualization.FileSystem;
using GVFS.Virtualization.Projection;
using Microsoft.Windows.ProjFS;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.Platform.Windows
{
    public partial class WindowsFileSystemVirtualizer : FileSystemVirtualizer, IRequiredCallbacks
    {
        /// <summary>
        /// GVFS uses the first byte of the providerId field of placeholders to version
        /// the data that it stores in the contentId (and providerId) fields of the placeholder
        /// </summary>
        public static readonly byte[] PlaceholderVersionId = new byte[] { PlaceholderVersion };

        private const string ClassName = nameof(WindowsFileSystemVirtualizer);
        private const int MaxBlobStreamBufferSize = 64 * 1024;
        private const int MinPrjLibThreads = 5;

        // Paired telemetry event names for the read-time corrupt-placeholder self-heal (see
        // GetFileStreamHandlerAsyncHandler). Defined once and shared by every emit site so the two
        // events stay greppable and cannot drift; _MalformedBlobShaRepaired + _MalformedBlobShaRepairFailed
        // together account for every non-aborted repair attempt (a read cancelled mid-repair, or aborted
        // because the app closed the handle, emits neither - it is retried, not a repair outcome).
        private const string MalformedShaRepairedEventName = nameof(GetFileStreamHandlerAsyncHandler) + "_MalformedBlobShaRepaired";
        private const string MalformedShaRepairFailedEventName = nameof(GetFileStreamHandlerAsyncHandler) + "_MalformedBlobShaRepairFailed";

        private IVirtualizationInstance virtualizationInstance;
        private ConcurrentDictionary<Guid, ActiveEnumeration> activeEnumerations;
        private ConcurrentDictionary<int, CancellationTokenSource> activeCommands;
        private readonly int placeholderLockWaitMs;
        private PlaceholderCreationWaitQueue placeholderWaitQueue;
        private long placeholderWaitStarted;
        private long placeholderWaitTimedOut;
        private long placeholderWaitQueueFull;
        private long placeholderWaitSucceeded;

        // ProjFS does not always deliver EndDirectoryEnumeration for a StartDirectoryEnumeration
        // (for example when an enumeration is cancelled), which leaks the corresponding
        // ActiveEnumeration - and the projected item list it pins - in this.activeEnumerations. Over
        // long-lived mounts this unbounded growth is a suspected contributor to the memory pressure
        // that ultimately crashes GVFS.Mount in the native ProjFS command-completion path.
        //
        // Eviction of stale (never-ended) enumerations is OFF by default and enabled only when the
        // gvfs.max-active-enumerations git config is set to a positive value: once activeEnumerations
        // grows past that threshold, a throttled sweep evicts entries idle longer than a timeout.
        // The count telemetry below is always emitted on the Heartbeat event so the leak can be
        // observed in the field before eviction is turned on anywhere.
        private static readonly TimeSpan ActiveEnumerationStaleTimeout = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ActiveEnumerationEvictionSweepInterval = TimeSpan.FromMinutes(1);

        // Effective staleness cutoff for a never-ended enumeration. Defaults to the constant above;
        // overridable by tests via ActiveEnumerationStaleTimeoutForTest.
        private TimeSpan activeEnumerationStaleTimeout = ActiveEnumerationStaleTimeout;

        // 0 disables eviction (the default). When > 0, it is the count of live enumerations above
        // which a sweep evicts stale ones. Read from git config (gvfs.max-active-enumerations).
        private int maxActiveEnumerations;

        // Monotonic (Environment.TickCount64, milliseconds) timestamp of the last eviction sweep, so
        // the throttle cannot be disturbed by wall-clock adjustments.
        private long lastEnumerationEvictionSweepTickCount = Environment.TickCount64;

        // Classifies and rate-limits "Failed to find active enumeration ID" failures (evicted vs
        // recently-ended vs never-seen, and once-per-ID error de-duplication). The eviction sweep in
        // this class records evictions into it via RecordEvicted.
        private readonly EnumerationFailureTracker enumerationFailureTracker = new EnumerationFailureTracker();

        // Test-only seam: invoked inside EndDirectoryEnumerationCallback after the ended ID is
        // recorded but before it is removed from activeEnumerations, so a test can interleave a
        // GetDirectoryEnumeration and verify the record-before-remove ordering. Null in production.
        private Action enumerationEndBeforeRemoveHookForTest;

        public WindowsFileSystemVirtualizer(GVFSContext context, GVFSGitObjects gitObjects)
            : this(
                  context,
                  gitObjects,
                  virtualizationInstance: null,
                  numWorkerThreads: FileSystemVirtualizer.DefaultNumWorkerThreads,
                  maxActiveEnumerations: ReadMaxActiveEnumerationsFromConfig(context),
                  placeholderLockWaitMs: ReadPlaceholderLockWaitMs(context.Tracer, context.Enlistment.WorkingDirectoryRoot))
        {
        }

        public WindowsFileSystemVirtualizer(
            GVFSContext context,
            GVFSGitObjects gitObjects,
            IVirtualizationInstance virtualizationInstance,
            int numWorkerThreads,
            int maxActiveEnumerations = 0,
            int placeholderLockWaitMs = GVFSConstants.GitConfig.PlaceholderLockWaitMsDefault)
            : base(context, gitObjects, numWorkerThreads)
        {
            if (placeholderLockWaitMs < 0 || placeholderLockWaitMs > GVFSConstants.GitConfig.PlaceholderLockWaitMsMaximum)
            {
                throw new ArgumentOutOfRangeException(nameof(placeholderLockWaitMs), placeholderLockWaitMs, "Placeholder lock wait must be between 0 and 60000 milliseconds.");
            }

            List<NotificationMapping> notificationMappings = new List<NotificationMapping>()
            {
                new NotificationMapping(Notifications.FilesInWorkingFolder | Notifications.FoldersInWorkingFolder, string.Empty),
                new NotificationMapping(NotificationType.None, GVFSConstants.DotGit.Root),
                new NotificationMapping(Notifications.IndexFile, GVFSConstants.DotGit.Index),
                new NotificationMapping(Notifications.LogsHeadFile, GVFSConstants.DotGit.Logs.Head),
                new NotificationMapping(Notifications.ExcludeAndHeadFile, GVFSConstants.DotGit.Info.ExcludePath),
                new NotificationMapping(Notifications.ExcludeAndHeadFile, GVFSConstants.DotGit.Info.SparseCheckoutPath),
                new NotificationMapping(Notifications.ExcludeAndHeadFile, GVFSConstants.DotGit.Head),
                new NotificationMapping(Notifications.FilesAndFoldersInRefsHeads, GVFSConstants.DotGit.Refs.Heads.Root),
            };

            // We currently use twice as many threads as connections to allow for
            // non-network operations to possibly succeed despite the connection limit
            uint threadCount = (uint)Math.Max(MinPrjLibThreads, Environment.ProcessorCount * 2);
            this.virtualizationInstance = virtualizationInstance ?? new VirtualizationInstance(
                context.Enlistment.WorkingDirectoryRoot,
                poolThreadCount: threadCount,
                concurrentThreadCount: threadCount,
                enableNegativePathCache: true,
                notificationMappings: notificationMappings);

            this.activeEnumerations = new ConcurrentDictionary<Guid, ActiveEnumeration>();
            this.activeCommands = new ConcurrentDictionary<int, CancellationTokenSource>();

            this.maxActiveEnumerations = maxActiveEnumerations;
            this.placeholderLockWaitMs = placeholderLockWaitMs;
        }

        protected override string EtwArea => ClassName;

        public override void AddHeartbeatMetadata(EventMetadata metadata)
        {
            // Always emitted, even when eviction is disabled, so the size of the activeEnumerations
            // collection (and thus whether the never-ended-enumeration leak is a real memory driver)
            // can be observed in the field before enabling eviction anywhere.
            metadata.Add("ActiveEnumerationCount", this.activeEnumerations.Count);
            metadata.Add("ActiveCommandCount", this.activeCommands.Count);
            metadata.Add("PlaceholderLockWaitMs", this.placeholderLockWaitMs);
            if (this.placeholderLockWaitMs > 0)
            {
                metadata.Add("PlaceholderLockWaitEnabled", true);
                metadata.Add("PlaceholderLockWaitStarted", Interlocked.Exchange(ref this.placeholderWaitStarted, 0));
                metadata.Add("PlaceholderLockWaitTimedOut", Interlocked.Exchange(ref this.placeholderWaitTimedOut, 0));
                metadata.Add("PlaceholderLockWaitQueueFull", Interlocked.Exchange(ref this.placeholderWaitQueueFull, 0));
                metadata.Add("PlaceholderLockWaitSucceeded", Interlocked.Exchange(ref this.placeholderWaitSucceeded, 0));
            }
        }

        internal Func<uint, NamedPipeMessages.LockData, long?, bool?> IsRequestDescendant { private get; set; }

        internal static int ReadPlaceholderLockWaitMs(ITracer tracer, string repoPath)
        {
            return ReadPlaceholderLockWaitMs(tracer, () =>
            {
                using (LibGit2Repo repo = new LibGit2Repo(tracer, repoPath))
                {
                    string value = repo.GetConfigString(GVFSConstants.GitConfig.PlaceholderLockWaitMs);
                    // String lookup cannot distinguish an unset key from a valueless key.
                    return value ?? (repo.GetConfigBool(GVFSConstants.GitConfig.PlaceholderLockWaitMs).HasValue ? string.Empty : null);
                }
            });
        }

        internal static int ReadPlaceholderLockWaitMs(ITracer tracer, Func<string> readConfig)
        {
            string rawValue;
            try
            {
                rawValue = readConfig();
            }
            catch (Exception e) when (e is InvalidDataException || e is LibGit2Exception)
            {
                tracer.RelatedWarning(
                    new EventMetadata
                    {
                        { "Area", ClassName },
                        { "ConfigName", GVFSConstants.GitConfig.PlaceholderLockWaitMs },
                        { "Exception", e.ToString() },
                    },
                    "Cannot read the placeholder lock wait config. Placeholder lock waits remain disabled.");
                return GVFSConstants.GitConfig.PlaceholderLockWaitMsDefault;
            }

            if (rawValue == null)
            {
                return GVFSConstants.GitConfig.PlaceholderLockWaitMsDefault;
            }

            if (int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) &&
                value >= 0 && value <= GVFSConstants.GitConfig.PlaceholderLockWaitMsMaximum)
            {
                return value;
            }

            tracer.RelatedWarning(
                new EventMetadata
                {
                    { "Area", ClassName },
                    { "ConfigName", GVFSConstants.GitConfig.PlaceholderLockWaitMs },
                },
                "Invalid placeholder lock wait config. Use an integer from 0 to 60000 milliseconds. Placeholder lock waits remain disabled.");
            return GVFSConstants.GitConfig.PlaceholderLockWaitMsDefault;
        }

        /// <summary>
        /// Reads the gvfs.max-active-enumerations git config value (0 = eviction disabled, the
        /// default). Uses the in-process libgit2 repo (no git.exe spawn). Never throws: any failure
        /// reading git config leaves eviction disabled.
        /// </summary>
        private static int ReadMaxActiveEnumerationsFromConfig(GVFSContext context)
        {
            try
            {
                if (context?.Repository != null &&
                    context.Repository.TryGetConfigValue(GVFSConstants.GitConfig.MaxActiveEnumerationsConfig, out string rawValue))
                {
                    if (string.IsNullOrWhiteSpace(rawValue))
                    {
                        // Setting is unset: eviction disabled.
                        return 0;
                    }

                    if (int.TryParse(rawValue.Trim(), out int value) && value > 0)
                    {
                        return value;
                    }

                    if (context.Tracer != null)
                    {
                        EventMetadata metadata = new EventMetadata();
                        metadata.Add("Area", ClassName);
                        metadata.Add("configValue", rawValue);
                        context.Tracer.RelatedWarning(metadata, nameof(ReadMaxActiveEnumerationsFromConfig) + ": could not parse " + GVFSConstants.GitConfig.MaxActiveEnumerationsConfig + " as a positive int, leaving enumeration eviction disabled");
                    }
                }
            }
            catch (Exception e)
            {
                if (context?.Tracer != null)
                {
                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("Area", ClassName);
                    metadata.Add("Exception", e.ToString());
                    context.Tracer.RelatedWarning(metadata, nameof(ReadMaxActiveEnumerationsFromConfig) + ": exception reading git config, leaving enumeration eviction disabled");
                }
            }

            return 0;
        }

        private void MaybeEvictStaleEnumerations()
        {
            if (this.maxActiveEnumerations <= 0)
            {
                // Eviction disabled (gvfs.max-active-enumerations unset or non-positive).
                return;
            }

            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref this.lastEnumerationEvictionSweepTickCount);
            if (now - last < (long)ActiveEnumerationEvictionSweepInterval.TotalMilliseconds)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref this.lastEnumerationEvictionSweepTickCount, now, last) != last)
            {
                // Another thread just claimed this sweep interval.
                return;
            }

            this.EvictStaleEnumerations();
        }

        private void EvictStaleEnumerations()
        {
            long now = Environment.TickCount64;

            if (this.activeEnumerations.Count <= this.maxActiveEnumerations)
            {
                return;
            }

            long cutoff = now - (long)this.activeEnumerationStaleTimeout.TotalMilliseconds;
            int evictedCount = 0;
            foreach (KeyValuePair<Guid, ActiveEnumeration> entry in this.activeEnumerations)
            {
                if (entry.Value.LastActivityTickCount < cutoff)
                {
                    // Record the eviction BEFORE removing from activeEnumerations so a concurrent
                    // GetDirectoryEnumeration for this ID always finds it in one collection or the
                    // other, and is never mis-attributed to a ProjFS unknown-ID delivery.
                    this.enumerationFailureTracker.RecordEvicted(entry.Key);
                    if (this.activeEnumerations.TryRemove(entry.Key, out _))
                    {
                        evictedCount++;
                    }
                    else
                    {
                        // Lost the race (e.g. a normal EndDirectoryEnumeration removed it first);
                        // it was not evicted by us, so undo the tracking entry.
                        this.enumerationFailureTracker.UndoEvicted(entry.Key);
                    }
                }
            }

            if (evictedCount > 0)
            {
                EventMetadata metadata = this.CreateEventMetadata();
                metadata.Add("evictedCount", evictedCount);
                metadata.Add("remainingCount", this.activeEnumerations.Count);
                metadata.Add("maxActiveEnumerations", this.maxActiveEnumerations);
                metadata.Add("staleTimeoutMinutes", this.activeEnumerationStaleTimeout.TotalMinutes);
                metadata.Add("gcTotalMemoryBytes", GC.GetTotalMemory(forceFullCollection: false));
                metadata.Add(
                    TracingConstants.MessageKey.WarningMessage,
                    nameof(this.EvictStaleEnumerations) + ": evicted stale directory enumerations that ProjFS never ended, to bound memory usage");
                this.Context.Tracer.RelatedEvent(EventLevel.Warning, nameof(this.EvictStaleEnumerations), metadata, Keywords.Telemetry);
            }
        }

        internal TimeSpan ActiveEnumerationStaleTimeoutForTest
        {
            set { this.activeEnumerationStaleTimeout = value; }
        }

        internal int MaxActiveEnumerationsForTest
        {
            set { this.maxActiveEnumerations = value; }
        }

        internal Action EnumerationEndBeforeRemoveHookForTest
        {
            set { this.enumerationEndBeforeRemoveHookForTest = value; }
        }

        internal bool ActiveEnumerationsContainsForTest(Guid enumerationId)
        {
            return this.activeEnumerations.ContainsKey(enumerationId);
        }

        internal EnumerationFailureTracker EnumerationFailureTrackerForTest => this.enumerationFailureTracker;

        /// <summary>
        /// Test-only: resets the sweep throttle and runs the same eviction path the enumeration hot
        /// callback runs, so eviction behavior can be exercised deterministically.
        /// </summary>
        internal void ForceEnumerationEvictionSweepForTest()
        {
            Interlocked.Exchange(
                ref this.lastEnumerationEvictionSweepTickCount,
                Environment.TickCount64 - (long)ActiveEnumerationEvictionSweepInterval.TotalMilliseconds - 1);
            this.MaybeEvictStaleEnumerations();
        }

        /// <remarks>
        /// Public for unit testing
        /// </remarks>
        public static bool InternalFileNameMatchesFilter(string name, string filter)
        {
            return PatternMatcher.StrictMatchPattern(filter, name);
        }

        public static FSResult HResultToFSResult(HResult result)
        {
            switch (result)
            {
                case HResult.Ok:
                    return FSResult.Ok;

                case HResult.DirNotEmpty:
                    return FSResult.DirectoryNotEmpty;

                case HResult.FileNotFound:
                case HResult.PathNotFound:
                    return FSResult.FileOrPathNotFound;

                case (HResult)HResultExtensions.HResultFromNtStatus.IoReparseTagNotHandled:
                    return FSResult.IoReparseTagNotHandled;

                case HResult.VirtualizationInvalidOp:
                    return FSResult.VirtualizationInvalidOperation;

                case (HResult)HResultExtensions.GenericProjFSError:
                    return FSResult.GenericProjFSError;

                default:
                    return FSResult.IOError;
            }
        }

        public override void Stop()
        {
            this.virtualizationInstance.StopVirtualizing();
        }

        public override void PrepareToStop()
        {
            this.placeholderWaitQueue?.Stop();
            base.PrepareToStop();
        }

        public override void Dispose()
        {
            this.placeholderWaitQueue?.Dispose();
            base.Dispose();
        }

        public override FileSystemResult ClearNegativePathCache(out uint totalEntryCount)
        {
            uint entryCount = 0;
            HResult result = this.TryInvokeProjFS(
                () => this.virtualizationInstance.ClearNegativePathCache(out entryCount),
                nameof(this.ClearNegativePathCache));
            totalEntryCount = entryCount;
            return new FileSystemResult(HResultToFSResult(result), unchecked((int)result));
        }

        public override FileSystemResult DeleteFile(string relativePath, UpdatePlaceholderType updateFlags, out UpdateFailureReason failureReason)
        {
            UpdateFailureCause failureCause = UpdateFailureCause.NoFailure;
            HResult result = this.TryInvokeProjFS(
                () => this.virtualizationInstance.DeleteFile(relativePath, (UpdateType)updateFlags, out failureCause),
                nameof(this.DeleteFile),
                relativePath);
            failureReason = (UpdateFailureReason)failureCause;
            return new FileSystemResult(HResultToFSResult(result), unchecked((int)result));
        }

        public override FileSystemResult WritePlaceholderFile(
            string relativePath,
            long endOfFile,
            string sha)
        {
            FileProperties properties = this.FileSystemCallbacks.GetLogsHeadFileProperties();
            HResult result = this.TryInvokeProjFS(
                () => this.virtualizationInstance.WritePlaceholderInfo(
                    relativePath,
                    properties.CreationTimeUTC,
                    properties.LastAccessTimeUTC,
                    properties.LastWriteTimeUTC,
                    changeTime: properties.LastWriteTimeUTC,
                    fileAttributes: FileAttributes.Archive,
                    endOfFile: endOfFile,
                    isDirectory: false,
                    contentId: FileSystemVirtualizer.ConvertShaToContentId(sha),
                    providerId: PlaceholderVersionId),
                nameof(this.WritePlaceholderFile),
                relativePath);

            return new FileSystemResult(HResultToFSResult(result), unchecked((int)result));
        }

        public override FileSystemResult WritePlaceholderDirectory(string relativePath)
        {
            FileProperties properties = this.FileSystemCallbacks.GetLogsHeadFileProperties();
            HResult result = this.TryInvokeProjFS(
                () => this.virtualizationInstance.WritePlaceholderInfo(
                    relativePath,
                    properties.CreationTimeUTC,
                    properties.LastAccessTimeUTC,
                    properties.LastWriteTimeUTC,
                    changeTime: properties.LastWriteTimeUTC,
                    fileAttributes: FileAttributes.Directory,
                    endOfFile: 0,
                    isDirectory: true,
                    contentId: FolderContentId,
                    providerId: PlaceholderVersionId),
                nameof(this.WritePlaceholderDirectory),
                relativePath);

            return new FileSystemResult(HResultToFSResult(result), unchecked((int)result));
        }

        public override FileSystemResult UpdatePlaceholderIfNeeded(
            string relativePath,
            DateTime creationTime,
            DateTime lastAccessTime,
            DateTime lastWriteTime,
            DateTime changeTime,
            FileAttributes fileAttributes,
            long endOfFile,
            string shaContentId,
            UpdatePlaceholderType updateFlags,
            out UpdateFailureReason failureReason)
        {
            UpdateFailureCause failureCause = UpdateFailureCause.NoFailure;
            HResult result = this.TryInvokeProjFS(
                () => this.virtualizationInstance.UpdateFileIfNeeded(
                    relativePath,
                    creationTime,
                    lastAccessTime,
                    lastWriteTime,
                    changeTime,
                    fileAttributes,
                    endOfFile,
                    ConvertShaToContentId(shaContentId),
                    PlaceholderVersionId,
                    (UpdateType)updateFlags,
                    out failureCause),
                nameof(this.UpdatePlaceholderIfNeeded),
                relativePath);
            failureReason = (UpdateFailureReason)failureCause;
            return new FileSystemResult(HResultToFSResult(result), unchecked((int)result));
        }

        public override FileSystemResult DehydrateFolder(string relativePath)
        {
            // Don't need to do anything here because the parent will reproject the folder.
            return new FileSystemResult(FSResult.Ok, 0);
        }

        // TODO: Need ProjFS 13150199 to be fixed so that GVFS doesn't leak memory if the enumeration cancelled.
        // Currently EndDirectoryEnumerationHandler must be called to remove the ActiveEnumeration from this.activeEnumerations
        public HResult StartDirectoryEnumerationCallback(int commandId, Guid enumerationId, string virtualPath, uint triggeringProcessId, string triggeringProcessImageFileName)
        {
            try
            {
                this.MaybeEvictStaleEnumerations();

                List<ProjectedFileInfo> projectedItems;
                if (this.FileSystemCallbacks.GitIndexProjection.TryGetProjectedItemsFromMemory(virtualPath, out projectedItems))
                {
                    ActiveEnumeration activeEnumeration = new ActiveEnumeration(projectedItems);
                    if (!this.activeEnumerations.TryAdd(enumerationId, activeEnumeration))
                    {
                        this.Context.Tracer.RelatedError(
                            this.CreateEventMetadata(enumerationId, virtualPath),
                            nameof(this.StartDirectoryEnumerationCallback) + ": Failed to add enumeration ID to active collection");

                        return HResult.InternalError;
                    }

                    return HResult.Ok;
                }

                CancellationTokenSource cancellationSource;
                if (!this.TryRegisterCommand(commandId, out cancellationSource))
                {
                    EventMetadata metadata = this.CreateEventMetadata(enumerationId, virtualPath);
                    metadata.Add("commandId", commandId);
                    this.Context.Tracer.RelatedWarning(metadata, nameof(this.StartDirectoryEnumerationCallback) + ": Failed to register command");
                }

                FileOrNetworkRequest startDirectoryEnumerationHandler = new FileOrNetworkRequest(
                    (blobSizesConnection) => this.StartDirectoryEnumerationAsyncHandler(
                        cancellationSource.Token,
                        blobSizesConnection,
                        commandId,
                        enumerationId,
                        virtualPath),
                    () => cancellationSource.Dispose());

                Exception e;
                if (!this.TryScheduleFileOrNetworkRequest(startDirectoryEnumerationHandler, out e))
                {
                    EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                    metadata.Add("commandId", commandId);
                    metadata.Add(TracingConstants.MessageKey.WarningMessage, nameof(this.StartDirectoryEnumerationCallback) + ": Failed to schedule async handler");
                    this.Context.Tracer.RelatedEvent(EventLevel.Warning, nameof(this.StartDirectoryEnumerationCallback) + "_FailedToScheduleAsyncHandler", metadata);

                    cancellationSource.Dispose();

                    return (HResult)HResultExtensions.HResultFromNtStatus.DeviceNotReady;
                }
            }
            catch (Exception e)
            {
                EventMetadata metadata = this.CreateEventMetadata(enumerationId, virtualPath, e);
                metadata.Add("commandId", commandId);
                this.LogUnhandledExceptionAndExit(nameof(this.StartDirectoryEnumerationCallback), metadata);
            }

            return HResult.Pending;
        }

        public HResult GetDirectoryEnumerationCallback(
        int commandId,
        Guid enumerationId,
        string filterFileName,
        bool restartScan,
        IDirectoryEnumerationResults results)
        {
            try
            {
                ActiveEnumeration activeEnumeration = null;
                if (!this.activeEnumerations.TryGetValue(enumerationId, out activeEnumeration))
                {
                    // Distinguish why the ID is absent so self-inflicted causes can be told apart from
                    // ProjFS races outside gvfs.exe's control. The tracker attributes eviction (the
                    // only cause GVFS can act on), a recent End (a benign close/query race), or a
                    // never-held ID.
                    EnumerationFailureReason enumerationFailureReason = this.enumerationFailureTracker.ClassifyMiss(enumerationId);

                    // Emit the full error only the first time a given ID is seen missing; the tracker
                    // suppresses the duplicate telemetry a caller's retry loop would otherwise generate
                    // (a single stuck enumeration has produced a very large number of events per machine
                    // in the field). The machine-based regression signal is preserved because the first
                    // occurrence still logs at Error.
                    if (this.enumerationFailureTracker.TryReserveReport(enumerationId))
                    {
                        EventMetadata metadata = this.CreateEventMetadata(enumerationId);
                        metadata.Add("filterFileName", filterFileName);
                        metadata.Add("restartScan", restartScan);
                        metadata.Add(nameof(EnumerationFailureReason), enumerationFailureReason.ToString());
                        this.Context.Tracer.RelatedError(metadata, nameof(this.GetDirectoryEnumerationCallback) + ": Failed to find active enumeration ID");
                    }

                    return HResult.InternalError;
                }

                activeEnumeration.RecordActivity();

                if (restartScan)
                {
                    activeEnumeration.RestartEnumeration(filterFileName);
                }
                else
                {
                    activeEnumeration.TrySaveFilterString(filterFileName);
                }

                HResult result = HResult.Ok;
                bool entryAdded = false;
                while (activeEnumeration.IsCurrentValid)
                {
                    ProjectedFileInfo fileInfo = activeEnumeration.Current;
                    FileProperties properties = this.FileSystemCallbacks.GetLogsHeadFileProperties();

                    bool addResult = results.Add(
                        fileName: fileInfo.Name,
                        fileSize: fileInfo.IsFolder ? 0 : fileInfo.Size,
                        isDirectory: fileInfo.IsFolder,
                        fileAttributes: fileInfo.IsFolder ? FileAttributes.Directory : FileAttributes.Archive,
                        creationTime: properties.CreationTimeUTC,
                        lastAccessTime: properties.LastAccessTimeUTC,
                        lastWriteTime: properties.LastWriteTimeUTC,
                        changeTime: properties.LastWriteTimeUTC);

                    if (addResult == true)
                    {
                        entryAdded = true;
                        activeEnumeration.MoveNext();
                    }
                    else
                    {
                        if (entryAdded)
                        {
                            result = HResult.Ok;
                        }

                        break;
                    }
                }

                return result;
            }
            catch (Win32Exception e)
            {
                this.Context.Tracer.RelatedWarning(
                    this.CreateEventMetadata(enumerationId, relativePath: null, exception: e),
                    nameof(this.GetDirectoryEnumerationCallback) + " caught Win32Exception");

                return HResultExtensions.HResultFromWin32(e.NativeErrorCode);
            }
            catch (Exception e)
            {
                this.LogUnhandledExceptionAndExit(
                    nameof(this.GetDirectoryEnumerationCallback),
                    this.CreateEventMetadata(enumerationId, relativePath: null, exception: e));

                return HResult.InternalError;
            }
        }

        public HResult EndDirectoryEnumerationCallback(Guid enumerationId)
        {
            try
            {
                // Record the end BEFORE removing from activeEnumerations so a GetDirectoryEnumeration
                // that races this end - ProjFS can deliver an in-flight Get concurrently with the
                // handle-close End for the same enumeration - is attributed to a recently-ended
                // enumeration rather than an ID GVFS never held. RecordEnded also prunes the tracking
                // maps on a throttle, so they stay bounded from this path.
                this.enumerationFailureTracker.RecordEnded(enumerationId);

                this.enumerationEndBeforeRemoveHookForTest?.Invoke();

                ActiveEnumeration activeEnumeration;
                if (!this.activeEnumerations.TryRemove(enumerationId, out activeEnumeration))
                {
                    // This End removed nothing from the active set. If GVFS's own eviction removed the
                    // ID, keep the ended marker (Evicted wins classification regardless). Otherwise GVFS
                    // never actually held this ID, so undo the marker recorded above, so a later Get is
                    // classified NeverSeen rather than skewed to EndedRecently. The record-before-remove
                    // ordering still holds for the normal successful-remove path, so a Get racing a real
                    // End stays race-safe.
                    if (!this.enumerationFailureTracker.IsRecentlyEvicted(enumerationId))
                    {
                        this.enumerationFailureTracker.UndoEnded(enumerationId);
                    }

                    this.Context.Tracer.RelatedWarning(
                        this.CreateEventMetadata(enumerationId),
                        nameof(this.EndDirectoryEnumerationCallback) + ": Failed to remove enumeration ID from active collection",
                        Keywords.Telemetry);

                    return HResult.InternalError;
                }
            }
            catch (Exception e)
            {
                this.LogUnhandledExceptionAndExit(
                    nameof(this.EndDirectoryEnumerationCallback),
                    this.CreateEventMetadata(enumerationId, relativePath: null, exception: e));
            }

            return HResult.Ok;
        }

        public HResult GetPlaceholderInfoCallback(
        int commandId,
        string virtualPath,
        uint triggeringProcessId,
        string triggeringProcessImageFileName)
        {
            try
            {
                if (this.placeholderLockWaitMs > 0)
                {
                    return this.DeferPlaceholderCreation(commandId, virtualPath, triggeringProcessId, triggeringProcessImageFileName);
                }

                bool isFolder;
                string fileName;
                if (!this.FileSystemCallbacks.GitIndexProjection.IsPathProjected(virtualPath, out fileName, out isFolder))
                {
                    return HResult.FileNotFound;
                }

                if (!isFolder &&
                    !this.IsSpecialGitFile(fileName) &&
                    !this.CanCreatePlaceholder())
                {
                    EventMetadata metadata = this.CreateEventMetadata(virtualPath);
                    metadata.Add("commandId", commandId);
                    metadata.Add("triggeringProcessId", triggeringProcessId);
                    metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                    metadata.Add(TracingConstants.MessageKey.VerboseMessage, $"{nameof(this.GetPlaceholderInfoCallback)}: Not allowed to create placeholder");
                    this.Context.Tracer.RelatedEvent(EventLevel.Verbose, nameof(this.GetPlaceholderInfoCallback), metadata);

                    this.FileSystemCallbacks.OnPlaceholderCreateBlockedForGit();

                    // Another process is modifying the working directory so we cannot modify it
                    // until they are done.
                    return HResult.FileNotFound;
                }

                CancellationTokenSource cancellationSource;
                if (!this.TryRegisterCommand(commandId, out cancellationSource))
                {
                    EventMetadata metadata = this.CreateEventMetadata(virtualPath);
                    metadata.Add("commandId", commandId);
                    metadata.Add("triggeringProcessId", triggeringProcessId);
                    metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                    this.Context.Tracer.RelatedWarning(metadata, nameof(this.GetPlaceholderInfoCallback) + ": Failed to register command");
                }

                FileOrNetworkRequest getPlaceholderInformationHandler = new FileOrNetworkRequest(
                    (blobSizesConnection) => this.GetPlaceholderInformationAsyncHandler(
                        cancellationSource.Token,
                        blobSizesConnection,
                        commandId,
                        virtualPath,
                        triggeringProcessId,
                        triggeringProcessImageFileName),
                    () => cancellationSource.Dispose());

                Exception e;
                if (!this.TryScheduleFileOrNetworkRequest(getPlaceholderInformationHandler, out e))
                {
                    EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                    metadata.Add("commandId", commandId);
                    metadata.Add("triggeringProcessId", triggeringProcessId);
                    metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                    metadata.Add(TracingConstants.MessageKey.WarningMessage, nameof(this.GetPlaceholderInfoCallback) + ": Failed to schedule async handler");
                    this.Context.Tracer.RelatedEvent(EventLevel.Warning, nameof(this.GetPlaceholderInfoCallback) + "_FailedToScheduleAsyncHandler", metadata);

                    cancellationSource.Dispose();

                    return (HResult)HResultExtensions.HResultFromNtStatus.DeviceNotReady;
                }
            }
            catch (Exception e)
            {
                EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                metadata.Add("commandId", commandId);
                metadata.Add("triggeringProcessId", triggeringProcessId);
                metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                this.LogUnhandledExceptionAndExit(nameof(this.GetPlaceholderInfoCallback), metadata);
            }

            return HResult.Pending;
        }

        public HResult GetFileDataCallback(
        int commandId,
        string virtualPath,
        ulong byteOffset,
        uint length,
        Guid streamGuid,
        byte[] contentId,
        byte[] providerId,
        uint triggeringProcessId,
        string triggeringProcessImageFileName)
        {
            try
            {
                if (contentId == null)
                {
                    this.Context.Tracer.RelatedError($"{nameof(this.GetFileDataCallback)} called with null contentId, path: " + virtualPath);
                    return HResult.InternalError;
                }

                if (providerId == null)
                {
                    this.Context.Tracer.RelatedError($"{nameof(this.GetFileDataCallback)} called with null epochId, path: " + virtualPath);
                    return HResult.InternalError;
                }

                string sha = GetShaFromContentId(contentId);
                byte placeholderVersion = GetPlaceholderVersionFromProviderId(providerId);

                EventMetadata metadata = new EventMetadata();
                metadata.Add("originalVirtualPath", virtualPath);
                metadata.Add("byteOffset", byteOffset);
                metadata.Add("length", length);
                metadata.Add("streamGuid", streamGuid);
                metadata.Add("triggeringProcessId", triggeringProcessId);
                metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                metadata.Add("sha", SHA1Util.ToLoggableShaString(sha));
                metadata.Add("placeholderVersion", placeholderVersion);
                metadata.Add("commandId", commandId);

                if (byteOffset != 0)
                {
                    this.Context.Tracer.RelatedError(metadata, "Invalid Parameter: byteOffset must be 0");
                    return HResult.InternalError;
                }

                if (placeholderVersion != FileSystemVirtualizer.PlaceholderVersion)
                {
                    this.Context.Tracer.RelatedError(metadata, nameof(this.GetFileDataCallback) + ": Unexpected placeholder version");
                    return HResult.InternalError;
                }

                CancellationTokenSource cancellationSource;
                if (!this.TryRegisterCommand(commandId, out cancellationSource))
                {
                    metadata.Add(TracingConstants.MessageKey.WarningMessage, nameof(this.GetFileDataCallback) + ": Failed to register command");
                    this.Context.Tracer.RelatedEvent(EventLevel.Warning, nameof(this.GetFileDataCallback) + "_FailedToRegisterCommand", metadata);
                }

                FileOrNetworkRequest getFileStreamHandler = new FileOrNetworkRequest(
                    (blobSizesConnection) => this.GetFileStreamHandlerAsyncHandler(
                        cancellationSource.Token,
                        commandId,
                        length,
                        streamGuid,
                        sha,
                        virtualPath,
                        metadata,
                        triggeringProcessImageFileName),
                    () =>
                    {
                        cancellationSource.Dispose();
                    });

                Exception e;
                if (!this.TryScheduleFileOrNetworkRequest(getFileStreamHandler, out e))
                {
                    metadata.Add("Exception", e?.ToString());
                    metadata.Add(TracingConstants.MessageKey.WarningMessage, nameof(this.GetFileDataCallback) + ": Failed to schedule async handler");
                    this.Context.Tracer.RelatedEvent(EventLevel.Warning, nameof(this.GetFileDataCallback) + "_FailedToScheduleAsyncHandler", metadata);

                    cancellationSource.Dispose();

                    return (HResult)HResultExtensions.HResultFromNtStatus.DeviceNotReady;
                }
            }
            catch (Exception e)
            {
                EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                metadata.Add("originalVirtualPath", virtualPath);
                metadata.Add("byteOffset", byteOffset);
                metadata.Add("length", length);
                metadata.Add("streamGuid", streamGuid);
                metadata.Add("triggeringProcessId", triggeringProcessId);
                metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                metadata.Add("commandId", commandId);
                this.LogUnhandledExceptionAndExit(nameof(this.GetFileDataCallback), metadata);
            }

            return HResult.Pending;
        }

        public override bool TryStart(out string error)
        {
            error = string.Empty;

            if (this.placeholderLockWaitMs > 0)
            {
                this.IsRequestDescendant ??= new PlaceholderRequestProcessTree(this.Context.Tracer).IsDescendant;
                this.placeholderWaitQueue = new PlaceholderCreationWaitQueue(this);
            }

            this.InitializeEnumerationPatternMatcher();

            this.virtualizationInstance.OnNotifyFileOverwritten = this.NotifyFileOverwrittenHandler;
            this.virtualizationInstance.OnNotifyPreCreateHardlink = null;
            this.virtualizationInstance.OnQueryFileName = this.QueryFileNameHandler;
            this.virtualizationInstance.OnNotifyFileOpened = null;
            this.virtualizationInstance.OnNotifyNewFileCreated = this.NotifyNewFileCreatedHandler;
            this.virtualizationInstance.OnNotifyPreDelete = this.NotifyPreDeleteHandler;
            this.virtualizationInstance.OnNotifyPreRename = this.NotifyPreRenameHandler;
            this.virtualizationInstance.OnNotifyFileRenamed = this.NotifyFileRenamedHandler;
            this.virtualizationInstance.OnNotifyHardlinkCreated = this.NotifyHardlinkCreated;
            this.virtualizationInstance.OnNotifyFileHandleClosedNoModification = null;
            this.virtualizationInstance.OnNotifyFileHandleClosedFileModifiedOrDeleted = this.NotifyFileHandleClosedFileModifiedOrDeletedHandler;
            this.virtualizationInstance.OnNotifyFilePreConvertToFull = this.NotifyFilePreConvertToFullHandler;

            this.virtualizationInstance.OnCancelCommand = this.CancelCommandHandler;

            HResult result = this.virtualizationInstance.StartVirtualizing(this);

            if (result != HResult.Ok)
            {
                this.Context.Tracer.RelatedError($"{nameof(this.virtualizationInstance.StartVirtualizing)} failed: " + result.ToString("X") + "(" + result.ToString("G") + ")");
                error = "Failed to start virtualization instance (" + result.ToString() + ")";

                if ((int)result == HResultExtensions.CantAttachToDevVolume)
                {
                    error += ". " + BuildProjFsAttachRemedy(this.Context.Enlistment.WorkingDirectoryRoot);
                }

                return false;
            }

            return true;
        }

        protected override void OnPossibleTombstoneFolderCreated(string relativePath)
        {
            this.FileSystemCallbacks.OnPossibleTombstoneFolderCreated(relativePath);
        }

        /// <summary>
        /// Builds the user-facing remedy for ERROR_CANT_ATTACH_TO_DEV_VOLUME, which a Dev
        /// Drive returns when PrjFlt is not on its allowed-filter list.
        /// </summary>
        /// <remarks>
        /// "fsutil devdrv setFiltersAllowed" REPLACES the allowed list, and without
        /// /volume it replaces the list for every developer volume on the machine. So the
        /// message must tell the user to read the current list first and include it, or
        /// following this advice would drop filters the machine already requires (an
        /// anti-malware filter, for example).
        /// </remarks>
        internal static string BuildProjFsAttachRemedy(string enlistmentRoot)
        {
            string volume;
            try
            {
                volume = Path.GetPathRoot(enlistmentRoot)?.TrimEnd(Path.DirectorySeparatorChar);
            }
            catch (ArgumentException)
            {
                volume = null;
            }

            if (string.IsNullOrEmpty(volume))
            {
                volume = "<volume>";
            }

            return "The ProjFS filter (PrjFlt) cannot attach to this volume. "
                + $"If {volume} is a Dev Drive, PrjFlt must be on its allowed-filter list. "
                + "From an elevated command prompt, list the filters that are already allowed:"
                + Environment.NewLine
                + $"    fsutil devdrv query {volume}"
                + Environment.NewLine
                + "then set the list again with PrjFlt added to it:"
                + Environment.NewLine
                + $"    fsutil devdrv setFiltersAllowed /f /volume {volume} \"<filters listed above>,PrjFlt\""
                + Environment.NewLine
                + "setFiltersAllowed replaces the list, so keep the existing entries";
        }

        private static void StreamCopyBlockTo(Stream input, Stream destination, long numBytes, byte[] buffer)
        {
            int read;
            while (numBytes > 0)
            {
                int bytesToRead = Math.Min(buffer.Length, (int)numBytes);
                read = input.Read(buffer, 0, bytesToRead);
                if (read <= 0)
                {
                    break;
                }

                destination.Write(buffer, 0, read);
                numBytes -= read;
            }
        }

        private static bool ProjFSPatternMatchingWorks()
        {
            const char DOSQm = '>';
            if (Utils.IsFileNameMatch("Test", "Test" + DOSQm))
            {
                // The installed version of ProjFS has been fixed to handle the special DOS characters
                return true;
            }

            return false;
        }

        private void InitializeEnumerationPatternMatcher()
        {
            bool projFSPatternMatchingWorks = ProjFSPatternMatchingWorks();

            if (projFSPatternMatchingWorks)
            {
                ActiveEnumeration.SetWildcardPatternMatcher(Utils.IsFileNameMatch);
            }
            else
            {
                ActiveEnumeration.SetWildcardPatternMatcher(InternalFileNameMatchesFilter);
            }

            this.Context.Tracer.RelatedEvent(
                EventLevel.Informational,
                nameof(this.InitializeEnumerationPatternMatcher),
                new EventMetadata() { { nameof(projFSPatternMatchingWorks), projFSPatternMatchingWorks } },
                Keywords.Telemetry);
        }

        private bool TryRegisterCommand(int commandId, out CancellationTokenSource cancellationSource)
        {
            cancellationSource = new CancellationTokenSource();
            return this.activeCommands.TryAdd(commandId, cancellationSource);
        }

        private bool TryCompleteCommand(int commandId, HResult result)
        {
            CancellationTokenSource cancellationSource;
            if (this.activeCommands.TryRemove(commandId, out cancellationSource))
            {
                // Track whether the native completion actually ran. If CompleteCommand faults under
                // memory pressure, TryInvokeProjFS swallows the exception so the mount survives, but
                // ProjFS never accepted the completion and so will not drive the matching
                // EndDirectoryEnumeration callback. In that case we must report the command as not
                // completed so callers clean up any state they registered (for example the active
                // enumeration) instead of leaking it.
                bool completionHandedOffToProjFS = false;
                this.TryInvokeProjFS(
                    () =>
                    {
                        HResult completionResult = this.virtualizationInstance.CompleteCommand(commandId, result);
                        completionHandedOffToProjFS = true;
                        return completionResult;
                    },
                    nameof(this.TryCompleteCommand),
                    addDetails: metadata =>
                    {
                        metadata.Add("commandId", commandId);
                        metadata.Add("completionResult", result.ToString("X") + "(" + result.ToString("G") + ")");
                    });

                return completionHandedOffToProjFS;
            }

            return false;
        }

        private void AddMemoryPressureData(EventMetadata metadata)
        {
            metadata.Add("activeEnumerations", this.activeEnumerations.Count);
            metadata.Add("activeCommands", this.activeCommands.Count);
            metadata.Add("gcTotalMemoryBytes", GC.GetTotalMemory(forceFullCollection: false));
        }

        /// <summary>
        /// Invokes a GVFS-initiated native ProjFS operation, converting a native failure into a
        /// failed <see cref="HResult"/> instead of a process crash.
        /// </summary>
        /// <remarks>
        /// A native ProjFS call can fault under memory pressure (for example a NullReferenceException
        /// surfaced from projectedfslib.dll). If that exception escaped, it would tear down
        /// GVFS.Mount, orphaning the virtualization root and causing every subsequent placeholder
        /// access to fail with STATUS_FILE_SYSTEM_VIRTUALIZATION_UNAVAILABLE (0xC000CE01). Callers
        /// map the returned non-Ok HResult to a failure result and continue serving the mount.
        ///
        /// This is used for outbound operations that are safe to fail individually. Operations that
        /// mutate projection state use <see cref="InvokeProjFSOrThrow"/> instead, which logs the same
        /// telemetry but rethrows. Callback completions funnel through <see cref="TryCompleteCommand"/>
        /// (which uses this guard); the file-stream handler already fails a single hydration on any
        /// exception.
        /// </remarks>
        private HResult TryInvokeProjFS(Func<HResult> nativeCall, string operationName, string relativePath = null, Action<EventMetadata> addDetails = null)
        {
            try
            {
                return nativeCall();
            }
            catch (Exception e)
            {
                this.LogProjFSNativeFailure(operationName, e, relativePath, addDetails);
                return HResult.InternalError;
            }
        }

        /// <summary>
        /// Invokes a GVFS-initiated native ProjFS operation for which swallowing a failure is unsafe
        /// (for example because it mutates projection state). Emits the same high-signal
        /// <c>*_NativeFailure</c> telemetry as <see cref="TryInvokeProjFS"/> for the memory-pressure
        /// diagnostics, then rethrows so the mount fails fast rather than continuing in an
        /// inconsistent state.
        /// </summary>
        private HResult InvokeProjFSOrThrow(Func<HResult> nativeCall, string operationName, string relativePath = null, Action<EventMetadata> addDetails = null)
        {
            try
            {
                return nativeCall();
            }
            catch (Exception e)
            {
                this.LogProjFSNativeFailure(operationName, e, relativePath, addDetails);
                throw;
            }
        }

        private void LogProjFSNativeFailure(string operationName, Exception e, string relativePath, Action<EventMetadata> addDetails)
        {
            EventMetadata metadata = this.CreateEventMetadata(relativePath, e);
            addDetails?.Invoke(metadata);
            this.AddMemoryPressureData(metadata);
            metadata.Add(
                TracingConstants.MessageKey.ErrorMessage,
                operationName + ": native ProjFS call threw under suspected memory pressure");
            this.Context.Tracer.RelatedError(metadata, operationName + "_NativeFailure", Keywords.Telemetry);
        }

        private void StartDirectoryEnumerationAsyncHandler(
            CancellationToken cancellationToken,
            BlobSizes.BlobSizesConnection blobSizesConnection,
            int commandId,
            Guid enumerationId,
            string virtualPath)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            HResult result;
            try
            {
                ActiveEnumeration activeEnumeration = new ActiveEnumeration(this.FileSystemCallbacks.GitIndexProjection.GetProjectedItems(cancellationToken, blobSizesConnection, virtualPath));

                if (!this.activeEnumerations.TryAdd(enumerationId, activeEnumeration))
                {
                    this.Context.Tracer.RelatedError(
                        this.CreateEventMetadata(enumerationId, virtualPath),
                        nameof(this.StartDirectoryEnumerationAsyncHandler) + ": Failed to add enumeration ID to active collection");

                    result = HResult.InternalError;
                }
                else
                {
                    result = HResult.Ok;
                }
            }
            catch (OperationCanceledException)
            {
                EventMetadata metadata = this.CreateEventMetadata(virtualPath);
                metadata.Add(TracingConstants.MessageKey.InfoMessage, nameof(this.StartDirectoryEnumerationAsyncHandler) + ": Operation cancelled");
                this.Context.Tracer.RelatedEvent(
                    EventLevel.Informational,
                    nameof(this.StartDirectoryEnumerationAsyncHandler) + "_Cancelled",
                    metadata);

                return;
            }
            catch (SizesUnavailableException e)
            {
                result = (HResult)HResultExtensions.HResultFromNtStatus.FileNotAvailable;

                EventMetadata metadata = this.CreateEventMetadata(enumerationId, virtualPath, e);
                metadata.Add("commandId", commandId);
                metadata.Add(nameof(result), result.ToString("X") + "(" + result.ToString("G") + ")");
                metadata.SetTelemetryAggregation(nameof(this.StartDirectoryEnumerationAsyncHandler), TelemetryFailureCategory.SizesUnavailable, "Failed");
                this.Context.Tracer.RelatedError(metadata, nameof(this.StartDirectoryEnumerationAsyncHandler) + ": caught SizesUnavailableException");
            }
            catch (Exception e)
            {
                result = HResult.InternalError;

                EventMetadata metadata = this.CreateEventMetadata(enumerationId, virtualPath, e);
                metadata.Add("commandId", commandId);
                this.LogUnhandledExceptionAndExit(nameof(this.StartDirectoryEnumerationAsyncHandler), metadata);
            }

            if (!this.TryCompleteCommand(commandId, result))
            {
                // Either the command was already canceled or the native completion failed under
                // memory pressure; in both cases no EndDirectoryEnumeration callback will arrive, so
                // remove the enumeration we just registered rather than leaking it.

                EventMetadata metadata = this.CreateEventMetadata(virtualPath);
                metadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(this.StartDirectoryEnumerationAsyncHandler)}: TryCompleteCommand returned false; command canceled or native completion failed");
                metadata.Add("commandId", commandId);
                metadata.Add("enumerationId", enumerationId);
                metadata.Add(nameof(result), result.ToString("X") + "(" + result.ToString("G") + ")");

                ActiveEnumeration activeEnumeration;
                bool activeEnumerationsUpdated = this.activeEnumerations.TryRemove(enumerationId, out activeEnumeration);
                metadata.Add("activeEnumerationsUpdated", activeEnumerationsUpdated);
                this.Context.Tracer.RelatedEvent(EventLevel.Informational, $"{nameof(this.StartDirectoryEnumerationAsyncHandler)}_CommandNotCompleted", metadata);
            }
        }

        /// <summary>
        /// QueryFileNameHandler is called by ProjFS when a file is being deleted or renamed.  It is an optimization so that ProjFS
        /// can avoid calling Start\Get\End enumeration to check if GVFS is still projecting a file.  This method uses the same
        /// rules for deciding what is projected as the enumeration callbacks.
        /// </summary>
        private HResult QueryFileNameHandler(string virtualPath)
        {
            try
            {
                if (FileSystemCallbacks.IsPathInsideDotGit(virtualPath))
                {
                    return HResult.FileNotFound;
                }

                bool isFolder;
                string fileName;
                if (!this.FileSystemCallbacks.GitIndexProjection.IsPathProjected(virtualPath, out fileName, out isFolder))
                {
                    return HResult.FileNotFound;
                }
            }
            catch (Exception e)
            {
                this.LogUnhandledExceptionAndExit(nameof(this.QueryFileNameHandler), this.CreateEventMetadata(virtualPath, e));
            }

            return HResult.Ok;
        }

        private bool GetPlaceholderInformationAsyncHandler(
            CancellationToken cancellationToken,
            BlobSizes.BlobSizesConnection blobSizesConnection,
            int commandId,
            string virtualPath,
            uint triggeringProcessId,
            string triggeringProcessImageFileName,
            PlaceholderCreationWaitQueue.Request deferredRequest = null)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return true;
            }

            HResult result = HResult.Ok;

            try
            {
                long generation = deferredRequest == null ? 0 : this.FileSystemCallbacks.GitIndexProjection.ProjectionGeneration;
                ProjectedFileInfo fileInfo;
                string parentFolderPath;
                try
                {
                    fileInfo = this.FileSystemCallbacks.GitIndexProjection.GetProjectedFileInfo(cancellationToken, blobSizesConnection, virtualPath, out parentFolderPath);
                    if (fileInfo == null)
                    {
                        if (deferredRequest != null && cancellationToken.IsCancellationRequested)
                        {
                            return true;
                        }

                        if (deferredRequest != null &&
                            (!this.FileSystemCallbacks.GitIndexProjection.IsProjectionParseComplete() ||
                             generation != this.FileSystemCallbacks.GitIndexProjection.ProjectionGeneration))
                        {
                            deferredRequest.BlockingReason = "ProjectionChangedOrUnavailable";
                            return false;
                        }

                        if (deferredRequest != null)
                        {
                            deferredRequest.Result = HResult.FileNotFound;
                        }

                        this.TryCompleteCommand(commandId, HResult.FileNotFound);
                        return true;
                    }
                }
                catch (OperationCanceledException)
                {
                    EventMetadata metadata = this.CreateEventMetadata(virtualPath);
                    metadata.Add(TracingConstants.MessageKey.InfoMessage, nameof(this.GetPlaceholderInformationAsyncHandler) + ": Operation cancelled");
                    this.Context.Tracer.RelatedEvent(
                        EventLevel.Informational,
                        $"{nameof(this.GetPlaceholderInformationAsyncHandler)}_{nameof(this.FileSystemCallbacks.GitIndexProjection.GetProjectedFileInfo)}_Cancelled",
                        metadata);
                    if (deferredRequest != null && !cancellationToken.IsCancellationRequested)
                    {
                        deferredRequest.Result = (HResult)HResultExtensions.HResultFromNtStatus.FileNotAvailable;
                        this.TryCompleteCommand(commandId, deferredRequest.Result.Value);
                    }

                    return true;
                }

                // The file name case in the virtualPath parameter might be different than the file name case in the repo.
                // Build a new virtualPath that preserves the case in the repo so that the placeholder file is created
                // with proper case.
                string gitCaseVirtualPath = Path.Combine(parentFolderPath, fileInfo.Name);

                string sha = fileInfo.IsFolder ? string.Empty : fileInfo.Sha.ToString();
                Action create = () =>
                {
                    if (deferredRequest != null && cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    FileSystemResult fileSystemResult = fileInfo.IsFolder
                        ? this.WritePlaceholderDirectory(gitCaseVirtualPath)
                        : this.WritePlaceholderFile(gitCaseVirtualPath, fileInfo.Size, sha);
                    result = (HResult)fileSystemResult.RawResult;
                    if (result != HResult.Ok)
                    {
                        EventMetadata metadata = this.CreateEventMetadata(virtualPath);
                        metadata.Add("gitCaseVirtualPath", gitCaseVirtualPath);
                        metadata.Add("triggeringProcessId", triggeringProcessId);
                        metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                        metadata.Add("FileName", fileInfo.Name);
                        metadata.Add("IsFolder", fileInfo.IsFolder);
                        metadata.Add(nameof(sha), sha);
                        metadata.Add(nameof(result), result.ToString("X") + "(" + result.ToString("G") + ")");
                        this.Context.Tracer.RelatedError(metadata, $"{nameof(this.GetPlaceholderInformationAsyncHandler)}: {nameof(this.virtualizationInstance.WritePlaceholderInfo)} failed");
                    }
                    else if (fileInfo.IsFolder)
                    {
                        this.FileSystemCallbacks.OnPlaceholderFolderCreated(gitCaseVirtualPath, triggeringProcessImageFileName);
                    }
                    else
                    {
                        this.FileSystemCallbacks.OnPlaceholderFileCreated(gitCaseVirtualPath, sha, triggeringProcessImageFileName);
                    }
                };

                if (deferredRequest == null)
                {
                    create();
                }
                else
                {
                    if (!this.Context.Repository.GVFSLock.TryAcquirePlaceholderCreation(
                        CanCreatePlaceholderForCommand, out IDisposable lease, out string blockingCommand))
                    {
                        deferredRequest.BlockingReason = "GitCommand";
                        deferredRequest.BlockingCommand = blockingCommand;
                        return false;
                    }

                    using (lease)
                    {
                        if (!this.FileSystemCallbacks.GitIndexProjection.TryCreatePlaceholder(generation, create))
                        {
                            deferredRequest.BlockingReason = "ProjectionChangedOrUnavailable";
                            return false;
                        }
                    }
                }
            }
            catch (SizesUnavailableException e)
            {
                result = (HResult)HResultExtensions.HResultFromNtStatus.FileNotAvailable;

                EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                metadata.Add("commandId", commandId);
                metadata.Add("triggeringProcessId", triggeringProcessId);
                metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                metadata.Add(nameof(result), result.ToString("X") + "(" + result.ToString("G") + ")");
                metadata.SetTelemetryAggregation(nameof(this.GetPlaceholderInformationAsyncHandler), TelemetryFailureCategory.SizesUnavailable, "Failed");
                this.Context.Tracer.RelatedError(metadata, nameof(this.GetPlaceholderInformationAsyncHandler) + ": caught SizesUnavailableException");
            }
            catch (Win32Exception e)
            {
                result = HResultExtensions.HResultFromWin32(e.NativeErrorCode);

                EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                metadata.Add("commandId", commandId);
                metadata.Add("triggeringProcessId", triggeringProcessId);
                metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                metadata.Add(nameof(result), result.ToString("X") + "(" + result.ToString("G") + ")");
                metadata.Add("NativeErrorCode", e.NativeErrorCode.ToString("X") + "(" + e.NativeErrorCode.ToString("G") + ")");
                this.Context.Tracer.RelatedWarning(metadata, nameof(this.GetPlaceholderInformationAsyncHandler) + ": caught Win32Exception");
            }
            catch (Exception e)
            {
                EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                metadata.Add("commandId", commandId);
                metadata.Add("triggeringProcessId", triggeringProcessId);
                metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                this.LogUnhandledExceptionAndExit(nameof(this.GetPlaceholderInformationAsyncHandler), metadata);
            }

            if (deferredRequest != null)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return true;
                }

                deferredRequest.Result = result;
            }

            this.TryCompleteCommand(commandId, result);
            return true;
        }

        private void GetFileStreamHandlerAsyncHandler(
            CancellationToken cancellationToken,
            int commandId,
            uint length,
            Guid streamGuid,
            string sha,
            string virtualPath,
            EventMetadata requestMetadata,
            string triggeringProcessImageFileName)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // Hoisted above the try so the catch handlers can tell whether a failure occurred while
            // repairing a malformed placeholder SHA and still emit the paired repair telemetry. The
            // _MalformedBlobShaRepaired and _MalformedBlobShaRepairFailed events must together account
            // for every non-aborted repair attempt, so a post-recovery hydration failure that THROWS
            // (size mismatch, local IO, ProjFS write failure, or any other exception) must be funneled
            // too - not just the TryCopyBlobContentStream-returned-false miss. A read cancelled
            // mid-repair, or aborted because the app closed the handle (HResult.Handle), emits neither.
            string hydrationSha = sha;
            bool repairingMalformedSha = false;

            try
            {
                // Read-time self-heal for a corrupt placeholder whose stored content-id is not a valid
                // SHA (for example the all-NUL content-id of a corrupt placeholder). #2074 fails such a
                // read cleanly to stop the crash and retry storm; here we go one step further and repair
                // the underlying data. The authoritative SHA for this path still exists in the git index
                // projection, so recover it and hydrate from that instead of the corrupt content-id. A
                // successful hydration writes the whole file, which converts the placeholder into a full
                // file on disk - the corrupt content-id is superseded and future reads never call back.
                //
                // We deliberately do NOT rewrite the placeholder's content-id in place (via
                // UpdateFileIfNeeded): the reader holds the file open for this GetFileData, so an in-place
                // update fails with ERROR_SHARING_VIOLATION. Confirmed empirically against real inbox
                // ProjFS: (1) serving the full content converts the placeholder to a full file so a second
                // read issues no GetFileData callback, and (2) UpdateFileIfNeeded on the file mid-read
                // returns 0x80070020 (ERROR_SHARING_VIOLATION). So hydrating from the recovered SHA is
                // both sufficient (the file is repaired for good) and the only option that works here.
                if (!SHA1Util.IsValidShaFormat(sha))
                {
                    if (!this.TryRecoverShaForMalformedPlaceholder(
                        virtualPath,
                        cancellationToken,
                        requestMetadata,
                        out hydrationSha))
                    {
                        // Could not recover a valid SHA (path deleted/renamed, or the projection lookup
                        // threw). Fall back to the same clean, non-crashing failure as #2074. The repair
                        // miss is already funneled by TryRecoverShaForMalformedPlaceholder.
                        requestMetadata.Add(nameof(GVFSGitObjects.BlobHydrationFailureCategory), GVFSGitObjects.BlobHydrationFailureCategory.Unexpected.ToString());
                        this.TryCompleteCommand(commandId, (HResult)HResultExtensions.HResultFromNtStatus.FileNotAvailable);
                        return;
                    }

                    repairingMalformedSha = true;

                    // Note: hydrating the recovered SHA goes through TryCopyBlobContentStream's normal
                    // download + retry budget. For a projected file whose blob is genuinely unavailable
                    // this costs a projection lookup plus that budget on every read - the same cost any
                    // valid-but-unavailable placeholder already pays - rather than #2074's cheap
                    // fast-fail. Accepted: the corruption is rare and this narrow sub-case (corrupt
                    // content-id AND path projected AND blob missing) is bounded per read and never
                    // re-crashes or retry-storms the way the original unhandled ArgumentException did.
                }

                if (!this.GitObjects.TryCopyBlobContentStream(
                    hydrationSha,
                    cancellationToken,
                    GVFSGitObjects.RequestSource.FileStreamCallback,
                    (stream, blobLength) =>
                    {
                        if (blobLength != length)
                        {
                            requestMetadata.Add("blobLength", blobLength);
                            requestMetadata.Add(nameof(GVFSGitObjects.BlobHydrationFailureCategory), GVFSGitObjects.BlobHydrationFailureCategory.SizeMismatch.ToString());
                            this.Context.Tracer.RelatedError(requestMetadata, $"{nameof(this.GetFileStreamHandlerAsyncHandler)}: Actual file length (blobLength) does not match requested length");

                            throw new GetFileStreamException(HResult.InternalError);
                        }

                        byte[] buffer = new byte[Math.Min(MaxBlobStreamBufferSize, blobLength)];
                        long remainingData = blobLength;

                        using (IWriteBuffer targetBuffer = this.virtualizationInstance.CreateWriteBuffer((uint)buffer.Length))
                        {
                            while (remainingData > 0)
                            {
                                cancellationToken.ThrowIfCancellationRequested();

                                uint bytesToCopy = (uint)Math.Min(remainingData, targetBuffer.Length);

                                try
                                {
                                    targetBuffer.Stream.Seek(0, SeekOrigin.Begin);
                                    StreamCopyBlockTo(stream, targetBuffer.Stream, bytesToCopy, buffer);
                                }
                                catch (IOException e)
                                {
                                    requestMetadata.Add("Exception", e.ToString());
                                    requestMetadata.Add(nameof(GVFSGitObjects.BlobHydrationFailureCategory), GVFSGitObjects.BlobHydrationFailureCategory.LocalIO.ToString());
                                    this.Context.Tracer.RelatedError(requestMetadata, "IOException while copying to unmanaged buffer.");

                                    throw new GetFileStreamException("IOException while copying to unmanaged buffer: " + e.Message, (HResult)HResultExtensions.HResultFromNtStatus.FileNotAvailable);
                                }

                                long writeOffset = length - remainingData;

                                HResult writeResult = this.virtualizationInstance.WriteFileData(streamGuid, targetBuffer, (ulong)writeOffset, bytesToCopy);
                                remainingData -= bytesToCopy;

                                if (writeResult != HResult.Ok)
                                {
                                    switch (writeResult)
                                    {
                                        case HResult.Handle:
                                            // HResult.Handle is expected, and occurs when an application closes a file handle before OnGetFileStream
                                            // is complete
                                            break;

                                        default:
                                            {
                                                requestMetadata.Add(nameof(GVFSGitObjects.BlobHydrationFailureCategory), GVFSGitObjects.BlobHydrationFailureCategory.ProjFSWriteFailed.ToString());
                                                this.Context.Tracer.RelatedError(requestMetadata, $"{nameof(this.virtualizationInstance.WriteFileData)} failed, error: " + writeResult.ToString("X") + "(" + writeResult.ToString("G") + ")");
                                            }

                                            break;
                                    }

                                    throw new GetFileStreamException(writeResult);
                                }
                            }
                        }
                    },
                    out GVFSGitObjects.BlobHydrationFailureCategory failureCategory,
                    failureMetadata: requestMetadata))
                {
                    requestMetadata.Add(nameof(GVFSGitObjects.BlobHydrationFailureCategory), failureCategory.ToString());
                    if (repairingMalformedSha)
                    {
                        // We recovered a valid SHA from the projection but TryCopyBlobContentStream
                        // reported a clean miss (the blob itself is unavailable). Funnel it distinctly
                        // from a projection miss.
                        this.EmitMalformedShaRepairFailed(requestMetadata, MalformedShaRepairFailureReason.HydrateFailed, hydrationSha);
                    }

                    if (requestMetadata.TelemetryAggregation != null)
                    {
                        requestMetadata.SetTelemetryAggregation(nameof(this.GetFileStreamHandlerAsyncHandler), requestMetadata.TelemetryAggregation.FailureCategory, "Failed");
                    }

                    this.Context.Tracer.RelatedError(requestMetadata, $"{nameof(this.GetFileStreamHandlerAsyncHandler)}: TryCopyBlobContentStream failed");

                    this.TryCompleteCommand(commandId, (HResult)HResultExtensions.HResultFromNtStatus.FileNotAvailable);
                    return;
                }

                if (repairingMalformedSha)
                {
                    // The corrupt placeholder was hydrated from the recovered SHA, so it is now a full
                    // file on disk. Emit a distinct event (paired with #2074's *_MalformedBlobSha
                    // detection) so we can watch the corrupt-placeholder population drain in telemetry.
                    this.EmitMalformedShaRepaired(requestMetadata, hydrationSha);
                }
            }
            catch (OperationCanceledException)
            {
                requestMetadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(this.GetFileStreamHandlerAsyncHandler)}: Operation cancelled");
                this.Context.Tracer.RelatedEvent(
                    EventLevel.Informational,
                    nameof(this.GetFileStreamHandlerAsyncHandler) + "_OperationCancelled",
                    requestMetadata);

                return;
            }
            catch (GetFileStreamException e)
            {
                requestMetadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(this.GetFileStreamHandlerAsyncHandler)}: GetFileStreamException HResult 0x{e.HResult:X8}");

                // Funnel a post-recovery hydration failure that threw (size mismatch, local IO, ProjFS
                // write failure). Exclude HResult.Handle: that means the application closed the file
                // handle before hydration finished, so the repair attempt was aborted by the reader, not
                // failed - counting it would inflate the repair-failure rate.
                if (repairingMalformedSha && (HResult)e.HResult != HResult.Handle)
                {
                    this.EmitMalformedShaRepairFailed(requestMetadata, MalformedShaRepairFailureReason.HydrateException, hydrationSha);
                }

                this.Context.Tracer.RelatedWarning(requestMetadata, nameof(this.GetFileStreamHandlerAsyncHandler) + "_GetFileStreamException");

                this.TryCompleteCommand(commandId, (HResult)e.HResult);
                return;
            }
            catch (Exception e)
            {
                requestMetadata.Add("Exception", e.ToString());
                requestMetadata.Add(nameof(GVFSGitObjects.BlobHydrationFailureCategory), GVFSGitObjects.BlobHydrationFailureCategory.Unexpected.ToString());

                if (repairingMalformedSha)
                {
                    this.EmitMalformedShaRepairFailed(requestMetadata, MalformedShaRepairFailureReason.HydrateException, hydrationSha);
                }

                this.Context.Tracer.RelatedError(requestMetadata, $"{nameof(this.GetFileStreamHandlerAsyncHandler)}: TryCopyBlobContentStream failed");

                this.TryCompleteCommand(commandId, (HResult)HResultExtensions.HResultFromNtStatus.FileNotAvailable);
                return;
            }

            this.FileSystemCallbacks.OnPlaceholderFileHydrated(triggeringProcessImageFileName);
            this.TryCompleteCommand(commandId, HResult.Ok);
        }

        /// <summary>
        /// The reason a corrupt-placeholder repair attempt failed, tagged on the
        /// _MalformedBlobShaRepairFailed telemetry event so the failure population is diagnosable.
        /// </summary>
        private enum MalformedShaRepairFailureReason
        {
            ProjectionMiss,       // The path is no longer projected as a file, so no authoritative SHA exists.
            ProjectionException,  // The projection lookup threw while recovering the SHA.
            HydrateFailed,        // A SHA was recovered but TryCopyBlobContentStream reported a clean miss.
            HydrateException,     // A SHA was recovered but hydration threw (see BlobHydrationFailureCategory).
        }

        /// <summary>
        /// Recovers the authoritative blob SHA for a corrupt placeholder from the git index projection.
        /// A corrupt placeholder presents a malformed content-id (for example 40 NUL characters), but the
        /// path is still projected, so the projection can supply the correct SHA. Returns true and sets
        /// <paramref name="recoveredSha"/> when a SHA is found; otherwise emits a distinct repair-failed
        /// telemetry event (with the reason) and returns false so the caller can fail the read cleanly
        /// instead of crashing. Never swallows <see cref="OperationCanceledException"/>.
        /// </summary>
        private bool TryRecoverShaForMalformedPlaceholder(
            string virtualPath,
            CancellationToken cancellationToken,
            EventMetadata requestMetadata,
            out string recoveredSha)
        {
            recoveredSha = null;
            MalformedShaRepairFailureReason repairFailedReason;

            try
            {
                // Recover the authoritative SHA for this path from the git index projection. Pass a null
                // BlobSizesConnection: repair needs only the SHA, not the blob size, so size resolution
                // (which can throw SizesUnavailableException) is skipped - a size-lookup fault must not
                // deny a SHA-only self-heal.
                //
                // The projection is read live, so a concurrent checkout / projection update can change
                // the SHA projected for this path between when ProjFS opened the placeholder and now.
                // Serving the currently-projected SHA is the best available answer for an already-corrupt
                // placeholder and matches the normal placeholder-creation path, which reads the same live
                // projection; the corrupt content-id carries no trustworthy prior revision to prefer.
                ProjectedFileInfo fileInfo = this.FileSystemCallbacks.GitIndexProjection.GetProjectedFileInfo(
                    cancellationToken,
                    blobSizesConnection: null,
                    virtualPath,
                    out string _);

                if (fileInfo != null && !fileInfo.IsFolder)
                {
                    // ProjectedFileInfo.Sha is a strongly-typed Sha1Id, which always renders as 40 hex
                    // characters, so the recovered SHA is well-formed by construction.
                    recoveredSha = fileInfo.Sha.ToString();
                    return true;
                }

                // The path is no longer projected as a file (for example it was deleted or renamed), so
                // there is no authoritative SHA to repair it with.
                repairFailedReason = MalformedShaRepairFailureReason.ProjectionMiss;
            }
            catch (OperationCanceledException)
            {
                // Let the caller's handler treat cancellation exactly as it does for a normal read.
                throw;
            }
            catch (Exception e)
            {
                // Any other projection failure is treated as an unrecoverable repair miss rather than a
                // crash: we are already on the rare corrupt-placeholder branch, so failing cleanly is
                // safer than propagating and exiting the mount.
                repairFailedReason = MalformedShaRepairFailureReason.ProjectionException;
                requestMetadata.Add("RepairException", e.ToString());
            }

            this.EmitMalformedShaRepairFailed(requestMetadata, repairFailedReason, recoveredSha: null);
            return false;
        }

        /// <summary>
        /// Emits the telemetry event marking a corrupt placeholder as repaired (hydrated from the
        /// recovered SHA). Paired with <see cref="EmitMalformedShaRepairFailed"/> so the two events
        /// together account for every repair attempt.
        /// </summary>
        private void EmitMalformedShaRepaired(EventMetadata requestMetadata, string recoveredSha)
        {
            requestMetadata["recoveredSha"] = SHA1Util.ToLoggableShaString(recoveredSha);
            this.Context.Tracer.RelatedEvent(EventLevel.Warning, MalformedShaRepairedEventName, requestMetadata, Keywords.Telemetry);
        }

        /// <summary>
        /// Emits the telemetry event marking a corrupt-placeholder repair attempt as failed, tagged with
        /// the <paramref name="reason"/>. Emitted on every repair-failure exit so that
        /// (repaired + repair-failed) accounts for every non-aborted repair attempt.
        /// </summary>
        private void EmitMalformedShaRepairFailed(EventMetadata requestMetadata, MalformedShaRepairFailureReason reason, string recoveredSha)
        {
            requestMetadata["RepairFailedReason"] = reason.ToString();
            if (recoveredSha != null)
            {
                requestMetadata["recoveredSha"] = SHA1Util.ToLoggableShaString(recoveredSha);
            }

            this.Context.Tracer.RelatedEvent(EventLevel.Warning, MalformedShaRepairFailedEventName, requestMetadata, Keywords.Telemetry);
        }

        private void NotifyNewFileCreatedHandler(
            string virtualPath,
            bool isDirectory,
            uint triggeringProcessId,
            string triggeringProcessImageFileName,
            out NotificationType notificationMask)
        {
            notificationMask = NotificationType.UseExistingMask;
            try
            {
                if (!FileSystemCallbacks.IsPathInsideDotGit(virtualPath))
                {
                    if (isDirectory)
                    {
                        GitCommandLineParser gitCommand = new GitCommandLineParser(this.Context.Repository.GVFSLock.GetLockedGitCommand());
                        if (gitCommand.IsValidGitCommand)
                        {
                            // When git recreates a directory that was previously deleted (and is
                            // tracked in ModifiedPaths), skip marking it as a ProjFS placeholder.
                            // Otherwise ProjFS would immediately project all children into it,
                            // conflicting with git's own attempt to populate the directory.
                            //
                            // This check is safe from races with the background task that updates
                            // ModifiedPaths: the deletion happens from a non-git process (e.g.,
                            // rmdir), and IsReadyForExternalAcquireLockRequests() blocks git from
                            // acquiring the GVFS lock until the background queue is drained. When
                            // git itself deletes a folder, the code takes the IsValidGitCommand
                            // path in OnWorkingDirectoryFileOrFolderDeleteNotification and calls
                            // OnPossibleTombstoneFolderCreated instead of OnFolderDeleted, so
                            // ModifiedPaths is not involved.
                            //
                            // See https://github.com/microsoft/VFSForGit/issues/1901
                            if (!this.FileSystemCallbacks.IsPathOrParentInModifiedPaths(virtualPath, isFolder: true))
                            {
                                this.MarkDirectoryAsPlaceholder(virtualPath, triggeringProcessId, triggeringProcessImageFileName);
                            }
                        }
                        else
                        {
                            this.FileSystemCallbacks.OnFolderCreated(virtualPath, out bool sparseFoldersUpdated);
                            if (sparseFoldersUpdated)
                            {
                                // When sparseFoldersUpdated is true it means the folder was previously excluded from the projection and was
                                // included so it needs to be marked as a placeholder so that it will start projecting items in the folder
                                this.MarkDirectoryAsPlaceholder(virtualPath, triggeringProcessId, triggeringProcessImageFileName);
                            }
                        }
                    }
                    else
                    {
                        this.FileSystemCallbacks.OnFileCreated(virtualPath);
                    }
                }
            }
            catch (Exception e)
            {
                EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                metadata.Add("isDirectory", isDirectory);
                metadata.Add("triggeringProcessId", triggeringProcessId);
                metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                this.LogUnhandledExceptionAndExit(nameof(this.NotifyNewFileCreatedHandler), metadata);
            }
        }

        private void MarkDirectoryAsPlaceholder(
            string virtualPath,
            uint triggeringProcessId,
            string triggeringProcessImageFileName)
        {
            string directoryPath = Path.Combine(this.Context.Enlistment.WorkingDirectoryRoot, virtualPath);
            HResult hr = this.InvokeProjFSOrThrow(
                () => this.virtualizationInstance.MarkDirectoryAsPlaceholder(
                    directoryPath,
                    FolderContentId,
                    PlaceholderVersionId),
                nameof(this.MarkDirectoryAsPlaceholder),
                virtualPath);

            if (hr == HResult.Ok)
            {
                this.FileSystemCallbacks.OnPlaceholderFolderCreated(virtualPath, triggeringProcessImageFileName);
            }
            else
            {
                EventMetadata metadata = this.CreateEventMetadata(virtualPath);
                metadata.Add("isDirectory", true);
                metadata.Add("triggeringProcessId", triggeringProcessId);
                metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                metadata.Add("HResult", hr.ToString());
                this.Context.Tracer.RelatedError(metadata, nameof(this.MarkDirectoryAsPlaceholder) + " error");
            }
        }

        private void NotifyFileOverwrittenHandler(
            string virtualPath,
            bool isDirectory,
            uint triggeringProcessId,
            string triggeringProcessImageFileName,
            out NotificationType notificationMask)
        {
            notificationMask = NotificationType.UseExistingMask;
            try
            {
                if (!FileSystemCallbacks.IsPathInsideDotGit(virtualPath)
                    && !isDirectory)
                {
                    this.FileSystemCallbacks.OnFileOverwritten(virtualPath);
                }
            }
            catch (Exception e)
            {
                EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                metadata.Add("isDirectory", isDirectory);
                metadata.Add("triggeringProcessId", triggeringProcessId);
                metadata.Add("triggeringProcessImageFileName", triggeringProcessImageFileName);
                this.LogUnhandledExceptionAndExit(nameof(this.NotifyFileOverwrittenHandler), metadata);
            }
        }

        private bool NotifyPreRenameHandler(string relativePath, string destinationPath, uint triggeringProcessId, string triggeringProcessImageFileName)
        {
            try
            {
                if (destinationPath.Equals(GVFSConstants.DotGit.Index, GVFSPlatform.Instance.Constants.PathComparison))
                {
                    string lockedGitCommand = this.Context.Repository.GVFSLock.GetLockedGitCommand();
                    if (string.IsNullOrEmpty(lockedGitCommand))
                    {
                        EventMetadata metadata = this.CreateEventMetadata(relativePath);
                        metadata.Add(TracingConstants.MessageKey.WarningMessage, "Blocked index rename outside the lock");
                        this.Context.Tracer.RelatedEvent(EventLevel.Warning, $"{nameof(this.NotifyPreRenameHandler)}_BlockedIndexRename", metadata);

                        return false;
                    }
                }
            }
            catch (Exception e)
            {
                EventMetadata metadata = this.CreateEventMetadata(relativePath, e);
                metadata.Add("destinationPath", destinationPath);
                this.LogUnhandledExceptionAndExit(nameof(this.NotifyPreRenameHandler), metadata);
            }

            return true;
        }

        private bool NotifyPreDeleteHandler(string virtualPath, bool isDirectory, uint triggeringProcessId, string triggeringProcessImageFileName)
        {
            // Only the path to the index should be registered for this handler
            return false;
        }

        private void NotifyFileRenamedHandler(
            string virtualPath,
            string destinationPath,
            bool isDirectory,
            uint triggeringProcessId,
            string triggeringProcessImageFileName,
            out NotificationType notificationMask)
        {
            notificationMask = NotificationType.UseExistingMask;
            this.OnFileRenamed(virtualPath, destinationPath, isDirectory);
        }

        private void NotifyHardlinkCreated(
            string relativeExistingFilePath,
            string relativeNewLinkPath,
            uint triggeringProcessId,
            string triggeringProcessImageFileName)
        {
            this.OnHardLinkCreated(relativeExistingFilePath, relativeNewLinkPath);
        }

        private void NotifyFileHandleClosedFileModifiedOrDeletedHandler(
            string virtualPath,
            bool isDirectory,
            bool isFileModified,
            bool isFileDeleted,
            uint triggeringProcessId,
            string triggeringProcessImageFileName)
        {
            try
            {
                bool pathInsideDotGit = FileSystemCallbacks.IsPathInsideDotGit(virtualPath);

                if (isFileModified)
                {
                    if (pathInsideDotGit)
                    {
                        // TODO 876861: See if ProjFS can provide process ID\name in this callback
                        this.OnDotGitFileOrFolderChanged(virtualPath);
                    }
                    else
                    {
                        this.FileSystemCallbacks.OnFileModified(virtualPath);
                    }
                }
                else if (isFileDeleted)
                {
                    if (pathInsideDotGit)
                    {
                        this.OnDotGitFileOrFolderDeleted(virtualPath);
                    }
                    else
                    {
                        this.OnWorkingDirectoryFileOrFolderDeleteNotification(virtualPath, isDirectory, isPreDelete: false);
                    }
                }
            }
            catch (Exception e)
            {
                EventMetadata metadata = this.CreateEventMetadata(virtualPath, e);
                metadata.Add("isDirectory", isDirectory);
                metadata.Add("isFileModified", isFileModified);
                metadata.Add("isFileDeleted", isFileDeleted);
                this.LogUnhandledExceptionAndExit(nameof(this.NotifyFileHandleClosedFileModifiedOrDeletedHandler), metadata);
            }
        }

        private bool NotifyFilePreConvertToFullHandler(string relativePath, uint triggeringProcessId, string triggeringProcessImageFileName)
        {
            this.OnFilePreConvertToFull(relativePath);
            return true;
        }

        private void CancelCommandHandler(int commandId)
        {
            try
            {
                CancellationTokenSource cancellationSource;
                if (this.activeCommands.TryRemove(commandId, out cancellationSource))
                {
                    try
                    {
                        cancellationSource.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Task already completed
                    }
                    catch (AggregateException e)
                    {
                        // An aggregate exception containing all the exceptions thrown by
                        // the registered callbacks on the associated CancellationToken

                        foreach (Exception innerException in e.Flatten().InnerExceptions)
                        {
                            if (!(innerException is OperationCanceledException) && !(innerException is TaskCanceledException))
                            {
                                EventMetadata metadata = this.CreateEventMetadata(relativePath: null, exception: innerException);
                                metadata.Add("commandId", commandId);
                                this.Context.Tracer.RelatedError(metadata, $"{nameof(this.CancelCommandHandler)}: AggregateException while requesting cancellation");
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                EventMetadata metadata = this.CreateEventMetadata(relativePath: null, exception: e);
                metadata.Add("commandId", commandId);
                this.LogUnhandledExceptionAndExit(nameof(this.CancelCommandHandler), metadata);
            }
        }

        private class GetFileStreamException : Exception
        {
            public GetFileStreamException(HResult errorCode)
                : this("GetFileStreamException exception, error: " + errorCode.ToString(), errorCode)
            {
            }

            public GetFileStreamException(string message, HResult result)
                : base(message)
            {
                this.HResult = (int)result;
            }
        }

        private class Notifications
        {
            public const NotificationType IndexFile =
                NotificationType.PreRename |
                NotificationType.PreDelete |
                NotificationType.FileRenamed |
                NotificationType.HardlinkCreated |
                NotificationType.FileHandleClosedFileModified;

            public const NotificationType LogsHeadFile =
                NotificationType.FileRenamed |
                NotificationType.HardlinkCreated |
                NotificationType.FileHandleClosedFileModified;

            public const NotificationType ExcludeAndHeadFile =
                NotificationType.FileRenamed |
                NotificationType.HardlinkCreated |
                NotificationType.FileHandleClosedFileDeleted |
                NotificationType.FileHandleClosedFileModified;

            public const NotificationType FilesAndFoldersInRefsHeads =
                NotificationType.FileRenamed |
                NotificationType.HardlinkCreated |
                NotificationType.FileHandleClosedFileDeleted |
                NotificationType.FileHandleClosedFileModified;

            public const NotificationType FilesInWorkingFolder =
                NotificationType.NewFileCreated |
                NotificationType.FileOverwritten |
                NotificationType.FileRenamed |
                NotificationType.HardlinkCreated |
                NotificationType.FileHandleClosedFileDeleted |
                NotificationType.FilePreConvertToFull |
                NotificationType.FileHandleClosedFileModified;

            public const NotificationType FoldersInWorkingFolder =
                NotificationType.NewFileCreated |
                NotificationType.FileRenamed |
                NotificationType.FileHandleClosedFileDeleted;
        }
    }
}
