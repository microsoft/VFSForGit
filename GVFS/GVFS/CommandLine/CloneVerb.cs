using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Maintenance;
using GVFS.Common.NamedPipes;
using GVFS.Common.Sparse;
using GVFS.Common.Tracing;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace GVFS.CommandLine
{
    public class CloneVerb : GVFSVerb
    {
        private const string CloneVerbName = "clone";
        private const string SparseIndexResultEventName = "CloneSparseIndex";

        internal delegate bool TryCloneStep(out string error);

        public string RepositoryURL { get; set; }

        public override string EnlistmentRootPathParameter { get; set; }

        public string CacheServerUrl { get; set; }

        public string PrefetchCacheServerUrl { get; set; }

        public string GetCacheServerUrl { get; set; }

        public string PostCacheServerUrl { get; set; }

        public string SizesCacheServerUrl { get; set; }

        public string Branch { get; set; }

        public bool SingleBranch { get; set; }

        public bool NoMount { get; set; }

        public bool NoPrefetch { get; set; }

        public string LocalCacheRoot { get; set; }

        /// <summary>
        /// Turn the sparse index on for the new enlistment, as <c>gvfs sparse-index --enable</c>
        /// does. Off by default.
        /// </summary>
        public bool SparseIndex { get; set; }

        // The result line of a clone with the sparse index, which the clone writes after the
        // status animation ends.
        private string sparseIndexResult;

        // The index that the checkout of a clone with the sparse index wrote.
        private GitIndexSummary clonedIndex;

        // The Git that the sparse-index check of the clone accepted, or null.
        private string sparseIndexGitBinPath;

        public static System.CommandLine.Command CreateCommand()
        {
            System.CommandLine.Command cmd = new System.CommandLine.Command("clone", "Clone a git repo and mount it as a GVFS virtual repo");

            System.CommandLine.Argument<string> repoUrlArg = new System.CommandLine.Argument<string>("repository-url")
            {
                Description = "The url of the repo",
                Arity = System.CommandLine.ArgumentArity.ExactlyOne,
            };
            cmd.Add(repoUrlArg);

            System.CommandLine.Argument<string> enlistmentArg = new System.CommandLine.Argument<string>("enlistment-root-path")
            {
                Description = "Full or relative path to the GVFS enlistment root",
                Arity = System.CommandLine.ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (_) => "",
            };
            cmd.Add(enlistmentArg);

            System.CommandLine.Option<string> cacheServerOption = new System.CommandLine.Option<string>("--cache-server-url") { Description = "The url or friendly name of the cache server" };
            cmd.Add(cacheServerOption);

            System.CommandLine.Option<string> prefetchCacheServerOption = new System.CommandLine.Option<string>("--prefetch-cache-server-url") { Description = "The cache server URL for the prefetch endpoint" };
            AddEndpointCacheServerUrlValidator(prefetchCacheServerOption);
            cmd.Add(prefetchCacheServerOption);

            System.CommandLine.Option<string> getCacheServerOption = new System.CommandLine.Option<string>("--get-cache-server-url") { Description = "The cache server URL for the objects GET endpoint" };
            AddEndpointCacheServerUrlValidator(getCacheServerOption);
            cmd.Add(getCacheServerOption);

            System.CommandLine.Option<string> postCacheServerOption = new System.CommandLine.Option<string>("--post-cache-server-url") { Description = "The cache server URL for the objects POST endpoint" };
            AddEndpointCacheServerUrlValidator(postCacheServerOption);
            cmd.Add(postCacheServerOption);

            System.CommandLine.Option<string> sizesCacheServerOption = new System.CommandLine.Option<string>("--sizes-cache-server-url") { Description = "The cache server URL for the sizes endpoint" };
            AddEndpointCacheServerUrlValidator(sizesCacheServerOption);
            cmd.Add(sizesCacheServerOption);

            System.CommandLine.Option<string> branchOption = new System.CommandLine.Option<string>("--branch", new[] { "-b" }) { Description = "Branch to checkout after clone" };
            cmd.Add(branchOption);

            System.CommandLine.Option<bool> singleBranchOption = new System.CommandLine.Option<bool>("--single-branch") { Description = "Use this option to only download metadata for the branch that will be checked out" };
            cmd.Add(singleBranchOption);

            System.CommandLine.Option<bool> noMountOption = new System.CommandLine.Option<bool>("--no-mount") { Description = "Use this option to only clone, but not mount the repo" };
            cmd.Add(noMountOption);

            System.CommandLine.Option<bool> noPrefetchOption = new System.CommandLine.Option<bool>("--no-prefetch") { Description = "Use this option to not prefetch commits after clone" };
            cmd.Add(noPrefetchOption);

            System.CommandLine.Option<string> localCacheOption = new System.CommandLine.Option<string>("--local-cache-path") { Description = "Use this option to override the path for the local GVFS cache." };
            cmd.Add(localCacheOption);

            System.CommandLine.Option<bool> sparseIndexOption = new System.CommandLine.Option<bool>(SparseIndexOptIn.CloneOption)
            {
                Description = "Turn the sparse index on for the new enlistment, as 'gvfs sparse-index --enable' does. The index is sparse from the start. This needs a Git that reports 'feature: vfs-sparse-index'. The sparse index is off by default.",
            };
            cmd.Add(sparseIndexOption);

            System.CommandLine.Option<string> internalOption = GVFSVerb.CreateInternalParametersOption();
            cmd.Add(internalOption);

            cmd.SetAction((System.CommandLine.ParseResult result) =>
            {
                CloneVerb verb = new CloneVerb();
                verb.RepositoryURL = result.GetValue(repoUrlArg);
                verb.EnlistmentRootPathParameter = result.GetValue(enlistmentArg) ?? "";
                if (verb.EnlistmentRootPathParameter.StartsWith("-"))
                {
                    Console.Error.WriteLine($"Unrecognized option '{verb.EnlistmentRootPathParameter}'");
                    Environment.Exit((int)ReturnCode.ParsingError);
                }

                verb.CacheServerUrl = result.GetValue(cacheServerOption);
                verb.PrefetchCacheServerUrl = result.GetValue(prefetchCacheServerOption);
                verb.GetCacheServerUrl = result.GetValue(getCacheServerOption);
                verb.PostCacheServerUrl = result.GetValue(postCacheServerOption);
                verb.SizesCacheServerUrl = result.GetValue(sizesCacheServerOption);
                verb.Branch = result.GetValue(branchOption);
                verb.SingleBranch = result.GetValue(singleBranchOption);
                verb.NoMount = result.GetValue(noMountOption);
                verb.NoPrefetch = result.GetValue(noPrefetchOption);
                verb.LocalCacheRoot = result.GetValue(localCacheOption);
                verb.SparseIndex = result.GetValue(sparseIndexOption);

                GVFSVerb.ApplyInternalParameters(verb, result, internalOption);
                try
                {
                    verb.Execute();
                }
                catch (GVFSVerb.VerbAbortedException)
                {
                }

                Environment.Exit((int)verb.ReturnCode);
            });

            return cmd;
        }

        private static void AddEndpointCacheServerUrlValidator(System.CommandLine.Option<string> option)
        {
            option.Validators.Add(
                result =>
                {
                    string url = result.GetValueOrDefault<string>();
                    if (url != null && !CacheServerInfo.IsValidUrl(url))
                    {
                        result.AddError($"Option '{option.Name}' requires an absolute URL.");
                    }
                });
        }

        protected override string VerbName
        {
            get { return CloneVerbName; }
        }

        public override void Execute()
        {
            int exitCode = 0;

            // First, before the clone reads or creates a folder, or uses the network.
            if (this.SparseIndex)
            {
                this.CheckGitSupportsSparseIndex();
            }

            this.ValidatePathParameter(this.EnlistmentRootPathParameter);
            this.ValidatePathParameter(this.LocalCacheRoot);

            string fullEnlistmentRootPathParameter;
            string normalizedEnlistmentRootPath = this.GetCloneRoot(out fullEnlistmentRootPathParameter);

            if (!string.IsNullOrWhiteSpace(this.LocalCacheRoot))
            {
                string fullLocalCacheRootPath = Path.GetFullPath(this.LocalCacheRoot);

                string errorMessage;
                string normalizedLocalCacheRootPath;
                if (!GVFSPlatform.Instance.FileSystem.TryGetNormalizedPath(fullLocalCacheRootPath, out normalizedLocalCacheRootPath, out errorMessage))
                {
                    this.ReportErrorAndExit($"Failed to determine normalized path for '--local-cache-path' path {fullLocalCacheRootPath}: {errorMessage}");
                }

                if (normalizedLocalCacheRootPath.StartsWith(
                    Path.Combine(normalizedEnlistmentRootPath, GVFSConstants.WorkingDirectoryRootName),
                    GVFSPlatform.Instance.Constants.PathComparison))
                {
                    this.ReportErrorAndExit("'--local-cache-path' cannot be inside the src folder");
                }
            }

            this.CheckKernelDriverSupported(normalizedEnlistmentRootPath);
            this.CheckNotInsideExistingRepo(normalizedEnlistmentRootPath);
            this.BlockEmptyCacheServerUrl(this.CacheServerUrl);
            this.BlockEmptyCacheServerUrl(this.PrefetchCacheServerUrl);
            this.BlockEmptyCacheServerUrl(this.GetCacheServerUrl);
            this.BlockEmptyCacheServerUrl(this.PostCacheServerUrl);
            this.BlockEmptyCacheServerUrl(this.SizesCacheServerUrl);
            this.BlockInvalidEndpointCacheServerUrl("--prefetch-cache-server-url", this.PrefetchCacheServerUrl);
            this.BlockInvalidEndpointCacheServerUrl("--get-cache-server-url", this.GetCacheServerUrl);
            this.BlockInvalidEndpointCacheServerUrl("--post-cache-server-url", this.PostCacheServerUrl);
            this.BlockInvalidEndpointCacheServerUrl("--sizes-cache-server-url", this.SizesCacheServerUrl);

            try
            {
                GVFSEnlistment enlistment;
                Result cloneResult = new Result(false);

                CacheServerInfo cacheServer = null;
                ServerGVFSConfig serverGVFSConfig = null;
                bool trustPackIndexes = GVFSConstants.GitConfig.TrustPackIndexesDefault;
                bool hasPrefetchPacks = false;

                using (JsonTracer tracer = new JsonTracer(GVFSConstants.GVFSEtwProviderName, "GVFSClone"))
                {
                    cloneResult = this.TryCreateEnlistment(fullEnlistmentRootPathParameter, normalizedEnlistmentRootPath, out enlistment);
                    if (cloneResult.Success)
                    {
                        // Create the enlistment root explicitly with CreateDirectoryAccessibleByAuthUsers before calling
                        // AddLogFileEventListener to ensure that elevated and non-elevated users have access to the root.
                        string createDirectoryError;
                        if (!GVFSPlatform.Instance.FileSystem.TryCreateDirectoryAccessibleByAuthUsers(enlistment.PrimaryEnlistmentRoot, out createDirectoryError))
                        {
                            this.ReportErrorAndExit($"Failed to create '{enlistment.PrimaryEnlistmentRoot}': {createDirectoryError}");
                        }

                        tracer.AddLogFileEventListener(
                            GVFSEnlistment.GetNewGVFSLogFileName(enlistment.GVFSLogsRoot, GVFSConstants.LogFileTypes.Clone),
                            EventLevel.Informational,
                            Keywords.Any);
                        tracer.WriteStartEvent(
                            enlistment.PrimaryEnlistmentRoot,
                            enlistment.RepoUrl,
                            this.CacheServerUrl,
                            new EventMetadata
                            {
                                { "Branch", this.Branch },
                                { "LocalCacheRoot", this.LocalCacheRoot },
                                { "SingleBranch", this.SingleBranch },
                                { "NoMount", this.NoMount },
                                { "NoPrefetch", this.NoPrefetch },
                                { "SparseIndex", this.SparseIndex },
                                { "Unattended", this.Unattended },
                                { "IsElevated", GVFSPlatform.Instance.IsElevated() },
                                { "NamedPipeName", enlistment.NamedPipeName },
                                { "ProcessID", Process.GetCurrentProcess().Id },
                                { nameof(this.EnlistmentRootPathParameter), this.EnlistmentRootPathParameter },
                                { nameof(fullEnlistmentRootPathParameter), fullEnlistmentRootPathParameter },
                            });

                        CacheServerResolver cacheServerResolver = new CacheServerResolver(tracer, enlistment);
                        cacheServer = cacheServerResolver.ParseUrlOrFriendlyName(this.CacheServerUrl);

                        string resolvedLocalCacheRoot;
                        if (string.IsNullOrWhiteSpace(this.LocalCacheRoot))
                        {
                            string localCacheRootError;
                            if (!LocalCacheResolver.TryGetDefaultLocalCacheRoot(enlistment, out resolvedLocalCacheRoot, out localCacheRootError))
                            {
                                this.ReportErrorAndExit(
                                    tracer,
                                    $"Failed to determine the default location for the local GVFS cache: `{localCacheRootError}`");
                            }
                        }
                        else
                        {
                            resolvedLocalCacheRoot = Path.GetFullPath(this.LocalCacheRoot);
                        }

                        this.Output.WriteLine("Clone parameters:");
                        this.Output.WriteLine("  Repo URL:     " + enlistment.RepoUrl);
                        this.Output.WriteLine("  Branch:       " + (string.IsNullOrWhiteSpace(this.Branch) ? "Default" : this.Branch));
                        this.Output.WriteLine("  Cache Server: " + cacheServer);
                        this.Output.WriteLine("  Local Cache:  " + resolvedLocalCacheRoot);
                        this.Output.WriteLine("  Destination:  " + enlistment.PrimaryEnlistmentRoot);
                        if (this.SparseIndex)
                        {
                            this.Output.WriteLine("  Sparse Index: On");
                        }

                        RetryConfig retryConfig = this.GetRetryConfig(tracer, enlistment, TimeSpan.FromMinutes(RetryConfig.FetchAndCloneTimeoutMinutes));

                        string authErrorMessage;
                        if (!this.TryAuthenticateAndQueryGVFSConfig(
                            tracer,
                            enlistment,
                            retryConfig,
                            out serverGVFSConfig,
                            out authErrorMessage,
                            fallbackCacheServer: cacheServer))
                        {
                            this.ReportErrorAndExit(tracer, "Cannot clone because authentication failed: " + authErrorMessage);
                        }

                        cacheServer = this.ResolveCacheServer(tracer, cacheServer, cacheServerResolver, serverGVFSConfig);
                        cacheServer = cacheServer.WithEndpointOverrides(
                            this.PrefetchCacheServerUrl,
                            this.GetCacheServerUrl,
                            this.PostCacheServerUrl,
                            this.SizesCacheServerUrl);

                        this.ValidateClientVersions(tracer, enlistment, serverGVFSConfig, showWarnings: true);

                        this.ShowStatusWhileRunning(
                            () =>
                            {
                                cloneResult = this.TryClone(tracer, enlistment, cacheServer, retryConfig, serverGVFSConfig, resolvedLocalCacheRoot);
                                return cloneResult.Success;
                            },
                            "Cloning",
                            normalizedEnlistmentRootPath);
                    }

                    if (!cloneResult.Success)
                    {
                        tracer.RelatedError(cloneResult.ErrorMessage);
                    }
                    else
                    {
                        trustPackIndexes = LibGit2Repo.GetConfigBoolOrDefault(
                            tracer,
                            enlistment.WorkingDirectoryBackingRoot,
                            GVFSConstants.GitConfig.TrustPackIndexes,
                            GVFSConstants.GitConfig.TrustPackIndexesDefault,
                            enlistment.CreateGitProcess(tracer).TryGetBoolFromConfig);

                        if (!this.NoPrefetch && !trustPackIndexes)
                        {
                            hasPrefetchPacks = HasPrefetchPacks(tracer, new PhysicalFileSystem(), enlistment.GitPackRoot);
                        }
                    }
                }

                if (cloneResult.Success)
                {
                    if (this.sparseIndexResult != null)
                    {
                        this.Output.WriteLine(this.sparseIndexResult);
                    }

                    if (!this.NoPrefetch)
                    {
                        /* If pack indexes are not trusted, the prefetch can take a long time.
                         * We will run the prefetch command in the background.
                         */
                        if (trustPackIndexes)
                        {
                            ReturnCode result = this.Execute<PrefetchVerb>(
                                enlistment,
                                verb =>
                                {
                                    verb.Commits = true;
                                    verb.SkipVersionCheck = true;
                                    verb.ResolvedCacheServer = cacheServer;
                                    verb.ServerGVFSConfig = serverGVFSConfig;
                                });

                            if (result != ReturnCode.Success)
                            {
                                this.Output.WriteLine("\r\nClone completed, but prefetch failed @ {0}", fullEnlistmentRootPathParameter);
                                this.Output.WriteLine("Run 'gvfs prefetch --commits' from '{0}' to retry prefetch.", fullEnlistmentRootPathParameter);
                                exitCode = (int)ReturnCode.CloneSucceededPrefetchFailed;
                            }
                        }
                        else
                        {
                            this.StartBackgroundPrefetch(
                                enlistment.PrimaryEnlistmentRoot,
                                hasPrefetchPacks,
                                startInfo =>
                                {
                                    using (Process process = Process.Start(startInfo))
                                    {
                                    }
                                });
                        }
                    }

                    if (this.NoMount)
                    {
                        this.Output.WriteLine("\r\nIn order to mount, first cd to within your enlistment, then call: ");
                        this.Output.WriteLine("gvfs mount");
                    }
                    else
                    {
                        ReturnCode mountResult = this.Execute<MountVerb>(
                            enlistment,
                            verb =>
                            {
                                verb.SkipMountedCheck = true;
                                verb.SkipVersionCheck = true;
                                verb.ResolvedCacheServer = cacheServer;
                                verb.DownloadedGVFSConfig = serverGVFSConfig;
                            });
                        if (mountResult != ReturnCode.Success)
                        {
                            exitCode = (int)mountResult;
                        }
                    }
                }
                else
                {
                    this.Output.WriteLine("\r\nCannot clone @ {0}", fullEnlistmentRootPathParameter);
                    this.Output.WriteLine("Error: {0}", cloneResult.ErrorMessage);
                    exitCode = (int)ReturnCode.GenericError;
                }
            }
            catch (AggregateException e)
            {
                this.Output.WriteLine("Cannot clone @ {0}:", fullEnlistmentRootPathParameter);
                foreach (Exception ex in e.Flatten().InnerExceptions)
                {
                    this.Output.WriteLine("Exception: {0}", ex.ToString());
                }

                exitCode = (int)ReturnCode.GenericError;
            }
            catch (VerbAbortedException)
            {
                throw;
            }
            catch (Exception e)
            {
                this.ReportErrorAndExit("Cannot clone @ {0}: {1}", fullEnlistmentRootPathParameter, e.ToString());
            }

            Environment.Exit(exitCode);
        }

        internal static bool HasPrefetchPacks(ITracer tracer, PhysicalFileSystem fileSystem, string gitPackRoot)
        {
            try
            {
                return fileSystem.DirectoryExists(gitPackRoot) &&
                    fileSystem.GetFiles(gitPackRoot, GVFSConstants.PrefetchPackPrefix + "-*.pack").Any(
                        pack => PrefetchStep.GetPrefetchPackTimestamp(pack).HasValue &&
                            fileSystem.FileExists(Path.ChangeExtension(pack, ".idx")) &&
                            !fileSystem.FileExists(Path.ChangeExtension(pack, GVFSConstants.InProgressPrefetchMarkerExtension)));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                tracer.RelatedWarning(
                    new EventMetadata
                    {
                        { nameof(gitPackRoot), gitPackRoot },
                        { "Exception", ex.ToString() },
                    },
                    "Could not check for cached prefetch packs. Prefetch will use the initial-prefetch announcement and window.");
                return false;
            }
        }

        internal void StartBackgroundPrefetch(string enlistmentRoot, bool hasPrefetchPacks, Action<ProcessStartInfo> startProcess)
        {
            try
            {
                startProcess(new ProcessStartInfo(
                    fileName: Environment.ProcessPath,
                    arguments: "prefetch --commits")
                    {
                        UseShellExecute = true,
                        WindowStyle = hasPrefetchPacks ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Minimized,
                        WorkingDirectory = enlistmentRoot
                    });

                if (!hasPrefetchPacks)
                {
                    this.Output.WriteLine("\r\nPrefetch of commit graph has been started as a background process. Git operations involving history may be slower until prefetch has completed.\r\n");
                }
            }
            catch (Win32Exception ex)
            {
                this.Output.WriteLine("\r\nError starting prefetch: " + ex.Message);
                this.Output.WriteLine("Run 'gvfs prefetch --commits' from within your enlistment to prefetch the commit graph.");
            }
        }

        private static bool IsForceCheckoutErrorCloneFailure(string checkoutError)
        {
            if (string.IsNullOrWhiteSpace(checkoutError) ||
                checkoutError.Contains("Already on"))
            {
                return false;
            }

            return true;
        }

        internal static string GetCheckoutError(GitProcess.Result result, string branch, bool optimisticCheckout)
        {
            if (result.ExitCodeIsSuccess)
            {
                return null;
            }

            StringBuilder checkoutErrors = new StringBuilder();
            foreach (string gitError in result.Errors.Split('\n'))
            {
                if (IsForceCheckoutErrorCloneFailure(gitError))
                {
                    checkoutErrors.AppendLine(gitError);
                }
            }

            if (checkoutErrors.Length == 0 && !optimisticCheckout)
            {
                return null;
            }

            return "Could not complete checkout of branch: " + branch + ", " +
                (checkoutErrors.Length > 0
                    ? checkoutErrors.ToString()
                    : $"git checkout exited with code {result.ExitCode}.");
        }

        internal static bool TryPrepareRootAttributes(
            ITracer tracer,
            bool usedCachedCommit,
            TryCloneStep prepareRootAttributes,
            TryCloneStep downloadCommit,
            out string error,
            out bool recoveryAttempted)
        {
            recoveryAttempted = false;
            if (prepareRootAttributes(out error))
            {
                return true;
            }

            if (!usedCachedCommit)
            {
                return false;
            }

            tracer.RelatedWarning(
                new EventMetadata { { "RootAttributesError", error } },
                "Clone could not prepare root .gitattributes from cached objects. Download the commit pack and retry root attributes.");
            recoveryAttempted = true;
            return downloadCommit(out error) && prepareRootAttributes(out error);
        }

        internal static GitProcess.Result CheckoutWithCommitRetry(
            ITracer tracer,
            GitProcess git,
            string branch,
            bool optimisticCheckout,
            Func<bool> downloadCommit,
            out bool downloadFailed,
            bool allowCommitDownload = true)
        {
            downloadFailed = false;
            GitProcess.Result result = git.ForceCheckout(branch);
            if (result.ExitCodeIsSuccess || !allowCommitDownload || !IsMissingTreeCheckoutError(result.Errors, optimisticCheckout))
            {
                return result;
            }

            if (optimisticCheckout)
            {
                tracer.RelatedWarning(
                    new EventMetadata { { "Branch", branch }, { "CheckoutErrors", result.Errors } },
                    "Clone checkout could not read a tree. Download the commit pack and retry checkout.");
            }

            if (!downloadCommit())
            {
                downloadFailed = true;
                return result;
            }

            return git.ForceCheckout(branch);
        }

        private static bool IsMissingTreeCheckoutError(string errors, bool optimisticCheckout)
        {
            if (!optimisticCheckout)
            {
                return errors.IndexOf("unable to read tree") > 0;
            }

            foreach (string line in errors.Split('\n'))
            {
                if (line.StartsWith("fatal: unable to read tree ", StringComparison.Ordinal) ||
                    line.StartsWith("error: unable to read tree ", StringComparison.Ordinal) ||
                    line.StartsWith("unable to read tree ", StringComparison.Ordinal) ||
                    line.StartsWith("fatal: bad tree object ", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private Result TryCreateEnlistment(
            string fullEnlistmentRootPathParameter,
            string normalizedEnlistementRootPath,
            out GVFSEnlistment enlistment)
        {
            enlistment = null;

            // Check that EnlistmentRootPath is empty before creating a tracer and LogFileEventListener as
            // LogFileEventListener will create a file in EnlistmentRootPath
            if (Directory.Exists(normalizedEnlistementRootPath) && Directory.EnumerateFileSystemEntries(normalizedEnlistementRootPath).Any())
            {
                if (fullEnlistmentRootPathParameter.Equals(normalizedEnlistementRootPath, GVFSPlatform.Instance.Constants.PathComparison))
                {
                    return new Result($"Clone directory '{fullEnlistmentRootPathParameter}' exists and is not empty");
                }

                return new Result($"Clone directory '{fullEnlistmentRootPathParameter}' ['{normalizedEnlistementRootPath}'] exists and is not empty");
            }

            string gitBinPath = GVFSPlatform.Instance.GitInstallation.GetInstalledGitBinPath();
            if (string.IsNullOrWhiteSpace(gitBinPath))
            {
                return new Result(GVFSConstants.GitIsNotInstalledError);
            }

            this.CheckGVFSHooksVersion(tracer: null, hooksVersion: out _);

            try
            {
                enlistment = new GVFSEnlistment(
                    normalizedEnlistementRootPath,
                    this.RepositoryURL,
                    gitBinPath,
                    authentication: null);
            }
            catch (InvalidRepoException e)
            {
                return new Result($"Error when creating a new GVFS enlistment at '{normalizedEnlistementRootPath}'. {e.Message}");
            }

            return new Result(true);
        }

        private Result TryClone(
            JsonTracer tracer,
            GVFSEnlistment enlistment,
            CacheServerInfo cacheServer,
            RetryConfig retryConfig,
            ServerGVFSConfig serverGVFSConfig,
            string resolvedLocalCacheRoot)
        {
            Result pipeResult;
            using (NamedPipeServer pipeServer = this.StartNamedPipe(tracer, enlistment, out pipeResult))
            {
                if (!pipeResult.Success)
                {
                    return pipeResult;
                }

                using (GitObjectsHttpRequestor objectRequestor = new GitObjectsHttpRequestor(tracer, enlistment, cacheServer, retryConfig))
                {
                    GitRefs refs = objectRequestor.QueryInfoRefs(this.SingleBranch ? this.Branch : null);

                    if (refs == null)
                    {
                        return new Result("Could not query info/refs from: " + Uri.EscapeDataString(enlistment.RepoUrl));
                    }

                    if (this.Branch == null)
                    {
                        this.Branch = refs.GetDefaultBranch();

                        EventMetadata metadata = new EventMetadata();
                        metadata.Add("Branch", this.Branch);
                        tracer.RelatedEvent(EventLevel.Informational, "CloneDefaultRemoteBranch", metadata);
                    }
                    else
                    {
                        if (!refs.HasBranch(this.Branch))
                        {
                            EventMetadata metadata = new EventMetadata();
                            metadata.Add("Branch", this.Branch);
                            tracer.RelatedEvent(EventLevel.Warning, "CloneBranchDoesNotExist", metadata);

                            string errorMessage = string.Format("Remote branch {0} not found in upstream origin", this.Branch);
                            return new Result(errorMessage);
                        }
                    }

                    if (!enlistment.TryCreateEnlistmentSubFolders())
                    {
                        string error = "Could not create enlistment directories";
                        tracer.RelatedError(error);
                        return new Result(error);
                    }

                    if (!GVFSPlatform.Instance.FileSystem.IsFileSystemSupported(enlistment.PrimaryEnlistmentRoot, out string fsError))
                    {
                        string error = $"FileSystem unsupported: {fsError}";
                        tracer.RelatedError(error);
                        return new Result(error);
                    }

                    string localCacheError;
                    if (!this.TryDetermineLocalCacheAndInitializePaths(tracer, enlistment, serverGVFSConfig, cacheServer, resolvedLocalCacheRoot, out localCacheError))
                    {
                        tracer.RelatedError(localCacheError);
                        return new Result(localCacheError);
                    }

                    // There's no need to use CreateDirectoryAccessibleByAuthUsers as these directories will inherit
                    // the ACLs used to create LocalCacheRoot
                    Directory.CreateDirectory(enlistment.GitObjectsRoot);
                    Directory.CreateDirectory(enlistment.GitPackRoot);
                    Directory.CreateDirectory(enlistment.BlobSizesRoot);

                    return this.CreateCloneUnderSparseIndexLock(tracer, enlistment, objectRequestor, refs, this.Branch);
                }
            }
        }

        private NamedPipeServer StartNamedPipe(ITracer tracer, GVFSEnlistment enlistment, out Result errorResult)
        {
            try
            {
                errorResult = new Result(true);
                return AllowAllLocksNamedPipeServer.Create(tracer, enlistment);
            }
            catch (PipeNameLengthException)
            {
                errorResult = new Result("Failed to clone. Path exceeds the maximum number of allowed characters");
                return null;
            }
        }

        private string GetCloneRoot(out string fullEnlistmentRootPathParameter)
        {
            fullEnlistmentRootPathParameter = null;

            try
            {
                string repoName = this.RepositoryURL.Substring(this.RepositoryURL.LastIndexOf('/') + 1);
                fullEnlistmentRootPathParameter =
                    string.IsNullOrWhiteSpace(this.EnlistmentRootPathParameter)
                    ? Path.Combine(Environment.CurrentDirectory, repoName)
                    : this.EnlistmentRootPathParameter;

                fullEnlistmentRootPathParameter = Path.GetFullPath(fullEnlistmentRootPathParameter);

                string errorMessage;
                string enlistmentRootPath;
                if (!GVFSPlatform.Instance.FileSystem.TryGetNormalizedPath(fullEnlistmentRootPathParameter, out enlistmentRootPath, out errorMessage))
                {
                    this.ReportErrorAndExit("Unable to determine normalized path of clone root: " + errorMessage);
                    return null;
                }

                return enlistmentRootPath;
            }
            catch (IOException e)
            {
                this.ReportErrorAndExit("Unable to determine clone root: " + e.ToString());
                return null;
            }
        }

        private void CheckKernelDriverSupported(string normalizedEnlistmentRootPath)
        {
            string warning;
            string error;
            if (!GVFSPlatform.Instance.KernelDriver.IsSupported(normalizedEnlistmentRootPath, out warning, out error))
            {
                this.ReportErrorAndExit($"Error: {error}");
            }
            else if (!string.IsNullOrEmpty(warning))
            {
                this.Output.WriteLine();
                this.Output.WriteLine($"WARNING: {warning}");
            }
        }

        private void CheckNotInsideExistingRepo(string normalizedEnlistmentRootPath)
        {
            string errorMessage;
            string existingEnlistmentRoot;
            if (GVFSPlatform.Instance.TryGetGVFSEnlistmentRoot(normalizedEnlistmentRootPath, out existingEnlistmentRoot, out errorMessage))
            {
                this.ReportErrorAndExit("Error: You can't clone inside an existing GVFS repo ({0})", existingEnlistmentRoot);
            }

            if (this.IsExistingPipeListening(normalizedEnlistmentRootPath))
            {
                this.ReportErrorAndExit($"Error: There is currently a GVFS.Mount process running for '{normalizedEnlistmentRootPath}'. This process must be stopped before cloning.");
            }
        }

        private bool TryDetermineLocalCacheAndInitializePaths(
            ITracer tracer,
            GVFSEnlistment enlistment,
            ServerGVFSConfig serverGVFSConfig,
            CacheServerInfo currentCacheServer,
            string localCacheRoot,
            out string errorMessage)
        {
            errorMessage = null;
            LocalCacheResolver localCacheResolver = new LocalCacheResolver(enlistment);

            string error;
            string localCacheKey;
            if (!localCacheResolver.TryGetLocalCacheKeyFromLocalConfigOrRemoteCacheServers(
                tracer,
                serverGVFSConfig,
                currentCacheServer,
                localCacheRoot,
                localCacheKey: out localCacheKey,
                errorMessage: out error))
            {
                errorMessage = "Error determining local cache key: " + error;
                return false;
            }

            EventMetadata metadata = new EventMetadata();
            metadata.Add("localCacheRoot", localCacheRoot);
            metadata.Add("localCacheKey", localCacheKey);
            metadata.Add(TracingConstants.MessageKey.InfoMessage, "Initializing cache paths");
            tracer.RelatedEvent(EventLevel.Informational, "CloneVerb_TryDetermineLocalCacheAndInitializePaths", metadata);

            enlistment.InitializeCachePathsFromKey(localCacheRoot, localCacheKey);

            return true;
        }

        private void BlockInvalidEndpointCacheServerUrl(string optionName, string url)
        {
            if (url != null && !CacheServerInfo.IsValidUrl(url))
            {
                this.ReportErrorAndExit($"Option '{optionName}' requires an absolute URL.");
            }
        }

        private Result CreateClone(
            ITracer tracer,
            GVFSEnlistment enlistment,
            GitObjectsHttpRequestor objectRequestor,
            GitRefs refs,
            string branch)
        {
            // The clone flow already resolved and validated the installed git version
            // (GVFSVerb.ValidateClientVersions -> CheckGitVersion, stored on the enlistment),
            // so parse that instead of shelling out for 'git --version' again inside Init. A
            // parse failure yields null, which conservatively omits the '--ref-format=files'
            // pin; TryInitRepo's reftable detection still catches the repo in that case.
            GitVersion.TryParseVersion(enlistment.GitVersion, out GitVersion installedGitVersion);

            Result initRepoResult = this.TryInitRepo(tracer, refs, enlistment, installedGitVersion);
            if (!initRepoResult.Success)
            {
                return initRepoResult;
            }

            PhysicalFileSystem fileSystem = new PhysicalFileSystem();
            string errorMessage;
            if (!this.TryCreateAlternatesFile(fileSystem, enlistment, out errorMessage))
            {
                return new Result("Error configuring alternate: " + errorMessage);
            }

            GitRepo gitRepo = new GitRepo(tracer, enlistment, fileSystem);
            GVFSContext context = new GVFSContext(tracer, fileSystem, gitRepo, enlistment);
            GVFSGitObjects gitObjects = new GVFSGitObjects(context, objectRequestor);
            string commitId = refs.GetTipCommitId(branch);
            GitProcess git = new GitProcess(enlistment);
            bool optimisticCheckout = LibGit2Repo.GetConfigBoolOrDefault(
                tracer,
                enlistment.WorkingDirectoryBackingRoot,
                GVFSConstants.GitConfig.OptimisticCloneCheckout,
                GVFSConstants.GitConfig.OptimisticCloneCheckoutDefault,
                git.TryGetBoolFromConfig);
            bool usedCachedCommit = optimisticCheckout && gitRepo.CommitAndRootTreeExists(commitId, out _);
            if (usedCachedCommit)
            {
                tracer.RelatedEvent(
                    EventLevel.Informational,
                    "Clone_UseCachedCommit",
                    new EventMetadata { { "CommitId", commitId } },
                    Keywords.Telemetry);
            }
            else if (!this.TryDownloadCommit(
                commitId,
                enlistment,
                objectRequestor,
                gitObjects,
                gitRepo,
                out errorMessage))
            {
                return new Result(errorMessage);
            }

            if (!GVFSVerb.TrySetRequiredGitConfigSettings(enlistment, out string configError))
            {
                return new Result("Unable to configure git repo: " + configError);
            }

            if (!GVFSVerb.TrySetOptionalGitConfigSettings(enlistment))
            {
                return new Result("Unable to configure git repo");
            }

            CacheServerResolver cacheServerResolver = new CacheServerResolver(tracer, enlistment);
            if (!cacheServerResolver.TrySaveUrlToLocalConfig(objectRequestor.CacheServer, out errorMessage))
            {
                return new Result("Unable to configure cache server: " + errorMessage);
            }

            if (!cacheServerResolver.TrySaveEndpointUrlsToLocalConfig(objectRequestor.CacheServer, out errorMessage))
            {
                return new Result("Unable to configure endpoint-specific cache servers: " + errorMessage);
            }

            string originBranchName = "origin/" + branch;
            GitProcess.Result createBranchResult = git.CreateBranchWithUpstream(branch, originBranchName);
            if (createBranchResult.ExitCodeIsFailure)
            {
                return new Result("Unable to create branch '" + originBranchName + "': " + createBranchResult.Errors + "\r\n" + createBranchResult.Output);
            }

            File.WriteAllText(
                Path.Combine(enlistment.WorkingDirectoryBackingRoot, GVFSConstants.DotGit.Head),
                "ref: refs/heads/" + branch);

            TryCloneStep downloadCommit = (out string error) => this.TryDownloadCommit(
                commitId,
                enlistment,
                objectRequestor,
                gitObjects,
                gitRepo,
                out error,
                checkLocalObjectCache: false);
            if (!TryPrepareRootAttributes(
                tracer,
                usedCachedCommit,
                (out string error) => this.TryDownloadRootGitAttributes(enlistment, gitObjects, gitRepo, out error),
                downloadCommit,
                out errorMessage,
                out bool rootRecoveryAttempted))
            {
                return new Result(errorMessage);
            }

            this.CreateGitScript(enlistment);

            string installHooksError;
            if (!HooksInstaller.InstallHooks(context, out installHooksError))
            {
                tracer.RelatedError(installHooksError);
                return new Result(installHooksError);
            }

            string downloadError = null;
            if (this.SparseIndex)
            {
                // Before the checkout, so that Git writes a sparse index at once and never writes a
                // full one. The hooks read the state file, which does not exist yet, so the checkout
                // sends no cone requests to the pipe of the clone.
                string sparseIndexError = this.PrepareSparseIndexCheckout(tracer, enlistment, git);
                if (sparseIndexError != null)
                {
                    return new Result(sparseIndexError);
                }
            }

            GitProcess.Result forceCheckoutResult = CheckoutWithCommitRetry(
                tracer,
                git,
                branch,
                optimisticCheckout,
                () => downloadCommit(out downloadError),
                out bool downloadFailed,
                allowCommitDownload: !rootRecoveryAttempted);
            if (downloadFailed)
            {
                return new Result(downloadError);
            }

            string checkoutError = GetCheckoutError(forceCheckoutResult, branch, optimisticCheckout);
            if (checkoutError != null)
            {
                tracer.RelatedError(checkoutError);
                return new Result(checkoutError);
            }

            if (this.SparseIndex)
            {
                // Last of the sparse-index steps, as for 'gvfs sparse-index --enable'.
                string sparseIndexError = this.FinishSparseIndexCheckout(tracer, enlistment, forceCheckoutResult, branch);
                if (sparseIndexError != null)
                {
                    return new Result(sparseIndexError);
                }
            }

            if (!RepoMetadata.TryInitialize(tracer, enlistment.DotGVFSRoot, out errorMessage))
            {
                tracer.RelatedError(errorMessage);
                return new Result(errorMessage);
            }

            try
            {
                RepoMetadata.Instance.SaveCloneMetadata(tracer, enlistment);
                this.LogEnlistmentInfoAndSetConfigValues(tracer, git, enlistment);
            }
            catch (Exception e)
            {
                tracer.RelatedError(e.ToString());
                return new Result(e.Message);
            }
            finally
            {
                RepoMetadata.Shutdown();
            }

            // Prepare the working directory folder for GVFS last to ensure that gvfs mount will fail if gvfs clone has failed
            Exception exception;
            string prepFileSystemError;
            if (!GVFSPlatform.Instance.KernelDriver.TryPrepareFolderForCallbacks(enlistment.WorkingDirectoryBackingRoot, out prepFileSystemError, out exception))
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add(nameof(prepFileSystemError), prepFileSystemError);
                if (exception != null)
                {
                    metadata.Add("Exception", exception.ToString());
                }

                tracer.RelatedError(metadata, $"{nameof(this.CreateClone)}: TryPrepareFolderForCallbacks failed");
                return new Result(prepFileSystemError);
            }

            return new Result(true);
        }

        /// <summary>
        /// Exit when <c>gvfs clone --sparse-index</c> must not run with the installed Git. See
        /// <see cref="SparseIndexOptIn.GetCloneRefusal"/>.
        /// </summary>
        private void CheckGitSupportsSparseIndex()
        {
            // Without a Git, TryCreateEnlistment reports that Git is not installed. The clone
            // checks again before its checkout that it runs the Git that this check accepted.
            string gitBinPath = GVFSPlatform.Instance.GitInstallation.GetInstalledGitBinPath();
            if (string.IsNullOrWhiteSpace(gitBinPath))
            {
                return;
            }

            string refusal = SparseIndexOptIn.GetCloneRefusal(
                () => new GitProcess(gitBinPath, workingDirectoryRoot: null).VersionBuildOptions(),
                gitBinPath,
                () => GitProcess.TryGetVersion(gitBinPath, out GitVersion version, out _) ? version.ToString() : null);
            if (refusal == null)
            {
                this.sparseIndexGitBinPath = gitBinPath;
                return;
            }

            using (JsonTracer tracer = new JsonTracer(GVFSConstants.GVFSEtwProviderName, "GVFSClone"))
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Succeeded", false);
                metadata.Add("Refused", true);
                metadata.Add(TracingConstants.MessageKey.ErrorMessage, refusal);
                tracer.RelatedEvent(EventLevel.Warning, SparseIndexResultEventName, metadata, Keywords.Telemetry);
            }

            this.ReportErrorAndExit(refusal);
        }

        /// <summary>
        /// Run <see cref="CreateClone"/>. With <see cref="SparseIndex"/>, hold the mount lock while
        /// it runs, as <c>gvfs sparse-index --enable</c> does, so that no mount and no other
        /// <c>gvfs sparse-index</c> runs while the clone writes the sparse-index state. Then
        /// record the result.
        /// </summary>
        private Result CreateCloneUnderSparseIndexLock(
            ITracer tracer,
            GVFSEnlistment enlistment,
            GitObjectsHttpRequestor objectRequestor,
            GitRefs refs,
            string branch)
        {
            if (!this.SparseIndex)
            {
                return this.CreateClone(tracer, enlistment, objectRequestor, refs, branch);
            }

            Result result;
            string mountLockPath = Path.Combine(enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.MountLock);
            try
            {
                using (FileBasedLock mountLock = GVFSPlatform.Instance.CreateFileBasedLock(new PhysicalFileSystem(), tracer, mountLockPath))
                {
                    result = mountLock.TryAcquireLock(out Exception lockError)
                        ? this.CreateClone(tracer, enlistment, objectRequestor, refs, branch)
                        : new Result($"Cannot take the mount lock '{mountLockPath}': {lockError?.Message}");
                }
            }
            catch (Exception e)
            {
                this.RecordSparseIndexResult(tracer, new Result(e.GetType().Name + ": " + e.Message));
                throw;
            }

            this.RecordSparseIndexResult(tracer, result);
            return result;
        }

        /// <summary>
        /// Record the result of the sparse-index steps of the clone: the steps before the checkout,
        /// the checkout, the steps after it, and the rest of <see cref="CreateClone"/>.
        /// </summary>
        private void RecordSparseIndexResult(ITracer tracer, Result result)
        {
            EventMetadata metadata = new EventMetadata();
            metadata.Add("Succeeded", result.Success);
            if (!result.Success)
            {
                metadata.Add(TracingConstants.MessageKey.ErrorMessage, result.ErrorMessage);
            }

            if (this.clonedIndex != null)
            {
                metadata.Add("EntryCount", this.clonedIndex.EntryCount);
                metadata.Add("SparseDirectoryCount", this.clonedIndex.SparseDirectoryCount);
                metadata.Add("TopLevelDirectoryCount", this.clonedIndex.TopLevelDirectories.Count);
            }

            tracer.RelatedEvent(result.Success ? EventLevel.Informational : EventLevel.Error, SparseIndexResultEventName, metadata, Keywords.Telemetry);
        }

        /// <summary>
        /// Set the sparse-index settings and write the root-only cone before the checkout of the
        /// clone. The modified paths of a new enlistment have only files of the root (the mount
        /// adds <c>.gitattributes</c>), and files of the root do not change a cone. So this is the
        /// cone that the mount builds from the modified paths of a new enlistment: the files of
        /// the root, and no directory.
        /// </summary>
        private string PrepareSparseIndexCheckout(ITracer tracer, GVFSEnlistment enlistment, GitProcess git)
        {
            // The checkout must run the Git that the check at the start of the clone accepted.
            if (!string.Equals(this.sparseIndexGitBinPath, enlistment.GitBinPath, StringComparison.OrdinalIgnoreCase))
            {
                return $"The Git of the clone ('{enlistment.GitBinPath}') is not the Git that the sparse-index check accepted ('{this.sparseIndexGitBinPath}'). Run the command again.";
            }

            string error = SparseIndexEnableSteps.SetSettings(tracer, git);
            if (error != null)
            {
                return error;
            }

            // Without directories, the cone does not depend on core.ignoreCase.
            ConePatternSet cone = ConeBuilder.BuildFromModifiedPaths(Array.Empty<string>(), ignoreCase: false);
            return SparseIndexEnableSteps.WriteConeFile(tracer, enlistment, cone);
        }

        /// <summary>
        /// After the checkout, check the index and the linked worktrees, and write the state file.
        /// Return null, or the reason that the clone fails.
        /// </summary>
        private string FinishSparseIndexCheckout(ITracer tracer, GVFSEnlistment enlistment, GitProcess.Result checkoutResult, string branch)
        {
            // GetCheckoutError accepts some failed checkouts. The state file must not record "on"
            // for an index that a failed checkout wrote.
            if (checkoutResult.ExitCodeIsFailure)
            {
                return GetCheckoutError(checkoutResult, branch, optimisticCheckout: true);
            }

            if (!GitIndexSummary.TryRead(enlistment.GitIndexPath, collectTopLevelDirectories: true, out GitIndexSummary index, out string indexError))
            {
                return "Cannot read the index after the checkout: " + indexError;
            }

            this.clonedIndex = index;

            // The hooks stop 'git worktree add' only after the state file exists.
            if (!GVFSEnlistment.TryGetKnownWorktreePaths(enlistment.DotGitRoot, out string[] worktrees, out string worktreeError, out _))
            {
                return "Cannot read the linked worktrees of the new enlistment: " + worktreeError;
            }

            if (worktrees.Length > 0)
            {
                return "A linked worktree was added to the new enlistment during the clone, and the sparse index does not support linked worktrees yet.";
            }

            string recordError = SparseIndexEnableSteps.WriteRecord(tracer, enlistment);
            if (recordError != null)
            {
                return recordError;
            }

            this.sparseIndexResult = SparseIndexOptIn.FormatCloneResult(index.EntryCount, index.SparseDirectoryCount, index.TopLevelDirectories.Count);
            return null;
        }

        // TODO(#1364): Don't call this method on POSIX platforms (or have it no-op on them)
        private void CreateGitScript(GVFSEnlistment enlistment)
        {
            FileInfo gitCmd = new FileInfo(Path.Combine(enlistment.PrimaryEnlistmentRoot, "git.cmd"));
            using (FileStream fs = gitCmd.Create())
            using (StreamWriter writer = new StreamWriter(fs))
            {
                writer.Write(
@"
@echo OFF
echo .
echo ^[105;30m
echo      This repo was cloned using GVFS, and the git repo is in the 'src' directory
echo      Switching you to the 'src' directory and rerunning your git command
echo                                                                                      [0m

@echo ON
cd src
git %*
");
            }

            gitCmd.Attributes = FileAttributes.Hidden;
        }

        private Result TryInitRepo(ITracer tracer, GitRefs refs, Enlistment enlistmentToInit, GitVersion installedGitVersion)
        {
            string repoPath = enlistmentToInit.WorkingDirectoryBackingRoot;
            GitProcess.Result initResult = GitProcess.Init(enlistmentToInit, installedGitVersion);
            if (initResult.ExitCodeIsFailure)
            {
                string error = string.Format("Could not init repo at to {0}: {1}", repoPath, initResult.Errors);
                tracer.RelatedError(error);
                return new Result(error);
            }

            // 'git init' above pins --ref-format=files when the installed git supports it (git
            // 2.45+), so init.defaultRefFormat=reftable cannot produce a reftable repo on a
            // supported git. This check remains as defense-in-depth: it covers the case where
            // the git version could not be determined (the pin is then omitted) and any repo
            // that reached v1 by another route. VFS for Git populates refs by writing
            // .git/packed-refs directly (below, and via GitRefs.ToPackedRefs) rather than
            // through git's ref backend, and a reftable repo ignores packed-refs - so such a
            // clone would silently produce an enlistment whose remote refs are invisible to
            // git. Fail fast with a clear error instead. A genuine config-read failure is also
            // fatal here: this is our own just-initialized repo, so a read error (as opposed to
            // the key being absent, which reports files-format) means its config is unreadable
            // and the clone cannot safely continue.
            GitProcess gitForFormatChecks = enlistmentToInit.CreateGitProcess();
            if (!RefStorage.TryIsReftableRepo(gitForFormatChecks, out bool isReftableRepo, out string refStorageReadError))
            {
                string readError = "Could not determine the new repository's ref storage format: " + refStorageReadError;
                tracer.RelatedError(readError);
                return new Result(readError);
            }
            else if (isReftableRepo)
            {
                tracer.RelatedError(RefStorage.UnsupportedReftableErrorMessage);
                return new Result(RefStorage.UnsupportedReftableErrorMessage);
            }

            // 'git init' above pins --object-format=sha1, so init.defaultObjectFormat=sha256
            // cannot produce a SHA256 repo on a supported git. This check remains as
            // defense-in-depth: it covers any pre-existing repo that reached v1 by another
            // route (e.g. an older GVFS build, or hand-edited config). A genuine
            // config-read failure is fatal here: this is our own just-initialized repo, so
            // a read error (as opposed to the key being absent, which reports SHA1) means
            // its config is unreadable and the clone cannot safely continue.
            if (!ObjectFormat.TryIsSha256Repo(gitForFormatChecks, out bool isSha256Repo, out string objectFormatReadError))
            {
                string readError = "Could not determine the new repository's object format: " + objectFormatReadError;
                tracer.RelatedError(readError);
                return new Result(readError);
            }
            else if (isSha256Repo)
            {
                tracer.RelatedError(ObjectFormat.UnsupportedSha256ErrorMessage);
                return new Result(ObjectFormat.UnsupportedSha256ErrorMessage);
            }

            try
            {
                GVFSPlatform.Instance.FileSystem.EnsureDirectoryIsOwnedByCurrentUser(enlistmentToInit.DotGitRoot);
            }
            catch (IOException e)
            {
                string error = string.Format("Could not ensure .git directory is owned by current user: {0}", e.Message);
                tracer.RelatedError(error);
                return new Result(error);
            }

            GitProcess.Result remoteAddResult = new GitProcess(enlistmentToInit).RemoteAdd("origin", enlistmentToInit.RepoUrl);
            if (remoteAddResult.ExitCodeIsFailure)
            {
                string error = string.Format("Could not add remote to {0}: {1}", repoPath, remoteAddResult.Errors);
                tracer.RelatedError(error);
                return new Result(error);
            }

            File.WriteAllText(
                Path.Combine(repoPath, GVFSConstants.DotGit.PackedRefs),
                refs.ToPackedRefs());

            return new Result(true);
        }

        private class Result
        {
            public Result(bool success)
            {
                this.Success = success;
                this.ErrorMessage = string.Empty;
            }

            public Result(string errorMessage)
            {
                this.Success = false;
                this.ErrorMessage = errorMessage;
            }

            public bool Success { get; }
            public string ErrorMessage { get; }
        }
    }
}
