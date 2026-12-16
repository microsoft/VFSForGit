using GVFS.Common.Git;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace GVFS.Common.Sparse
{
    /// <summary>
    /// The decisions and the configuration sequence of the <c>gvfs sparse-index</c> verb, which
    /// turns the automatic sparse index on and off. This class does no I/O.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The feature is off by default. Only <c>gvfs sparse-index --enable</c> and
    /// <c>gvfs clone --sparse-index</c> turn it on. Both write the same settings, a cone file,
    /// and the state file, in the same order (see <see cref="EnableSettings"/>).
    /// </para>
    /// <para>
    /// The Git settings are the request, and the state file of <see cref="SparseIndexState"/> is
    /// the fact. Enable writes the state file last, after the settings and the cone file. Disable
    /// deletes it last. Both run while no mount runs, and they hold the mount lock. A mount refuses
    /// to start when the settings and the state file do not agree, so an interrupted run does not
    /// leave a sparse index that is only partly on. The refusal names this verb, and a second run
    /// finishes the change.
    /// </para>
    /// <para>
    /// Enable sets <c>gvfs.auto-sparse-index</c> first. If the flag came last, an interrupted
    /// enable could leave the Git settings and a cone file without the flag. Git could then write
    /// a sparse index that the projection refuses.
    /// </para>
    /// <para>
    /// Disable makes the index full and deletes the persisted projection before it changes a
    /// setting, and it removes the flag last, so that an interrupted disable stays "not off" and
    /// a second run finishes it. It uses <c>git config --local</c>, not <c>--worktree</c>,
    /// because <c>--worktree</c> fails when another worktree exists and
    /// <c>extensions.worktreeConfig</c> is off.
    /// </para>
    /// <para>
    /// The sparse index does not support linked worktrees yet. Enable refuses while linked
    /// worktrees exist (see <see cref="GetLinkedWorktreeRefusal"/>), and the hooks stop
    /// <c>git worktree add</c> while the state file records "on". A worktree that Git added while
    /// the sparse index was on can have a sparse index. In a linked worktree, only disable runs:
    /// after the primary is off, it makes the index of that worktree full.
    /// </para>
    /// </remarks>
    public static class SparseIndexOptIn
    {
        public const string VerbName = "sparse-index";
        public const string EnableOption = "--enable";
        public const string DisableOption = "--disable";
        public const string StatusOption = "--status";

        /// <summary>The option of <c>gvfs clone</c> that turns the sparse index on for the new enlistment.</summary>
        public const string CloneOption = "--sparse-index";

        /// <summary>The exit code of <c>git config --unset-all</c> when the key is not set.</summary>
        public const int ConfigKeyNotSetExitCode = 5;

        /// <summary>
        /// The arguments of the <c>git update-index</c> command that makes a sparse index full
        /// while the enlistment is not mounted. It turns off the virtual file system, the hooks,
        /// the sparse index, and the sparse checkout for this command only. Git then expands every
        /// sparse-directory entry from its tree, keeps the skip-worktree bits, staged changes, and
        /// merge stages, and does not change the working tree. Without the virtual file system,
        /// Git would otherwise see the projected files outside the cone and clear their
        /// skip-worktree bits, so the command also sets <c>sparse.expectFilesOutsideOfPatterns</c>.
        /// </summary>
        public const string ExpandIndexWithoutMountArguments =
            "-c core.virtualfilesystem= -c core.hookspath= -c index.sparse=false -c core.sparseCheckout=false " +
            "-c sparse.expectFilesOutsideOfPatterns=true update-index --force-write-index";

        /// <summary>The settings that enable sets, in order.</summary>
        public static readonly IReadOnlyList<KeyValuePair<string, string>> EnableSettings = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>(GVFSConstants.GitConfig.AutoSparseIndex, "true"),
            new KeyValuePair<string, string>(GitConfigSetting.CoreSparseCheckoutName, "true"),
            new KeyValuePair<string, string>(GitConfigSetting.CoreSparseCheckoutConeName, "true"),
            new KeyValuePair<string, string>(GitConfigSetting.IndexSparseName, "true"),
        };

        /// <summary>The Git settings that disable removes before it deletes the cone file.</summary>
        public static readonly IReadOnlyList<string> DisableGitSettings = new List<string>
        {
            GitConfigSetting.IndexSparseName,
            GitConfigSetting.CoreSparseCheckoutConeName,
            GitConfigSetting.CoreSparseCheckoutName,
        };

        /// <summary>The state of the mount's cone manager, as the verb sees it.</summary>
        public enum ConeManagerState
        {
            /// <summary>No mount accepts a connection on the pipe.</summary>
            NotMounted,

            /// <summary>The mount is not ready (mounting, unmounting, or failed).</summary>
            MountNotReady,

            /// <summary>The mount manages the cone.</summary>
            Active,

            /// <summary>The mount runs, but it does not manage the cone.</summary>
            NotActive,

            /// <summary>
            /// The mount does not know the request (an older version), or it accepted the
            /// connection and did not reply. Treat it as mounted.
            /// </summary>
            Unknown,
        }

        /// <summary>How disable makes the index full.</summary>
        public enum DisableMethod
        {
            /// <summary>Nothing is on. Disable does nothing.</summary>
            AlreadyOff,

            /// <summary>
            /// The mount's cone manager widens the cone to every top-level directory and applies
            /// it, with the feature still on. Then the verb unmounts, checks the index again, and
            /// turns the settings off.
            /// </summary>
            WidenThroughMount,

            /// <summary>
            /// The verb unmounts when necessary and runs
            /// <see cref="ExpandIndexWithoutMountArguments"/> when the index has sparse-directory
            /// entries. This works also with a Git that does not support the sparse index under a
            /// virtual file system, for example after the mount refused to start.
            /// </summary>
            ExpandWithoutMount,
        }

        /// <summary>The state of the sparse-checkout file.</summary>
        public enum ConeFileKind
        {
            Missing,
            Cone,
            NotCone,
            Unreadable,
        }

        /// <summary>
        /// Return the reply value of a <see cref="NamedPipes.NamedPipeMessages.ConeManagement.StatusRequest"/>
        /// as a <see cref="ConeManagerState"/>.
        /// </summary>
        public static ConeManagerState ParseConeStatusReply(string reply)
        {
            switch (reply)
            {
                case NamedPipes.NamedPipeMessages.ConeManagement.SuccessResult:
                    return ConeManagerState.Active;
                case NamedPipes.NamedPipeMessages.ConeManagement.NotEnabledResult:
                    return ConeManagerState.NotActive;
                case NamedPipes.NamedPipeMessages.MountNotReadyResult:
                    return ConeManagerState.MountNotReady;
                default:
                    return ConeManagerState.Unknown;
            }
        }

        /// <summary>
        /// Return the reason that enable must not run, or null. The checks run in order, and a
        /// check runs only when the checks before it pass, so that enable with a Git that does not
        /// support the sparse index reads nothing else.
        /// </summary>
        /// <param name="gitSupportsSparseIndex">The Git of the enlistment reports <see cref="AutoSparseIndexConeManager.SparseIndexFeature"/>.</param>
        /// <param name="gitBinPath">The Git of the enlistment, which the mount runs.</param>
        /// <param name="gitVersion">The version of that Git, or null when it is not known.</param>
        /// <param name="indexError">Null when the index can be read, else the read error.</param>
        /// <param name="countLinkedWorktrees">Returns the number of linked worktrees, or -1 when they cannot be read.</param>
        /// <param name="countSparseFolders">Returns the number of folders of <c>gvfs sparse</c>.</param>
        public static string GetEnableRefusal(
            bool gitSupportsSparseIndex,
            string gitBinPath,
            string gitVersion,
            string indexError,
            Func<int> countLinkedWorktrees,
            Func<int> countSparseFolders)
        {
            ArgumentNullException.ThrowIfNull(countLinkedWorktrees);
            ArgumentNullException.ThrowIfNull(countSparseFolders);

            if (!gitSupportsSparseIndex)
            {
                return GetGitSupportRefusal(gitBinPath, gitVersion) + " Nothing was changed.";
            }

            if (indexError != null)
            {
                return $"Error: The index cannot be read: {indexError} Nothing was changed.";
            }

            int worktrees = countLinkedWorktrees();
            string worktreeRefusal = GetLinkedWorktreeRefusal(worktrees);
            if (worktreeRefusal != null)
            {
                return worktreeRefusal;
            }

            int sparseFolders = countSparseFolders();
            if (sparseFolders > 0)
            {
                return
                    $"Error: This enlistment uses 'gvfs sparse' ({sparseFolders} folders). " +
                    "The sparse index cannot be used with it. To use the sparse index, run 'gvfs sparse --disable' first. Nothing was changed.";
            }

            return null;
        }

        /// <summary>
        /// Return the reason that <c>gvfs clone --sparse-index</c> must not run, or null. A new
        /// enlistment has no index, no linked worktrees, and no folders of <c>gvfs sparse</c>, so
        /// only the Git check of <see cref="GetEnableRefusal"/> applies before the clone. Clone
        /// runs the check before it uses the network or writes to the disk.
        /// </summary>
        /// <param name="getBuildOptions">Runs <c>git version --build-options</c> with the Git of the new enlistment.</param>
        /// <param name="gitBinPath">The Git of the new enlistment, which the mount runs.</param>
        /// <param name="getGitVersion">Returns the version of that Git, or null when it is not known.</param>
        public static string GetCloneRefusal(Func<GitProcess.Result> getBuildOptions, string gitBinPath, Func<string> getGitVersion)
        {
            ArgumentNullException.ThrowIfNull(getBuildOptions);
            ArgumentNullException.ThrowIfNull(getGitVersion);

            string withoutTheOption = $" To clone without the sparse index, run the command without '{CloneOption}'. Nothing was cloned.";
            GitProcess.Result buildOptions = getBuildOptions();
            if (buildOptions.ExitCodeIsFailure)
            {
                return
                    $"Error: 'git version --build-options' failed with the Git that VFS for Git runs ('{gitBinPath}'), " +
                    $"exit code {buildOptions.ExitCode}: {buildOptions.Errors?.Trim()}" + withoutTheOption;
            }

            if (AutoSparseIndexConeManager.GitSupportsSparseIndex(buildOptions))
            {
                return null;
            }

            return GetGitSupportRefusal(gitBinPath, getGitVersion()) + withoutTheOption;
        }

        /// <summary>
        /// Return the line that <c>gvfs clone --sparse-index</c> writes about the index of the new
        /// enlistment. With the root-only cone, every top-level directory is outside the cone.
        /// </summary>
        /// <param name="entryCount">The entry count of the index header.</param>
        /// <param name="sparseDirectoryCount">The number of sparse-directory entries.</param>
        /// <param name="topLevelDirectoryCount">The number of top-level directories in the index.</param>
        public static string FormatCloneResult(uint entryCount, int sparseDirectoryCount, int topLevelDirectoryCount)
        {
            string line = string.Format(
                CultureInfo.InvariantCulture,
                "The sparse index is on. The index has {0} entries, {1} sparse-directory entries.",
                entryCount,
                sparseDirectoryCount);
            if (sparseDirectoryCount > 0)
            {
                return line;
            }

            if (topLevelDirectoryCount == 0)
            {
                return line + " The branch has no directories, so the index has nothing to collapse.";
            }

            return line + string.Format(
                CultureInfo.InvariantCulture,
                " Warning: Git did not collapse the {0} directories outside the cone. To collapse them, run 'gvfs {1} {2}'.",
                topLevelDirectoryCount,
                VerbName,
                EnableOption);
        }

        /// <summary>
        /// Return the reason that the sparse index cannot be turned on with this Git. The text
        /// names the Git and its version, so that the user can find the Git that VFS for Git runs.
        /// </summary>
        private static string GetGitSupportRefusal(string gitBinPath, string gitVersion)
        {
            return
                $"Error: The Git that VFS for Git runs ('{gitBinPath}', version {gitVersion ?? "unknown"}) does not report " +
                $"'{AutoSparseIndexConeManager.SparseIndexFeature}' in 'git version --build-options'. " +
                "The sparse index needs a Git with this feature.";
        }

        /// <summary>
        /// Return the reason that enable must not run because of linked worktrees, or null. The
        /// sparse index does not support linked worktrees yet. Enable checks the count again under
        /// the mount lock, after the unmount, so that a worktree that was added in the meantime
        /// also stops it.
        /// </summary>
        /// <param name="linkedWorktrees">The number of linked worktrees, or -1 when they cannot be read.</param>
        public static string GetLinkedWorktreeRefusal(int linkedWorktrees)
        {
            if (linkedWorktrees == 0)
            {
                return null;
            }

            if (linkedWorktrees < 0)
            {
                return "Error: VFS for Git cannot read the linked worktrees of this enlistment, and the sparse index does not support linked worktrees yet. " +
                    "To show them, run 'git worktree list'. Nothing was changed.";
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "Error: This enlistment has linked worktrees ({0}), and the sparse index does not support linked worktrees yet. " +
                "To turn the sparse index on, remove the linked worktrees first, or wait for worktree support. " +
                "To show them, run 'git worktree list'. Before you remove a worktree, commit and push or back up any work in it that you need to keep. " +
                "To remove one, run 'git worktree remove <path>'. Nothing was changed.",
                linkedWorktrees);
        }

        /// <summary>
        /// Return the lines that name the linked worktrees whose index is sparse or cannot be read,
        /// with the recovery step, or no lines when there are none.
        /// </summary>
        /// <param name="listError">The reason that the linked worktrees cannot be listed, or null.</param>
        public static List<string> GetSparseLinkedWorktreeLines(IReadOnlyCollection<string> sparseWorktrees, IReadOnlyCollection<string> unreadableWorktrees, string listError = null)
        {
            ArgumentNullException.ThrowIfNull(sparseWorktrees);
            ArgumentNullException.ThrowIfNull(unreadableWorktrees);

            List<string> lines = new List<string>();
            if (listError != null)
            {
                lines.Add(
                    $"VFS for Git cannot read the linked worktrees of this enlistment: {listError} To show them, run 'git worktree list'. " +
                    $"If a linked worktree does not mount, run 'gvfs {VerbName} {DisableOption}' in that worktree.");
            }

            foreach (string worktree in sparseWorktrees)
            {
                lines.Add($"The linked worktree '{worktree}' still has a sparse index. To make it full, run 'gvfs {VerbName} {DisableOption}' in that worktree.");
            }

            foreach (string worktree in unreadableWorktrees)
            {
                lines.Add($"VFS for Git cannot read the index of the linked worktree '{worktree}'. If that worktree does not mount, run 'gvfs {VerbName} {DisableOption}' in it.");
            }

            return lines;
        }

        /// <summary>
        /// Return true when no part of the sparse index is on: the state file, the flag, a Git
        /// setting, the cone file, or a sparse-directory entry in the index or in the persisted
        /// projection. <c>core.sparseCheckout</c> with a file that is not in cone mode does not
        /// count (see <see cref="SparseIndexGitSupportGuard"/>).
        /// </summary>
        /// <param name="record">The mode that the state file records.</param>
        /// <param name="autoSparseIndex">The flag, or null when it cannot be read.</param>
        /// <param name="coneModeSetting">The value of <c>core.sparseCheckoutCone</c>; true when it cannot be read.</param>
        /// <param name="indexSparse">The value of <c>index.sparse</c>; true when it cannot be read.</param>
        /// <param name="coneFile">The state of the sparse-checkout file.</param>
        /// <param name="indexIsSparse">The index has sparse-directory entries; true when it cannot be read.</param>
        /// <param name="projectionIsSparse">The persisted projection has sparse-directory entries; true when it cannot be read.</param>
        public static bool IsOff(SparseIndexMode record, bool? autoSparseIndex, bool coneModeSetting, bool indexSparse, ConeFileKind coneFile, bool indexIsSparse, bool projectionIsSparse)
        {
            return record == SparseIndexMode.Off &&
                autoSparseIndex == false &&
                !coneModeSetting &&
                !indexSparse &&
                coneFile != ConeFileKind.Cone &&
                coneFile != ConeFileKind.Unreadable &&
                !indexIsSparse &&
                !projectionIsSparse;
        }

        /// <summary>Choose how disable makes the index full.</summary>
        public static DisableMethod ChooseDisableMethod(bool isOff, ConeManagerState coneManager)
        {
            if (isOff)
            {
                return DisableMethod.AlreadyOff;
            }

            return coneManager == ConeManagerState.Active ? DisableMethod.WidenThroughMount : DisableMethod.ExpandWithoutMount;
        }

        /// <summary>
        /// Return true when <c>git config --unset-all</c> removed the key, or the key was not set.
        /// </summary>
        public static bool IsUnsetSuccess(int exitCode)
        {
            return exitCode == 0 || exitCode == ConfigKeyNotSetExitCode;
        }

        /// <summary>
        /// Return the entry count of the full index: the entries of the sparse index, without its
        /// sparse-directory entries, plus the entries of their trees.
        /// </summary>
        public static long GetFullIndexEntryCount(uint sparseIndexEntryCount, int sparseDirectoryCount, long treeEntryCount)
        {
            return (long)sparseIndexEntryCount - sparseDirectoryCount + treeEntryCount;
        }

        /// <summary>
        /// Return the widen paths that make the cone include every directory: each top-level
        /// directory with a trailing '/', in requests of at most
        /// <see cref="AutoSparseIndexConeManager.MaxWidenPaths"/> paths.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// A directory is not a path that a widen request can carry, or it is not valid UTF-8 (it
        /// has U+FFFD). Git compares the bytes, so such a directory cannot be in the cone.
        /// </exception>
        public static List<List<string>> GetWidenAllRequests(IReadOnlyList<string> topLevelDirectories)
        {
            ArgumentNullException.ThrowIfNull(topLevelDirectories);

            List<List<string>> requests = new List<List<string>>();
            List<string> current = null;
            foreach (string directory in topLevelDirectories)
            {
                string path = directory + GVFSConstants.GitPathSeparatorString;
                if (directory.Contains('\uFFFD') || !ConePathspecResolver.IsValidGitPath(path) || !ConePatternSet.IsValidDirectory(directory))
                {
                    throw new ArgumentException($"The top-level directory '{directory}' cannot be in a cone-mode sparse-checkout file.", nameof(topLevelDirectories));
                }

                if (current == null || current.Count == AutoSparseIndexConeManager.MaxWidenPaths)
                {
                    current = new List<string>();
                    requests.Add(current);
                }

                current.Add(path);
            }

            return requests;
        }

        /// <summary>The lines of <c>gvfs sparse-index --status</c>. A null setting cannot be read.</summary>
        public static List<string> FormatStatus(
            SparseIndexMode record,
            string recordPath,
            bool? autoSparseIndex,
            bool? coreSparseCheckout,
            bool? coreSparseCheckoutCone,
            bool? indexSparse,
            bool gitSupportsSparseIndex,
            string gitBinPath,
            string gitVersion,
            ConeFileKind coneFile,
            ConePatternSet cone,
            GitIndexSummary index,
            string indexError,
            ConeManagerState coneManager)
        {
            List<string> lines = new List<string>();
            lines.Add("Sparse index (recorded by 'gvfs " + VerbName + "'): " + FormatRecord(record));
            lines.Add($"{GVFSConstants.GitConfig.AutoSparseIndex}: {FormatSetting(autoSparseIndex)}");
            lines.Add(
                $"Git settings: {GitConfigSetting.CoreSparseCheckoutName}={FormatSetting(coreSparseCheckout)}, " +
                $"{GitConfigSetting.CoreSparseCheckoutConeName}={FormatSetting(coreSparseCheckoutCone)}, {GitConfigSetting.IndexSparseName}={FormatSetting(indexSparse)}");
            string[] mismatch = SparseIndexState.GetMismatch(
                record,
                new SparseIndexRequest(autoSparseIndex, coreSparseCheckout, coreSparseCheckoutCone, indexSparse),
                recordPath);
            if (mismatch == null)
            {
                lines.Add("Settings: agree with the record");
            }
            else
            {
                lines.Add("Settings: do not agree with the record. " + string.Join(" ", mismatch));
            }

            lines.Add($"Git: '{gitBinPath}', version {gitVersion ?? "unknown"}, {(gitSupportsSparseIndex ? "supports" : "does not support")} the sparse index ('{AutoSparseIndexConeManager.SparseIndexFeature}')");
            lines.Add("Cone: " + FormatCone(coneFile, cone));
            lines.Add("Index: " + FormatIndex(index, indexError));
            lines.Add("Mount: " + FormatConeManager(coneManager));
            return lines;
        }

        private static string FormatRecord(SparseIndexMode record)
        {
            switch (record)
            {
                case SparseIndexMode.On:
                    return "on";
                case SparseIndexMode.Off:
                    return "off";
                default:
                    return "the state file cannot be read";
            }
        }

        private static string FormatSetting(bool? value)
        {
            if (!value.HasValue)
            {
                return "not readable";
            }

            return value.Value ? "true" : "false";
        }

        private static string FormatCone(ConeFileKind coneFile, ConePatternSet cone)
        {
            switch (coneFile)
            {
                case ConeFileKind.Missing:
                    return "no sparse-checkout file";
                case ConeFileKind.NotCone:
                    return "the sparse-checkout file is not a cone-mode file";
                case ConeFileKind.Unreadable:
                    return "the sparse-checkout file cannot be read";
                default:
                    if (cone == null)
                    {
                        return "the sparse-checkout file has the cone-mode header, but its patterns are not valid cone patterns";
                    }

                    int count = cone.ParentOnlyDirectories.Count + cone.RecursiveDirectories.Count;
                    return string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} directories ({1} with only their files, {2} with their subtrees)",
                        count,
                        cone.ParentOnlyDirectories.Count,
                        cone.RecursiveDirectories.Count);
            }
        }

        private static string FormatIndex(GitIndexSummary index, string indexError)
        {
            if (index == null)
            {
                return "cannot be read: " + indexError;
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "{0} entries (version {1}), {2}",
                index.EntryCount,
                index.Version,
                index.IsSparse
                    ? string.Format(CultureInfo.InvariantCulture, "sparse: {0} sparse-directory entries", index.SparseDirectoryCount)
                    : "full: no sparse-directory entries");
        }

        private static string FormatConeManager(ConeManagerState state)
        {
            switch (state)
            {
                case ConeManagerState.NotMounted:
                    return "not mounted";
                case ConeManagerState.MountNotReady:
                    return "not ready";
                case ConeManagerState.Active:
                    return "mounted, manages the sparse-index cone";
                case ConeManagerState.NotActive:
                    return "mounted, does not manage the sparse-index cone";
                default:
                    return "mounted, does not report whether it manages the sparse-index cone";
            }
        }
    }
}
