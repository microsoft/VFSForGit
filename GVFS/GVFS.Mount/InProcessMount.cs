using GVFS.Common;
using GVFS.Common.Database;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Maintenance;
using GVFS.Common.NamedPipes;
using GVFS.Common.Prefetch;
using GVFS.Common.Sparse;
using GVFS.Common.Tracing;
using GVFS.PlatformLoader;
using GVFS.Virtualization;
using GVFS.Virtualization.FileSystem;
using GVFS.Virtualization.Projection;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static GVFS.Common.Git.LibGit2Repo;

namespace GVFS.Mount
{
    public class InProcessMount
    {
        // Tests show that 250 is the max supported pipe name length
        private const int MaxPipeNameLength = 250;
        private const int MutexMaxWaitTimeMS = 500;

        // This is value chosen based on tested scenarios to limit the required download time for
        // all the trees. This is approximately the amount of trees that can be downloaded in 1 second.
        // Downloading an entire commit pack also takes around 1 second, so this should limit downloading
        // all the trees in a commit to ~2-3 seconds.
        private const int MissingTreeThresholdForDownloadingCommitPack = 200;

        // Number of unique missing trees to track with LRU eviction. Eviction is commit-based:
        // when capacity is reached, the LRU commit and all its unique trees are dropped to make room.
        // Set to 20x the threshold so that enough trees can accumulate for the heuristic to
        // reliably trigger a commit pack download.
        private const int TrackedTreeCapacity = MissingTreeThresholdForDownloadingCommitPack * 20;

        private const int StatusCacheDeleteAttempts = 5;
        private const int StatusCacheDeleteRetryDelayMs = 100;

        private readonly bool showDebugWindow;
        private readonly string mountId;

        // Set only for a linked worktree mount
        private readonly string primaryEnlistmentId;

        private FileSystemCallbacks fileSystemCallbacks;

        // Handles cone widen and narrow requests. Null when the sparse index was off (see
        // SparseIndexState) when the projection was created.
        private AutoSparseIndexConeManager coneManager;

        // The mode that the sparse-index state file recorded when the mount started.
        private SparseIndexMode sparseIndexMode;

        // Checks the sparse-index settings again when the Git config changes. Null until the mount
        // can handle lock requests.
        private SparseIndexStateMonitor sparseIndexStateMonitor;

        // Test only: refuses cone requests (see ConeRequestFaultInjection). Null unless the
        // functional tests set its environment variable.
        private ConeRequestFaultInjection coneRequestFaults;

        // The projection seed for the first projection of the mount (see ProjectionSeed). Null
        // after that projection takes it, and when the mount does not write a seed.
        private ProjectionSeed projectionSeed;
        private GVFSDatabase gvfsDatabase;
        private GVFSEnlistment enlistment;
        private ITracer tracer;
        private GitMaintenanceScheduler maintenanceScheduler;

        private CacheServerInfo cacheServer;
        private RetryConfig retryConfig;
        private GitStatusCacheConfig gitStatusCacheConfig;

        private GVFSContext context;
        private GVFSGitObjects gitObjects;

        private volatile MountState currentState;
        private volatile string mountProgressMessage;

        // Keeps the pipe answering GetStatus after a failure so the client can read the
        // reason, instead of racing this process to exit and seeing a broken pipe.
        private readonly MountFailureReporter mountFailureReporter;

        // When false (default), the mount process does not surface progress phase
        // strings over the named pipe, so the CLI falls back to its static spinner.
        // This gates only the display layer; the early-pipe reliability infrastructure
        // (early pipe start, HandleRequest Mounting guard, null-safe GetStatus) is unaffected.
        private bool reportMountProgress;
        private HeartbeatThread heartbeat;
        private ManualResetEvent unmountEvent;


        private readonly MissingTreeTracker missingTreeTracker;

        // True if InProcessMount is calling git reset as part of processing
        // a folder dehydrate request
        private volatile bool resetForDehydrateInProgress;

        // Above zero from the start to the end of a folder dehydrate request. The cone manager
        // then does not return clean files to placeholders.
        private int folderDehydrateCount;

        public InProcessMount(ITracer tracer, GVFSEnlistment enlistment, string mountId, string primaryEnlistmentId, CacheServerInfo cacheServer, RetryConfig retryConfig, GitStatusCacheConfig gitStatusCacheConfig, bool showDebugWindow)
        {
            this.tracer = tracer;
            this.mountId = mountId;
            this.primaryEnlistmentId = primaryEnlistmentId;
            this.retryConfig = retryConfig;
            this.gitStatusCacheConfig = gitStatusCacheConfig;
            this.cacheServer = cacheServer;
            this.enlistment = enlistment;
            this.showDebugWindow = showDebugWindow;
            this.unmountEvent = new ManualResetEvent(false);
            this.mountFailureReporter = new MountFailureReporter(tracer);
            this.missingTreeTracker = new MissingTreeTracker(tracer, TrackedTreeCapacity);
        }

        private enum MountState
        {
            Invalid = 0,

            Mounting,
            Ready,
            Unmounting,
            MountFailed
        }

        public void Mount(EventLevel verbosity, Keywords keywords)
        {
            this.currentState = MountState.Mounting;

            // For worktree mounts, create the .gvfs metadata directory and
            // bootstrap it with cache paths from the primary enlistment
            if (this.enlistment.IsWorktree)
            {
                this.InitializeWorktreeMetadata();
            }

            string mountLockPath = Path.Combine(this.enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.MountLock);
            using (FileBasedLock mountLock = GVFSPlatform.Instance.CreateFileBasedLock(
                new PhysicalFileSystem(),
                this.tracer,
                mountLockPath))
            {
                if (!mountLock.TryAcquireLock(out Exception lockException))
                {
                    if (lockException is IOException)
                    {
                        this.FailMountAndExit(ReturnCode.MountAlreadyRunning, "Mount: Another mount process is already running.");
                    }

                    this.FailMountAndExit("Mount: Failed to acquire mount lock: {0}", lockException.Message);
                }

                this.MountWithLockAcquired(verbosity, keywords);
            }
        }

