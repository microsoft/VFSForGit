using GVFS.Common;
using GVFS.Common.Database;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.NamedPipes;
using GVFS.Common.Sparse;
using GVFS.Common.Tracing;
using GVFS.Virtualization.Projection;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace GVFS.CommandLine
{
    /// <summary>
    /// Turns the automatic sparse index on and off, and shows its state. See
    /// <see cref="SparseIndexOptIn"/> for the decisions and the configuration sequence.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The projection reads <c>gvfs.auto-sparse-index</c> when the mount starts, so enable and
    /// disable unmount the enlistment, change the settings, and mount it again.
    /// </para>
    /// <para>
    /// The mount's cone manager owns the cone file while it runs. When the verb changes the
    /// cone of a running mount, it does it as a Git command does: it takes the GVFS lock for its
    /// own process, and it sends the cone requests of the hooks (<c>ConeApply</c> and
    /// <c>ConeWiden</c>) with its process id. The mount then writes the cone file and runs
    /// <c>git sparse-checkout reapply</c> itself, so it does not see a change outside the mount.
    /// The verb writes the cone file only while the enlistment is not mounted.
    /// </para>
    /// </remarks>
    public class SparseIndexVerb : GVFSVerb.ForExistingEnlistment
    {
        private const int PipeConnectTimeoutMs = 500;

        public bool Enable { get; set; }

        public bool Disable { get; set; }

        public bool Status { get; set; }

        protected override string VerbName => SparseIndexOptIn.VerbName;

        public static System.CommandLine.Command CreateCommand()
        {
            System.CommandLine.Command cmd = new System.CommandLine.Command(
                SparseIndexOptIn.VerbName,
                "Turn the automatic sparse index on or off, or show its state. The sparse index is off by default.");

            System.CommandLine.Argument<string> enlistmentArg = GVFSVerb.CreateEnlistmentPathArgument();
            cmd.Add(enlistmentArg);

            System.CommandLine.Option<bool> enableOption = new System.CommandLine.Option<bool>(SparseIndexOptIn.EnableOption)
            {
                Description = "Turn the sparse index on. This needs a Git that reports 'feature: vfs-sparse-index'. The enlistment is unmounted, configured, mounted, and its index is collapsed.",
            };
            cmd.Add(enableOption);

            System.CommandLine.Option<bool> disableOption = new System.CommandLine.Option<bool>(SparseIndexOptIn.DisableOption)
            {
                Description = "Turn the sparse index off and make the index full. This also works while the enlistment is not mounted, with any supported Git.",
            };
            cmd.Add(disableOption);

            System.CommandLine.Option<bool> statusOption = new System.CommandLine.Option<bool>(SparseIndexOptIn.StatusOption)
            {
                Description = "Show the state of the sparse index. This is the default.",
            };
            cmd.Add(statusOption);

            System.CommandLine.Option<string> internalOption = GVFSVerb.CreateInternalParametersOption();
            cmd.Add(internalOption);

            GVFSVerb.SetActionForVerbWithEnlistment<SparseIndexVerb>(cmd, enlistmentArg, internalOption, defaultEnlistmentPathToCwd: true,
                (verb, result) =>
                {
                    verb.Enable = result.GetValue(enableOption);
                    verb.Disable = result.GetValue(disableOption);
                    verb.Status = result.GetValue(statusOption);
                });

            return cmd;
        }

        protected override void Execute(GVFSEnlistment enlistment)
        {
            int actions = (this.Enable ? 1 : 0) + (this.Disable ? 1 : 0) + (this.Status ? 1 : 0);
            if (actions > 1)
            {
                this.ReportErrorAndExit($"Use only one of {SparseIndexOptIn.EnableOption}, {SparseIndexOptIn.DisableOption}, and {SparseIndexOptIn.StatusOption}.");
            }

            if (enlistment.IsWorktree)
            {
                this.ReportErrorAndExit($"Error: 'gvfs {SparseIndexOptIn.VerbName}' does not support a linked worktree. Run it in the primary enlistment.");
            }

            using (JsonTracer tracer = new JsonTracer(GVFSConstants.GVFSEtwProviderName, "SparseIndex"))
            {
                tracer.AddLogFileEventListener(
                    GVFSEnlistment.GetNewGVFSLogFileName(enlistment.GVFSLogsRoot, GVFSConstants.LogFileTypes.SparseIndex),
                    EventLevel.Informational,
                    Keywords.Any);
                tracer.WriteStartEvent(
                    enlistment.PrimaryEnlistmentRoot,
                    enlistment.RepoUrl,
                    CacheServerResolver.GetUrlFromConfig(enlistment),
                    new EventMetadata
                    {
                        { nameof(this.Enable), this.Enable },
                        { nameof(this.Disable), this.Disable },
                    });

                if (this.Enable)
                {
                    this.EnableSparseIndex(tracer, enlistment);
                }
                else if (this.Disable)
                {
                    this.DisableSparseIndex(tracer, enlistment);
                }
                else
                {
                    this.WriteStatus(tracer, enlistment);
                }
            }
        }

        private static bool ReadBool(GitProcess git, string name, bool defaultValue, out bool readable)
        {
            if (git.TryGetBoolFromConfig(name, out bool? value, out _))
            {
                readable = true;
                return value ?? defaultValue;
            }

            readable = false;
            return defaultValue;
        }

        private static bool HasLinkedWorktrees(GVFSEnlistment enlistment)
        {
            string worktrees = Path.Combine(enlistment.DotGitRoot, "worktrees");
            return Directory.Exists(worktrees) && Directory.EnumerateDirectories(worktrees).Any();
        }

        private static void DeleteFileIfExists(string path)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        private void EnableSparseIndex(ITracer tracer, GVFSEnlistment enlistment)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            GitProcess git = new GitProcess(enlistment);
            bool gitSupportsSparseIndex = AutoSparseIndexConeManager.GitSupportsSparseIndex(git.VersionBuildOptions());
            string refusal = SparseIndexOptIn.GetEnableRefusal(
                gitSupportsSparseIndex,
                enlistment.GitBinPath,
                this.GetGitVersion(enlistment),
                enlistment.IsWorktree,
                HasLinkedWorktrees(enlistment),
                this.CountSparseFolders(enlistment));
            if (refusal != null)
            {
                this.ReportErrorAndExit(tracer, refusal);
            }

            State state = this.ReadState(enlistment, git, collectTopLevelDirectories: false);
            uint? entriesBefore = state.Index?.EntryCount;

            bool settingsComplete = state.AutoSparseIndex == true && state.CoreSparseCheckout && state.ConeModeSetting && state.IndexSparse && state.ConeFile == SparseIndexOptIn.ConeFileKind.Cone;
            if (!settingsComplete || state.ConeManager != SparseIndexOptIn.ConeManagerState.Active)
            {
                bool wasMounted = state.ConeManager != SparseIndexOptIn.ConeManagerState.NotMounted;
                if (wasMounted)
                {
                    this.Unmount(tracer);
                }

                this.WriteMessage(tracer, "Turning on the sparse index");
                foreach (KeyValuePair<string, string> setting in SparseIndexOptIn.EnableSettings)
                {
                    GitProcess.Result result = git.SetInLocalConfig(setting.Key, setting.Value);
                    if (result.ExitCodeIsFailure)
                    {
                        this.ReportErrorAndExit(tracer, $"Error: Cannot set {setting.Key}: {result.Errors}{Environment.NewLine}{this.GetUndoMessage()}");
                    }
                }

                this.WriteConeFileOfModifiedPaths(tracer, enlistment, git);
                this.MountOrExit(tracer, skipVersionCheck: wasMounted);
            }

            // The mount does not apply the cone when it starts. Without this request, the index
            // stays full until a Git command that holds the GVFS lock reads it.
            this.WriteMessage(tracer, "Collapsing the index");
            string reply = this.SendConeRequestsUnderLock(
                tracer,
                enlistment,
                $"gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.EnableOption}",
                pid => new[] { new NamedPipeMessages.Message(NamedPipeMessages.ConeManagement.ApplyRequest, new NamedPipeMessages.ConeManagement.ApplyParameters(pid).ToBody()) });
            if (reply != NamedPipeMessages.ConeManagement.SuccessResult)
            {
                this.ReportErrorAndExit(
                    tracer,
                    $"Error: The sparse index is on, but the mount did not collapse the index (reply '{reply}'). " +
                    "The next Git command that writes the index collapses it. For details, see the mount log." + Environment.NewLine +
                    this.GetUndoMessage());
            }

            this.WriteResult(tracer, enlistment, "The sparse index is on.", entriesBefore, stopwatch);
        }

        private void DisableSparseIndex(ITracer tracer, GVFSEnlistment enlistment)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            GitProcess git = new GitProcess(enlistment);
            State state = this.ReadState(enlistment, git, collectTopLevelDirectories: true);
            uint? entriesBefore = state.Index?.EntryCount;
            bool isOff = SparseIndexOptIn.IsOff(state.AutoSparseIndex, state.ConeModeSetting, state.IndexSparse, state.ConeFile, state.Index?.IsSparse ?? true);
            SparseIndexOptIn.DisableMethod method = SparseIndexOptIn.ChooseDisableMethod(isOff, state.ConeManager);
            tracer.RelatedInfo($"{nameof(SparseIndexOptIn.DisableMethod)}: {method}, {nameof(SparseIndexOptIn.ConeManagerState)}: {state.ConeManager}");

            if (method == SparseIndexOptIn.DisableMethod.AlreadyOff)
            {
                this.WriteMessage(tracer, "The sparse index is already off.");
                return;
            }

            bool wasMounted = state.ConeManager != SparseIndexOptIn.ConeManagerState.NotMounted;
            List<List<string>> widenRequests = null;
            if (method == SparseIndexOptIn.DisableMethod.WidenThroughMount)
            {
                if (state.Index == null)
                {
                    this.ReportErrorAndExit(tracer, "Error: " + state.IndexError + " Nothing was changed.");
                }

                try
                {
                    widenRequests = SparseIndexOptIn.GetWidenAllRequests(state.Index.TopLevelDirectories);
                }
                catch (ArgumentException e)
                {
                    // The mount cannot add such a directory to the cone, but Git can expand the
                    // index without the mount.
                    this.WriteMessage(tracer, e.Message + " The index is made full while the enlistment is not mounted.");
                    method = SparseIndexOptIn.DisableMethod.ExpandWithoutMount;
                }
            }

            if (method == SparseIndexOptIn.DisableMethod.WidenThroughMount)
            {
                this.WidenToAllDirectoriesThroughMount(tracer, enlistment, state.Index.TopLevelDirectories.Count, widenRequests);
                this.Unmount(tracer);
            }
            else
            {
                if (wasMounted)
                {
                    this.Unmount(tracer);
                }

                this.ExpandIndexWithoutMount(tracer, enlistment, git);
            }

            this.WriteMessage(tracer, "Turning off the sparse index");
            foreach (string setting in SparseIndexOptIn.DisableSettings)
            {
                git.DeleteFromLocalConfig(setting);
            }

            List<string> stillOn = new List<string>();
            foreach (string setting in SparseIndexOptIn.DisableSettings)
            {
                if (ReadBool(git, setting, defaultValue: false, out bool readable) || !readable)
                {
                    stillOn.Add(setting);
                }
            }

            string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(enlistment);
            try
            {
                DeleteFileIfExists(sparseCheckoutPath);
                DeleteFileIfExists(sparseCheckoutPath + ConeFileWriter.BackupExtension);
                DeleteFileIfExists(Path.Combine(enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.ConeChangePending));

                // The persisted projection can be a copy of the sparse index. With the feature
                // off, the projection refuses a sparse-directory entry, so the next mount must
                // build the projection from the full index.
                DeleteFileIfExists(Path.Combine(enlistment.DotGVFSRoot, GitIndexProjection.ProjectionIndexBackupName));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                this.ReportErrorAndExit(tracer, $"Error: The index is full, but a file of the sparse index cannot be deleted: {e.Message}. Delete it, and then run 'gvfs mount'.");
            }

            if (stillOn.Count > 0)
            {
                this.WriteMessage(
                    tracer,
                    $"Warning: These settings are still true or cannot be read, maybe from another config file: {string.Join(", ", stillOn)}. " +
                    "Remove them, so that Git does not use a sparse index.");
            }

            if (wasMounted)
            {
                this.MountOrExit(tracer, skipVersionCheck: true);
                this.WriteResult(tracer, enlistment, "The sparse index is off.", entriesBefore, stopwatch);
            }
            else
            {
                this.WriteResult(tracer, enlistment, "The sparse index is off. Run 'gvfs mount' to mount the enlistment.", entriesBefore, stopwatch);
            }
        }

        /// <summary>
        /// Make the mount's cone include every directory, with the feature still on, so that the
        /// mount makes the index full. Git refuses to leave cone mode or the sparse index under a
        /// virtual file system while the index has sparse-directory entries, because a file that
        /// a sparse-directory entry hides can then come back.
        /// </summary>
        private void WidenToAllDirectoriesThroughMount(ITracer tracer, GVFSEnlistment enlistment, int directoryCount, List<List<string>> requests)
        {
            this.WriteMessage(tracer, string.Format(CultureInfo.InvariantCulture, "Adding all {0} top-level directories to the cone", directoryCount));
            string reply = NamedPipeMessages.ConeManagement.SuccessResult;
            if (requests.Count > 0)
            {
                reply = this.SendConeRequestsUnderLock(
                    tracer,
                    enlistment,
                    $"gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}",
                    pid => requests.Select(paths => new NamedPipeMessages.Message(
                        NamedPipeMessages.ConeManagement.WidenRequest,
                        new NamedPipeMessages.ConeManagement.WidenParameters(pid, paths).ToBody())).ToArray(),
                    verifyBeforeRelease: () => this.TryReadIndex(enlistment, collectTopLevelDirectories: false, out GitIndexSummary full, out string error) && !full.IsSparse);
            }

            if (reply != NamedPipeMessages.ConeManagement.SuccessResult)
            {
                this.ReportErrorAndExit(
                    tracer,
                    $"Error: The mount did not make the index full (reply '{reply}'). The sparse index is still on. For details, see the mount log.");
            }
        }

        private void ExpandIndexWithoutMount(ITracer tracer, GVFSEnlistment enlistment, GitProcess git)
        {
            if (!this.TryReadIndex(enlistment, collectTopLevelDirectories: false, out GitIndexSummary index, out string error))
            {
                this.ReportErrorAndExit(tracer, "Error: " + error);
            }

            if (!index.IsSparse)
            {
                return;
            }

            this.WriteMessage(tracer, string.Format(CultureInfo.InvariantCulture, "Expanding the {0} sparse-directory entries of the index", index.SparseDirectoryCount));
            GitProcess.Result result = git.ExpandSparseIndexWithoutMount();
            if (result.ExitCodeIsFailure ||
                !this.TryReadIndex(enlistment, collectTopLevelDirectories: false, out index, out error) ||
                index.IsSparse)
            {
                this.ReportErrorAndExit(
                    tracer,
                    $"Error: Git did not make the index full. The sparse index is still on. {result.Errors}{error}");
            }
        }

        private void WriteConeFileOfModifiedPaths(ITracer tracer, GVFSEnlistment enlistment, GitProcess git)
        {
            PhysicalFileSystem fileSystem = new PhysicalFileSystem();
            string databasePath = Path.Combine(enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.Databases.ModifiedPaths);
            if (!ModifiedPathsDatabase.TryLoadOrCreate(tracer, databasePath, fileSystem, out ModifiedPathsDatabase modifiedPaths, out string error))
            {
                this.ReportErrorAndExit(tracer, $"Error: Cannot read the modified paths: {error}{Environment.NewLine}{this.GetUndoMessage()}");
            }

            ConePatternSet cone;
            using (modifiedPaths)
            {
                bool ignoreCase = ReadBool(git, GitConfigSetting.CoreIgnoreCaseName, defaultValue: false, out _);
                try
                {
                    // The same cone that the mount writes at its first apply.
                    cone = ConeBuilder.BuildFromModifiedPaths(modifiedPaths.GetAllModifiedPaths(), ignoreCase);
                }
                catch (ArgumentException e)
                {
                    this.ReportErrorAndExit(tracer, $"Error: {e.Message}{Environment.NewLine}{this.GetUndoMessage()}");
                    return;
                }
            }

            string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(enlistment);
            Directory.CreateDirectory(Path.GetDirectoryName(sparseCheckoutPath));
            ConeFileWriteResult writeResult = new ConeFileWriter(fileSystem).Write(sparseCheckoutPath, cone, out string backupPath, out Exception writeError);
            if (writeResult == ConeFileWriteResult.Failed)
            {
                this.ReportErrorAndExit(tracer, $"Error: Cannot write '{sparseCheckoutPath}': {writeError?.Message}{Environment.NewLine}{this.GetUndoMessage()}");
            }

            if (backupPath != null)
            {
                fileSystem.TryDeleteFile(backupPath);
            }
        }

        /// <summary>
        /// Take the GVFS lock for this process, send the cone requests, and release the lock.
        /// The mount applies a cone request only for the process that holds the GVFS lock.
        /// </summary>
        /// <returns>The reply of the first request that did not succeed, or the success reply.</returns>
        private string SendConeRequestsUnderLock(
            ITracer tracer,
            GVFSEnlistment enlistment,
            string fullCommand,
            Func<string, NamedPipeMessages.Message[]> createRequests,
            Func<bool> verifyBeforeRelease = null)
        {
            int pid = Process.GetCurrentProcess().Id;
            bool isElevated = GVFSPlatform.Instance.IsElevated();
            using (NamedPipeClient pipeClient = new NamedPipeClient(enlistment.NamedPipeName))
            {
                if (!pipeClient.Connect())
                {
                    this.ReportErrorAndExit(tracer, "Error: Cannot connect to the mount. Run 'gvfs status' to check that the enlistment is mounted.");
                }

                if (!GVFSLock.TryAcquireGVFSLockForProcess(
                        this.Unattended,
                        pipeClient,
                        fullCommand,
                        pid,
                        isElevated,
                        isConsoleOutputRedirectedToFile: Console.IsOutputRedirected,
                        checkAvailabilityOnly: false,
                        gvfsEnlistmentRoot: enlistment.PrimaryEnlistmentRoot,
                        gitCommandSessionId: string.Empty,
                        result: out string lockResult))
                {
                    this.ReportErrorAndExit(tracer, "Error: Cannot take the GVFS lock. " + lockResult);
                }

                string reply = NamedPipeMessages.ConeManagement.SuccessResult;
                try
                {
                    foreach (NamedPipeMessages.Message request in createRequests(pid.ToString(CultureInfo.InvariantCulture)))
                    {
                        pipeClient.SendRequest(request);
                        reply = pipeClient.ReadResponse()?.Header;
                        EventMetadata metadata = new EventMetadata();
                        metadata.Add("Request", request.Header);
                        metadata.Add("Reply", reply);
                        tracer.RelatedEvent(EventLevel.Informational, "ConeRequest", metadata);
                        if (reply != NamedPipeMessages.ConeManagement.SuccessResult)
                        {
                            break;
                        }
                    }

                    if (reply == NamedPipeMessages.ConeManagement.SuccessResult && verifyBeforeRelease != null && !verifyBeforeRelease())
                    {
                        reply = "index is still sparse";
                    }
                }
                finally
                {
                    GVFSLock.ReleaseGVFSLock(
                        this.Unattended,
                        pipeClient,
                        fullCommand,
                        pid,
                        isElevated,
                        isConsoleOutputRedirectedToFile: Console.IsOutputRedirected,
                        responseHandler: _ => { },
                        gvfsEnlistmentRoot: enlistment.PrimaryEnlistmentRoot);
                }

                return reply;
            }
        }

        private void MountOrExit(ITracer tracer, bool skipVersionCheck)
        {
            using (StringWriter mountOutput = new StringWriter())
            {
                ReturnCode returnCode = ReturnCode.GenericError;
                bool mounted = this.ShowStatusWhileRunning(
                    () =>
                    {
                        returnCode = this.ExecuteGVFSVerb<MountVerb>(
                            tracer,
                            verb =>
                            {
                                verb.SkipInstallHooks = true;
                                verb.SkipVersionCheck = skipVersionCheck;
                                verb.SkipMountedCheck = true;
                            },
                            mountOutput);
                        return returnCode == ReturnCode.Success;
                    },
                    "Mounting");
                if (!mounted)
                {
                    this.ReportErrorAndExit(tracer, returnCode, "Error: The mount failed:" + Environment.NewLine + mountOutput.ToString());
                }
            }
        }

        private void WriteStatus(ITracer tracer, GVFSEnlistment enlistment)
        {
            GitProcess git = new GitProcess(enlistment);
            State state = this.ReadState(enlistment, git, collectTopLevelDirectories: false);
            bool gitSupportsSparseIndex = AutoSparseIndexConeManager.GitSupportsSparseIndex(git.VersionBuildOptions());
            this.Output.WriteLine("Sparse index of " + enlistment.PrimaryEnlistmentRoot);
            foreach (string line in SparseIndexOptIn.FormatStatus(
                state.AutoSparseIndex,
                state.CoreSparseCheckout,
                state.ConeModeSetting,
                state.IndexSparse,
                gitSupportsSparseIndex,
                enlistment.GitBinPath,
                this.GetGitVersion(enlistment),
                state.ConeFile,
                state.Cone,
                state.Index,
                state.IndexError,
                state.ConeManager))
            {
                this.Output.WriteLine("  " + line);
                tracer.RelatedInfo(line);
            }
        }

        private void WriteResult(ITracer tracer, GVFSEnlistment enlistment, string message, uint? entriesBefore, Stopwatch stopwatch)
        {
            string entries = this.TryReadIndex(enlistment, collectTopLevelDirectories: false, out GitIndexSummary index, out string error)
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "The index has {0} entries ({1} before), {2} sparse-directory entries.",
                    index.EntryCount,
                    entriesBefore?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
                    index.SparseDirectoryCount)
                : "The index cannot be read: " + error;

            EventMetadata metadata = new EventMetadata();
            metadata.Add("EntriesBefore", entriesBefore);
            metadata.Add("EntriesAfter", index?.EntryCount);
            metadata.Add("SparseDirectoriesAfter", index?.SparseDirectoryCount);
            metadata.Add("ElapsedMs", stopwatch.ElapsedMilliseconds);
            tracer.RelatedEvent(EventLevel.Informational, "SparseIndexResult", metadata, Keywords.Telemetry);

            this.WriteMessage(tracer, message + " " + entries);
        }

        private State ReadState(GVFSEnlistment enlistment, GitProcess git, bool collectTopLevelDirectories)
        {
            State state = new State();
            bool flag = ReadBool(git, GVFSConstants.GitConfig.AutoSparseIndex, GVFSConstants.GitConfig.AutoSparseIndexDefault, out bool flagReadable);
            state.AutoSparseIndex = flagReadable ? flag : (bool?)null;

            // A setting that cannot be read counts as true, so that disable turns it off.
            state.CoreSparseCheckout = ReadBool(git, GitConfigSetting.CoreSparseCheckoutName, defaultValue: false, out bool readable) || !readable;
            state.ConeModeSetting = ReadBool(git, SparseIndexOptIn.CoreSparseCheckoutConeName, defaultValue: false, out readable) || !readable;
            state.IndexSparse = ReadBool(git, GitConfigSetting.IndexSparseName, defaultValue: false, out readable) || !readable;
            bool ignoreCase = ReadBool(git, GitConfigSetting.CoreIgnoreCaseName, defaultValue: false, out _);

            string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(enlistment);
            try
            {
                if (!File.Exists(sparseCheckoutPath))
                {
                    state.ConeFile = SparseIndexOptIn.ConeFileKind.Missing;
                }
                else if (new FileInfo(sparseCheckoutPath).Length > ConeCoverage.MaxConeFileBytes)
                {
                    state.ConeFile = SparseIndexOptIn.ConeFileKind.Unreadable;
                }
                else
                {
                    string content = ConeCoverage.DecodeConeFile(File.ReadAllBytes(sparseCheckoutPath));
                    if (!ConeCoverage.HasConeHeader(content))
                    {
                        state.ConeFile = SparseIndexOptIn.ConeFileKind.NotCone;
                    }
                    else
                    {
                        state.ConeFile = SparseIndexOptIn.ConeFileKind.Cone;
                        state.Cone = ConeCoverage.TryParseConeFile(content, ignoreCase, out ConePatternSet cone) ? cone : null;
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                state.ConeFile = SparseIndexOptIn.ConeFileKind.Unreadable;
            }

            if (this.TryReadIndex(enlistment, collectTopLevelDirectories, out GitIndexSummary index, out string error))
            {
                state.Index = index;
            }
            else
            {
                state.IndexError = error;
            }

            state.ConeManager = this.QueryConeManager(enlistment);
            return state;
        }

        private bool TryReadIndex(GVFSEnlistment enlistment, bool collectTopLevelDirectories, out GitIndexSummary index, out string error)
        {
            return GitIndexSummary.TryRead(enlistment.GitIndexPath, collectTopLevelDirectories, out index, out error);
        }

        private SparseIndexOptIn.ConeManagerState QueryConeManager(GVFSEnlistment enlistment)
        {
            using (NamedPipeClient pipeClient = new NamedPipeClient(enlistment.NamedPipeName))
            {
                if (!pipeClient.Connect(PipeConnectTimeoutMs))
                {
                    return SparseIndexOptIn.ConeManagerState.NotMounted;
                }

                try
                {
                    pipeClient.SendRequest(new NamedPipeMessages.Message(NamedPipeMessages.ConeManagement.StatusRequest, null));
                    return SparseIndexOptIn.ParseConeStatusReply(pipeClient.ReadResponse()?.Header);
                }
                catch (BrokenPipeException)
                {
                    return SparseIndexOptIn.ConeManagerState.NotMounted;
                }
            }
        }

        private int CountSparseFolders(GVFSEnlistment enlistment)
        {
            try
            {
                using (GVFSDatabase database = new GVFSDatabase(new PhysicalFileSystem(), enlistment.DotGVFSRoot, new SqliteDatabase()))
                {
                    return new SparseTable(database).GetAll().Count;
                }
            }
            catch (GVFSDatabaseException e)
            {
                this.ReportErrorAndExit("Error: Cannot read the folders of 'gvfs sparse': " + e.Message);
                return 0;
            }
        }

        private string GetGitVersion(GVFSEnlistment enlistment)
        {
            return GitProcess.TryGetVersion(enlistment.GitBinPath, out GitVersion version, out _) ? version.ToString() : null;
        }

        private string GetUndoMessage()
        {
            return $"To turn the sparse index off again, run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}'.";
        }

        private void WriteMessage(ITracer tracer, string message)
        {
            this.Output.WriteLine(message);
            tracer.RelatedEvent(
                EventLevel.Informational,
                "SparseIndex",
                new EventMetadata
                {
                    { TracingConstants.MessageKey.InfoMessage, message }
                });
        }

        private sealed class State
        {
            public bool? AutoSparseIndex { get; set; }

            public bool CoreSparseCheckout { get; set; }

            public bool ConeModeSetting { get; set; }

            public bool IndexSparse { get; set; }

            public SparseIndexOptIn.ConeFileKind ConeFile { get; set; }

            public ConePatternSet Cone { get; set; }

            public GitIndexSummary Index { get; set; }

            public string IndexError { get; set; }

            public SparseIndexOptIn.ConeManagerState ConeManager { get; set; }
        }
    }
}
