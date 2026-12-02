using GVFS.Common;
using GVFS.Common.Http;
using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.DiskLayoutUpgrades;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace GVFS.CommandLine
{
    public class MountVerb : GVFSVerb.ForExistingEnlistment
    {
        private const string MountVerbName = "mount";
        private Process mountProcess;
        private volatile string currentMountProgress;

        public string Verbosity { get; set; }

        public string KeywordsCsv { get; set; }

        public static System.CommandLine.Command CreateCommand()
        {
            System.CommandLine.Command cmd = new System.CommandLine.Command("mount", "Mount a GVFS virtual repo");

            System.CommandLine.Argument<string> enlistmentArg = GVFSVerb.CreateEnlistmentPathArgument();
            cmd.Add(enlistmentArg);

            System.CommandLine.Option<string> verbosityOption = new System.CommandLine.Option<string>("--verbosity", new[] { "-v" })
            {
                Description = "Sets the verbosity of console logging. Accepts: Verbose, Informational, Warning, Error",
                DefaultValueFactory = (_) => GVFSConstants.VerbParameters.Mount.DefaultVerbosity,
            };
            cmd.Add(verbosityOption);

            System.CommandLine.Option<string> keywordsOption = new System.CommandLine.Option<string>("--keywords", new[] { "-k" })
            {
                Description = "A CSV list of logging filter keywords. Accepts: Any, Network",
                DefaultValueFactory = (_) => GVFSConstants.VerbParameters.Mount.DefaultKeywords,
            };
            cmd.Add(keywordsOption);

            System.CommandLine.Option<string> internalOption = GVFSVerb.CreateInternalParametersOption();
            cmd.Add(internalOption);

            GVFSVerb.SetActionForVerbWithEnlistment<MountVerb>(cmd, enlistmentArg, internalOption, defaultEnlistmentPathToCwd: true,
                (verb, result) =>
                {
                    verb.Verbosity = result.GetValue(verbosityOption) ?? "";
                    verb.KeywordsCsv = result.GetValue(keywordsOption) ?? "";
                });

            return cmd;
        }

        public bool SkipMountedCheck { get; set; }
        public bool SkipVersionCheck { get; set; }
        public bool SkipInstallHooks { get; set; }
        public CacheServerInfo ResolvedCacheServer { get; set; }
        public ServerGVFSConfig DownloadedGVFSConfig { get; set; }

        protected override string VerbName
        {
            get { return MountVerbName; }
        }

        public override void InitializeDefaultParameterValues()
        {
            this.Verbosity = GVFSConstants.VerbParameters.Mount.DefaultVerbosity;
            this.KeywordsCsv = GVFSConstants.VerbParameters.Mount.DefaultKeywords;
        }

        protected override void PreCreateEnlistment()
        {
            string errorMessage;
            string enlistmentRoot;

            // Always check if the given path is a worktree first, before
            // falling back to the standard .gvfs/ walk-up. A worktree dir
            // may be under the enlistment tree, so TryGetGVFSEnlistmentRoot
            // can succeed by walking up — but we still need worktree-specific handling.
            string pathToCheck = string.IsNullOrEmpty(this.EnlistmentRootPathParameter)
                ? Environment.CurrentDirectory
                : this.EnlistmentRootPathParameter;

            string worktreeError;
            GVFSEnlistment.WorktreeInfo wtInfo = GVFSEnlistment.TryGetWorktreeInfo(pathToCheck, out worktreeError);
            if (worktreeError != null)
            {
                this.ReportErrorAndExit("Error: failed to check worktree status for '{0}': {1}", pathToCheck, worktreeError);
            }

            if (wtInfo?.SharedGitDir != null)
            {
                // This is a worktree mount request. Find the primary enlistment root.
                enlistmentRoot = wtInfo.GetEnlistmentRoot();

                if (enlistmentRoot == null)
                {
                    this.ReportErrorAndExit("Error: could not determine enlistment root for worktree '{0}'", pathToCheck);
                }

                // Check the worktree-specific pipe, not the primary
                if (!this.SkipMountedCheck)
                {
                    string worktreePipeName = GVFSPlatform.Instance.GetNamedPipeName(enlistmentRoot) + wtInfo.PipeSuffix;
                    using (NamedPipeClient pipeClient = new NamedPipeClient(worktreePipeName))
                    {
                        if (pipeClient.Connect(500))
                        {
                            this.ReportErrorAndExit(tracer: null, exitCode: ReturnCode.Success, error: $"The worktree at '{wtInfo.WorktreePath}' is already mounted.");
                        }
                    }
                }
            }
            else if (!GVFSPlatform.Instance.TryGetGVFSEnlistmentRoot(this.EnlistmentRootPathParameter, out enlistmentRoot, out errorMessage))
            {
                this.ReportErrorAndExit("Error: '{0}' is not a valid GVFS enlistment", this.EnlistmentRootPathParameter);
            }
            else
            {
                // Primary enlistment — check primary pipe as before
                if (!this.SkipMountedCheck)
                {
                    if (this.IsExistingPipeListening(enlistmentRoot))
                    {
                        this.ReportErrorAndExit(tracer: null, exitCode: ReturnCode.Success, error: $"The repo at '{enlistmentRoot}' is already mounted.");
                    }
                }
            }

            string diskLayoutError;
            ReturnCode diskLayoutReturnCode;
            if (!DiskLayoutUpgrade.TryRunAllUpgrades(enlistmentRoot, out diskLayoutError, out diskLayoutReturnCode))
            {
                if (diskLayoutReturnCode == ReturnCode.MissingDiskLayoutVersion)
                {
                    this.ReportErrorAndExit(tracer: null, exitCode: diskLayoutReturnCode, error: "Error: " + diskLayoutError);
                }
                else
                {
                    string upgradeErrorMessage = "Failed to upgrade repo disk layout.";
                    if (!string.IsNullOrWhiteSpace(diskLayoutError))
                    {
                        upgradeErrorMessage += " " + diskLayoutError;
                    }

                    this.ReportErrorAndExit(upgradeErrorMessage + " " + ConsoleHelper.GetGVFSLogMessage(enlistmentRoot));
                }
            }

            string error;
            ReturnCode returnCode;
            if (!DiskLayoutUpgrade.TryCheckDiskLayoutVersion(tracer: null, enlistmentRoot: enlistmentRoot, error: out error, returnCode: out returnCode))
            {
                this.ReportErrorAndExit(tracer: null, exitCode: returnCode, error: "Error: " + error);
            }
        }

        protected override void Execute(GVFSEnlistment enlistment)
        {
            string errorMessage = null;
            string mountExecutableLocation = null;
            using (JsonTracer tracer = new JsonTracer(10766, GVFSConstants.GVFSEtwProviderName, "ExecuteMount"))
            {
                // Validate these before handing them to the background process
                // which cannot tell the user when they are bad
                this.ValidateEnumArgs();

                CacheServerInfo cacheServerFromConfig = CacheServerResolver.GetCacheServerFromConfig(enlistment);

                tracer.AddLogFileEventListener(
                    GVFSEnlistment.GetNewGVFSLogFileName(enlistment.GVFSLogsRoot, GVFSConstants.LogFileTypes.MountVerb),
                    EventLevel.Verbose,
                    Keywords.Any);
                tracer.WriteStartEvent(
                    enlistment.PrimaryEnlistmentRoot,
                    enlistment.RepoUrl,
                    cacheServerFromConfig.Url,
                    new EventMetadata
                    {
                        { "Unattended", this.Unattended },
                        { "IsElevated", GVFSPlatform.Instance.IsElevated() },
                        { "NamedPipeName", enlistment.NamedPipeName },
                        { nameof(this.EnlistmentRootPathParameter), this.EnlistmentRootPathParameter },
                    });

                if (!GVFSPlatform.Instance.KernelDriver.IsReady(tracer, enlistment.WorkingDirectoryRoot, this.Output, out errorMessage))
                {
                    tracer.RelatedEvent(10767,
                        EventLevel.Informational,
                        $"{nameof(MountVerb)}_{nameof(this.Execute)}_EnablingKernelDriverViaService",
                        new EventMetadata
                        {
                            { "KernelDriver.IsReady_Error", errorMessage },
                            { TracingConstants.MessageKey.InfoMessage, "Service will retry" }
                        });

                    if (!this.ShowStatusWhileRunning(
                        () => { return this.TryEnableAndAttachPrjFltThroughService(enlistment.WorkingDirectoryRoot, out errorMessage); },
                        $"Attaching ProjFS to volume"))
                    {
                        this.ReportErrorAndExit(tracer, ReturnCode.FilterError, errorMessage);
                    }
                }

                // Verify mount executable exists before launching
                mountExecutableLocation = Path.Combine(ProcessHelper.GetCurrentProcessLocation(), GVFSPlatform.Instance.Constants.MountExecutableName);
                if (!File.Exists(mountExecutableLocation))
                {
                    this.ReportErrorAndExit(tracer, $"Could not find {GVFSPlatform.Instance.Constants.MountExecutableName}. You may need to reinstall GVFS.");
                }

                if (!this.ShowStatusWhileRunning(
                    () => { return this.TryMount(tracer, enlistment, mountExecutableLocation, out errorMessage); },
                    getMessage: () => this.currentMountProgress,
                    "Mounting",
                    enlistment.WorkingDirectoryRoot))
                {
                    ReturnCode mountExitCode = ReturnCode.GenericError;
                    if (this.mountProcess != null)
                    {
                        try
                        {
                            if (!this.mountProcess.HasExited)
                            {
                                this.mountProcess.WaitForExit(1000);
                            }

                            if (this.mountProcess.HasExited)
                            {
                                // TryMount already reported a failure, so a child exit
                                // code of Success (0) is itself abnormal (e.g. the
                                // mount process exited before its named pipe was
                                // ready). Reporting Success here would make gvfs
                                // mount's own exit code say the mount worked when it
                                // did not, so keep the GenericError default instead.
                                mountExitCode = GetMountFailureReturnCode(this.mountProcess.ExitCode);
                            }
                        }
                        catch (InvalidOperationException)
                        {
                        }
                        finally
                        {
                            this.mountProcess.Dispose();
                            this.mountProcess = null;
                        }
                    }

                    this.ReportErrorAndExit(tracer, mountExitCode, errorMessage);
                }

                this.mountProcess?.Dispose();
                this.mountProcess = null;

                if (!this.Unattended)
                {
                    tracer.RelatedInfo(10768, $"{nameof(this.Execute)}: Registering for automount");

                    if (this.ShowStatusWhileRunning(
                        () => { return this.RegisterMount(enlistment, out errorMessage); },
                        "Registering for automount"))
                    {
                        tracer.RelatedInfo(10769, $"{nameof(this.Execute)}: Registered for automount");
                    }
                    else
                    {
                        this.Output.WriteLine("    WARNING: " + errorMessage);
                        tracer.RelatedInfo(10770, $"{nameof(this.Execute)}: Failed to register for automount");
                    }
                }
            }
        }

        internal static ReturnCode GetMountFailureReturnCode(int childExitCode)
        {
            ReturnCode returnCode = (ReturnCode)childExitCode;
            return returnCode == ReturnCode.Success ? ReturnCode.GenericError : returnCode;
        }

        private bool TryMount(ITracer tracer, GVFSEnlistment enlistment, string mountExecutableLocation, out string errorMessage)
        {
            const string ParamPrefix = "--";

            // For worktrees, pass the worktree path so GVFS.Mount.exe creates the right enlistment
            string mountPath = enlistment.IsWorktree
                ? enlistment.WorkingDirectoryRoot
                : enlistment.PrimaryEnlistmentRoot;

            tracer.RelatedInfo(10771, $"{nameof(this.TryMount)}: Launching background process('{mountExecutableLocation}') for {mountPath}");

            this.mountProcess = GVFSPlatform.Instance.StartBackgroundVFS4GProcess(
                tracer,
                mountExecutableLocation,
                new[]
                {
                    mountPath,
                    ParamPrefix + GVFSConstants.VerbParameters.Mount.Verbosity,
                    this.Verbosity,
                    ParamPrefix + GVFSConstants.VerbParameters.Mount.Keywords,
                    this.KeywordsCsv,
                    ParamPrefix + GVFSConstants.VerbParameters.Mount.StartedByService,
                    this.StartedByService.ToString(),
                    ParamPrefix + GVFSConstants.VerbParameters.Mount.StartedByVerb,
                    true.ToString()
                });

            tracer.RelatedInfo(10772, $"{nameof(this.TryMount)}: Waiting for repo to be mounted");

            Process process = this.mountProcess;
            Func<GVFSEnlistment.MountProcessSnapshot> snapshot = () =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        return new GVFSEnlistment.MountProcessSnapshot(process.Id, hasExited: false, exitCode: 0);
                    }

                    return new GVFSEnlistment.MountProcessSnapshot(process.Id, hasExited: true, exitCode: process.ExitCode);
                }
                catch (InvalidOperationException)
                {
                    // Process object disposed or not started — treat as exited.
                    return new GVFSEnlistment.MountProcessSnapshot(processId: 0, hasExited: true, exitCode: -1);
                }
            };

            return GVFSEnlistment.WaitUntilMounted(
                tracer,
                enlistment.NamedPipeName,
                enlistment.WorkingDirectoryRoot,
                this.Unattended,
                snapshot,
                out errorMessage,
                onProgress: progress => this.currentMountProgress = progress);
        }

        private bool RegisterMount(GVFSEnlistment enlistment, out string errorMessage)
        {
            errorMessage = string.Empty;

            NamedPipeMessages.RegisterRepoRequest request = new NamedPipeMessages.RegisterRepoRequest();

            // Worktree mounts register with their worktree path so they can be
            // listed and unregistered independently of the primary enlistment.
            request.EnlistmentRoot = enlistment.IsWorktree
                ? enlistment.WorkingDirectoryRoot
                : enlistment.PrimaryEnlistmentRoot;

            request.OwnerSID = GVFSPlatform.Instance.GetCurrentUser();

            using (NamedPipeClient client = new NamedPipeClient(this.ServicePipeName))
            {
                if (!client.Connect())
                {
                    errorMessage = "Unable to register repo because GVFS.Service is not responding.";
                    return false;
                }

                try
                {
                    client.SendRequest(request.ToMessage());
                    NamedPipeMessages.Message response = client.ReadResponse();
                    if (response.Header == NamedPipeMessages.RegisterRepoRequest.Response.Header)
                    {
                        NamedPipeMessages.RegisterRepoRequest.Response message = NamedPipeMessages.RegisterRepoRequest.Response.FromMessage(response);

                        if (!string.IsNullOrEmpty(message.ErrorMessage))
                        {
                            errorMessage = message.ErrorMessage;
                            return false;
                        }

                        if (message.State != NamedPipeMessages.CompletionState.Success)
                        {
                            errorMessage = "Unable to register repo. " + errorMessage;
                            return false;
                        }
                        else
                        {
                            return true;
                        }
                    }
                    else
                    {
                        errorMessage = string.Format("GVFS.Service responded with unexpected message: {0}", response);
                        return false;
                    }
                }
                catch (BrokenPipeException e)
                {
                    errorMessage = "Unable to communicate with GVFS.Service: " + e.ToString();
                    return false;
                }
            }
        }

        private void ValidateEnumArgs()
        {
            if (!Enum.TryParse(this.KeywordsCsv, out Keywords _))
            {
                this.ReportErrorAndExit("Error: Invalid logging filter keywords: " + this.KeywordsCsv);
            }

            if (!Enum.TryParse(this.Verbosity, out EventLevel _))
            {
                this.ReportErrorAndExit("Error: Invalid logging verbosity: " + this.Verbosity);
            }
        }
    }
}