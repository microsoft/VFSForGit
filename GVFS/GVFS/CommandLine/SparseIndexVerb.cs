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
    /// The mount reads the state file of <see cref="SparseIndexState"/> when it starts, so enable
    /// and disable unmount the enlistment, change the settings and the state file, and mount it
    /// again.
    /// </para>
    /// <para>
    /// The mount's cone manager owns the cone file while it runs. When the verb changes the
    /// cone of a running mount, it does it as a Git command does: it takes the GVFS lock for its
    /// own process, and it sends the cone requests of the hooks (<c>ConeApply</c> and
    /// <c>ConeWiden</c>) with its process id. The mount then writes the cone file and runs
    /// <c>git sparse-checkout reapply</c> itself. The verb writes the cone file and the index
    /// only after it made sure that no mount runs.
    /// </para>
    /// </remarks>
    public class SparseIndexVerb : GVFSVerb.ForExistingEnlistment
    {
        // A mount answers a connection at once.
        private const int MountProbeTimeoutMs = 500;

        // After an unmount, the mount process can take a moment to end and release the mount lock.
        private const int MountLockWaitMs = 30 * 1000;
        private const int MountLockRetryDelayMs = 250;
        private const string IndexCopyExtension = ".gvfs-sparse-index-expand";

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
                Description = "Turn the sparse index on and collapse the index. This needs a Git that reports 'feature: vfs-sparse-index'. Unless the sparse index is already on, the enlistment is unmounted, configured, and mounted.",
            };
            cmd.Add(enableOption);

            System.CommandLine.Option<bool> disableOption = new System.CommandLine.Option<bool>(SparseIndexOptIn.DisableOption)
            {
                Description = "Turn the sparse index off and make the index full. This also works while the enlistment is not mounted, with a Git that does not report 'feature: vfs-sparse-index'. In a linked worktree, it runs only after the primary enlistment is off: it makes a sparse index of the worktree full, and deletes the cone-mode sparse-checkout file and the persisted projection of the worktree.",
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

            if (enlistment.IsWorktree && !this.Disable)
            {
                this.ReportErrorAndExit(
                    $"Error: 'gvfs {SparseIndexOptIn.VerbName}' does not support a linked worktree. Run it in the primary enlistment. " +
                    $"In a linked worktree, only '{SparseIndexOptIn.DisableOption}' runs: it makes a sparse index of the worktree full.");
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

                try
                {
                    if (this.Enable)
                    {
                        this.EnableSparseIndex(tracer, enlistment);
                    }
                    else if (this.Disable && enlistment.IsWorktree)
                    {
                        this.MakeLinkedWorktreeIndexFull(tracer, enlistment);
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
                catch (Exception e) when (!(e is VerbAbortedException))
                {
                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("Exception", e.ToString());
                    tracer.RelatedError(metadata, "Unexpected exception");
                    this.Fail(tracer, "Error: " + e.Message + (this.Enable || this.Disable ? Environment.NewLine + GetUndoMessage(this.Enable) : string.Empty));
                }
            }
        }

        private static string GetUndoMessage(bool enable)
        {
            return enable
                ? $"To turn the sparse index off again, run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}'. If the enlistment is not mounted, then run 'gvfs mount'."
                : $"The sparse index is still on, or it is partly off. Run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}' again.";
        }

        private static bool? ReadSetting(GitProcess git, string name)
        {
            if (git.TryGetBoolFromConfig(name, out bool? value, out _))
            {
                return value ?? false;
            }

            return null;
        }

        private static void DeleteFileIfExists(string path)
        {
            // File.Exists returns false also when the file cannot be read, so delete without it.
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException)
            {
            }
        }

        private void EnableSparseIndex(ITracer tracer, GVFSEnlistment enlistment)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            GitProcess git = new GitProcess(enlistment);
            bool gitSupportsSparseIndex = AutoSparseIndexConeManager.GitSupportsSparseIndex(git.VersionBuildOptions());
            State state = gitSupportsSparseIndex ? this.ReadState(enlistment, git, collectTopLevelDirectories: false) : null;
            string refusal = SparseIndexOptIn.GetEnableRefusal(
                gitSupportsSparseIndex,
                enlistment.GitBinPath,
                this.GetGitVersion(enlistment),
                state?.IndexError,
                () => this.CountLinkedWorktrees(tracer, enlistment),
                () => this.CountSparseFolders(tracer, enlistment));
            if (refusal != null)
            {
                this.Fail(tracer, refusal);
            }

            uint? entriesBefore = state.Index?.EntryCount;
            bool settingsComplete =
                state.Record == SparseIndexMode.On &&
                state.AutoSparseIndex == true &&
                state.CoreSparseCheckout == true &&
                state.ConeModeSetting == true &&
                state.IndexSparse == true &&
                state.ConeFile == SparseIndexOptIn.ConeFileKind.Cone;
            if (!settingsComplete || state.ConeManager != SparseIndexOptIn.ConeManagerState.Active)
            {
                bool wasMounted = state.ConeManager != SparseIndexOptIn.ConeManagerState.NotMounted;
                if (wasMounted)
                {
                    this.UnmountOrExit(tracer, enlistment, "Nothing was changed.");
                }

                // The mount lock keeps a mount from starting while the settings change.
                string worktreeRefusal;
                using (FileBasedLock mountLock = this.AcquireMountLockOrExit(tracer, enlistment, "Nothing was changed."))
                {
                    // A 'git worktree add' can finish after the first count and before the unmount.
                    // The hooks stop it only after the state file exists, so count again here.
                    worktreeRefusal = SparseIndexOptIn.GetLinkedWorktreeRefusal(this.CountLinkedWorktrees(tracer, enlistment));
                    if (worktreeRefusal == null)
                    {
                        this.WriteMessage(tracer, "Turning on the sparse index");
                        foreach (KeyValuePair<string, string> setting in SparseIndexOptIn.EnableSettings)
                        {
                            GitProcess.Result result = git.SetInLocalConfig(setting.Key, setting.Value);
                            if (result.ExitCodeIsFailure)
                            {
                                this.Fail(tracer, $"Error: Cannot set {setting.Key}: {result.Errors}{Environment.NewLine}{GetUndoMessage(enable: true)}");
                            }
                        }

                        this.WriteConeFileOfModifiedPaths(tracer, enlistment, state.IgnoreCase);

                        // Last, so that an enable that stops before this leaves the flag without the
                        // record, and the mount refuses to start until enable or disable runs again.
                        this.WriteRecordOrExit(tracer, enlistment);
                    }
                }

                if (worktreeRefusal != null)
                {
                    if (wasMounted)
                    {
                        this.MountOrExit(tracer, skipVersionCheck: true, worktreeRefusal);
                    }

                    this.Fail(tracer, worktreeRefusal);
                }

                this.MountOrExit(tracer, skipVersionCheck: wasMounted, GetUndoMessage(enable: true));
            }

            // The mount does not apply the cone when it starts. Without this request, the index
            // stays full until a Git command that holds the GVFS lock reads it.
            this.WriteMessage(tracer, "Collapsing the index");
            string error = this.RunUnderGVFSLock(
                tracer,
                enlistment,
                $"gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.EnableOption}",
                "The sparse index is on, but the index is not collapsed. " + GetUndoMessage(enable: true),
                (pipeClient, pid) =>
                {
                    string reply = this.SendConeRequest(
                        tracer,
                        pipeClient,
                        new NamedPipeMessages.Message(NamedPipeMessages.ConeManagement.ApplyRequest, new NamedPipeMessages.ConeManagement.ApplyParameters(pid).ToBody()));
                    return reply == NamedPipeMessages.ConeManagement.SuccessResult ? null : $"The mount replied '{reply}'.";
                });
            if (error != null)
            {
                this.Fail(
                    tracer,
                    $"Error: The sparse index is on, but the mount did not collapse the index. {error} " +
                    "The next Git command that writes the index collapses it. For details, see the mount log." + Environment.NewLine +
                    GetUndoMessage(enable: true));
            }

            this.WriteResult(tracer, enlistment, "The sparse index is on.", entriesBefore, stopwatch);
        }

        private void DisableSparseIndex(ITracer tracer, GVFSEnlistment enlistment)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            GitProcess git = new GitProcess(enlistment);
            State state = this.ReadState(enlistment, git, collectTopLevelDirectories: true);
            uint? entriesBefore = state.Index?.EntryCount;
            bool isOff = SparseIndexOptIn.IsOff(
                state.Record,
                state.AutoSparseIndex,
                state.ConeModeSetting ?? true,
                state.IndexSparse ?? true,
                state.ConeFile,
                state.Index?.IsSparse ?? true,
                state.ProjectionIsSparse);
            SparseIndexOptIn.DisableMethod method = SparseIndexOptIn.ChooseDisableMethod(isOff, state.ConeManager);
            tracer.RelatedInfo($"{nameof(SparseIndexOptIn.DisableMethod)}: {method}, {nameof(SparseIndexOptIn.ConeManagerState)}: {state.ConeManager}");

            if (method == SparseIndexOptIn.DisableMethod.AlreadyOff)
            {
                this.WriteMessage(tracer, "The sparse index is already off.");
                this.WriteSparseLinkedWorktrees(tracer, enlistment);
                return;
            }

            bool wasMounted = state.ConeManager != SparseIndexOptIn.ConeManagerState.NotMounted;
            if (method == SparseIndexOptIn.DisableMethod.WidenThroughMount)
            {
                this.WidenToAllDirectoriesThroughMount(tracer, enlistment, git);
            }

            if (wasMounted)
            {
                this.UnmountOrExit(tracer, enlistment, GetUndoMessage(enable: false));
            }

            // The mount lock keeps a mount from starting until the settings are off. Another Git
            // command or mount can change the index after the widen, so the verb checks it again
            // without the mount.
            using (FileBasedLock mountLock = this.AcquireMountLockOrExit(tracer, enlistment, GetUndoMessage(enable: false)))
            {
                this.ExpandIndexWithoutMount(tracer, enlistment, git);

                this.WriteMessage(tracer, "Turning off the sparse index");
                string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(enlistment);

                // The persisted projection can be a copy of the sparse index. With the feature off,
                // the projection refuses a sparse-directory entry, so the next mount must build the
                // projection from the full index. Delete it while the flag is still on, so that a
                // disable that stops later is not "already off".
                this.DeleteFilesOrExit(
                    tracer,
                    Path.Combine(enlistment.DotGVFSRoot, GitIndexProjection.ProjectionIndexBackupName),
                    Path.Combine(enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.ConeChangePending),
                    SparseIndexState.GetMismatchPath(enlistment.DotGVFSRoot));

                this.TurnOffSettingsOrExit(tracer, git, SparseIndexOptIn.DisableGitSettings);
                this.DeleteFilesOrExit(tracer, sparseCheckoutPath, sparseCheckoutPath + ConeFileWriter.BackupExtension);
                this.TurnOffSettingsOrExit(tracer, git, new[] { GVFSConstants.GitConfig.AutoSparseIndex });

                // Last, so that a disable that stops before this is not "already off", and the
                // mount refuses to start until disable runs again.
                this.DeleteFilesOrExit(tracer, SparseIndexState.GetRecordPath(enlistment.PrimaryDotGVFSRoot));
            }

            if (wasMounted)
            {
                this.MountOrExit(tracer, skipVersionCheck: true, "The sparse index is off. Fix the error, and then run 'gvfs mount'.");
                this.WriteResult(tracer, enlistment, "The sparse index is off.", entriesBefore, stopwatch);
            }
            else
            {
                this.WriteResult(tracer, enlistment, "The sparse index is off. Run 'gvfs mount' to mount the enlistment.", entriesBefore, stopwatch);
            }

            this.WriteSparseLinkedWorktrees(tracer, enlistment);
        }

        /// <summary>
        /// Name each linked worktree whose index is sparse or cannot be read, with its recovery
        /// step. The sparse index does not support linked worktrees, but a worktree that Git added
        /// while the sparse index was on can have a sparse index. Disable in the primary does not
        /// change it.
        /// </summary>
        private void WriteSparseLinkedWorktrees(ITracer tracer, GVFSEnlistment enlistment)
        {
            List<string> sparse = new List<string>();
            List<string> unreadable = new List<string>();
            if (!GVFSEnlistment.TryGetKnownWorktreePaths(enlistment.DotGitRoot, out string[] worktreePaths, out string listError, out Exception listException))
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Error", listError);
                metadata.Add("Exception", listException?.ToString());
                tracer.RelatedWarning(metadata, "Cannot read the linked worktrees");
                worktreePaths = Array.Empty<string>();
            }

            foreach (string worktreePath in worktreePaths)
            {
                GVFSEnlistment.WorktreeInfo worktree = GVFSEnlistment.TryGetWorktreeInfo(worktreePath, out string worktreeError);
                if (worktree == null || !string.Equals(worktree.WorktreePath, worktreePath, StringComparison.OrdinalIgnoreCase))
                {
                    // Without a working directory, 'git worktree prune' removes the registration.
                    if (worktreeError != null || Directory.Exists(worktreePath))
                    {
                        tracer.RelatedWarning($"Cannot read the linked worktree '{worktreePath}': {worktreeError ?? "it has no readable .git file"}");
                        unreadable.Add(worktreePath);
                    }

                    continue;
                }

                string indexPath = Path.Combine(worktree.WorktreeGitDir, GVFSConstants.DotGit.IndexName);
                try
                {
                    using (FileStream stream = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (!GitIndexSummary.TryRead(stream, collectTopLevelDirectories: false, out GitIndexSummary index, out string indexError))
                        {
                            tracer.RelatedWarning($"Cannot read '{indexPath}': {indexError}");
                            unreadable.Add(worktree.WorktreePath);
                        }
                        else if (index.IsSparse)
                        {
                            sparse.Add(worktree.WorktreePath);
                        }
                    }
                }
                catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
                {
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    tracer.RelatedWarning($"Cannot read '{indexPath}': {e}");
                    unreadable.Add(worktree.WorktreePath);
                }
            }

            foreach (string line in SparseIndexOptIn.GetSparseLinkedWorktreeLines(sparse, unreadable, listError))
            {
                this.WriteMessage(tracer, line);
            }
        }

        /// <summary>
        /// Return the kind of the sparse-checkout file, and its decoded content when it is a
        /// cone-mode file.
        /// </summary>
        private static SparseIndexOptIn.ConeFileKind ReadConeFileKind(string sparseCheckoutPath, out string content)
        {
            content = null;
            try
            {
                FileInfo coneFile = new FileInfo(sparseCheckoutPath);
                if (!coneFile.Exists)
                {
                    return SparseIndexOptIn.ConeFileKind.Missing;
                }

                if (coneFile.Length > ConeCoverage.MaxConeFileBytes)
                {
                    return SparseIndexOptIn.ConeFileKind.Unreadable;
                }

                string decoded = ConeCoverage.DecodeConeFile(File.ReadAllBytes(sparseCheckoutPath));
                if (!ConeCoverage.HasConeHeader(decoded))
                {
                    return SparseIndexOptIn.ConeFileKind.NotCone;
                }

                content = decoded;
                return SparseIndexOptIn.ConeFileKind.Cone;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return SparseIndexOptIn.ConeFileKind.Unreadable;
            }
        }

        /// <summary>
        /// Make the index of a linked worktree full, and delete its sparse-index files: the
        /// cone-mode sparse-checkout file, the persisted projection, and the pending and mismatch
        /// files. The sparse index does not support linked worktrees, but a worktree that Git added
        /// while the sparse index was on can have a sparse index. When the primary is off, the
        /// worktree mount refuses that index, and this is its recovery. Runs only when the primary
        /// is off.
        /// </summary>
        /// <remarks>
        /// As disable in the primary does, it deletes a cone-mode sparse-checkout file without a
        /// check of who wrote it: with a Git that does not support the sparse index, the mount
        /// refuses any cone-mode file (see <see cref="SparseIndexGitSupportGuard"/>).
        /// </remarks>
        private void MakeLinkedWorktreeIndexFull(ITracer tracer, GVFSEnlistment enlistment)
        {
            SparseIndexMode primaryMode = SparseIndexState.ReadRecordFile(enlistment.PrimaryDotGVFSRoot);
            if (primaryMode != SparseIndexMode.Off)
            {
                this.Fail(
                    tracer,
                    $"Error: The sparse index is on in the primary enlistment '{enlistment.PrimaryEnlistmentRoot}', or its state file cannot be read. " +
                    $"Run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}' in the primary enlistment first, and then run it again in this worktree. Nothing was changed.");
            }

            Stopwatch stopwatch = Stopwatch.StartNew();
            GitProcess git = new GitProcess(enlistment);
            string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(enlistment);
            string[] stateFiles =
            {
                Path.Combine(enlistment.DotGVFSRoot, GitIndexProjection.ProjectionIndexBackupName),
                Path.Combine(enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.ConeChangePending),
                SparseIndexState.GetMismatchPath(enlistment.DotGVFSRoot),
            };

            if (!this.TryReadIndex(enlistment, collectTopLevelDirectories: false, out GitIndexSummary index, out string indexError))
            {
                this.Fail(tracer, $"Error: {indexError} Nothing was changed.");
            }

            SparseIndexOptIn.ConeFileKind coneFile = ReadConeFileKind(sparseCheckoutPath, out _);
            this.FailIfConeFileIsUnreadable(tracer, coneFile, sparseCheckoutPath, "Nothing was changed.");
            if (!index.IsSparse && coneFile != SparseIndexOptIn.ConeFileKind.Cone && !IsSparseOrUnreadable(stateFiles[0]) && !stateFiles.Skip(1).Any(MayExist))
            {
                this.WriteMessage(tracer, "The index of this linked worktree is already full.");
                return;
            }

            string stateMessage = "The index of the worktree did not change.";
            bool wasMounted = this.QueryConeManager(enlistment) != SparseIndexOptIn.ConeManagerState.NotMounted;
            if (wasMounted)
            {
                this.UnmountOrExit(tracer, enlistment, stateMessage);
            }

            using (FileBasedLock mountLock = this.AcquireMountLockOrExit(tracer, enlistment, stateMessage))
            {
                // A Git command can change the file until the unmount.
                coneFile = ReadConeFileKind(sparseCheckoutPath, out _);
                this.FailIfConeFileIsUnreadable(tracer, coneFile, sparseCheckoutPath, "Nothing was changed. Run 'gvfs mount' to mount the worktree.");

                this.ExpandIndexWithoutMount(
                    tracer,
                    enlistment,
                    git,
                    $"To download the missing trees, run 'git ls-tree -r <tree>' for each tree in the mounted primary enlistment '{enlistment.PrimaryEnlistmentRoot}', " +
                    $"and then run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}' in this worktree again. Run 'gvfs mount' to mount the worktree.");

                // The persisted projection can be a copy of the sparse index, and the next mount
                // would use it instead of the index.
                this.DeleteFilesOrExit(tracer, stateFiles);
                if (coneFile == SparseIndexOptIn.ConeFileKind.Cone)
                {
                    this.WriteMessage(tracer, $"Deleting the cone-mode sparse-checkout file '{sparseCheckoutPath}'");
                    this.DeleteFilesOrExit(tracer, sparseCheckoutPath, sparseCheckoutPath + ConeFileWriter.BackupExtension);
                }
            }

            uint? entriesBefore = index.EntryCount;
            if (wasMounted)
            {
                this.MountOrExit(tracer, skipVersionCheck: true, "The index of the worktree is full. Fix the error, and then run 'gvfs mount'.");
                this.WriteResult(tracer, enlistment, "The index of the linked worktree is full.", entriesBefore, stopwatch);
            }
            else
            {
                this.WriteResult(tracer, enlistment, "The index of the linked worktree is full. Run 'gvfs mount' to mount the worktree.", entriesBefore, stopwatch);
            }
        }

        private void FailIfConeFileIsUnreadable(ITracer tracer, SparseIndexOptIn.ConeFileKind coneFile, string sparseCheckoutPath, string stateMessage)
        {
            if (coneFile == SparseIndexOptIn.ConeFileKind.Unreadable)
            {
                this.Fail(
                    tracer,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Error: VFS for Git cannot read '{0}', or the file is larger than {1} bytes. If no other process uses the file, move it to another folder, and then run the command again. {2}",
                        sparseCheckoutPath,
                        ConeCoverage.MaxConeFileBytes,
                        stateMessage));
            }
        }

        /// <summary>Return false only when the file does not exist. A file that cannot be read counts as present.</summary>
        private static bool MayExist(string path)
        {
            try
            {
                File.GetAttributes(path);
                return true;
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return true;
            }
        }

        /// <summary>
        /// Make the mount's cone include every directory, with the feature still on, so that the
        /// mount makes the index full. Git refuses to leave cone mode or the sparse index under a
        /// virtual file system while the index has sparse-directory entries, because a file that
        /// a sparse-directory entry hides can then come back. When a top-level directory cannot be
        /// in a cone file, the verb leaves the expansion to <see cref="ExpandIndexWithoutMount"/>.
        /// </summary>
        private void WidenToAllDirectoriesThroughMount(ITracer tracer, GVFSEnlistment enlistment, GitProcess git)
        {
            bool expandWithoutMount = false;
            string error = this.RunUnderGVFSLock(
                tracer,
                enlistment,
                $"gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}",
                "Nothing was turned off.",
                (pipeClient, pid) =>
                {
                    // Read the index under the lock: no Git command changes it until the release.
                    if (!this.TryReadIndex(enlistment, collectTopLevelDirectories: true, out GitIndexSummary index, out string readError))
                    {
                        return readError;
                    }

                    List<List<string>> requests;
                    try
                    {
                        requests = SparseIndexOptIn.GetWidenAllRequests(index.TopLevelDirectories);
                    }
                    catch (ArgumentException e)
                    {
                        this.WriteMessage(tracer, e.Message + " The index is made full while the enlistment is not mounted.");
                        expandWithoutMount = true;
                        return null;
                    }

                    if (!this.TryGetFullIndexEntryCount(git, index, useReadObjectHook: true, out long expected, out string countError))
                    {
                        return countError;
                    }

                    this.WriteMessage(tracer, string.Format(CultureInfo.InvariantCulture, "Adding all {0} top-level directories to the cone", index.TopLevelDirectories.Count));
                    foreach (List<string> paths in requests)
                    {
                        string reply = this.SendConeRequest(
                            tracer,
                            pipeClient,
                            new NamedPipeMessages.Message(NamedPipeMessages.ConeManagement.WidenRequest, new NamedPipeMessages.ConeManagement.WidenParameters(pid, paths).ToBody()));
                        if (reply != NamedPipeMessages.ConeManagement.SuccessResult)
                        {
                            return $"The mount replied '{reply}'. For details, see the mount log.";
                        }
                    }

                    return this.CheckIndexIsFull(enlistment.GitIndexPath, expected);
                });

            if (error != null)
            {
                this.Fail(tracer, $"Error: The mount did not make the index full. {error} Nothing was turned off.");
            }

            if (expandWithoutMount)
            {
                tracer.RelatedInfo("The widen through the mount was skipped. The index is expanded without the mount.");
            }
        }

        /// <summary>
        /// Make the index full without the mount, when it is sparse. The caller holds the mount
        /// lock. The verb takes Git's index lock, so that no Git command writes the index. Git
        /// expands a copy of the index, and the copy replaces the index only after the check, so
        /// that a failure or an interruption leaves the index as it was.
        /// </summary>
        /// <param name="missingTreesAdvice">The recovery step when a tree is not local, or null for the step of the primary.</param>
        private void ExpandIndexWithoutMount(ITracer tracer, GVFSEnlistment enlistment, GitProcess git, string missingTreesAdvice = null)
        {
            string indexPath = enlistment.GitIndexPath;
            string indexLockPath = indexPath + GVFSConstants.DotGit.LockExtension;
            string copyPath = indexPath + IndexCopyExtension;
            FileStream indexLock = null;
            try
            {
                // Git creates its lock file with O_EXCL, so its index writers fail while this file exists.
                indexLock = new FileStream(indexLockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                this.Fail(
                    tracer,
                    $"Error: Cannot create '{indexLockPath}': {e.Message} If no Git process runs, delete the file. Then run the command again. Nothing was turned off.");
            }

            using (indexLock)
            {
                if (!this.TryReadIndex(indexPath, collectTopLevelDirectories: false, out GitIndexSummary index, out string error))
                {
                    this.Fail(tracer, $"Error: {error} Nothing was turned off.");
                }

                if (!index.IsSparse)
                {
                    return;
                }

                this.WriteMessage(tracer, string.Format(CultureInfo.InvariantCulture, "Expanding the {0} sparse-directory entries of the index", index.SparseDirectoryCount));

                // Git drops a sparse-directory entry whose tree it cannot read, without an error.
                // Each tree must be local, and the result must have one entry for each file of
                // those trees.
                if (!this.TryGetFullIndexEntryCount(git, index, useReadObjectHook: false, out long expected, out error))
                {
                    this.Fail(
                        tracer,
                        $"Error: {error} Nothing was turned off. " +
                        (missingTreesAdvice ??
                            $"To download the missing trees, mount the enlistment with a Git that reports '{AutoSparseIndexConeManager.SparseIndexFeature}', " +
                            $"and then run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}' while it is mounted."));
                }

                try
                {
                    File.Copy(indexPath, copyPath, overwrite: true);
                    GitProcess.Result result = git.ExpandSparseIndexWithoutMount(
                        copyPath,
                        Path.Combine(enlistment.DotGVFSRoot, SparseIndexOptIn.NoHooksFolderName));
                    string checkError = result.ExitCodeIsFailure ? "Git failed: " + result.Errors.Trim() : this.CheckIndexIsFull(copyPath, expected);
                    if (checkError != null)
                    {
                        this.Fail(
                            tracer,
                            $"Error: Git did not make the index full. {checkError} The index did not change, and nothing was turned off. " +
                            $"If this Git cannot read a sparse index, install a Git that reports '{AutoSparseIndexConeManager.SparseIndexFeature}', and then run the command again.");
                    }

                    File.Move(copyPath, indexPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(copyPath))
                    {
                        File.Delete(copyPath);
                    }
                }
            }
        }

        /// <summary>Return null when the index is full and has <paramref name="expected"/> entries, else the reason.</summary>
        private string CheckIndexIsFull(string indexPath, long expected)
        {
            if (!this.TryReadIndex(indexPath, collectTopLevelDirectories: false, out GitIndexSummary full, out string error))
            {
                return error;
            }

            if (full.IsSparse || full.EntryCount != expected)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "The index has {0} entries and {1} sparse-directory entries, but the full index has {2} entries.",
                    full.EntryCount,
                    full.SparseDirectoryCount,
                    expected);
            }

            return null;
        }

        private bool TryGetFullIndexEntryCount(GitProcess git, GitIndexSummary index, bool useReadObjectHook, out long expected, out string error)
        {
            long treeEntries = 0;
            foreach (GitIndexSummary.SparseDirectory directory in index.SparseDirectories)
            {
                GitProcess.Result result = git.CountTreeEntries(directory.TreeId, useReadObjectHook, out long count);
                if (result.ExitCodeIsFailure)
                {
                    expected = 0;
                    error = $"The tree {directory.TreeId} of the sparse-directory entry '{directory.Path}' cannot be read: {result.Errors.Trim()}";
                    return false;
                }

                treeEntries += count;
            }

            expected = SparseIndexOptIn.GetFullIndexEntryCount(index.EntryCount, index.SparseDirectoryCount, treeEntries);
            error = null;
            return true;
        }

        private void TurnOffSettingsOrExit(ITracer tracer, GitProcess git, IEnumerable<string> settings)
        {
            foreach (string setting in settings)
            {
                GitProcess.Result result = git.DeleteFromLocalConfig(setting);
                if (!SparseIndexOptIn.IsUnsetSuccess(result.ExitCode))
                {
                    this.Fail(tracer, $"Error: Cannot remove {setting} from the config of the enlistment: {result.Errors.Trim()}{Environment.NewLine}{GetUndoMessage(enable: false)}");
                }

                // Another config file, for example the global one, can still set it.
                if (ReadSetting(git, setting) != false)
                {
                    this.Fail(
                        tracer,
                        $"Error: {setting} is still true, or it cannot be read. To find the config file that sets it, run 'git config --show-origin --get-all {setting}'. " +
                        $"Remove it from that file. {GetUndoMessage(enable: false)}");
                }
            }
        }

        private void DeleteFilesOrExit(ITracer tracer, params string[] paths)
        {
            foreach (string path in paths)
            {
                try
                {
                    DeleteFileIfExists(path);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("Path", path);
                    metadata.Add("Exception", e.ToString());
                    tracer.RelatedError(metadata, "Cannot delete a file of the sparse index");
                    this.Fail(tracer, $"Error: The index is full, but '{path}' cannot be deleted: {e.Message}{Environment.NewLine}{GetUndoMessage(enable: false)}");
                }
            }
        }

        private void WriteRecordOrExit(ITracer tracer, GVFSEnlistment enlistment)
        {
            string recordPath = SparseIndexState.GetRecordPath(enlistment.PrimaryDotGVFSRoot);
            if (!new PhysicalFileSystem().TryWriteTempFileAndRename(recordPath, SparseIndexState.OnContent + Environment.NewLine, out Exception error))
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Path", recordPath);
                metadata.Add("Exception", error?.ToString());
                tracer.RelatedError(metadata, "Cannot write the sparse-index state file");
                this.Fail(tracer, $"Error: Cannot write '{recordPath}': {error?.Message}{Environment.NewLine}{GetUndoMessage(enable: true)}");
            }
        }

        private void WriteConeFileOfModifiedPaths(ITracer tracer, GVFSEnlistment enlistment, bool ignoreCase)
        {
            PhysicalFileSystem fileSystem = new PhysicalFileSystem();
            string databasePath = Path.Combine(enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.Databases.ModifiedPaths);
            if (!ModifiedPathsDatabase.TryLoadOrCreate(tracer, databasePath, fileSystem, out ModifiedPathsDatabase modifiedPaths, out string error))
            {
                this.Fail(tracer, $"Error: Cannot read the modified paths: {error}{Environment.NewLine}{GetUndoMessage(enable: true)}");
            }

            ConePatternSet cone;
            using (modifiedPaths)
            {
                try
                {
                    // The same cone that the mount writes at its first apply.
                    cone = ConeBuilder.BuildFromModifiedPaths(modifiedPaths.GetAllModifiedPaths(), ignoreCase);
                }
                catch (ArgumentException e)
                {
                    this.Fail(tracer, $"Error: {e.Message}{Environment.NewLine}{GetUndoMessage(enable: true)}");
                    return;
                }
            }

            string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(enlistment);
            Directory.CreateDirectory(Path.GetDirectoryName(sparseCheckoutPath));
            ConeFileWriteResult writeResult = new ConeFileWriter(fileSystem).Write(sparseCheckoutPath, cone, out string backupPath, out Exception writeError);
            if (writeResult == ConeFileWriteResult.Failed)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Exception", writeError?.ToString());
                tracer.RelatedError(metadata, "Cannot write the cone file");
                this.Fail(tracer, $"Error: Cannot write '{sparseCheckoutPath}': {writeError?.Message}{Environment.NewLine}{GetUndoMessage(enable: true)}");
            }

            if (backupPath != null)
            {
                fileSystem.TryDeleteFile(backupPath);
            }
        }

        /// <summary>
        /// Take the GVFS lock for this process, run <paramref name="action"/>, and release the
        /// lock. The mount applies a cone request only for the process that holds the GVFS lock.
        /// </summary>
        /// <param name="action">Gets the pipe and the process id, and returns null or an error.</param>
        /// <returns>Null, or the error of <paramref name="action"/>.</returns>
        private string RunUnderGVFSLock(ITracer tracer, GVFSEnlistment enlistment, string fullCommand, string stateMessage, Func<NamedPipeClient, string, string> action)
        {
            int pid = Process.GetCurrentProcess().Id;
            bool isElevated = GVFSPlatform.Instance.IsElevated();
            using (NamedPipeClient pipeClient = new NamedPipeClient(enlistment.NamedPipeName))
            {
                if (!pipeClient.Connect())
                {
                    this.Fail(tracer, "Error: Cannot connect to the mount. Run 'gvfs status' to check that the enlistment is mounted. " + stateMessage);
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
                    this.Fail(tracer, "Error: Cannot take the GVFS lock. " + lockResult + " " + stateMessage);
                }

                NamedPipeMessages.ReleaseLock.Response release = null;
                try
                {
                    return action(pipeClient, pid.ToString(CultureInfo.InvariantCulture));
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
                        responseHandler: response => release = response,
                        gvfsEnlistmentRoot: enlistment.PrimaryEnlistmentRoot);
                    this.WarnIfReleaseFailed(tracer, release);
                }
            }
        }

        private void WarnIfReleaseFailed(ITracer tracer, NamedPipeMessages.ReleaseLock.Response release)
        {
            if (release?.Result != NamedPipeMessages.ReleaseLock.SuccessResult)
            {
                this.WriteMessage(tracer, $"Warning: The mount did not confirm the release of the GVFS lock (reply '{release?.Result}').");
            }
            else if (release.ResponseData != null && (release.ResponseData.FailedToUpdateCount > 0 || release.ResponseData.FailedToDeleteCount > 0))
            {
                this.WriteMessage(
                    tracer,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Warning: The mount could not update {0} placeholders and could not delete {1} placeholders. For details, see the mount log.",
                        release.ResponseData.FailedToUpdateCount,
                        release.ResponseData.FailedToDeleteCount));
            }
        }

        private string SendConeRequest(ITracer tracer, NamedPipeClient pipeClient, NamedPipeMessages.Message request)
        {
            pipeClient.SendRequest(request);
            string reply = pipeClient.ReadResponse()?.Header;
            EventMetadata metadata = new EventMetadata();
            metadata.Add("Request", request.Header);
            metadata.Add("Reply", reply);
            tracer.RelatedEvent(EventLevel.Informational, "ConeRequest", metadata);
            return reply;
        }

        private void UnmountOrExit(ITracer tracer, GVFSEnlistment enlistment, string stateMessage)
        {
            using (StringWriter output = new StringWriter())
            {
                ReturnCode returnCode = ReturnCode.GenericError;
                bool unmounted = this.ShowStatusWhileRunning(
                    () =>
                    {
                        returnCode = this.ExecuteGVFSVerb<UnmountVerb>(tracer, outputWriter: output);
                        return returnCode == ReturnCode.Success;
                    },
                    "Unmounting",
                    suppressGvfsLogMessage: true);
                if (!unmounted)
                {
                    this.Fail(
                        tracer,
                        returnCode,
                        "Error: The unmount failed:" + Environment.NewLine + output.ToString().Trim() + Environment.NewLine +
                        "Close the programs that use files in the enlistment, and run the command again. " + stateMessage);
                }
            }

        }

        /// <summary>
        /// Take the mount lock of the enlistment, which a mount holds while it runs, so that no
        /// mount runs or starts until the caller disposes the lock.
        /// </summary>
        private FileBasedLock AcquireMountLockOrExit(ITracer tracer, GVFSEnlistment enlistment, string stateMessage)
        {
            string mountLockPath = Path.Combine(enlistment.DotGVFSRoot, GVFSConstants.DotGVFS.MountLock);
            FileBasedLock mountLock = GVFSPlatform.Instance.CreateFileBasedLock(new PhysicalFileSystem(), tracer, mountLockPath);
            Stopwatch wait = Stopwatch.StartNew();
            Exception lockError;
            while (!mountLock.TryAcquireLock(out lockError))
            {
                if (!(lockError is IOException) || wait.ElapsedMilliseconds > MountLockWaitMs)
                {
                    mountLock.Dispose();
                    this.Fail(
                        tracer,
                        $"Error: A mount of the enlistment runs or starts ({lockError?.Message}). Run 'gvfs unmount', and then run the command again. {stateMessage}");
                }

                System.Threading.Thread.Sleep(MountLockRetryDelayMs);
            }

            return mountLock;
        }

        private void MountOrExit(ITracer tracer, bool skipVersionCheck, string stateMessage)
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
                    this.Fail(tracer, returnCode, "Error: The mount failed:" + Environment.NewLine + mountOutput.ToString().Trim() + Environment.NewLine + stateMessage);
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
                state.Record,
                SparseIndexState.GetRecordPath(enlistment.PrimaryDotGVFSRoot),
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
            metadata.Add("Succeeded", true);
            metadata.Add("EntriesBefore", entriesBefore);
            metadata.Add("EntriesAfter", index?.EntryCount);
            metadata.Add("SparseDirectoriesAfter", index?.SparseDirectoryCount);
            metadata.Add("ElapsedMs", stopwatch.ElapsedMilliseconds);
            tracer.RelatedEvent(EventLevel.Informational, "SparseIndexResult", metadata, Keywords.Telemetry);

            this.WriteMessage(tracer, message + " " + entries);
        }

        private void Fail(ITracer tracer, string message)
        {
            this.Fail(tracer, ReturnCode.GenericError, message);
        }

        private void Fail(ITracer tracer, ReturnCode returnCode, string message)
        {
            EventMetadata metadata = new EventMetadata();
            metadata.Add("Succeeded", false);
            metadata.Add("Enable", this.Enable);
            metadata.Add("Disable", this.Disable);
            metadata.Add(TracingConstants.MessageKey.ErrorMessage, message);
            tracer.RelatedEvent(EventLevel.Error, "SparseIndexResult", metadata, Keywords.Telemetry);
            this.ReportErrorAndExit(tracer, returnCode == ReturnCode.Success ? ReturnCode.GenericError : returnCode, message);
        }

        private State ReadState(GVFSEnlistment enlistment, GitProcess git, bool collectTopLevelDirectories)
        {
            State state = new State();
            state.Record = SparseIndexState.ReadRecordFile(enlistment.PrimaryDotGVFSRoot);
            state.AutoSparseIndex = ReadSetting(git, GVFSConstants.GitConfig.AutoSparseIndex);
            state.CoreSparseCheckout = ReadSetting(git, GitConfigSetting.CoreSparseCheckoutName);
            state.ConeModeSetting = ReadSetting(git, GitConfigSetting.CoreSparseCheckoutConeName);
            state.IndexSparse = ReadSetting(git, GitConfigSetting.IndexSparseName);
            state.IgnoreCase = ReadSetting(git, GitConfigSetting.CoreIgnoreCaseName) ?? false;

            string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(enlistment);
            state.ConeFile = ReadConeFileKind(sparseCheckoutPath, out string coneContent);
            if (state.ConeFile == SparseIndexOptIn.ConeFileKind.Cone)
            {
                state.Cone = ConeCoverage.TryParseConeFile(coneContent, state.IgnoreCase, out ConePatternSet cone) ? cone : null;
            }

            if (this.TryReadIndex(enlistment, collectTopLevelDirectories, out GitIndexSummary index, out string error))
            {
                state.Index = index;
            }
            else
            {
                state.IndexError = error;
            }

            // A persisted projection that cannot be read counts as sparse, so that disable deletes it.
            string projectionPath = Path.Combine(enlistment.DotGVFSRoot, GitIndexProjection.ProjectionIndexBackupName);
            state.ProjectionIsSparse = IsSparseOrUnreadable(projectionPath);

            state.ConeManager = this.QueryConeManager(enlistment);
            return state;
        }

        private static bool IsSparseOrUnreadable(string indexPath)
        {
            try
            {
                using (FileStream stream = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    return !GitIndexSummary.TryRead(stream, collectTopLevelDirectories: false, out GitIndexSummary summary, out _) || summary.IsSparse;
                }
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return true;
            }
        }

        private bool TryReadIndex(GVFSEnlistment enlistment, bool collectTopLevelDirectories, out GitIndexSummary index, out string error)
        {
            return this.TryReadIndex(enlistment.GitIndexPath, collectTopLevelDirectories, out index, out error);
        }

        private bool TryReadIndex(string indexPath, bool collectTopLevelDirectories, out GitIndexSummary index, out string error)
        {
            return GitIndexSummary.TryRead(indexPath, collectTopLevelDirectories, out index, out error);
        }

        private SparseIndexOptIn.ConeManagerState QueryConeManager(GVFSEnlistment enlistment)
        {
            using (NamedPipeClient pipeClient = new NamedPipeClient(enlistment.NamedPipeName))
            {
                if (!pipeClient.Connect(MountProbeTimeoutMs))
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
                    // A mount accepted the connection, so it can still run.
                    return SparseIndexOptIn.ConeManagerState.Unknown;
                }
            }
        }

        private int CountLinkedWorktrees(ITracer tracer, GVFSEnlistment enlistment)
        {
            if (GVFSEnlistment.TryGetKnownWorktreePaths(enlistment.DotGitRoot, out string[] paths, out string error, out Exception exception))
            {
                return paths.Length;
            }

            EventMetadata metadata = new EventMetadata();
            metadata.Add("Error", error);
            metadata.Add("Exception", exception?.ToString());
            tracer.RelatedWarning(metadata, "Cannot read the linked worktrees");
            return -1;
        }

        private int CountSparseFolders(ITracer tracer, GVFSEnlistment enlistment)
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
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Exception", e.ToString());
                tracer.RelatedError(metadata, "Cannot read the folders of 'gvfs sparse'");
                this.Fail(tracer, "Error: Cannot read the folders of 'gvfs sparse': " + e.Message + " Nothing was changed.");
                return 0;
            }
        }

        private string GetGitVersion(GVFSEnlistment enlistment)
        {
            return GitProcess.TryGetVersion(enlistment.GitBinPath, out GitVersion version, out _) ? version.ToString() : null;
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
            public SparseIndexMode Record { get; set; }

            // A setting is null when it cannot be read.
            public bool? AutoSparseIndex { get; set; }

            public bool? CoreSparseCheckout { get; set; }

            public bool? ConeModeSetting { get; set; }

            public bool? IndexSparse { get; set; }

            public bool IgnoreCase { get; set; }

            public SparseIndexOptIn.ConeFileKind ConeFile { get; set; }

            public ConePatternSet Cone { get; set; }

            public GitIndexSummary Index { get; set; }

            public string IndexError { get; set; }

            public bool ProjectionIsSparse { get; set; }

            public SparseIndexOptIn.ConeManagerState ConeManager { get; set; }
        }
    }
}