        private void MountWithLockAcquired(EventLevel verbosity, Keywords keywords)
        {
            // Start auth + config query immediately — these are network-bound and don't
            // depend on repo metadata or cache paths. Every millisecond of network latency
            // we can overlap with local I/O is a win.
            // TryInitializeAndQueryGVFSConfig combines the anonymous probe, credential fetch,
            // and config query into at most 2 HTTP requests (1 for anonymous repos), reusing
            // the same HttpClient/TCP connection.
            Stopwatch mountPhaseTimer = Stopwatch.StartNew();
            Stopwatch parallelTimer = Stopwatch.StartNew();
            bool hasCacheServer = this.cacheServer != null && !string.IsNullOrWhiteSpace(this.cacheServer.Url);

            // Fire-and-forget background auth is gated behind gvfs.background-cache-auth
            // (default off). When the flag is off, mount blocks on auth/config
            // synchronously even if a cache server is configured (pre-existing behavior).
            bool useBackgroundAuth = hasCacheServer && this.IsBackgroundCacheAuthEnabled();

            this.tracer.RelatedEvent(
                EventLevel.Informational,
                "MountPhase",
                new EventMetadata
                {
                    { "Phase", "ParallelMountStarted" },
                    { "HasCacheServer", hasCacheServer },
                    { "UseBackgroundAuth", useBackgroundAuth },
                    { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                },
                Keywords.Telemetry);

            // Deliberately unconditional: callbacks must wait for the auth result in
            // every mount, not only when background auth is enabled.
            this.enlistment.Authentication.MarkInitializationStarted();

            // With background auth enabled, auth/config is best-effort: mount can
            // proceed without it. We still attempt it so GCM can pop up a renewal
            // prompt for stale tokens, but we don't block mount on the result. A
            // longer credential timeout is acceptable only because we don't block.
            var networkTask = Task.Run(() =>
            {
                Stopwatch sw = Stopwatch.StartNew();
                ServerGVFSConfig config;
                string authConfigError;
                bool isAuthFailure;

                if (!this.enlistment.Authentication.TryInitializeAndQueryGVFSConfig(
                    this.tracer, this.enlistment, this.retryConfig,
                    out config, out authConfigError, out isAuthFailure,
                    credentialTimeoutMs: useBackgroundAuth ? GitAuthentication.BackgroundCredentialTimeoutMs : GitAuthentication.DefaultCredentialTimeoutMs))
                {
                    if (hasCacheServer)
                    {
                        this.tracer.RelatedWarning("Mount will proceed with fallback cache server: " + authConfigError);
                        config = null;
                    }
                    else
                    {
                        ReturnCode exitCode = ReturnCode.RemoteGvfsConfigError;
                        if (isAuthFailure)
                        {
                            exitCode = authConfigError != null && authConfigError.Contains("Credential manager did not respond")
                                ? ReturnCode.CredentialTimeout
                                : ReturnCode.AuthenticationError;
                        }

                        this.FailMountAndExit(
                            exitCode,
                            "Unable to query /gvfs/config" + Environment.NewLine + authConfigError);
                    }
                }

                this.ValidateGVFSVersion(config, failOnError: !hasCacheServer);

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "MountPhase",
                    new EventMetadata
                    {
                        { "Phase", "NetworkValidationComplete" },
                        { "DurationMs", sw.ElapsedMilliseconds },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);


                this.tracer.RelatedInfo("ParallelMount: Auth + config completed in {0}ms", sw.ElapsedMilliseconds);
                return config;
            });
            // We must initialize repo metadata before starting the pipe server so it
            // can immediately handle status requests
            string error;
            if (!RepoMetadata.TryInitialize(this.tracer, this.enlistment.DotGVFSRoot, out error))
            {
                this.FailMountAndExit("Failed to load repo metadata: " + error);
            }

            string gitObjectsRoot;
            if (!RepoMetadata.Instance.TryGetGitObjectsRoot(out gitObjectsRoot, out error))
            {
                this.FailMountAndExit("Failed to determine git objects root from repo metadata: " + error);
            }

            string localCacheRoot;
            if (!RepoMetadata.Instance.TryGetLocalCacheRoot(out localCacheRoot, out error))
            {
                this.FailMountAndExit("Failed to determine local cache path from repo metadata: " + error);
            }

            string blobSizesRoot;
            if (!RepoMetadata.Instance.TryGetBlobSizesRoot(out blobSizesRoot, out error))
            {
                this.FailMountAndExit("Failed to determine blob sizes root from repo metadata: " + error);
            }

            this.tracer.RelatedEvent(
                EventLevel.Informational,
                "CachePathsLoaded",
                new EventMetadata
                {
                    { "gitObjectsRoot", gitObjectsRoot },
                    { "localCacheRoot", localCacheRoot },
                    { "blobSizesRoot", blobSizesRoot },
                });

            this.enlistment.InitializeCachePaths(localCacheRoot, gitObjectsRoot, blobSizesRoot);

            // Start the projection seed now, so that Git writes it while the mount authenticates,
            // checks the enlistment, and updates the hooks. See ProjectionSeed.
            ProjectionSeed projectionSeed = ProjectionSeed.TryStart(
                this.tracer,
                this.enlistment,
                RepoMetadata.Instance,
                (indexFile, timeoutMs) => new GitProcess(this.enlistment).WriteProjectionSeed(indexFile, timeoutMs));
            if (projectionSeed != null)
            {
                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "MountPhase",
                    new EventMetadata
                    {
                        { "Phase", "ProjectionSeedStarted" },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);
            }

            // Read the display-layer flag once before the pipe opens so the very first
            // GetStatus request is served consistently. Only gates the progress strings;
            // the pipe still starts early regardless (reliability infrastructure).
            this.reportMountProgress = this.ShouldReportMountProgress();

            // Start the pipe server early so MountVerb can connect and poll progress
            // during the parallel validation phase. Only GetStatus requests are
            // handled while currentState == Mounting (see HandleRequest guard).
            this.mountProgressMessage = "Authenticating and validating";
            using (NamedPipeServer pipeServer = this.StartNamedPipe())
            {
                this.mountFailureReporter.OnNamedPipeReady();

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    $"{nameof(this.Mount)}_StartedNamedPipe",
                    new EventMetadata { { "NamedPipeName", this.enlistment.NamedPipeName } });

                // Local validations and git config run while we wait for the network
                Task localTask = Task.Run(() =>
                {
                    Stopwatch sw = Stopwatch.StartNew();

                    this.ValidateGitVersion();
                    this.tracer.RelatedInfo("ParallelMount: ValidateGitVersion completed in {0}ms", sw.ElapsedMilliseconds);

                    this.ValidateHooksVersion();
                    this.ValidateFileSystemSupportsRequiredFeatures();

                    GitProcess git = new GitProcess(this.enlistment);
                    if (!git.IsValidRepo())
                    {
                        this.FailMountAndExit("The .git folder is missing or has invalid contents");
                    }

                    // Check this before TrySetRequiredGitConfigSettings, which unconditionally
                    // forces core.repositoryformatversion back to 0 (matching what 'git init'
                    // writes for a files-format repo) without knowing about extensions.refstorage.
                    // Applying that write to a reftable repo would leave behind an inconsistent
                    // config (repositoryformatversion=0 with a v1-only extension still present)
                    // that git itself then refuses to parse at all - so this check must run first,
                    // before any other git config mutation. VFS for Git also writes refs directly
                    // rather than through git's ref backend, so a reftable repo cannot be used
                    // regardless. A genuine config-read failure is fatal here rather than a
                    // warning: a missing key reports the repo as files-format and does not reach
                    // this branch, so a read error means the config is anomalous and proceeding
                    // into the force-write could brick an unsupported repo. Retry a few times
                    // first (see RetryShortConfigRead) to ride out a purely transient failure -
                    // e.g. AV momentarily holding .git/config - rather than failing mount on
                    // something that would have succeeded moments later; a failure that
                    // persists through the retries would fail mount later anyway once
                    // TrySetRequiredGitConfigSettings itself tries to read/write that config.
                    if (!RetryShortConfigRead(() => RefStorage.TryIsReftableRepo(git, out bool v, out string e) ? (true, v, e) : (false, v, e), out bool isReftableRepo, out string refStorageReadError))
                    {
                        // Pass the git error as a format argument, not concatenated into the
                        // format string: FailMountAndExit routes through ITracer.RelatedError(
                        // string, params object[]), which runs string.Format, so a '{' in the
                        // git stderr (possible with a crafted/corrupt .git/config) would throw
                        // a FormatException instead of failing the mount cleanly.
                        this.FailMountAndExit("Could not determine the repository's ref storage format: {0}", refStorageReadError);
                    }
                    else if (isReftableRepo)
                    {
                        this.FailMountAndExit(RefStorage.UnsupportedReftableErrorMessage);
                    }

                    // Same rationale and retry policy as above, for SHA256: applying the
                    // required-config force-write to a SHA256 repo (extensions.objectformat)
                    // would brick it identically, so this check must also run before that
                    // write. A genuine config-read failure is fatal here rather than a
                    // warning: a missing key reports the repo as SHA1 and does not reach this
                    // branch, so a read error means the config is anomalous and proceeding
                    // into the force-write could brick an unsupported repo.
                    if (!RetryShortConfigRead(() => ObjectFormat.TryIsSha256Repo(git, out bool v, out string e) ? (true, v, e) : (false, v, e), out bool isSha256Repo, out string objectFormatReadError))
                    {
                        // See the matching comment on the ref storage format check above:
                        // FailMountAndExit requires the git error as a format argument rather
                        // than concatenated into the format string, to avoid a FormatException
                        // on a stray '{' in crafted/corrupt git stderr.
                        this.FailMountAndExit("Could not determine the repository's object format: {0}", objectFormatReadError);
                    }
                    else if (isSha256Repo)
                    {
                        this.FailMountAndExit(ObjectFormat.UnsupportedSha256ErrorMessage);
                    }

                    if (!GVFSPlatform.Instance.FileSystem.IsFileSystemSupported(this.enlistment.WorkingDirectoryRoot, out string fsError))
                    {
                        this.FailMountAndExit("FileSystem unsupported: " + fsError);
                    }

                    this.tracer.RelatedInfo("ParallelMount: Local validations completed in {0}ms", sw.ElapsedMilliseconds);

                    // After the repository checks, so that a repository that Git cannot read gets
                    // their error, and before any config change.
                    this.CheckSparseIndexStateOrExit();

                    if (!RequiredGitConfig.TrySetRequiredSettings(this.enlistment, this.tracer, out string configError))
                    {
                        this.FailMountAndExit("Unable to configure git repo: " + configError);
                    }

                    this.LogEnlistmentInfoAndSetConfigValues();

                    this.tracer.RelatedEvent(
                        EventLevel.Informational,
                        "MountPhase",
                        new EventMetadata
                        {
                            { "Phase", "LocalValidationComplete" },
                            { "DurationMs", sw.ElapsedMilliseconds },
                            { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                        },
                        Keywords.Telemetry);

                    this.tracer.RelatedInfo("ParallelMount: Local validations + git config completed in {0}ms", sw.ElapsedMilliseconds);
                });

                try
                {
                    if (useBackgroundAuth)
                    {
                        // With background auth, don't block mount on the network task.
                        // Auth runs in the background to warm credentials / pop GCM,
                        // but mount proceeds immediately using the local cache server URL.
                        localTask.Wait();

                        // Observe background task exceptions so they don't go unhandled.
                        networkTask.ContinueWith(
                            t => this.tracer.RelatedWarning("Background auth task failed: " + t.Exception.Flatten().InnerExceptions[0].Message),
                            TaskContinuationOptions.OnlyOnFaulted);
                    }
                    else
                    {
                        Task.WaitAll(networkTask, localTask);
                    }
                }
                catch (AggregateException ae)
                {
                    this.FailMountAndExit(ae.Flatten().InnerExceptions[0].Message);
                }

                parallelTimer.Stop();
                this.tracer.RelatedInfo("ParallelMount: All parallel tasks completed in {0}ms", parallelTimer.ElapsedMilliseconds);

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "MountPhase",
                    new EventMetadata
                    {
                        { "Phase", "ParallelMountComplete" },
                        { "DurationMs", parallelTimer.ElapsedMilliseconds },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);

                // Only background auth leaves the network task potentially unfinished;
                // in that case we resolve the cache server from local config (null).
                // Otherwise we waited on the network task and can use its result.
                ServerGVFSConfig serverGVFSConfig = useBackgroundAuth ? null : networkTask.Result;

                this.mountProgressMessage = "Resolving cache server";
                CacheServerResolver cacheServerResolver = new CacheServerResolver(this.tracer, this.enlistment);
                CacheServerInfo cacheServerFromConfig = this.cacheServer;
                this.cacheServer = cacheServerResolver
                    .ResolveNameFromRemote(cacheServerFromConfig.Url, serverGVFSConfig)
                    .WithEndpointOverridesFrom(cacheServerFromConfig);

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "MountPhase",
                    new EventMetadata
                    {
                        { "Phase", "CacheServerResolved" },
                        { "CacheServerUrl", this.cacheServer.Url ?? string.Empty },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);

                this.EnsureLocalCacheIsHealthy(serverGVFSConfig);

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "MountPhase",
                    new EventMetadata
                    {
                        { "Phase", "LocalCacheHealthy" },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);

                this.mountProgressMessage = "Preparing mount";
                this.context = this.CreateContext();

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "MountPhase",
                    new EventMetadata
                    {
                        { "Phase", "ContextCreated" },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);

                if (this.context.Unattended)
                {
                    this.tracer.RelatedEvent(EventLevel.Critical, GVFSConstants.UnattendedEnvironmentVariable, null);
                }

                this.ValidateMountPoints();

                string errorMessage;

                // Worktrees share hooks with the primary enlistment via core.hookspath,
                // so skip installation to avoid locking conflicts with the running mount.
                if (!this.enlistment.IsWorktree && !HooksInstaller.TryUpdateHooks(this.context, out errorMessage))
                {
                    this.FailMountAndExit(errorMessage);
                }

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "MountPhase",
                    new EventMetadata
                    {
                        { "Phase", "HooksUpdated" },
                        { "Skipped", this.enlistment.IsWorktree },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);

                GVFSPlatform.Instance.ConfigureVisualStudio(this.enlistment.GitBinPath, this.tracer);

                // The projection is the first work that can use the seed.
                if (projectionSeed != null)
                {
                    bool seedWritten = projectionSeed.WaitUntilWritten();
                    this.projectionSeed = seedWritten ? projectionSeed : null;
                    this.tracer.RelatedEvent(
                        EventLevel.Informational,
                        "MountPhase",
                        new EventMetadata
                        {
                            { "Phase", "ProjectionSeedCollected" },
                            { "SeedWritten", seedWritten },
                            { "WaitMs", projectionSeed.WaitMilliseconds },
                            { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                        },
                        Keywords.Telemetry);
                }

                this.mountProgressMessage = "Starting virtualization";

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "MountPhase",
                    new EventMetadata
                    {
                        { "Phase", "VirtualizationStarting" },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);

                this.MountAndStartWorkingDirectoryCallbacks(this.cacheServer);

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "MountPhase",
                    new EventMetadata
                    {
                        { "Phase", "VirtualizationComplete" },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);

                try
                {
                    Console.Title = "GVFS " + ProcessHelper.GetCurrentProcessVersion() + " - " + this.enlistment.WorkingDirectoryRoot;
                }
                catch (IOException)
                {
                    // Console.Title throws when the process has no console (e.g. started as background/hidden process)
                }

                this.tracer.RelatedEvent(
                    EventLevel.Informational,
                    "Mount",
                    new EventMetadata
                    {
                        // Use TracingConstants.MessageKey.InfoMessage rather than TracingConstants.MessageKey.CriticalMessage
                        // as this message should not appear as an error
                        { TracingConstants.MessageKey.InfoMessage, "Virtual repo is ready" },
                        { "ElapsedMs", mountPhaseTimer.ElapsedMilliseconds },
                    },
                    Keywords.Telemetry);

                this.mountProgressMessage = null;
                this.currentState = MountState.Ready;

                this.unmountEvent.WaitOne();
            }
        }

        private GVFSContext CreateContext()
        {
            PhysicalFileSystem fileSystem = new PhysicalFileSystem();
            GitRepo gitRepo = this.CreateOrReportAndExit(
                () => new GitRepo(
                    this.tracer,
                    this.enlistment,
                    fileSystem),
                "Failed to read git repo");
            return new GVFSContext(this.tracer, fileSystem, gitRepo, this.enlistment);
        }

        private bool IsBackgroundCacheAuthEnabled()
        {
            return LibGit2Repo.GetConfigBoolOrDefault(
                this.tracer,
                this.enlistment.WorkingDirectoryBackingRoot,
                GVFSConstants.GitConfig.BackgroundCacheAuth,
                GVFSConstants.GitConfig.BackgroundCacheAuthDefault,
                this.enlistment.CreateGitProcess(this.tracer).TryGetBoolFromConfig);
        }

        private void ValidateMountPoints()
        {
            DirectoryInfo workingDirectoryRootInfo = new DirectoryInfo(this.enlistment.WorkingDirectoryBackingRoot);
            if (!workingDirectoryRootInfo.Exists)
            {
                this.FailMountAndExit("Failed to initialize file system callbacks. Directory \"{0}\" must exist.", this.enlistment.WorkingDirectoryBackingRoot);
            }

            if (this.enlistment.IsWorktree)
            {
                // Worktrees have a .git file (not directory) pointing to the shared git dir
                string dotGitFile = Path.Combine(this.enlistment.WorkingDirectoryBackingRoot, GVFSConstants.DotGit.Root);
                if (!File.Exists(dotGitFile))
                {
                    this.FailMountAndExit("Failed to mount worktree. File \"{0}\" must exist.", dotGitFile);
                }
            }
            else
            {
                string dotGitPath = Path.Combine(this.enlistment.WorkingDirectoryBackingRoot, GVFSConstants.DotGit.Root);
                DirectoryInfo dotGitPathInfo = new DirectoryInfo(dotGitPath);
                if (!dotGitPathInfo.Exists)
                {
                    this.FailMountAndExit("Failed to mount. Directory \"{0}\" must exist.", dotGitPathInfo);
                }
            }
        }

        /// <summary>
        /// For worktree mounts, create the .gvfs metadata directory and
        /// bootstrap RepoMetadata with cache paths from the primary enlistment
        /// and with the enlistment ID of the worktree.
        /// </summary>
        private void InitializeWorktreeMetadata()
        {
            string dotGVFSRoot = this.enlistment.DotGVFSRoot;
            if (!Directory.Exists(dotGVFSRoot))
            {
                try
                {
                    Directory.CreateDirectory(dotGVFSRoot);
                    this.tracer.RelatedInfo($"Created worktree metadata directory: {dotGVFSRoot}");
                }
                catch (Exception e)
                {
                    this.FailMountAndExit("Failed to create worktree metadata directory '{0}': {1}", dotGVFSRoot, e.Message);
                }
            }

            // Bootstrap RepoMetadata from the primary enlistment's metadata.
            // Use try/finally to guarantee Shutdown() even if an unexpected
            // exception occurs — the singleton must not be left pointing at
            // the primary's metadata directory.
            string primaryDotGVFS = Path.Combine(this.enlistment.PrimaryEnlistmentRoot, GVFSPlatform.Instance.Constants.DotGVFSRoot);
            string error;
            string gitObjectsRoot;
            string localCacheRoot;
            string blobSizesRoot;

            if (!RepoMetadata.TryInitialize(this.tracer, primaryDotGVFS, out error))
            {
                this.FailMountAndExit("Failed to read primary enlistment metadata: " + error);
            }

            try
            {
                if (!RepoMetadata.Instance.TryGetGitObjectsRoot(out gitObjectsRoot, out error))
                {
                    this.FailMountAndExit("Failed to read git objects root from primary metadata: " + error);
                }

                if (!RepoMetadata.Instance.TryGetLocalCacheRoot(out localCacheRoot, out error))
                {
                    this.FailMountAndExit("Failed to read local cache root from primary metadata: " + error);
                }

                if (!RepoMetadata.Instance.TryGetBlobSizesRoot(out blobSizesRoot, out error))
                {
                    this.FailMountAndExit("Failed to read blob sizes root from primary metadata: " + error);
                }
            }
            finally
            {
                RepoMetadata.Shutdown();
            }

            // Initialize cache paths on the enlistment so SaveWorktreeMetadata
            // can persist them into the worktree's metadata
            this.enlistment.InitializeCachePaths(localCacheRoot, gitObjectsRoot, blobSizesRoot);

            string worktreeEnlistmentId = null;
            if (string.IsNullOrWhiteSpace(this.primaryEnlistmentId))
            {
                this.tracer.RelatedWarning(
                    new EventMetadata(),
                    "The primary enlistment ID is not available. The worktree keeps its stored enlistment ID.",
                    Keywords.Telemetry);
            }
            else
            {
                worktreeEnlistmentId = GVFSEnlistment.CreateWorktreeEnlistmentId(this.primaryEnlistmentId, this.enlistment.Worktree.Name);
            }

            // Initialize the worktree's own metadata with cache paths, the disk
            // layout version, and the enlistment ID of the worktree.
            if (!RepoMetadata.TryInitialize(this.tracer, dotGVFSRoot, out error))
            {
                this.FailMountAndExit("Failed to initialize worktree metadata: " + error);
            }

            try
            {
                RepoMetadata.Instance.SaveWorktreeMetadata(this.tracer, this.enlistment, worktreeEnlistmentId);
            }
            finally
            {
                RepoMetadata.Shutdown();
            }
        }

        private NamedPipeServer StartNamedPipe()
        {
            try
            {
                return NamedPipeServer.StartNewServer(this.enlistment.NamedPipeName, this.tracer, this.HandleRequest);
            }
            catch (PipeNameLengthException)
            {
                this.FailMountAndExit("Failed to create mount point. Mount path exceeds the maximum number of allowed characters");
                return null;
            }
        }

        private bool ShouldReportMountProgress()
        {
            // Do not use the context's shared LibGit2RepoInvoker: the invoker isn't created
            // until CreateContext (after the pipe starts), and its constructor force-loads the
            // object store, which we must not do on the pre-pipe critical path. The static
            // helper opens only the repo handle + config (no object store), or runs git config
            // when the environment changes git config.
            return LibGit2Repo.GetConfigBoolOrDefault(
                this.tracer,
                this.enlistment.WorkingDirectoryBackingRoot,
                GVFSConstants.GitConfig.MountProgress,
                GVFSConstants.GitConfig.MountProgressDefault,
                this.enlistment.CreateGitProcess(this.tracer).TryGetBoolFromConfig);
        }

        private void FailMountAndExit(string error, params object[] args)
        {
            this.FailMountAndExit(ReturnCode.GenericError, error, args);
        }

        /// <summary>
        /// Retries a 'git config' read a few times, a short delay apart, before giving up -
        /// so a purely transient failure (for example AV momentarily holding .git/config)
        /// does not fail mount outright. A failure that persists through the retries is
        /// still fatal to the caller: mount would reach the same unreadable config again
        /// moments later via TrySetRequiredGitConfigSettings, so there is nothing to gain by
        /// retrying longer than this.
        /// </summary>
        private static bool RetryShortConfigRead(Func<(bool success, bool value, string error)> tryRead, out bool value, out string error)
        {
            const int maxAttempts = 3;
            const int delayMs = 100;

            (bool success, bool value, string error) result = (false, false, null);
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                result = tryRead();
                if (result.success)
                {
                    break;
                }

                if (attempt < maxAttempts)
                {
                    Thread.Sleep(delayMs);
                }
            }

            value = result.value;
            error = result.error;
            return result.success;
        }

        /// <summary>
        /// Deletes the status cache file of this enlistment. Without a GitStatusCache,
        /// nothing updates or deletes that file, but git still reads it when
        /// status.deserializePath names it. For example, an attended mount of a linked
        /// worktree writes the path of the primary to the shared config.
        /// </summary>
        private void DeleteStatusCacheFileOrExit()
        {
            string statusCachePath = this.context.Enlistment.GitStatusCachePath;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (this.context.FileSystem.FileExists(statusCachePath))
                    {
                        this.context.FileSystem.DeleteFile(statusCachePath);
                    }

                    return;
                }
                catch (IOException e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
                {
                    return;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    if (attempt == StatusCacheDeleteAttempts)
                    {
                        this.FailMountAndExit("Failed to delete the unused git status cache file {0}: {1}", statusCachePath, e.Message);
                        return;
                    }

                    Thread.Sleep(StatusCacheDeleteRetryDelayMs);
                }
            }
        }

