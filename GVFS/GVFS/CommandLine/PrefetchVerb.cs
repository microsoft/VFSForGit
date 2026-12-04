using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Maintenance;
using GVFS.Common.NamedPipes;
using GVFS.Common.Prefetch;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.CommandLine
{
    public class PrefetchVerb : GVFSVerb.ForExistingEnlistment
    {
        private const string PrefetchVerbName = "prefetch";

        private const int LockWaitTimeMs = 100;
        private const int WaitingOnLockLogThreshold = 50;
        private const int IoFailureRetryDelayMS = 50;
        private const string PrefetchCommitsAndTreesLock = "prefetch-commits-trees.lock";

        private const int ChunkSize = 4000;
        private static readonly int SearchThreadCount = Environment.ProcessorCount;
        private static readonly int DownloadThreadCount = Environment.ProcessorCount;
        private static readonly int IndexThreadCount = Environment.ProcessorCount;

        public string Files { get; set; }

        public string Folders { get; set; }

        public string FoldersListFile { get; set; }

        public bool FilesFromStdIn { get; set; }

        public bool FoldersFromStdIn { get; set; }

        public string FilesListFile { get; set; }

        public string Objects { get; set; }

        public string ObjectsListFile { get; set; }

        public bool ObjectsFromStdIn { get; set; }

        public int? CommitDepth { get; set; }

        public bool HydrateFiles { get; set; }

        public bool Commits { get; set; }

        public bool Verbose { get; set; }

        public bool FromClone { get; set; }

        public static System.CommandLine.Command CreateCommand()
        {
            System.CommandLine.Command cmd = new System.CommandLine.Command("prefetch", "Prefetch commit packs, file contents, or specified objects");

            System.CommandLine.Argument<string> enlistmentArg = GVFSVerb.CreateEnlistmentPathArgument();
            cmd.Add(enlistmentArg);

            System.CommandLine.Option<string> filesOption = new System.CommandLine.Option<string>("--files")
            {
                Description = "A semicolon-delimited list of files to fetch. Simple prefix wildcards, e.g. *.txt, are supported.",
                DefaultValueFactory = (_) => "",
            };
            cmd.Add(filesOption);

            System.CommandLine.Option<string> foldersOption = new System.CommandLine.Option<string>("--folders")
            {
                Description = "A semicolon-delimited list of folders to fetch. Wildcards are not supported.",
                DefaultValueFactory = (_) => "",
            };
            cmd.Add(foldersOption);

            System.CommandLine.Option<string> foldersListOption = new System.CommandLine.Option<string>("--folders-list")
            {
                Description = "A file containing line-delimited list of folders to fetch. Wildcards are not supported.",
                DefaultValueFactory = (_) => "",
            };
            cmd.Add(foldersListOption);

            System.CommandLine.Option<bool> stdinFilesOption = new System.CommandLine.Option<bool>("--stdin-files-list") { Description = "Specify this flag to load file list from stdin. Same format as when loading from file." };
            cmd.Add(stdinFilesOption);

            System.CommandLine.Option<bool> stdinFoldersOption = new System.CommandLine.Option<bool>("--stdin-folders-list") { Description = "Specify this flag to load folder list from stdin. Same format as when loading from file." };
            cmd.Add(stdinFoldersOption);

            System.CommandLine.Option<string> filesListOption = new System.CommandLine.Option<string>("--files-list")
            {
                Description = "A file containing line-delimited list of files to fetch. Wildcards are supported.",
                DefaultValueFactory = (_) => "",
            };
            cmd.Add(filesListOption);

            System.CommandLine.Option<string> objectsOption = new System.CommandLine.Option<string>("--objects")
            {
                Description = "A semicolon-delimited list of full SHA-1 object IDs to fetch.",
            };
            cmd.Add(objectsOption);

            System.CommandLine.Option<string> objectsListOption = new System.CommandLine.Option<string>("--objects-list")
            {
                Description = "A file with one full SHA-1 object ID per line.",
            };
            cmd.Add(objectsListOption);

            System.CommandLine.Option<bool> stdinObjectsOption = new System.CommandLine.Option<bool>("--stdin-objects-list")
            {
                Description = "Read object IDs from stdin, one per line.",
            };
            cmd.Add(stdinObjectsOption);

            System.CommandLine.Option<int?> commitDepthOption = new System.CommandLine.Option<int?>("--commit-depth")
            {
                Description = "Commit history depth for object prefetch. Zero fetches only specified objects. Positive values also fetch history and trees.",
            };
            cmd.Add(commitDepthOption);

            System.CommandLine.Option<bool> hydrateOption = new System.CommandLine.Option<bool>("--hydrate") { Description = "Specify this flag to also hydrate files in the working directory." };
            cmd.Add(hydrateOption);

            System.CommandLine.Option<bool> commitsOption = new System.CommandLine.Option<bool>("--commits", new[] { "-c" }) { Description = "Fetch the latest commit and tree packs. This option cannot be combined with file, folder, or object selectors." };
            cmd.Add(commitsOption);

            System.CommandLine.Option<bool> verboseOption = new System.CommandLine.Option<bool>("--verbose") { Description = "Show all outputs on the console in addition to writing them to a log file." };
            cmd.Add(verboseOption);

            System.CommandLine.Option<bool> fromCloneOption = new System.CommandLine.Option<bool>("--from-clone") { Hidden = true };
            cmd.Add(fromCloneOption);

            System.CommandLine.Option<string> internalOption = GVFSVerb.CreateInternalParametersOption();
            cmd.Add(internalOption);

            cmd.Validators.Add(result =>
            {
                if (!TryValidateObjectOptions(
                    result.GetValue(objectsOption) != null || result.GetValue(objectsListOption) != null || result.GetValue(stdinObjectsOption),
                    !string.IsNullOrWhiteSpace(result.GetValue(filesOption)) ||
                        !string.IsNullOrWhiteSpace(result.GetValue(foldersOption)) ||
                        !string.IsNullOrWhiteSpace(result.GetValue(filesListOption)) ||
                        !string.IsNullOrWhiteSpace(result.GetValue(foldersListOption)) ||
                        result.GetValue(stdinFilesOption) || result.GetValue(stdinFoldersOption),
                    result.GetValue(commitsOption),
                    result.GetValue(hydrateOption),
                    result.GetValue(commitDepthOption),
                    out string error))
                {
                    result.AddError(error);
                }
            });

            GVFSVerb.SetActionForVerbWithEnlistment<PrefetchVerb>(cmd, enlistmentArg, internalOption, defaultEnlistmentPathToCwd: true,
                (verb, result) =>
                {
                    verb.Files = result.GetValue(filesOption) ?? "";
                    verb.Folders = result.GetValue(foldersOption) ?? "";
                    verb.FoldersListFile = result.GetValue(foldersListOption) ?? "";
                    verb.FilesFromStdIn = result.GetValue(stdinFilesOption);
                    verb.FoldersFromStdIn = result.GetValue(stdinFoldersOption);
                    verb.FilesListFile = result.GetValue(filesListOption) ?? "";
                    verb.Objects = result.GetValue(objectsOption);
                    verb.ObjectsListFile = result.GetValue(objectsListOption);
                    verb.ObjectsFromStdIn = result.GetValue(stdinObjectsOption);
                    verb.CommitDepth = result.GetValue(commitDepthOption);
                    verb.HydrateFiles = result.GetValue(hydrateOption);
                    verb.Commits = result.GetValue(commitsOption);
                    verb.Verbose = result.GetValue(verboseOption);
                    verb.FromClone = result.GetValue(fromCloneOption);
                });

            return cmd;
        }

        public bool SkipVersionCheck { get; set; }
        public CacheServerInfo ResolvedCacheServer { get; set; }
        public ServerGVFSConfig ServerGVFSConfig { get; set; }

        protected override string VerbName
        {
            get { return PrefetchVerbName; }
        }

        protected override void Execute(GVFSEnlistment enlistment)
        {
            using (JsonTracer tracer = new JsonTracer(10773, GVFSConstants.GVFSEtwProviderName, "Prefetch"))
            {
                if (this.Verbose)
                {
                    tracer.AddDiagnosticConsoleEventListener(EventLevel.Informational, Keywords.Any);
                }

                var cacheServerFromConfig = CacheServerResolver.GetCacheServerFromConfig(enlistment);

                string logFilePath = GVFSEnlistment.GetNewGVFSLogFileName(enlistment.GVFSLogsRoot, GVFSConstants.LogFileTypes.Prefetch);
                tracer.AddLogFileEventListener(
                    logFilePath,
                    EventLevel.Informational,
                    Keywords.Any);
                tracer.WriteStartEvent(
                    enlistment.PrimaryEnlistmentRoot,
                    enlistment.RepoUrl,
                    cacheServerFromConfig.Url);

                try
                {
                    bool objectMode = this.Objects != null || this.ObjectsListFile != null || this.ObjectsFromStdIn;
                    if (!TryValidateObjectOptions(
                        objectMode,
                        !string.IsNullOrWhiteSpace(this.Files) || !string.IsNullOrWhiteSpace(this.Folders) ||
                            !string.IsNullOrWhiteSpace(this.FilesListFile) || !string.IsNullOrWhiteSpace(this.FoldersListFile) ||
                            this.FilesFromStdIn || this.FoldersFromStdIn,
                        this.Commits,
                        this.HydrateFiles,
                        this.CommitDepth,
                        out string optionError))
                    {
                        this.ReportErrorAndExit(tracer, optionError);
                    }

                    bool prefetchOffloadEnabled = !this.FromClone && this.IsPrefetchOffloadEnabled(tracer, enlistment);
                    this.WriteClonePrefetchContext(
                        tracer,
                        enlistment.PrimaryEnlistmentRoot,
                        logFilePath,
                        title => Console.Title = title);

                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("Commits", this.Commits);
                    metadata.Add("Files", this.Files);
                    metadata.Add("Folders", this.Folders);
                    metadata.Add("FileListFile", this.FilesListFile);
                    metadata.Add("FoldersListFile", this.FoldersListFile);
                    metadata.Add("FilesFromStdIn", this.FilesFromStdIn);
                    metadata.Add("FoldersFromStdIn", this.FoldersFromStdIn);
                    metadata.Add("HydrateFiles", this.HydrateFiles);
                    metadata.Add("ObjectMode", objectMode);
                    metadata.Add("ObjectsListFile", this.ObjectsListFile);
                    metadata.Add("ObjectsFromStdIn", this.ObjectsFromStdIn);
                    metadata.Add("CommitDepth", this.CommitDepth ?? 0);
                    metadata.Add("PrefetchOffloadEnabled", prefetchOffloadEnabled);
                    tracer.RelatedEvent(10774, EventLevel.Informational, "PerformPrefetch", metadata);

                    if (objectMode)
                    {
                        this.PrefetchObjects(tracer, enlistment, cacheServerFromConfig, prefetchOffloadEnabled);
                    }
                    else if (this.Commits)
                    {
                        if (!string.IsNullOrWhiteSpace(this.Files) ||
                            !string.IsNullOrWhiteSpace(this.Folders) ||
                            !string.IsNullOrWhiteSpace(this.FoldersListFile) ||
                            !string.IsNullOrWhiteSpace(this.FilesListFile) ||
                            this.FilesFromStdIn ||
                            this.FoldersFromStdIn)
                        {
                            this.ReportErrorAndExit(tracer, "You cannot prefetch commits and blobs at the same time.");
                        }

                        if (this.HydrateFiles)
                        {
                            this.ReportErrorAndExit(tracer, "You can only specify --hydrate with --files or --folders");
                        }

                        // Try offload silently — if mount isn't available this returns
                        // false quickly and we fall through to the direct-auth path which
                        // has its own spinner. We don't wrap this in ShowStatusWhileRunning
                        // because a false return (mount unavailable) would print "Failed"
                        // to the console, which is misleading for an expected fallback.
                        bool offloadSucceeded = prefetchOffloadEnabled && this.TryPrefetchCommitsViaMountProcess(tracer, enlistment);

                        if (!offloadSucceeded)
                        {
                            GitObjectsHttpRequestor objectRequestor;
                            CacheServerInfo resolvedCacheServer;
                            this.InitializeServerConnection(
                                tracer,
                                enlistment,
                                cacheServerFromConfig,
                                out objectRequestor,
                                out resolvedCacheServer);
                            this.PrefetchCommits(tracer, enlistment, objectRequestor, resolvedCacheServer);
                        }
                    }
                    else
                    {
                        string headCommitId;
                        List<string> filesList;
                        List<string> foldersList;
                        FileBasedDictionary<string, string> prefetchCache;
                        int prefetchCacheSize;

                        this.LoadBlobPrefetchArgs(tracer, enlistment, out headCommitId, out filesList, out foldersList, out prefetchCache, out prefetchCacheSize);

                        if (BlobPrefetcher.IsNoopPrefetch(tracer, prefetchCache, headCommitId, filesList, foldersList, this.HydrateFiles))
                        {
                            Console.WriteLine("All requested files are already available. Nothing new to prefetch.");
                        }
                        else if (filesList.Count == 0 && foldersList.Count == 0)
                        {
                            this.ReportErrorAndExit(tracer, "Did you mean to fetch all blobs? If so, specify `--files '*'` to confirm.");
                        }
                        else if (this.HydrateFiles)
                        {
                            // For --hydrate, try offloading the download phase to the mount
                            // (without hydration), then hydrate locally in the verb process.
                            // This avoids the mount process writing to ProjFS-virtualized files
                            // (self-callback risk) while still benefiting from warm auth.
                            bool offloadSucceeded = prefetchOffloadEnabled &&
                                this.TryPrefetchBlobsViaMountProcess(tracer, enlistment, filesList, foldersList, headCommitId);

                            if (!offloadSucceeded)
                            {
                                // Mount unavailable/offload disabled — fall back to direct auth for download
                                GitObjectsHttpRequestor objectRequestor;
                                CacheServerInfo resolvedCacheServer;
                                this.InitializeServerConnection(
                                    tracer,
                                    enlistment,
                                    cacheServerFromConfig,
                                    out objectRequestor,
                                    out resolvedCacheServer);
                                this.PrefetchBlobs(tracer, enlistment, headCommitId, filesList, foldersList, prefetchCache, prefetchCacheSize, objectRequestor, resolvedCacheServer);
                            }
                            else
                            {
                                // Mount handled download — hydrate locally, then update noop
                                // cache. Cache update is after hydration so a hydration failure
                                // doesn't suppress the retry on the next run.
                                this.HydrateMatchingFiles(tracer, enlistment, filesList, foldersList);
                                BlobPrefetcher.UpdateNoopCache(prefetchCache, prefetchCacheSize, headCommitId, filesList, foldersList, this.HydrateFiles);
                            }
                        }
                        else if (!prefetchOffloadEnabled ||
                            !this.TryPrefetchBlobsViaMountProcess(tracer, enlistment, filesList, foldersList, headCommitId))
                        {
                            GitObjectsHttpRequestor objectRequestor;
                            CacheServerInfo resolvedCacheServer;
                            this.InitializeServerConnection(
                                tracer,
                                enlistment,
                                cacheServerFromConfig,
                                out objectRequestor,
                                out resolvedCacheServer);
                            this.PrefetchBlobs(tracer, enlistment, headCommitId, filesList, foldersList, prefetchCache, prefetchCacheSize, objectRequestor, resolvedCacheServer);
                        }
                        else
                        {
                            // Mount handled download — update noop cache so repeat runs are skipped
                            BlobPrefetcher.UpdateNoopCache(prefetchCache, prefetchCacheSize, headCommitId, filesList, foldersList, hydrate: false);
                        }
                    }
                }
                catch (VerbAbortedException)
                {
                    throw;
                }
                catch (AggregateException aggregateException)
                {
                    this.Output.WriteLine(
                        "Cannot prefetch {0}. " + ConsoleHelper.GetGVFSLogMessage(enlistment.WorkingDirectoryRoot),
                        enlistment.WorkingDirectoryRoot);
                    foreach (Exception innerException in aggregateException.Flatten().InnerExceptions)
                    {
                        tracer.RelatedError(10775,
                            new EventMetadata
                            {
                                { "Verb", typeof(PrefetchVerb).Name },
                                { "Exception", innerException.ToString() }
                            },
                            $"Unhandled {innerException.GetType().Name}: {innerException.Message}");
                    }

                    Environment.ExitCode = (int)ReturnCode.GenericError;
                }
                catch (Exception e)
                {
                    this.Output.WriteLine(
                        "Cannot prefetch {0}. " + ConsoleHelper.GetGVFSLogMessage(enlistment.WorkingDirectoryRoot),
                        enlistment.WorkingDirectoryRoot);
                    tracer.RelatedError(10776,
                        new EventMetadata
                        {
                            { "Verb", typeof(PrefetchVerb).Name },
                            { "Exception", e.ToString() }
                        },
                        $"Unhandled {e.GetType().Name}: {e.Message}");

                    Environment.ExitCode = (int)ReturnCode.GenericError;
                }
            }
        }

        internal static bool TryValidateObjectOptions(
            bool objectMode,
            bool hasPaths,
            bool commits,
            bool hydrate,
            int? commitDepth,
            out string error)
        {
            if (commitDepth < 0)
            {
                error = "--commit-depth must be zero or a positive integer.";
            }
            else if (!objectMode && commitDepth.HasValue)
            {
                error = "--commit-depth requires an object selector.";
            }
            else if (objectMode && (hasPaths || commits || hydrate))
            {
                error = "Object selectors cannot be combined with --commits, file or folder selectors, or --hydrate.";
            }
            else
            {
                error = null;
            }

            return error == null;
        }

        private void PrefetchObjects(
            ITracer tracer,
            GVFSEnlistment enlistment,
            CacheServerInfo cacheServer,
            bool offloadEnabled)
        {
            List<string> objectIds = new List<string>();
            if (!BlobPrefetcher.TryLoadObjectList(
                enlistment, this.Objects ?? "", this.ObjectsListFile, objectIds, this.ObjectsFromStdIn, out string error))
            {
                this.ReportErrorAndExit(tracer, error);
            }

            int depth = this.CommitDepth ?? 0;
            if (offloadEnabled && this.TryPrefetchObjectsViaMountProcess(tracer, enlistment, objectIds, depth))
            {
                return;
            }

            this.InitializeServerConnection(tracer, enlistment, cacheServer, out GitObjectsHttpRequestor requestor, out CacheServerInfo resolvedCacheServer);
            using (requestor)
            {
                ObjectPrefetcher prefetcher = new ObjectPrefetcher(tracer, enlistment, requestor, ChunkSize, DownloadThreadCount, IndexThreadCount);
                int alreadyCached = 0;
                bool success = false;
                Func<bool> download = () => success = prefetcher.Prefetch(objectIds, depth, out alreadyCached);
                if (this.Verbose)
                {
                    download();
                }
                else
                {
                    this.ShowStatusWhileRunning(download, "Fetching objects " + this.GetCacheServerDisplay(resolvedCacheServer, enlistment.RepoUrl));
                }

                if (!success)
                {
                    this.ReportErrorAndExit(tracer, "Object prefetch failed: " + prefetcher.Error + " " + ConsoleHelper.GetGVFSLogMessage(enlistment.WorkingDirectoryRoot));
                }

                this.WriteObjectPrefetchStats(objectIds.Count, alreadyCached);
            }
        }

        private bool TryPrefetchObjectsViaMountProcess(ITracer tracer, GVFSEnlistment enlistment, List<string> objectIds, int depth)
        {
            using (NamedPipeClient pipeClient = new NamedPipeClient(enlistment.NamedPipeName))
            {
                if (!pipeClient.Connect())
                {
                    tracer.RelatedInfo(11040, "Object prefetch offload is unavailable. Use direct prefetch.");
                    return false;
                }

                NamedPipeMessages.PrefetchObjects.Request request = new NamedPipeMessages.PrefetchObjects.Request
                {
                    ObjectIds = objectIds,
                    CommitDepth = depth,
                };
                if (!pipeClient.TrySendRequest(request.CreateMessage()) || !pipeClient.TryReadResponse(out NamedPipeMessages.Message message))
                {
                    tracer.RelatedWarning(11041, "Object prefetch offload communication failed. Use direct prefetch.");
                    return false;
                }

                if (message.Header != NamedPipeMessages.PrefetchObjects.CompleteResult)
                {
                    tracer.RelatedInfo(11042, "Object prefetch offload returned '{0}'. Use direct prefetch.", message.Header);
                    return false;
                }

                NamedPipeMessages.PrefetchObjects.Response response = NamedPipeMessages.PrefetchObjects.Response.FromMessage(message);
                if (!response.Success)
                {
                    this.ReportErrorAndExit(tracer, "Object prefetch failed (via mount): " + response.Error);
                }

                this.WriteObjectPrefetchStats(objectIds.Count, response.AlreadyCachedCount);
                return true;
            }
        }

        private void WriteObjectPrefetchStats(int requestedCount, int alreadyCachedCount)
        {
            this.Output.WriteLine();
            this.Output.WriteLine("Stats:");
            this.Output.WriteLine("  Requested objects: " + requestedCount);
            this.Output.WriteLine("  Already cached:    " + alreadyCachedCount);
            this.Output.WriteLine("  Requested roots downloaded: " + (requestedCount - alreadyCachedCount));
        }

        private void InitializeServerConnection(
            ITracer tracer,
            GVFSEnlistment enlistment,
            CacheServerInfo cacheServerFromConfig,
            out GitObjectsHttpRequestor objectRequestor,
            out CacheServerInfo resolvedCacheServer)
        {
            RetryConfig retryConfig = this.GetRetryConfig(tracer, enlistment, TimeSpan.FromMinutes(RetryConfig.FetchAndCloneTimeoutMinutes));

            // These this.* arguments are set if this is a follow-on operation from clone or mount.
            resolvedCacheServer = this.ResolvedCacheServer;
            ServerGVFSConfig serverGVFSConfig = this.ServerGVFSConfig;

            // If ResolvedCacheServer is set, then we have already tried querying the server config and checking versions.
            if (resolvedCacheServer == null)
            {
                if (serverGVFSConfig == null)
                {
                    string authErrorMessage;
                    if (!this.TryAuthenticateAndQueryGVFSConfig(
                        tracer,
                        enlistment,
                        retryConfig,
                        out serverGVFSConfig,
                        out authErrorMessage,
                        fallbackCacheServer: cacheServerFromConfig))
                    {
                        this.ReportErrorAndExit(tracer, "Unable to prefetch because authentication failed: " + authErrorMessage);
                    }
                }

                CacheServerResolver cacheServerResolver = new CacheServerResolver(tracer, enlistment);

                resolvedCacheServer = cacheServerResolver
                    .ResolveNameFromRemote(cacheServerFromConfig.Url, serverGVFSConfig)
                    .WithEndpointOverridesFrom(cacheServerFromConfig);

                if (!this.SkipVersionCheck)
                {
                    this.ValidateClientVersions(tracer, enlistment, serverGVFSConfig, showWarnings: false);
                }

                this.Output.WriteLine("Configured cache server: " + resolvedCacheServer);
            }

            this.InitializeLocalCacheAndObjectsPaths(tracer, enlistment, retryConfig, serverGVFSConfig, resolvedCacheServer);
            objectRequestor = new GitObjectsHttpRequestor(tracer, enlistment, resolvedCacheServer, retryConfig);
        }

        /// <summary>
        /// Attempts to offload the commit prefetch to a running mount process,
        /// which already has warm authentication. Returns true if the mount
        /// handled the request (success or failure); returns false if offload
        /// is unavailable and the caller should fall back to direct auth.
        /// </summary>
        private bool TryPrefetchCommitsViaMountProcess(ITracer tracer, GVFSEnlistment enlistment)
        {
            using (NamedPipeClient pipeClient = new NamedPipeClient(enlistment.NamedPipeName))
            {
                if (!pipeClient.Connect())
                {
                    tracer.RelatedInfo(10777, "TryPrefetchCommitsViaMountProcess: Mount not running, falling back to direct prefetch");
                    return false;
                }

                NamedPipeMessages.Message request = new NamedPipeMessages.Message(NamedPipeMessages.PrefetchCommits.Request, null);
                if (!pipeClient.TrySendRequest(request))
                {
                    tracer.RelatedWarning(10778, "TryPrefetchCommitsViaMountProcess: Failed to send request, falling back to direct prefetch");
                    return false;
                }

                NamedPipeMessages.Message response;
                if (!pipeClient.TryReadResponse(out response))
                {
                    tracer.RelatedWarning(10779, "TryPrefetchCommitsViaMountProcess: Failed to read response, falling back to direct prefetch");
                    return false;
                }

                switch (response.Header)
                {
                    case NamedPipeMessages.PrefetchCommits.CompleteResult:
                        NamedPipeMessages.PrefetchCommits.Response prefetchResponse =
                            NamedPipeMessages.PrefetchCommits.Response.FromMessage(response);

                        if (prefetchResponse.Success)
                        {
                            tracer.RelatedInfo(10780, "TryPrefetchCommitsViaMountProcess: Mount completed prefetch successfully");
                            return true;
                        }

                        this.ReportErrorAndExit(tracer, "Prefetching commits and trees failed (via mount): " + prefetchResponse.Error);
                        return true;

                    case NamedPipeMessages.PrefetchCommits.MountNotReadyResult:
                        tracer.RelatedInfo(10781, "TryPrefetchCommitsViaMountProcess: Mount not ready, falling back to direct prefetch");
                        return false;

                    default:
                        // Older mount that doesn't recognize PrefetchCommits
                        tracer.RelatedInfo(10782, "TryPrefetchCommitsViaMountProcess: Unexpected response '{0}', falling back to direct prefetch", response.Header);
                        return false;
                }
            }
        }

        /// <summary>
        /// Attempts to offload the blob prefetch to a running mount process,
        /// which already has warm authentication. Returns true if the mount
        /// handled the request (success or failure); returns false if offload
        /// is unavailable and the caller should fall back to direct auth.
        /// </summary>
        private bool TryPrefetchBlobsViaMountProcess(
            ITracer tracer,
            GVFSEnlistment enlistment,
            List<string> filesList,
            List<string> foldersList,
            string headCommitId)
        {
            using (NamedPipeClient pipeClient = new NamedPipeClient(enlistment.NamedPipeName))
            {
                if (!pipeClient.Connect())
                {
                    tracer.RelatedInfo(10783, "TryPrefetchBlobsViaMountProcess: Mount not running, falling back to direct prefetch");
                    return false;
                }

                NamedPipeMessages.PrefetchBlobs.Request request = new NamedPipeMessages.PrefetchBlobs.Request
                {
                    Files = filesList,
                    Folders = foldersList,
                    HeadCommitId = headCommitId,
                };

                if (!pipeClient.TrySendRequest(request.CreateMessage()))
                {
                    tracer.RelatedWarning(10784, "TryPrefetchBlobsViaMountProcess: Failed to send request, falling back to direct prefetch");
                    return false;
                }

                NamedPipeMessages.Message response;
                if (!pipeClient.TryReadResponse(out response))
                {
                    tracer.RelatedWarning(10785, "TryPrefetchBlobsViaMountProcess: Failed to read response, falling back to direct prefetch");
                    return false;
                }

                switch (response.Header)
                {
                    case NamedPipeMessages.PrefetchBlobs.CompleteResult:
                        NamedPipeMessages.PrefetchBlobs.Response blobResponse =
                            NamedPipeMessages.PrefetchBlobs.Response.FromMessage(response);

                        if (blobResponse.Success)
                        {
                            tracer.RelatedInfo(10786, "TryPrefetchBlobsViaMountProcess: Mount completed blob prefetch successfully");

                            Console.WriteLine();
                            Console.WriteLine("Stats:");
                            Console.WriteLine("  Matched blobs:    " + blobResponse.MatchedBlobCount);
                            Console.WriteLine("  Already cached:   " + (blobResponse.MatchedBlobCount - blobResponse.DownloadedBlobCount));
                            Console.WriteLine("  Downloaded:       " + blobResponse.DownloadedBlobCount);

                            return true;
                        }

                        this.ReportErrorAndExit(tracer, "Prefetching blobs failed (via mount): " + blobResponse.Error);
                        return true;

                    case NamedPipeMessages.PrefetchBlobs.MountNotReadyResult:
                        tracer.RelatedInfo(10787, "TryPrefetchBlobsViaMountProcess: Mount not ready, falling back to direct prefetch");
                        return false;

                    default:
                        tracer.RelatedInfo(10788, "TryPrefetchBlobsViaMountProcess: Unexpected response '{0}', falling back to direct prefetch", response.Header);
                        return false;
                }
            }
        }

        internal void WriteClonePrefetchContext(
            ITracer tracer,
            string enlistmentRoot,
            string logFilePath,
            Action<string> setConsoleTitle)
        {
            if (!this.FromClone)
            {
                return;
            }

            try
            {
                setConsoleTitle("VFS for Git: history prefetch - " + enlistmentRoot);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                tracer.RelatedWarning(10789,
                    new EventMetadata { { "Exception", ex.ToString() } },
                    "Could not set the history prefetch window title.");
            }

            this.Output.WriteLine("VFS for Git: history prefetch");
            this.Output.WriteLine("Repository: {0}", enlistmentRoot);
            this.Output.WriteLine("Prefetch client process ID: {0}", Environment.ProcessId);
            this.Output.WriteLine("Prefetch downloads commits and trees and builds local pack indexes.");
            this.Output.WriteLine("After mount succeeds, you can use the repository while prefetch runs.");
            this.Output.WriteLine("History commands can be slower until prefetch finishes.");
            this.Output.WriteLine("To retry an interrupted prefetch, run 'gvfs prefetch --commits' from '{0}'.", enlistmentRoot);
            this.Output.WriteLine("Log: {0}\r\n", logFilePath);
        }

        private void PrefetchCommits(ITracer tracer, GVFSEnlistment enlistment, GitObjectsHttpRequestor objectRequestor, CacheServerInfo cacheServer)
        {
            bool success;
            string error = string.Empty;
            PhysicalFileSystem fileSystem = new PhysicalFileSystem();
            GitRepo repo = new GitRepo(tracer, enlistment, fileSystem);
            GVFSContext context = new GVFSContext(tracer, fileSystem, repo, enlistment);
            GitObjects gitObjects = new GVFSGitObjects(context, objectRequestor);

            if (this.Verbose)
            {
                success = new PrefetchStep(context, gitObjects, requireCacheLock: false).TryPrefetchCommitsAndTrees(out error);
            }
            else
            {
                success = this.ShowStatusWhileRunning(
                    () => new PrefetchStep(context, gitObjects, requireCacheLock: false).TryPrefetchCommitsAndTrees(out error),
                "Fetching commits and trees " + this.GetCacheServerDisplay(cacheServer, enlistment.RepoUrl));
            }

            if (!success)
            {
                this.ReportErrorAndExit(tracer, "Prefetching commits and trees failed: " + error);
            }
        }

        private void LoadBlobPrefetchArgs(
            ITracer tracer,
            GVFSEnlistment enlistment,
            out string headCommitId,
            out List<string> filesList,
            out List<string> foldersList,
            out FileBasedDictionary<string, string> prefetchCache,
            out int prefetchCacheSize)
        {
            string error;

            // Read cache size from git config
            prefetchCacheSize = BlobPrefetcher.DefaultPrefetchCacheSize;
            GitProcess gitProcess = new GitProcess(enlistment);
            if (gitProcess.TryGetFromConfig(BlobPrefetcher.PrefetchCacheSizeConfigKey, forceOutsideEnlistment: false, out string cacheSizeValue))
            {
                if (int.TryParse(cacheSizeValue, out int parsedSize))
                {
                    prefetchCacheSize = Math.Clamp(parsedSize, 0, BlobPrefetcher.MaxPrefetchCacheSize);
                }
                else
                {
                    tracer.RelatedWarning(10790, $"Invalid value '{cacheSizeValue}' for {BlobPrefetcher.PrefetchCacheSizeConfigKey}, using default {BlobPrefetcher.DefaultPrefetchCacheSize}");
                }
            }

            prefetchCache = null;
            if (prefetchCacheSize > 0)
            {
                if (!FileBasedDictionary<string, string>.TryCreate(
                        tracer,
                        Path.Combine(enlistment.DotGVFSRoot, BlobPrefetcher.BlobPrefetchCacheFile),
                        new PhysicalFileSystem(),
                        out prefetchCache,
                        out error))
                {
                    tracer.RelatedWarning(10791, "Unable to load prefetch cache: " + error);
                }
            }

            filesList = new List<string>();
            foldersList = new List<string>();

            if (!BlobPrefetcher.TryLoadFileList(enlistment, this.Files, this.FilesListFile, filesList, readListFromStdIn: this.FilesFromStdIn, error: out error))
            {
                this.ReportErrorAndExit(tracer, error);
            }

            if (!BlobPrefetcher.TryLoadFolderList(enlistment, this.Folders, this.FoldersListFile, foldersList, readListFromStdIn: this.FoldersFromStdIn, error: out error))
            {
                this.ReportErrorAndExit(tracer, error);
            }

            GitProcess.Result result = gitProcess.RevParse(GVFSConstants.DotGit.HeadName);
            if (result.ExitCodeIsFailure)
            {
                this.ReportErrorAndExit(tracer, result.Errors);
            }

            headCommitId = result.Output.Trim();
        }

        private void PrefetchBlobs(
            ITracer tracer,
            GVFSEnlistment enlistment,
            string headCommitId,
            List<string> filesList,
            List<string> foldersList,
            FileBasedDictionary<string, string> prefetchCache,
            int prefetchCacheSize,
            GitObjectsHttpRequestor objectRequestor,
            CacheServerInfo cacheServer)
        {
            BlobPrefetcher blobPrefetcher = new BlobPrefetcher(
                tracer,
                enlistment,
                objectRequestor,
                filesList,
                foldersList,
                prefetchCache,
                prefetchCacheSize,
                ChunkSize,
                SearchThreadCount,
                DownloadThreadCount,
                IndexThreadCount);

            if (blobPrefetcher.FolderList.Count == 0 &&
                blobPrefetcher.FileList.Count == 0)
            {
                this.ReportErrorAndExit(tracer, "Did you mean to fetch all blobs? If so, specify `--files '*'` to confirm.");
            }

            if (this.HydrateFiles)
            {
                if (!this.CheckIsMounted(verbose: true))
                {
                    this.ReportErrorAndExit("You can only specify --hydrate if the repo is mounted. Run 'gvfs mount' and try again.");
                }
            }

            int matchedBlobCount = 0;
            int downloadedBlobCount = 0;
            int hydratedFileCount = 0;

            Func<bool> doPrefetch =
                () =>
                {
                    try
                    {
                        blobPrefetcher.PrefetchWithStats(
                            headCommitId,
                            isBranch: false,
                            hydrateFilesAfterDownload: this.HydrateFiles,
                            matchedBlobCount: out matchedBlobCount,
                            downloadedBlobCount: out downloadedBlobCount,
                            hydratedFileCount: out hydratedFileCount);
                        return !blobPrefetcher.HasFailures;
                    }
                    catch (BlobPrefetcher.FetchException e)
                    {
                        tracer.RelatedError(10792, e.Message);
                        return false;
                    }
                };

            if (this.Verbose)
            {
                doPrefetch();
            }
            else
            {
                string message =
                    this.HydrateFiles
                    ? "Fetching blobs and hydrating files "
                    : "Fetching blobs ";
                this.ShowStatusWhileRunning(doPrefetch, message + this.GetCacheServerDisplay(cacheServer, enlistment.RepoUrl));
            }

            if (blobPrefetcher.HasFailures)
            {
                Environment.ExitCode = 1;
            }
            else
            {
                Console.WriteLine();
                Console.WriteLine("Stats:");
                Console.WriteLine("  Matched blobs:    " + matchedBlobCount);
                Console.WriteLine("  Already cached:   " + (matchedBlobCount - downloadedBlobCount));
                Console.WriteLine("  Downloaded:       " + downloadedBlobCount);
                if (this.HydrateFiles)
                {
                    Console.WriteLine("  Hydrated files:   " + hydratedFileCount);
                }
            }
        }

        private bool CheckIsMounted(bool verbose)
        {
            Func<bool> checkMount = () => this.Execute<StatusVerb>(
                    this.EnlistmentRootPathParameter,
                    verb => verb.Output = new StreamWriter(new MemoryStream())) == ReturnCode.Success;

            if (verbose)
            {
                return ConsoleHelper.ShowStatusWhileRunning(
                    checkMount,
                    "Checking that GVFS is mounted",
                    this.Output,
                    showSpinner: true,
                    gvfsLogEnlistmentRoot: null);
            }
            else
            {
                return checkMount();
            }
        }

        private string GetCacheServerDisplay(CacheServerInfo cacheServer, string repoUrl)
        {
            if (!cacheServer.IsNone(repoUrl))
            {
                return "from cache server";
            }

            return "from origin (no cache server)";
        }

        private bool IsPrefetchOffloadEnabled(ITracer tracer, GVFSEnlistment enlistment)
        {
            return LibGit2Repo.GetConfigBoolOrDefault(
                tracer,
                enlistment.WorkingDirectoryBackingRoot,
                GVFSConstants.GitConfig.PrefetchOffload,
                GVFSConstants.GitConfig.PrefetchOffloadDefault,
                enlistment.CreateGitProcess(tracer).TryGetBoolFromConfig);
        }

        /// <summary>
        /// Hydrates files matching the file/folder filters by reading 1 byte from each.
        /// Runs in the verb process (not the mount) to avoid ProjFS self-callbacks.
        /// Blobs should already be in the object cache from a prior download phase.
        /// </summary>
        private void HydrateMatchingFiles(
            ITracer tracer,
            GVFSEnlistment enlistment,
            List<string> filesList,
            List<string> foldersList)
        {
            string workingDir = enlistment.WorkingDirectoryRoot;
            List<string> filesToHydrate = new List<string>();

            // Collect files from folder filters
            foreach (string folder in foldersList)
            {
                string normalizedFolder = folder.Replace(GVFSConstants.GitPathSeparator, Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
                string fullFolderPath = Path.Combine(workingDir, normalizedFolder);
                if (Directory.Exists(fullFolderPath))
                {
                    filesToHydrate.AddRange(Directory.EnumerateFiles(fullFolderPath, "*", SearchOption.AllDirectories));
                }
            }

            // Collect files from file filters (supports simple prefix wildcards like *.txt)
            foreach (string filePattern in filesList)
            {
                string normalizedPattern = filePattern.Replace(GVFSConstants.GitPathSeparator, Path.DirectorySeparatorChar);

                if (normalizedPattern.StartsWith("*"))
                {
                    // Prefix wildcard — search entire working directory
                    filesToHydrate.AddRange(Directory.EnumerateFiles(workingDir, normalizedPattern, SearchOption.AllDirectories));
                }
                else
                {
                    // Exact file path
                    string fullPath = Path.Combine(workingDir, normalizedPattern);
                    if (File.Exists(fullPath))
                    {
                        filesToHydrate.Add(fullPath);
                    }
                }
            }

            if (filesToHydrate.Count == 0)
            {
                tracer.RelatedInfo(10793, "HydrateMatchingFiles: No files to hydrate");
                return;
            }

            int hydratedCount = 0;
            int failedCount = 0;
            int maxParallelism = Math.Max(1, Environment.ProcessorCount / 2);

            bool success = true;
            Func<bool> doHydrate = () =>
            {
                Parallel.ForEach(
                    filesToHydrate,
                    new ParallelOptions { MaxDegreeOfParallelism = maxParallelism },
                    filePath =>
                    {
                        if (GVFSPlatform.Instance.FileSystem.HydrateFile(filePath, new byte[1], out Exception failure))
                        {
                            Interlocked.Increment(ref hydratedCount);
                        }
                        else
                        {
                            EventMetadata metadata = HydrationFailureDiagnostics.BuildMetadata(filePath, failure);

                            // RelatedWarning defaults to Keywords.None, which the telemetry pipe
                            // filters out — pass Keywords.Telemetry explicitly so this failure is
                            // actually visible, matching RelatedError's default elsewhere.
                            tracer.RelatedWarning(10794, metadata, "HydrateMatchingFiles: Failed to hydrate " + filePath, Keywords.Telemetry);
                            Interlocked.Increment(ref failedCount);
                        }
                    });

                return failedCount == 0;
            };

            if (this.Verbose)
            {
                success = doHydrate();
            }
            else
            {
                success = this.ShowStatusWhileRunning(doHydrate, "Hydrating files");
            }

            Console.WriteLine();
            Console.WriteLine("  Hydrated files:   " + hydratedCount);
            if (failedCount > 0)
            {
                Console.WriteLine("  Failed to hydrate: " + failedCount);
                Environment.ExitCode = 1;
            }
        }
    }
}