        private void FailMountAndExit(ReturnCode returnCode, string error, params object[] args)
        {
            // Format once, before taking ownership. RelatedError would otherwise format a
            // second time without protection, and a throw there re-enters this method.
            string failureMessage = MountFailureReporter.FormatFailure(error, args);

            if (!this.mountFailureReporter.TryBeginFailure((int)returnCode, failureMessage))
            {
                // Unreachable in production: every path that returns false ends the process.
                return;
            }

            this.currentState = MountState.MountFailed;

            this.tracer.RelatedError(failureMessage);
            if (this.showDebugWindow)
            {
                Console.WriteLine("\nPress Enter to Exit");
                Console.ReadLine();
            }

            // The failure response must reach the client before the process exits, so
            // report it before tearing anything down.
            this.mountFailureReporter.WaitForClientToReadFailure();

            try
            {
                if (this.fileSystemCallbacks != null)
                {
                    this.fileSystemCallbacks.Dispose();
                    this.fileSystemCallbacks = null;
                }
            }
            catch (Exception e)
            {
                // Disposal must not stop the process from exiting with the reported failure.
                // The telemetry keyword keeps a disposal failure visible.
                this.tracer.RelatedWarning(
                    null,
                    $"{nameof(this.FailMountAndExit)}: Exception while disposing file system callbacks: {e}",
                    Keywords.Telemetry);
            }

            Environment.Exit((int)returnCode);
        }

        private T CreateOrReportAndExit<T>(Func<T> factory, string reportMessage)
        {
            try
            {
                return factory();
            }
            catch (Exception e)
            {
                this.FailMountAndExit(reportMessage + " " + e.ToString());
                throw;
            }
        }

        /// <summary>
        /// Whether the handler for <paramref name="header"/> can safely run in
        /// <paramref name="state"/>. Requests that cannot are answered with
        /// <see cref="NamedPipeMessages.MountNotReadyResult"/>.
        /// </summary>
        private static bool IsRequestHandledInState(MountState state, string header)
        {
            switch (state)
            {
                case MountState.Mounting:
                    // Other handlers depend on the context, fileSystemCallbacks and similar
                    // state that is not initialized yet.
                    return header == NamedPipeMessages.GetStatus.Request;

                case MountState.MountFailed:
                    // A mount can fail at any step, so the same state is still missing here.
                    // GetStatus carries the failure to the client. Unmount is answered
                    // without tearing anything down.
                    return header == NamedPipeMessages.GetStatus.Request
                        || header == NamedPipeMessages.Unmount.Request;

                default:
                    return true;
            }
        }

        private void HandleRequest(ITracer tracer, string request, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.Message message = NamedPipeMessages.Message.FromString(request);

            if (!IsRequestHandledInState(this.currentState, message.Header))
            {
                connection.TrySendResponse(NamedPipeMessages.MountNotReadyResult);
                return;
            }

            try
            {
                switch (message.Header)
                {
                    case NamedPipeMessages.GetStatus.Request:
                        this.HandleGetStatusRequest(connection);
                        break;

                    case NamedPipeMessages.Unmount.Request:
                        this.HandleUnmountRequest(connection);
                        break;

                    case NamedPipeMessages.AcquireLock.AcquireRequest:
                        this.HandleLockRequest(message.Body, connection);
                        break;

                    case NamedPipeMessages.ReleaseLock.Request:
                        this.HandleReleaseLockRequest(message.Body, connection);
                        break;

                    case NamedPipeMessages.DownloadObject.DownloadRequest:
                        this.HandleDownloadObjectRequest(message, connection);
                        break;

                    case NamedPipeMessages.ModifiedPaths.ListRequest:
                        this.HandleModifiedPathsListRequest(message, connection);
                        break;

                    case NamedPipeMessages.PostIndexChanged.NotificationRequest:
                        this.HandlePostIndexChangedRequest(message, connection);
                        break;

                    case NamedPipeMessages.PrepareForUnstage.Request:
                        this.HandlePrepareForUnstageRequest(message, connection);
                        break;

                    case NamedPipeMessages.RunPostFetchJob.PostFetchJob:
                        this.HandlePostFetchJobRequest(message, connection);
                        break;

                    case NamedPipeMessages.DehydrateFolders.Dehydrate:
                        Interlocked.Increment(ref this.folderDehydrateCount);
                        try
                        {
                            this.HandleDehydrateFolders(message, connection);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref this.folderDehydrateCount);
                        }
                        break;

                    case NamedPipeMessages.PrefetchCommits.Request:
                        this.HandlePrefetchCommitsRequest(connection);
                        break;

                    case NamedPipeMessages.PrefetchBlobs.RequestHeader:
                        this.HandlePrefetchBlobsRequest(message, connection);
                        break;

                    case NamedPipeMessages.HydrationStatus.Request:
                        this.HandleGetHydrationStatusRequest(connection);
                        break;

                    case NamedPipeMessages.ConeManagement.WidenRequest:
                    case NamedPipeMessages.ConeManagement.NarrowRequest:
                    case NamedPipeMessages.ConeManagement.ApplyRequest:
                    case NamedPipeMessages.ConeManagement.StatusRequest:
                        this.HandleConeRequest(message, connection);
                        break;

                    default:
                        EventMetadata metadata = new EventMetadata();
                        metadata.Add("Area", "Mount");
                        metadata.Add("Header", message.Header);
                        this.tracer.RelatedError(metadata, "HandleRequest: Unknown request");

                        connection.TrySendResponse(NamedPipeMessages.UnknownRequest);
                        break;
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Area", "Mount");
                metadata.Add("Header", message.Header);
                metadata.Add("Exception", e.ToString());
                this.tracer.RelatedError(metadata, "HandleRequest: Unhandled exception in request handler");
                throw;
            }
        }

        private void HandleGetHydrationStatusRequest(NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.HydrationStatus.CacheInfo info = new NamedPipeMessages.HydrationStatus.CacheInfo();
            EnlistmentHydrationSummary summary = this.fileSystemCallbacks?.GetCachedHydrationSummary(out info);
            if (summary == null || !summary.IsValid)
            {
                this.tracer.RelatedInfo(
                    $"{nameof(this.HandleGetHydrationStatusRequest)}: " +
                    (summary == null ? "No cached hydration summary available yet" : "Cached hydration summary is invalid"));

                connection.TrySendResponse(
                    new NamedPipeMessages.Message(NamedPipeMessages.HydrationStatus.NotAvailableResult, info.ToBody()));
                return;
            }

            NamedPipeMessages.HydrationStatus.Response response = summary.ToResponse();

            connection.TrySendResponse(
                new NamedPipeMessages.Message(NamedPipeMessages.HydrationStatus.SuccessResult, response.ToBody(info)));
        }

        private void HandleConeRequest(NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            string result;
            if (this.currentState != MountState.Ready)
            {
                result = NamedPipeMessages.MountNotReadyResult;
            }
            else if (this.coneRequestFaults?.GetForcedReply(message.Header) is string forcedReply)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Area", "Mount");
                metadata.Add("Header", message.Header);
                metadata.Add("Reply", forcedReply);
                this.tracer.RelatedEvent(EventLevel.Informational, "ConeRequestFaultInjected", metadata);
                result = forcedReply;
            }
            else
            {
                result = AutoSparseIndexConeManager.HandleRequest(this.coneManager, this.tracer, message);
            }

            connection.TrySendResponse(result);
        }

        private void HandleDehydrateFolders(NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.DehydrateFolders.Request request = NamedPipeMessages.DehydrateFolders.Request.FromMessage(message);

            EventMetadata metadata = new EventMetadata();
            metadata.Add(nameof(request.Folders), request.Folders);
            metadata.Add(TracingConstants.MessageKey.InfoMessage, "Received dehydrate folders request");
            this.tracer.RelatedEvent(EventLevel.Informational, nameof(this.HandleDehydrateFolders), metadata);

            NamedPipeMessages.DehydrateFolders.Response response;
            if (this.currentState == MountState.Ready)
            {
                response = new NamedPipeMessages.DehydrateFolders.Response(NamedPipeMessages.DehydrateFolders.DehydratedResult);
                string[] folders = request.Folders.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                StringBuilder resetFolderPaths = new StringBuilder();
                List<string> movedFolders = BackupFoldersWhileUnmounted(request, response, folders);

                foreach (string folder in movedFolders)
                {
                    if (this.fileSystemCallbacks.TryDehydrateFolder(folder, out string errorMessage))
                    {
                        response.SuccessfulFolders.Add(folder);
                    }
                    else
                    {
                        response.FailedFolders.Add($"{folder}\0{errorMessage}");
                    }

                    resetFolderPaths.Append($"\"{folder.Replace(Path.DirectorySeparatorChar, GVFSConstants.GitPathSeparator)}\" ");
                }

                // Since modified paths could have changed with the dehydrate, the paths that were dehydrated need to be reset in the index
                string resetPaths = resetFolderPaths.ToString();
                GitProcess gitProcess = new GitProcess(this.enlistment);

                EventMetadata resetIndexMetadata = new EventMetadata();
                resetIndexMetadata.Add(nameof(resetPaths), resetPaths);

                GitProcess.Result refreshIndexResult;
                this.resetForDehydrateInProgress = true;
                try
                {
                    // Because we've set resetForDehydrateInProgress to true, this call to 'git reset' will also force
                    // the projection to be updated (required because 'git reset' will adjust the skip worktree bits in
                    // the index).
                    refreshIndexResult = gitProcess.Reset(GVFSConstants.DotGit.HeadName, resetPaths);
                }
                finally
                {
                    this.resetForDehydrateInProgress = false;
                }

                resetIndexMetadata.Add(nameof(refreshIndexResult.ExitCode), refreshIndexResult.ExitCode);
                resetIndexMetadata.Add(nameof(refreshIndexResult.Output), refreshIndexResult.Output);
                resetIndexMetadata.Add(nameof(refreshIndexResult.Errors), refreshIndexResult.Errors);
                resetIndexMetadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(this.HandleDehydrateFolders)}: Reset git index");
                this.tracer.RelatedEvent(EventLevel.Informational, $"{nameof(this.HandleDehydrateFolders)}_ResetIndex", resetIndexMetadata);

                // The reset widened the sparse-index cone for the folders. The next Git command
                // collapses them again.
                this.coneManager?.RequestApply();
            }
            else
            {
                response = new NamedPipeMessages.DehydrateFolders.Response(NamedPipeMessages.DehydrateFolders.MountNotReadyResult);
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        private List<string> BackupFoldersWhileUnmounted(NamedPipeMessages.DehydrateFolders.Request request, NamedPipeMessages.DehydrateFolders.Response response, string[] folders)
        {
            /* We can't move folders while the virtual file system is mounted, so unmount it first.
             * After moving the folders, remount the virtual file system.
             */

            var movedFolders = new List<string>();
            try
            {
                /* Set to "Mounting" instead of "Unmounting" so that incoming requests
                 * that are rejected will know they can try again soon.
                 */
                this.currentState = MountState.Mounting;
                this.UnmountAndStopWorkingDirectoryCallbacks(willRemountInSameProcess: true);
                foreach (string folder in folders)
                {
                    try
                    {
                        var source = Path.Combine(this.enlistment.WorkingDirectoryBackingRoot, folder);
                        var destination = Path.Combine(request.BackupFolderPath, folder);
                        var destinationParent = Path.GetDirectoryName(destination);
                        this.context.FileSystem.CreateDirectory(destinationParent);
                        if (this.context.FileSystem.DirectoryExists(source))
                        {
                            this.context.FileSystem.MoveDirectory(source, destination);
                        }
                        movedFolders.Add(folder);
                    }
                    catch (Exception ex)
                    {
                        response.FailedFolders.Add($"{folder}\0{ex.Message}");
                        continue;
                    }
                }
            }
            finally
            {
                this.MountAndStartWorkingDirectoryCallbacks(this.cacheServer, alreadyInitialized: true);
                this.currentState = MountState.Ready;
            }

            return movedFolders;
        }

        private void HandleLockRequest(string messageBody, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.AcquireLock.Response response;

            NamedPipeMessages.LockRequest request = new NamedPipeMessages.LockRequest(messageBody);
            NamedPipeMessages.LockData requester = request.RequestData;

            // Before the reply, so that the pre-command hook of this command finds the mismatch
            // file when the sparse-index settings changed. Before the state checks below, so that
            // the check does not run between those checks and their use of the callbacks. A
            // request that only checks the lock (git status without locks, or the post-command
            // hook's ownership check) takes no lock, so it is not denied.
            bool? sparseIndexStatePublished = null;
            if (this.currentState == MountState.Ready && !requester.CheckAvailabilityOnly)
            {
                sparseIndexStatePublished = this.sparseIndexStateMonitor?.Check() != false;
            }

            if (this.currentState == MountState.Unmounting)
            {
                response = new NamedPipeMessages.AcquireLock.Response(NamedPipeMessages.AcquireLock.UnmountInProgressResult);

                EventMetadata metadata = new EventMetadata();
                metadata.Add("LockRequest", requester.ToString());
                metadata.Add(TracingConstants.MessageKey.InfoMessage, "Request denied, unmount in progress");
                this.tracer.RelatedEvent(EventLevel.Informational, "HandleLockRequest_UnmountInProgress", metadata);
            }
            else if (this.currentState != MountState.Ready)
            {
                response = new NamedPipeMessages.AcquireLock.Response(NamedPipeMessages.AcquireLock.MountNotReadyResult);
            }
            else if (!requester.CheckAvailabilityOnly && !(sparseIndexStatePublished ?? this.sparseIndexStateMonitor?.Check() != false))
            {
                // The hook of this command would not see the mismatch, and an index writer would
                // run. The hook waits and asks again, and the monitor tries to write the file again.
                response = new NamedPipeMessages.AcquireLock.Response(
                    NamedPipeMessages.AcquireLock.DenyGVFSResult,
                    responseData: null,
                    denyGVFSMessage: "Waiting for GVFS to record a change of the sparse-index settings (see the mount log)");
            }
            else
            {
                bool lockAcquired = false;

                NamedPipeMessages.LockData existingExternalHolder = null;
                string denyGVFSMessage = null;

                bool lockAvailable = this.context.Repository.GVFSLock.IsLockAvailableForExternalRequestor(out existingExternalHolder);
                bool isReadyForExternalLockRequests = this.fileSystemCallbacks.IsReadyForExternalAcquireLockRequests(requester, out denyGVFSMessage);

                if (!requester.CheckAvailabilityOnly && isReadyForExternalLockRequests)
                {
                    lockAcquired = this.context.Repository.GVFSLock.TryAcquireLockForExternalRequestor(requester, out existingExternalHolder);
                }

                if (requester.CheckAvailabilityOnly && lockAvailable && isReadyForExternalLockRequests)
                {
                    response = new NamedPipeMessages.AcquireLock.Response(NamedPipeMessages.AcquireLock.AvailableResult);
                }
                else if (lockAcquired)
                {
                    response = new NamedPipeMessages.AcquireLock.Response(NamedPipeMessages.AcquireLock.AcceptResult);
                    this.tracer.SetGitCommandSessionId(requester.GitCommandSessionId);
                }
                else if (existingExternalHolder == null)
                {
                    response = new NamedPipeMessages.AcquireLock.Response(NamedPipeMessages.AcquireLock.DenyGVFSResult, responseData: null, denyGVFSMessage: denyGVFSMessage);
                }
                else
                {
                    response = new NamedPipeMessages.AcquireLock.Response(NamedPipeMessages.AcquireLock.DenyGitResult, existingExternalHolder);
                }
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        private void HandleReleaseLockRequest(string messageBody, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.LockRequest request = new NamedPipeMessages.LockRequest(messageBody);

            if (request.RequestData == null)
            {
                this.tracer.RelatedError($"{nameof(this.HandleReleaseLockRequest)} received invalid lock request with body '{messageBody}'");
                this.UnmountAndStopWorkingDirectoryCallbacks();
                Environment.Exit((int)ReturnCode.NullRequestData);
            }

            NamedPipeMessages.ReleaseLock.Response response = this.fileSystemCallbacks.TryReleaseExternalLock(request.RequestData.PID);
            if (response.Result == NamedPipeMessages.ReleaseLock.SuccessResult)
            {
                this.tracer.SetGitCommandSessionId(string.Empty);

                // The command can have committed or restored modified files.
                this.coneManager?.OnGitCommandCompleted();
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        private void HandlePostIndexChangedRequest(NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.PostIndexChanged.Response response;
            NamedPipeMessages.PostIndexChanged.Request request = new NamedPipeMessages.PostIndexChanged.Request(message);
            if (request == null)
            {
                response = new NamedPipeMessages.PostIndexChanged.Response(NamedPipeMessages.UnknownRequest);
            }
            else if (this.currentState != MountState.Ready)
            {
                response = new NamedPipeMessages.PostIndexChanged.Response(NamedPipeMessages.MountNotReadyResult);
            }
            else
            {
                if (this.resetForDehydrateInProgress)
                {
                    // To avoid having to parse the index twice when dehydrating folders, repurpose the PostIndexChangedRequest
                    // for git reset to rebuild the projection.  Additionally, if we were to call ForceIndexProjectionUpdate
                    // directly in HandleDehydrateFolders we'd have a race condition where the OnIndexWriteRequiringModifiedPathsValidation
                    // background task would be trying to parse the index at the same time as HandleDehydrateFolders

                    this.fileSystemCallbacks.ForceIndexProjectionUpdate(invalidateProjection: true, invalidateModifiedPaths: false);
                }
                else
                {
                    this.fileSystemCallbacks.ForceIndexProjectionUpdate(request.UpdatedWorkingDirectory, request.UpdatedSkipWorktreeBits);
                }

                response = new NamedPipeMessages.PostIndexChanged.Response(NamedPipeMessages.PostIndexChanged.SuccessResult);
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        /// <summary>
        /// Handles a request to prepare for an unstage operation (e.g., restore --staged).
        /// Runs git diff --cached for the request's pathspecs and adds the staged files to
        /// ModifiedPaths so that git will clear skip-worktree and process them. With a
        /// sparse index, a staged file that the cone does not include makes a cone change
        /// pending, which the hook applies before git runs.
        /// </summary>
        private void HandlePrepareForUnstageRequest(NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.PrepareForUnstage.Response response;

            if (this.currentState != MountState.Ready)
            {
                response = new NamedPipeMessages.PrepareForUnstage.Response(NamedPipeMessages.MountNotReadyResult);
            }
            else
            {
                try
                {
                    string pathspec = message.Body;
                    bool success = this.fileSystemCallbacks.AddStagedFilesToModifiedPaths(pathspec, out int addedCount);

                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("addedToModifiedPaths", addedCount);
                    metadata.Add("pathspec", pathspec ?? "(all)");
                    metadata.Add("success", success);
                    this.tracer.RelatedEvent(
                        EventLevel.Informational,
                        nameof(this.HandlePrepareForUnstageRequest),
                        metadata);

                    response = new NamedPipeMessages.PrepareForUnstage.Response(
                        success
                            ? NamedPipeMessages.PrepareForUnstage.SuccessResult
                            : NamedPipeMessages.PrepareForUnstage.FailureResult);
                }
                catch (Exception e)
                {
                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("Exception", e.ToString());
                    this.tracer.RelatedError(metadata, nameof(this.HandlePrepareForUnstageRequest) + " failed");
                    response = new NamedPipeMessages.PrepareForUnstage.Response(NamedPipeMessages.PrepareForUnstage.FailureResult);
                }
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        private void HandleModifiedPathsListRequest(NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.ModifiedPaths.Response response;
            NamedPipeMessages.ModifiedPaths.Request request = new NamedPipeMessages.ModifiedPaths.Request(message);
            if (request == null)
            {
                response = new NamedPipeMessages.ModifiedPaths.Response(NamedPipeMessages.UnknownRequest);
            }
            else if (this.currentState != MountState.Ready)
            {
                response = new NamedPipeMessages.ModifiedPaths.Response(NamedPipeMessages.MountNotReadyResult);
            }
            else
            {
                if (request.Version != NamedPipeMessages.ModifiedPaths.CurrentVersion)
                {
                    response = new NamedPipeMessages.ModifiedPaths.Response(NamedPipeMessages.ModifiedPaths.InvalidVersion);
                }
                else
                {
                    string data = string.Join("\0", this.fileSystemCallbacks.GetAllModifiedPaths()) + "\0";
                    response = new NamedPipeMessages.ModifiedPaths.Response(NamedPipeMessages.ModifiedPaths.SuccessResult, data);
                }
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        private void HandleDownloadObjectRequest(NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.DownloadObject.Response response;

            NamedPipeMessages.DownloadObject.Request request = new NamedPipeMessages.DownloadObject.Request(message);
            string objectSha = request.RequestSha;
            if (this.currentState != MountState.Ready)
            {
                response = new NamedPipeMessages.DownloadObject.Response(NamedPipeMessages.MountNotReadyResult);
            }
            else
            {
                if (!SHA1Util.IsValidShaFormat(objectSha))
                {
                    response = new NamedPipeMessages.DownloadObject.Response(NamedPipeMessages.DownloadObject.InvalidSHAResult);
                }
                else
                {
                    try
                    {
                        response = this.DownloadObject(objectSha);
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        EventMetadata metadata = new EventMetadata();
                        metadata.Add("Area", "Mount");
                        metadata.Add("objectSha", objectSha);
                        metadata.Add("Exception", e.ToString());
                        this.tracer.RelatedWarning(metadata, nameof(this.HandleDownloadObjectRequest) + ": Exception downloading object");

                        response = new NamedPipeMessages.DownloadObject.Response(NamedPipeMessages.DownloadObject.DownloadFailed);
                    }
                }
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        private NamedPipeMessages.DownloadObject.Response DownloadObject(string objectSha)
        {
            NamedPipeMessages.DownloadObject.Response response;
            Stopwatch downloadTime = Stopwatch.StartNew();

            /* If this is the root tree for a commit that was was just downloaded, assume that more
             * trees will be needed soon and download them as well by using the download commit API.
             *
             * Otherwise, or as a fallback if the commit download fails, download the object directly.
             */
            if (this.ShouldDownloadCommitPack(objectSha, out string commitSha)
                && this.gitObjects.TryDownloadCommit(commitSha))
            {
                this.DownloadedCommitPack(commitSha);
                response = new NamedPipeMessages.DownloadObject.Response(NamedPipeMessages.DownloadObject.SuccessResult);
                // FUTURE: Should the stats be updated to reflect all the trees in the pack?
                // FUTURE: Should we try to clean up duplicate trees or increase depth of the commit download?
            }
            else if (this.gitObjects.TryDownloadAndSaveObject(objectSha, GVFSGitObjects.RequestSource.NamedPipeMessage) == GitObjects.DownloadAndSaveObjectResult.Success)
            {
                this.UpdateTreesForDownloadedCommits(objectSha);
                response = new NamedPipeMessages.DownloadObject.Response(NamedPipeMessages.DownloadObject.SuccessResult);
            }
            else
            {
                response = new NamedPipeMessages.DownloadObject.Response(NamedPipeMessages.DownloadObject.DownloadFailed);
            }

            Native.ObjectTypes? objectType;
            this.context.Repository.TryGetObjectType(objectSha, out objectType);
            this.context.Repository.GVFSLock.Stats.RecordObjectDownload(objectType == Native.ObjectTypes.Blob, downloadTime.ElapsedMilliseconds);

            if (objectType == Native.ObjectTypes.Commit
                && !this.context.Repository.CommitAndRootTreeExists(objectSha, out var treeSha)
                && !string.IsNullOrEmpty(treeSha))
            {
                /* If a commit is downloaded, it wasn't prefetched.
                 * The trees for the commit may be needed soon depending on the context.
                 * e.g. git log (without a pathspec) doesn't need trees, but git checkout does.
                 *
                 * If any prefetch has been done there is probably a similar commit/tree in the graph,
                 * but in case there isn't (such as if the cache server repack maintenance job is failing)
                 * we should still try to avoid downloading an excessive number of loose trees for a commit.
                 *
                 * Save the tree/commit so if more trees are requested we can download all the trees for the commit in a batch.
                 */
                this.missingTreeTracker.AddMissingRootTree(treeSha: treeSha, commitSha: objectSha);
            }

            return response;
        }

        private bool ShouldDownloadCommitPack(string objectSha, out string commitSha)
        {
            if (!this.missingTreeTracker.TryGetCommits(objectSha, out string[] commitShas))
            {
                commitSha = null;
                return false;
            }

            /* This is a heuristic to prevent downloading multiple packs related to git history commands.
             * Closely related commits are likely to have similar trees, so we'll find fewer missing trees in them.
             * Conversely, if we know (from previously downloaded missing trees) that a commit has a lot of missing
             * trees left, we'll probably need to download many more trees for the commit so we should download the pack.
             */
            int missingTreeCount = this.missingTreeTracker.GetHighestMissingTreeCount(commitShas, out commitSha);

            return missingTreeCount > MissingTreeThresholdForDownloadingCommitPack;
        }

        private void UpdateTreesForDownloadedCommits(string objectSha)
        {
            /* If we are downloading missing trees, we probably are missing more trees for the commit.
             * Update our list of trees associated with the commit so we can use the # of missing trees
             * as a heuristic to decide whether to batch download all the trees for the commit the
             * next time a missing one is requested.
             */
            if (!this.missingTreeTracker.TryGetCommits(objectSha, out _))
            {
                return;
            }

            if (!this.context.Repository.TryGetObjectType(objectSha, out var objectType)
                || objectType != Native.ObjectTypes.Tree)
            {
                return;
            }

            if (this.context.Repository.TryGetMissingSubTrees(objectSha, out var missingSubTrees))
            {
                this.missingTreeTracker.AddMissingSubTrees(objectSha, missingSubTrees);
            }
        }

        private void DownloadedCommitPack(string commitSha)
        {
            this.missingTreeTracker.MarkCommitComplete(commitSha);
        }

        private void HandlePostFetchJobRequest(NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.RunPostFetchJob.Request request = new NamedPipeMessages.RunPostFetchJob.Request(message);

            this.tracer.RelatedInfo("Received post-fetch job request with body {0}", message.Body);

            NamedPipeMessages.RunPostFetchJob.Response response;
            if (this.currentState == MountState.Ready)
            {
                List<string> packIndexes = GVFSJsonOptions.Deserialize<List<string>>(message.Body);
                this.maintenanceScheduler.EnqueueOneTimeStep(new PostFetchStep(this.context, packIndexes));

                response = new NamedPipeMessages.RunPostFetchJob.Response(NamedPipeMessages.RunPostFetchJob.QueuedResult);
            }
            else
            {
                response = new NamedPipeMessages.RunPostFetchJob.Response(NamedPipeMessages.RunPostFetchJob.MountNotReadyResult);
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        private void HandlePrefetchCommitsRequest(NamedPipeServer.Connection connection)
        {
            this.tracer.RelatedInfo("Received prefetch commits request");

            if (this.currentState != MountState.Ready)
            {
                connection.TrySendResponse(
                    new NamedPipeMessages.Message(NamedPipeMessages.PrefetchCommits.MountNotReadyResult, null));
                return;
            }

            NamedPipeMessages.PrefetchCommits.Response response;
            try
            {
                // Use a callback to enqueue the post-fetch step directly on the
                // maintenance scheduler, avoiding a re-entrant named pipe call.
                PrefetchStep prefetchStep = new PrefetchStep(
                    this.context,
                    this.gitObjects,
                    requireCacheLock: false,
                    postFetchCallback: packIndexes =>
                    {
                        this.maintenanceScheduler.EnqueueOneTimeStep(new PostFetchStep(this.context, packIndexes));
                    });

                string error;
                bool success = prefetchStep.TryPrefetchCommitsAndTrees(out error);

                response = new NamedPipeMessages.PrefetchCommits.Response
                {
                    Success = success,
                    Error = error,
                };
            }
            catch (Exception e)
            {
                this.tracer.RelatedError("HandlePrefetchCommitsRequest: Exception: {0}", e.ToString());
                response = new NamedPipeMessages.PrefetchCommits.Response
                {
                    Success = false,
                    Error = e.Message,
                };
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        private void HandlePrefetchBlobsRequest(NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            this.tracer.RelatedInfo("Received prefetch blobs request");

            if (this.currentState != MountState.Ready)
            {
                connection.TrySendResponse(
                    new NamedPipeMessages.Message(NamedPipeMessages.PrefetchBlobs.MountNotReadyResult, null));
                return;
            }

            NamedPipeMessages.PrefetchBlobs.Request request = NamedPipeMessages.PrefetchBlobs.Request.FromMessage(message);

            // Validate inputs — do not trust IPC requests blindly
            if (request.Files == null || request.Folders == null)
            {
                connection.TrySendResponse(new NamedPipeMessages.PrefetchBlobs.Response
                {
                    Success = false,
                    Error = "Files and Folders must not be null",
                }.CreateMessage());
                return;
            }

            if (request.Files.Count == 0 && request.Folders.Count == 0)
            {
                connection.TrySendResponse(new NamedPipeMessages.PrefetchBlobs.Response
                {
                    Success = false,
                    Error = "Files and Folders must not both be empty",
                }.CreateMessage());
                return;
            }

            if (string.IsNullOrWhiteSpace(request.HeadCommitId))
            {
                connection.TrySendResponse(new NamedPipeMessages.PrefetchBlobs.Response
                {
                    Success = false,
                    Error = "HeadCommitId must be specified",
                }.CreateMessage());
                return;
            }

            NamedPipeMessages.PrefetchBlobs.Response response;
            try
            {
                // Create a fresh GitObjectsHttpRequestor using the mount's warm auth.
                // BlobPrefetcher constructs its own PrefetchGitObjects internally.
                using (GitObjectsHttpRequestor objectRequestor = new GitObjectsHttpRequestor(
                    this.tracer, this.enlistment, this.cacheServer, this.retryConfig))
                {
                    // Open LastBlobPrefetch.dat so BlobPrefetcher can update noop state
                    string lastPrefetchPath = Path.Combine(this.enlistment.DotGVFSRoot, "LastBlobPrefetch.dat");
                    FileBasedDictionary<string, string> lastPrefetchArgs;
                    string dictError;
                    if (!FileBasedDictionary<string, string>.TryCreate(
                            this.tracer, lastPrefetchPath, new PhysicalFileSystem(),
                            out lastPrefetchArgs, out dictError))
                    {
                        this.tracer.RelatedWarning("HandlePrefetchBlobsRequest: Unable to load last prefetch args: " + dictError);
                        lastPrefetchArgs = null;
                    }

                    // Cap thread counts to avoid starving virtualization callbacks
                    int maxThreads = Math.Max(1, Environment.ProcessorCount / 2);
                    int downloadThreads = Math.Min(maxThreads, 16);

                    BlobPrefetcher blobPrefetcher = new BlobPrefetcher(
                        this.tracer,
                        this.enlistment,
                        objectRequestor,
                        request.Files,
                        request.Folders,
                        prefetchCache: null,
                        maxCacheSize: 0,
                        chunkSize: 4000,
                        searchThreadCount: maxThreads,
                        downloadThreadCount: downloadThreads,
                        indexThreadCount: maxThreads);

                    int matchedBlobCount;
                    int downloadedBlobCount;
                    int hydratedFileCount;

                    blobPrefetcher.PrefetchWithStats(
                        request.HeadCommitId,
                        isBranch: false,
                        hydrateFilesAfterDownload: false,
                        matchedBlobCount: out matchedBlobCount,
                        downloadedBlobCount: out downloadedBlobCount,
                        hydratedFileCount: out hydratedFileCount);

                    response = new NamedPipeMessages.PrefetchBlobs.Response
                    {
                        Success = !blobPrefetcher.HasFailures,
                        Error = blobPrefetcher.HasFailures ? "Blob prefetch encountered failures" : null,
                        MatchedBlobCount = matchedBlobCount,
                        DownloadedBlobCount = downloadedBlobCount,
                    };
                }
            }
            catch (BlobPrefetcher.FetchException e)
            {
                this.tracer.RelatedError("HandlePrefetchBlobsRequest: FetchException: {0}", e.Message);
                response = new NamedPipeMessages.PrefetchBlobs.Response
                {
                    Success = false,
                    Error = e.Message,
                };
            }
            catch (Exception e)
            {
                this.tracer.RelatedError("HandlePrefetchBlobsRequest: Exception: {0}", e.ToString());
                response = new NamedPipeMessages.PrefetchBlobs.Response
                {
                    Success = false,
                    Error = e.Message,
                };
            }

            connection.TrySendResponse(response.CreateMessage());
        }

        private void HandleGetStatusRequest(NamedPipeServer.Connection connection)
        {
            MountState state = this.currentState;

            NamedPipeMessages.GetStatus.Response response = new NamedPipeMessages.GetStatus.Response();
            response.EnlistmentRoot = this.enlistment.WorkingDirectoryRoot;
            response.LocalCacheRoot = !string.IsNullOrWhiteSpace(this.enlistment.LocalCacheRoot) ? this.enlistment.LocalCacheRoot : this.enlistment.GitObjectsRoot;
            response.RepoUrl = this.enlistment.RepoUrl;
            response.CacheServer = this.cacheServer?.ToString() ?? string.Empty;
            response.LockStatus = this.context?.Repository?.GVFSLock != null ? this.context.Repository.GVFSLock.GetStatus() : "Unavailable";
            response.DiskLayoutVersion = $"{GVFSPlatform.Instance.DiskLayoutUpgrade.Version.CurrentMajorVersion}.{GVFSPlatform.Instance.DiskLayoutUpgrade.Version.CurrentMinorVersion}";

            switch (state)
            {
                case MountState.Mounting:
                    response.MountStatus = NamedPipeMessages.GetStatus.Mounting;
                    if (this.reportMountProgress)
                    {
                        response.MountProgress = this.mountProgressMessage;
                    }

                    break;

                case MountState.Ready:
                    response.MountStatus = NamedPipeMessages.GetStatus.Ready;
                    response.BackgroundOperationCount = this.fileSystemCallbacks.BackgroundOperationCount;
                    break;

                case MountState.Unmounting:
                    response.MountStatus = NamedPipeMessages.GetStatus.Unmounting;
                    break;

                case MountState.MountFailed:
                    response.MountStatus = NamedPipeMessages.GetStatus.MountFailed;
                    response.MountError = this.mountFailureReporter.FailureMessage;
                    break;

                default:
                    response.MountStatus = NamedPipeMessages.UnknownGVFSState;
                    break;
            }

            this.mountFailureReporter.TrySendStatus(
                () => connection.TrySendResponse(response.ToJson()),
                carriesMountFailure: state == MountState.MountFailed);
        }

        private void HandleUnmountRequest(NamedPipeServer.Connection connection)
        {
            switch (this.currentState)
            {
                case MountState.Mounting:
                    connection.TrySendResponse(NamedPipeMessages.Unmount.NotMounted);
                    break;

                // A failed mount is already ending the process. Tearing down here would race
                // that, and exit with Success instead of the reported failure.
                case MountState.MountFailed:
                    connection.TrySendResponse(NamedPipeMessages.Unmount.MountFailed);
                    break;

                case MountState.Ready:
                    this.currentState = MountState.Unmounting;

                    connection.TrySendResponse(NamedPipeMessages.Unmount.Acknowledged);
                    this.UnmountAndStopWorkingDirectoryCallbacks();
                    connection.TrySendResponse(NamedPipeMessages.Unmount.Completed);

                    this.unmountEvent.Set();
                    Environment.Exit((int)ReturnCode.Success);
                    break;

                case MountState.Unmounting:
                    connection.TrySendResponse(NamedPipeMessages.Unmount.AlreadyUnmounting);
                    break;

                default:
                    connection.TrySendResponse(NamedPipeMessages.UnknownGVFSState);
                    break;
            }
        }

        private void MountAndStartWorkingDirectoryCallbacks(CacheServerInfo cache, bool alreadyInitialized = false)
        {
            string error;

            GitObjectsHttpRequestor objectRequestor = new GitObjectsHttpRequestor(this.context.Tracer, this.context.Enlistment, cache, this.retryConfig);
            this.gitObjects = new GVFSGitObjects(this.context, objectRequestor);
            FileSystemVirtualizer virtualizer = this.CreateOrReportAndExit(() => GVFSPlatformLoader.CreateFileSystemVirtualizer(this.context, this.gitObjects), "Failed to create src folder virtualizer");

            GitStatusCache gitStatusCache = (!this.context.Unattended && GVFSPlatform.Instance.IsGitStatusCacheSupported()) ? new GitStatusCache(this.context, this.gitStatusCacheConfig) : null;
            if (gitStatusCache != null)
            {
                this.tracer.RelatedInfo("Git status cache enabled. Backoff time: {0}ms", this.gitStatusCacheConfig.BackoffTime.TotalMilliseconds);
            }
            else
            {
                this.tracer.RelatedInfo("Git status cache is not enabled");
                this.DeleteStatusCacheFileOrExit();
            }

            this.gvfsDatabase = this.CreateOrReportAndExit(() => new GVFSDatabase(this.context.FileSystem, this.context.Enlistment.DotGVFSRoot, new SqliteDatabase()), "Failed to create database connection");
            this.fileSystemCallbacks = this.CreateOrReportAndExit(
                () =>
                {
                    return new FileSystemCallbacks(
                        this.context,
                        this.gitObjects,
                        RepoMetadata.Instance,
                        blobSizes: null,
                        gitIndexProjection: null,
                        backgroundFileSystemTaskRunner: null,
                        fileSystemVirtualizer: virtualizer,
                        placeholderDatabase: new PlaceholderTable(this.gvfsDatabase),
                        sparseCollection: new SparseTable(this.gvfsDatabase),
                        gitStatusCache: gitStatusCache);
                }, "Failed to create src folder callback listener");
            this.maintenanceScheduler = this.CreateOrReportAndExit(() => new GitMaintenanceScheduler(this.context, this.gitObjects), "Failed to start maintenance scheduler");

            if (!alreadyInitialized)
            {
                int majorVersion;
                int minorVersion;
                if (!RepoMetadata.Instance.TryGetOnDiskLayoutVersion(out majorVersion, out minorVersion, out error))
                {
                    this.FailMountAndExit("Error: {0}", error);
                }

                if (majorVersion != GVFSPlatform.Instance.DiskLayoutUpgrade.Version.CurrentMajorVersion)
                {
                    this.FailMountAndExit(
                        "Error: On disk version ({0}) does not match current version ({1})",
                        majorVersion,
                        GVFSPlatform.Instance.DiskLayoutUpgrade.Version.CurrentMajorVersion);
                }
            }

            try
            {
                // Only the first projection of the mount process can use the seed. A callback
                // restart for a folder dehydrate parses the index as before.
                this.fileSystemCallbacks.GitIndexProjection.OfferSeed(Interlocked.Exchange(ref this.projectionSeed, null));

                if (!this.fileSystemCallbacks.TryStart(out error))
                {
                    this.FailMountAndExit("Error: {0}. \r\nPlease confirm that gvfs clone completed without error.", error);
                }
            }
            catch (SparseIndexNotSupportedException e)
            {
                // The message tells the user how to recover. GitIndexProjection already logged the stack trace.
                this.FailMountAndExit("Error: {0}", e.Message);
            }
            catch (SparseIndexExpansionException e)
            {
                // The message tells the user what to do next. GitIndexProjection already logged the stack trace.
                this.FailMountAndExit("Error: {0}", e.Message);
            }
            catch (Exception e)
            {
                this.FailMountAndExit("Failed to initialize src folder callbacks. {0}", e.ToString());
            }

            this.coneManager = this.CreateConeManagerIfEnabled(refuseMismatch: !alreadyInitialized);
            if (this.coneManager != null)
            {
                this.fileSystemCallbacks.SetWorkingDirectoryChangeObserver(this.coneManager);
                this.coneManager.Start();

                this.coneRequestFaults = ConeRequestFaultInjection.FromEnvironment(Environment.GetEnvironmentVariable);
                if (this.coneRequestFaults != null)
                {
                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("Area", "Mount");
                    metadata.Add("FaultFile", this.coneRequestFaults.FaultFilePath);
                    metadata.Add(TracingConstants.MessageKey.WarningMessage, $"{ConeRequestFaultInjection.FaultFileEnvironmentVariable} is set. This is for tests only: the fault file can make the mount refuse cone requests.");
                    this.tracer.RelatedEvent(EventLevel.Warning, "ConeRequestFaultInjection", metadata);
                }
            }
            else
            {
                // A pending file from an earlier mount with the feature on would make every hook
                // send a request that this mount does not apply.
                this.DeleteConeChangePendingFile();
            }

            this.heartbeat = new HeartbeatThread(this.tracer, this.fileSystemCallbacks);
            this.heartbeat.Start();

            // One monitor for the life of the mount: a callback restart (for a folder dehydrate)
            // keeps it, so that two monitors never write and delete the same mismatch file.
            this.sparseIndexStateMonitor = this.sparseIndexStateMonitor ?? this.CreateSparseIndexStateMonitor();
        }

        private void DeleteConeChangePendingFile()
        {
            string pendingFilePath = MountConeManagerEnvironment.GetPendingFilePath(this.enlistment);
            if (!this.context.FileSystem.TryDeleteFile(pendingFilePath, out Exception error) && error != null)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Area", "Mount");
                metadata.Add("Exception", error.ToString());
                this.tracer.RelatedWarning(metadata, nameof(this.DeleteConeChangePendingFile) + " failed");
            }
        }

        /// <param name="refuseMismatch">
        /// True when the mount starts. Then a change of the state file or the Git settings since
        /// the start check fails the mount. When the mount restarts its callbacks (for example for
        /// a folder dehydrate), the state monitor reports such a change instead.
        /// </param>
        private AutoSparseIndexConeManager CreateConeManagerIfEnabled(bool refuseMismatch)
        {
            // The projection read the state file again when it was created. It must agree with the
            // mode that the start check accepted, or the mount and the hooks would disagree.
            bool projectionExpands = this.fileSystemCallbacks.GitIndexProjection.IsSparseIndexSupportEnabled;
            if (refuseMismatch && projectionExpands != (this.sparseIndexMode == SparseIndexMode.On))
            {
                string recordPath = SparseIndexState.GetRecordPath(this.enlistment.PrimaryDotGVFSRoot);
                SparseIndexMode projectionMode = projectionExpands ? SparseIndexMode.On : SparseIndexMode.Off;
                this.FailMountAndExit("{0}", "Error: " + string.Join(Environment.NewLine, SparseIndexState.GetRecordChangedLines(this.sparseIndexMode, projectionMode, recordPath)));
            }

            if (!projectionExpands)
            {
                return null;
            }

            // Without these settings, "git sparse-checkout reapply" fails or writes a full index.
            // The start check accepted them, but the config can change in the meantime.
            string[] mismatch = refuseMismatch
                ? SparseIndexState.GetMismatch(this.sparseIndexMode, this.ReadSparseIndexRequest(), SparseIndexState.GetRecordPath(this.enlistment.PrimaryDotGVFSRoot))
                : null;
            if (mismatch != null)
            {
                this.FailMountAndExit("{0}", "Error: " + string.Join(Environment.NewLine, mismatch) + Environment.NewLine + "Then run 'gvfs mount'.");
            }

            // A Git without the feature runs "git sparse-checkout reapply" but leaves a full index
            // full, so the cone change would not make the index smaller.
            GitProcess.Result buildOptions = new GitProcess(this.enlistment).VersionBuildOptions();
            if (!AutoSparseIndexConeManager.GitSupportsSparseIndex(buildOptions))
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Area", "Mount");
                metadata.Add("GitBinPath", this.enlistment.GitBinPath);
                metadata.Add("ExitCode", buildOptions.ExitCode);
                metadata.Add(
                    TracingConstants.MessageKey.WarningMessage,
                    $"The sparse index is on, but 'git version --build-options' does not show '{AutoSparseIndexConeManager.SparseIndexFeature}'. The mount does not change the sparse-checkout cone.");
                this.tracer.RelatedEvent(EventLevel.Warning, nameof(this.CreateConeManagerIfEnabled), metadata, Keywords.Telemetry);
                return null;
            }

            string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(this.enlistment);
            bool ignoreCase = this.context.Repository.GetConfigBoolOrDefault(GitConfigSetting.CoreIgnoreCaseName, defaultValue: false);
            return new AutoSparseIndexConeManager(
                this.tracer,
                this.context.FileSystem,
                sparseCheckoutPath,
                ignoreCase,
                new MountConeManagerEnvironment(this.context, this.fileSystemCallbacks, sparseCheckoutPath, () => Volatile.Read(ref this.folderDehydrateCount) > 0));
        }

        /// <summary>
        /// Fail the mount when the enlistment uses the automatic sparse index and the Git that the
        /// mount runs does not support it (see <see cref="SparseIndexGitSupportGuard"/>), or when
        /// the Git config does not agree with the sparse-index state file (see
        /// <see cref="SparseIndexState"/>). Keep the mode of the state file for the mount.
        /// </summary>
        private void CheckSparseIndexStateOrExit()
        {
            string recordPath = SparseIndexState.GetRecordPath(this.enlistment.PrimaryDotGVFSRoot);
            SparseIndexMode record = SparseIndexState.ReadRecordFile(this.enlistment.PrimaryDotGVFSRoot);
            SparseIndexRequest request = this.ReadSparseIndexRequest();
            string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(this.enlistment);
            string coneFileStart = this.ReadConeFileStart(sparseCheckoutPath);

            // First the Git check: its error names 'gvfs sparse-index --disable', which works with
            // any Git. The enable that the mismatch error can name needs a Git with the feature.
            SparseIndexGitSupportGuard.Triggers triggers = SparseIndexGitSupportGuard.GetTriggers(request.AutoSparseIndex == true, coneFileStart, record);
            if (triggers != SparseIndexGitSupportGuard.Triggers.None)
            {
                GitProcess.Result buildOptions = new GitProcess(this.enlistment).VersionBuildOptions();
                if (!AutoSparseIndexConeManager.GitSupportsSparseIndex(buildOptions))
                {
                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("Area", "Mount");
                    metadata.Add("Triggers", triggers.ToString());
                    metadata.Add("GitBinPath", this.enlistment.GitBinPath);
                    metadata.Add("GitVersion", this.enlistment.GitVersion);
                    metadata.Add("BuildOptionsExitCode", buildOptions.ExitCode);
                    this.tracer.RelatedEvent(EventLevel.Warning, "SparseIndexGitNotSupported", metadata, Keywords.Telemetry);

                    this.FailMountAndExit(
                        "{0}",
                        SparseIndexGitSupportGuard.GetRefusalMessage(triggers, this.enlistment.GitBinPath, this.enlistment.GitVersion, sparseCheckoutPath));
                }
            }

            string[] mismatch = SparseIndexState.GetMismatch(record, request, recordPath);
            if (mismatch != null)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Area", "Mount");
                metadata.Add("Record", record.ToString());
                metadata.Add(TracingConstants.MessageKey.WarningMessage, string.Join(" ", mismatch));
                this.tracer.RelatedEvent(EventLevel.Warning, "SparseIndexSettingsMismatch", metadata, Keywords.Telemetry);

                this.FailMountAndExit("{0}", "Error: " + string.Join(Environment.NewLine, mismatch) + Environment.NewLine + "Then run 'gvfs mount'.");
            }

            // A mismatch file of an earlier mount would make the hooks stop commands.
            string mismatchPath = SparseIndexState.GetMismatchPath(this.enlistment.DotGVFSRoot);
            if (!new PhysicalFileSystem().TryDeleteFile(mismatchPath, out Exception deleteError) && deleteError != null)
            {
                this.FailMountAndExit("Failed to delete {0}: {1}", mismatchPath, deleteError.Message);
            }

            this.sparseIndexMode = record;
        }

        /// <summary>
        /// Read the sparse-index settings from the Git config. A new libgit2 repository reads the
        /// config file again, also when it changed after an earlier read. When the environment
        /// changes the Git config, which libgit2 does not see, Git reads the settings.
        /// </summary>
        private SparseIndexRequest ReadSparseIndexRequest()
        {
            if (LibGit2Repo.EnvironmentChangesGitConfig())
            {
                GitProcess git = this.enlistment.CreateGitProcess(this.tracer);
                return SparseIndexRequest.Read(key =>
                {
                    if (!git.TryGetBoolFromConfig(key, out bool? value, out string error))
                    {
                        throw new InvalidDataException(error);
                    }

                    return value;
                });
            }

            try
            {
                using (LibGit2Repo repo = new LibGit2Repo(this.tracer, this.enlistment.WorkingDirectoryBackingRoot))
                {
                    return SparseIndexRequest.Read(repo.GetConfigBool);
                }
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Area", "Mount");
                metadata.Add("Exception", e.ToString());
                this.tracer.RelatedWarning(metadata, "Cannot open the repository to read the sparse-index settings");
                return SparseIndexRequest.Unreadable(e.Message);
            }
        }

        /// <summary>
        /// Return a value that changes when the local Git config file, the config.worktree file,
        /// or the sparse-index state file changes: their last write times and lengths. A file that
        /// does not exist has an empty stamp.
        /// </summary>
        private string ReadSparseIndexStamp()
        {
            return string.Join(
                "|",
                GetFileStamp(Path.Combine(this.enlistment.DotGitRoot, "config")),
                GetFileStamp(this.enlistment.WorktreeConfigPath),
                GetFileStamp(SparseIndexState.GetRecordPath(this.enlistment.PrimaryDotGVFSRoot)));
        }

        private static string GetFileStamp(string path)
        {
            FileInfo file = new FileInfo(path);
            if (!file.Exists)
            {
                // A directory at the path is not a missing file: the state file then cannot be read.
                return Directory.Exists(path) ? "directory" : string.Empty;
            }

            return file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + ":" + file.Length.ToString(CultureInfo.InvariantCulture);
        }

        private SparseIndexStateMonitor CreateSparseIndexStateMonitor()
        {
            string mismatchPath = SparseIndexState.GetMismatchPath(this.enlistment.DotGVFSRoot);
            PhysicalFileSystem fileSystem = new PhysicalFileSystem();
            return new SparseIndexStateMonitor(
                this.tracer,
                this.sparseIndexMode,
                SparseIndexState.GetRecordPath(this.enlistment.PrimaryDotGVFSRoot),
                this.ReadSparseIndexStamp,
                this.ReadSparseIndexRequest,
                () => SparseIndexState.ReadRecordFile(this.enlistment.PrimaryDotGVFSRoot),
                lines =>
                {
                    if (!fileSystem.TryWriteTempFileAndRename(mismatchPath, string.Join(Environment.NewLine, lines) + Environment.NewLine, out Exception error))
                    {
                        throw error ?? new IOException("Cannot write " + mismatchPath);
                    }
                },
                () =>
                {
                    if (!fileSystem.TryDeleteFile(mismatchPath, out Exception error) && error != null)
                    {
                        throw error;
                    }
                });
        }

        /// <summary>
        /// Read the start of the sparse-checkout file, or return null when it does not exist.
        /// A file that cannot be read fails the mount: it could be a cone file.
        /// </summary>
        private string ReadConeFileStart(string sparseCheckoutPath)
        {
            try
            {
                using (FileStream stream = new FileStream(sparseCheckoutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] buffer = new byte[SparseIndexGitSupportGuard.ConeHeaderReadLength];
                    int length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                    return ConeCoverage.DecodeConeFile(buffer.AsSpan(0, length).ToArray());
                }
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                this.FailMountAndExit("Failed to read the sparse-checkout file {0}: {1}", sparseCheckoutPath, e.Message);
                return null;
            }
        }

        private void ValidateGitVersion()
        {
            GitVersion gitVersion = null;
            if (string.IsNullOrEmpty(this.enlistment.GitBinPath) || !GitProcess.TryGetVersion(this.enlistment.GitBinPath, out gitVersion, out string _))
            {
                this.FailMountAndExit("Error: Unable to retrieve the Git version");
            }

            this.enlistment.SetGitVersion(gitVersion.ToString());

            if (gitVersion.Platform != GVFSConstants.SupportedGitVersion.Platform)
            {
                this.FailMountAndExit("Error: Invalid version of Git {0}. Must use vfs version.", gitVersion);
            }

            if (gitVersion.IsLessThan(GVFSConstants.SupportedGitVersion))
            {
                this.FailMountAndExit(
                    "Error: Installed Git version {0} is less than the minimum supported version of {1}.",
                    gitVersion,
                    GVFSConstants.SupportedGitVersion);
            }
            else if (gitVersion.Revision != GVFSConstants.SupportedGitVersion.Revision)
            {
                this.FailMountAndExit(
                    "Error: Installed Git version {0} has revision number {1} instead of {2}."
                    + " This Git version is too new, so either downgrade Git or upgrade VFS for Git."
                    + " The minimum supported version of Git is {3}.",
                    gitVersion,
                    gitVersion.Revision,
                    GVFSConstants.SupportedGitVersion.Revision,
                    GVFSConstants.SupportedGitVersion);
            }
        }

        private void ValidateHooksVersion()
        {
            string hooksVersion;
            string error;
            if (!GVFSPlatform.Instance.TryGetGVFSHooksVersion(out hooksVersion, out error))
            {
                this.FailMountAndExit(error);
            }

            string gvfsVersion = ProcessHelper.GetCurrentProcessVersion();
            if (hooksVersion != gvfsVersion)
            {
                this.FailMountAndExit("GVFS.Hooks version ({0}) does not match GVFS version ({1}).", hooksVersion, gvfsVersion);
            }

            this.enlistment.SetGVFSHooksVersion(hooksVersion);
        }

        private void ValidateFileSystemSupportsRequiredFeatures()
        {
            try
            {
                string warning;
                string error;
                if (!GVFSPlatform.Instance.KernelDriver.IsSupported(this.enlistment.WorkingDirectoryRoot, out warning, out error))
                {
                    this.FailMountAndExit("Error: {0}", error);
                }
            }
            catch (Exception e)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Exception", e.ToString());
                this.tracer.RelatedError(metadata, "Failed to determine if file system supports features required by GVFS");
                this.FailMountAndExit("Error: Failed to determine if file system supports features required by GVFS.");
            }
        }

        private ServerGVFSConfig QueryAndValidateGVFSConfig()
        {
            ServerGVFSConfig serverGVFSConfig = null;
            string errorMessage = null;

            using (ConfigHttpRequestor configRequestor = new ConfigHttpRequestor(this.tracer, this.enlistment, this.retryConfig))
            {
                const bool LogErrors = true;
                if (!configRequestor.TryQueryGVFSConfig(LogErrors, out serverGVFSConfig, out _, out errorMessage))
                {
                    // If we have a valid cache server, continue without config (matches verb fallback behavior)
                    if (this.cacheServer != null && !string.IsNullOrWhiteSpace(this.cacheServer.Url))
                    {
                        this.tracer.RelatedWarning("Unable to query /gvfs/config: " + errorMessage);
                        serverGVFSConfig = null;
                    }
                    else
                    {
                        this.FailMountAndExit("Unable to query /gvfs/config" + Environment.NewLine + errorMessage);
                    }
                }
            }

            this.ValidateGVFSVersion(serverGVFSConfig);

            return serverGVFSConfig;
        }

        private void ValidateGVFSVersion(ServerGVFSConfig config, bool failOnError = true)
        {
            using (ITracer activity = this.tracer.StartActivity("ValidateGVFSVersion", EventLevel.Informational))
            {
                if (ProcessHelper.IsDevelopmentVersion())
                {
                    return;
                }

                string recordedVersion = ProcessHelper.GetCurrentProcessVersion();
                int plus = recordedVersion.IndexOf('+');
                Version currentVersion = new Version(plus < 0 ? recordedVersion : recordedVersion.Substring(0, plus));
                IEnumerable<ServerGVFSConfig.VersionRange> allowedGvfsClientVersions =
                    config != null
                    ? config.AllowedGVFSClientVersions
                    : null;

                if (allowedGvfsClientVersions == null || !allowedGvfsClientVersions.Any())
                {
                    string warningMessage = "WARNING: Unable to validate your GVFS version" + Environment.NewLine;
                    if (config == null)
                    {
                        warningMessage += "Could not query valid GVFS versions from: " + Uri.EscapeDataString(this.enlistment.RepoUrl);
                    }
                    else
                    {
                        warningMessage += "Server not configured to provide supported GVFS versions";
                    }

                    this.tracer.RelatedWarning(warningMessage);
                    return;
                }

                foreach (ServerGVFSConfig.VersionRange versionRange in config.AllowedGVFSClientVersions)
                {
                    if (currentVersion >= versionRange.Min &&
                        (versionRange.Max == null || currentVersion <= versionRange.Max))
                    {
                        activity.RelatedEvent(
                            EventLevel.Informational,
                            "GVFSVersionValidated",
                            new EventMetadata
                            {
                                { "SupportedVersionRange", versionRange },
                            });

                        this.enlistment.SetGVFSVersion(currentVersion.ToString());
                        return;
                    }
                }

                activity.RelatedError("GVFS version {0} is not supported", currentVersion);
                if (failOnError)
                {
                    this.FailMountAndExit("ERROR: Your GVFS version is no longer supported. Install the latest and try again.");
                }
            }
        }

        private void EnsureLocalCacheIsHealthy(ServerGVFSConfig serverGVFSConfig)
        {
            if (!Directory.Exists(this.enlistment.LocalCacheRoot))
            {
                try
                {
                    this.tracer.RelatedInfo($"{nameof(this.EnsureLocalCacheIsHealthy)}: Local cache root: {this.enlistment.LocalCacheRoot} missing, recreating it");
                    Directory.CreateDirectory(this.enlistment.LocalCacheRoot);
                }
                catch (Exception e)
                {
                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("Exception", e.ToString());
                    metadata.Add("enlistment.LocalCacheRoot", this.enlistment.LocalCacheRoot);
                    this.tracer.RelatedError(metadata, $"{nameof(this.EnsureLocalCacheIsHealthy)}: Exception while trying to create local cache root");
                    this.FailMountAndExit("Failed to create local cache: " + this.enlistment.LocalCacheRoot);
                }
            }

            PhysicalFileSystem fileSystem = new PhysicalFileSystem();
            if (Directory.Exists(this.enlistment.GitObjectsRoot))
            {
                bool gitObjectsRootInAlternates = false;
                string alternatesFilePath = Path.Combine(this.enlistment.DotGitRoot, GVFSConstants.DotGit.Objects.Info.AlternatesRelativePath);
                if (File.Exists(alternatesFilePath))
                {
                    try
                    {
                        using (Stream stream = fileSystem.OpenFileStream(
                            alternatesFilePath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite,
                            callFlushFileBuffers: false))
                        {
                            using (StreamReader reader = new StreamReader(stream))
                            {
                                while (!reader.EndOfStream)
                                {
                                    string alternatesLine = reader.ReadLine();
                                    if (string.Equals(alternatesLine, this.enlistment.GitObjectsRoot, GVFSPlatform.Instance.Constants.PathComparison))
                                    {
                                        gitObjectsRootInAlternates = true;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        EventMetadata exceptionMetadata = new EventMetadata();
                        exceptionMetadata.Add("Exception", e.ToString());
                        this.tracer.RelatedError(exceptionMetadata, $"{nameof(this.EnsureLocalCacheIsHealthy)}: Exception while trying to validate alternates file");
                        this.FailMountAndExit($"Failed to validate that alternates file includes git objects root: {e.Message}");
                    }
                }
                else
                {
                    this.tracer.RelatedInfo($"{nameof(this.EnsureLocalCacheIsHealthy)}: Alternates file not found");
                }

                if (!gitObjectsRootInAlternates)
                {
                    this.tracer.RelatedInfo($"{nameof(this.EnsureLocalCacheIsHealthy)}: GitObjectsRoot ({this.enlistment.GitObjectsRoot}) missing from alternates files, recreating alternates");
                    string error;
                    if (!this.TryCreateAlternatesFile(fileSystem, out error))
                    {
                        this.FailMountAndExit($"Failed to update alternates file to include git objects root: {error}");
                    }
                }
            }
            else
            {
                this.tracer.RelatedInfo($"{nameof(this.EnsureLocalCacheIsHealthy)}: GitObjectsRoot ({this.enlistment.GitObjectsRoot}) missing, determining new root");

                if (serverGVFSConfig == null)
                {
                    using (ConfigHttpRequestor configRequestor = new ConfigHttpRequestor(this.tracer, this.enlistment, this.retryConfig))
                    {
                        string configError;
                        if (!configRequestor.TryQueryGVFSConfig(true, out serverGVFSConfig, out _, out configError))
                        {
                            this.FailMountAndExit("Unable to query /gvfs/config" + Environment.NewLine + configError);
                        }
                    }
                }

                string localCacheKey;
                string error;
                LocalCacheResolver localCacheResolver = new LocalCacheResolver(this.enlistment);
                if (!localCacheResolver.TryGetLocalCacheKeyFromLocalConfigOrRemoteCacheServers(
                    this.tracer,
                    serverGVFSConfig,
                    this.cacheServer,
                    this.enlistment.LocalCacheRoot,
                    localCacheKey: out localCacheKey,
                    errorMessage: out error))
                {
                    this.FailMountAndExit($"Previous git objects root ({this.enlistment.GitObjectsRoot}) not found, and failed to determine new local cache key: {error}");
                }

                EventMetadata keyMetadata = new EventMetadata();
                keyMetadata.Add("localCacheRoot", this.enlistment.LocalCacheRoot);
                keyMetadata.Add("localCacheKey", localCacheKey);
                keyMetadata.Add(TracingConstants.MessageKey.InfoMessage, "Initializing and persisting updated paths");
                this.tracer.RelatedEvent(EventLevel.Informational, "EnsureLocalCacheIsHealthy_InitializePathsFromKey", keyMetadata);
                this.enlistment.InitializeCachePathsFromKey(this.enlistment.LocalCacheRoot, localCacheKey);

                this.tracer.RelatedInfo($"{nameof(this.EnsureLocalCacheIsHealthy)}: Creating GitObjectsRoot ({this.enlistment.GitObjectsRoot}), GitPackRoot ({this.enlistment.GitPackRoot}), and BlobSizesRoot ({this.enlistment.BlobSizesRoot})");
                try
                {
                    Directory.CreateDirectory(this.enlistment.GitObjectsRoot);
                    Directory.CreateDirectory(this.enlistment.GitPackRoot);
                }
                catch (Exception e)
                {
                    EventMetadata exceptionMetadata = new EventMetadata();
                    exceptionMetadata.Add("Exception", e.ToString());
                    exceptionMetadata.Add("enlistment.GitObjectsRoot", this.enlistment.GitObjectsRoot);
                    exceptionMetadata.Add("enlistment.GitPackRoot", this.enlistment.GitPackRoot);
                    this.tracer.RelatedError(exceptionMetadata, $"{nameof(this.EnsureLocalCacheIsHealthy)}: Exception while trying to create objects and pack folders");
                    this.FailMountAndExit("Failed to create objects and pack folders");
                }

                this.tracer.RelatedInfo($"{nameof(this.EnsureLocalCacheIsHealthy)}: Creating new alternates file");
                if (!this.TryCreateAlternatesFile(fileSystem, out error))
                {
                    this.FailMountAndExit($"Failed to update alternates file with new objects path: {error}");
                }

                this.tracer.RelatedInfo($"{nameof(this.EnsureLocalCacheIsHealthy)}: Saving git objects root ({this.enlistment.GitObjectsRoot}) in repo metadata");
                RepoMetadata.Instance.SetGitObjectsRoot(this.enlistment.GitObjectsRoot);

                this.tracer.RelatedInfo($"{nameof(this.EnsureLocalCacheIsHealthy)}: Saving blob sizes root ({this.enlistment.BlobSizesRoot}) in repo metadata");
                RepoMetadata.Instance.SetBlobSizesRoot(this.enlistment.BlobSizesRoot);
            }

            if (!Directory.Exists(this.enlistment.BlobSizesRoot))
            {
                this.tracer.RelatedInfo($"{nameof(this.EnsureLocalCacheIsHealthy)}: BlobSizesRoot ({this.enlistment.BlobSizesRoot}) not found, re-creating");
                try
                {
                    Directory.CreateDirectory(this.enlistment.BlobSizesRoot);
                }
                catch (Exception e)
                {
                    EventMetadata exceptionMetadata = new EventMetadata();
                    exceptionMetadata.Add("Exception", e.ToString());
                    exceptionMetadata.Add("enlistment.BlobSizesRoot", this.enlistment.BlobSizesRoot);
                    this.tracer.RelatedError(exceptionMetadata, $"{nameof(this.EnsureLocalCacheIsHealthy)}: Exception while trying to create blob sizes folder");
                    this.FailMountAndExit("Failed to create blob sizes folder");
                }
            }
        }

        private bool TryCreateAlternatesFile(PhysicalFileSystem fileSystem, out string errorMessage)
        {
            try
            {
                string alternatesFilePath = Path.Combine(this.enlistment.DotGitRoot, GVFSConstants.DotGit.Objects.Info.AlternatesRelativePath);
                string tempFilePath= alternatesFilePath + ".tmp";
                fileSystem.WriteAllText(tempFilePath, this.enlistment.GitObjectsRoot);
                fileSystem.MoveAndOverwriteFile(tempFilePath, alternatesFilePath);
            }
            catch (SecurityException e) { errorMessage = e.Message; return false; }
            catch (IOException e) { errorMessage = e.Message; return false; }

            errorMessage = null;
            return true;
        }

        private void LogEnlistmentInfoAndSetConfigValues()
        {
            EventMetadata metadata = new EventMetadata();
            metadata.Add(nameof(RepoMetadata.Instance.EnlistmentId), RepoMetadata.Instance.EnlistmentId);
            if (this.enlistment.IsWorktree)
            {
                metadata.Add("PrimaryEnlistmentId", this.primaryEnlistmentId);
            }

            metadata.Add("mountId", this.mountId);
            metadata.Add("Enlistment", this.enlistment);
            metadata.Add("PhysicalDiskInfo", GVFSPlatform.Instance.GetPhysicalDiskInfo(this.enlistment.WorkingDirectoryRoot, sizeStatsOnly: false));
            this.tracer.RelatedEvent(EventLevel.Informational, "EnlistmentInfo", metadata, Keywords.Telemetry);

            GitProcess git = this.enlistment.CreateGitProcess(this.tracer);
            GitProcess.Result configResult;
            if (this.enlistment.IsWorktree)
            {
                // See RequiredGitConfig.TrySetRequiredSettings for why a worktree does not write to the shared config.
                configResult = git.SetInFileConfig(this.enlistment.WorktreeConfigPath, GVFSConstants.GitConfig.MountId, this.mountId, replaceAll: true);
                if (configResult.ExitCodeIsFailure)
                {
                    this.tracer.RelatedWarning(
                        new EventMetadata { { "Error", configResult.Errors } },
                        "Could not update worktree config with mount id",
                        Keywords.Telemetry);
                }

                this.RestoreSharedEnlistmentIdOfPrimary(git);
                return;
            }

            configResult = git.SetInLocalConfig(GVFSConstants.GitConfig.EnlistmentId, RepoMetadata.Instance.EnlistmentId, replaceAll: true);
            if (configResult.ExitCodeIsFailure)
            {
                string error = "Could not update config with enlistment id, error: " + configResult.Errors;
                this.tracer.RelatedWarning(error);
            }

            configResult = git.SetInLocalConfig(GVFSConstants.GitConfig.MountId, this.mountId, replaceAll: true);
            if (configResult.ExitCodeIsFailure)
            {
                string error = "Could not update config with mount id, error: " + configResult.Errors;
                this.tracer.RelatedWarning(error);
            }
        }

        /// <summary>
        /// Keeps the shared enlistment ID equal to the enlistment ID of the primary.
        /// A worktree mount writes it only when the shared value differs.
        /// </summary>
        private void RestoreSharedEnlistmentIdOfPrimary(GitProcess git)
        {
            if (string.IsNullOrWhiteSpace(this.primaryEnlistmentId))
            {
                return;
            }

            GitProcess.ConfigResult sharedResult = git.GetFromLocalConfig(GVFSConstants.GitConfig.EnlistmentId);
            if (!sharedResult.TryParseAsString(out string sharedEnlistmentId, out string readError))
            {
                this.tracer.RelatedWarning(
                    new EventMetadata { { "Error", readError } },
                    "Could not read the shared enlistment ID",
                    Keywords.Telemetry);
                return;
            }

            if (string.Equals(sharedEnlistmentId?.Trim(), this.primaryEnlistmentId, StringComparison.Ordinal))
            {
                return;
            }

            GitProcess.Result configResult = git.SetInLocalConfig(GVFSConstants.GitConfig.EnlistmentId, this.primaryEnlistmentId, replaceAll: true);
            if (configResult.ExitCodeIsFailure)
            {
                this.tracer.RelatedWarning(
                    new EventMetadata { { "Error", configResult.Errors } },
                    "Could not restore the shared enlistment ID of the primary",
                    Keywords.Telemetry);
            }
        }

        private void UnmountAndStopWorkingDirectoryCallbacks(bool willRemountInSameProcess = false)
        {
            if (this.maintenanceScheduler != null)
            {
                this.maintenanceScheduler.Dispose();
                this.maintenanceScheduler = null;
            }

            if (this.heartbeat != null)
            {
                this.heartbeat.Stop();
                this.heartbeat = null;
            }

            if (this.coneManager != null)
            {
                this.fileSystemCallbacks?.SetWorkingDirectoryChangeObserver(null);
                this.coneManager.Stop();
                this.coneManager = null;
            }

            this.coneRequestFaults = null;

            if (this.fileSystemCallbacks != null)
            {
                this.fileSystemCallbacks.Stop();
                this.fileSystemCallbacks.Dispose();
                this.fileSystemCallbacks = null;
            }

            this.gvfsDatabase?.Dispose();
            this.gvfsDatabase = null;

            if (!willRemountInSameProcess)
            {
                this.context?.Dispose();
                this.context = null;
            }
        }
    }
}