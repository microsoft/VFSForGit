using GVFS.Common.Git;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace GVFS.Common.Sparse
{
    /// <summary>
    /// The decisions and the configuration sequence of the <c>gvfs sparse-index</c> verb, which
    /// turns the automatic sparse index on and off. This class does no I/O.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The feature is off by default. Only <c>gvfs sparse-index --enable</c> turns it on.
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
    /// The verb changes only the primary enlistment. A linked worktree never uses the sparse
    /// index: its mode is always off, and its <c>config.worktree</c> overrides the shared
    /// settings (see <see cref="LinkedWorktreeSettings"/>). Thus enable and disable do not need
    /// to stop or change a worktree mount, and linked worktrees do not stop enable. In a linked
    /// worktree, only <c>--disable</c> runs: it makes a sparse index of that worktree full, as
    /// the recovery from a hand change.
    /// </para>
    /// </remarks>
    public static class SparseIndexOptIn
    {
        public const string VerbName = "sparse-index";
        public const string EnableOption = "--enable";
        public const string DisableOption = "--disable";
        public const string StatusOption = "--status";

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

        /// <summary>
        /// The settings that a linked worktree keeps in its <c>config.worktree</c>, so that it
        /// never uses the sparse index. Enable and disable change only the shared config, which
        /// a linked worktree also reads. These values override it, so that Git writes a full index
        /// in the worktree, and <c>gvfs.auto-sparse-index</c> agrees with the mode of the
        /// worktree, which is always off (see <see cref="SparseIndexState.GetEnlistmentMode"/>).
        /// The worktree mount writes them each time it starts.
        /// </summary>
        public static readonly IReadOnlyList<KeyValuePair<string, string>> LinkedWorktreeSettings = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>(GVFSConstants.GitConfig.AutoSparseIndex, "false"),
            new KeyValuePair<string, string>(GitConfigSetting.CoreSparseCheckoutConeName, "false"),
            new KeyValuePair<string, string>(GitConfigSetting.IndexSparseName, "false"),
        };

        /// <summary>
        /// Return the <c>-c</c> options that give a Git command the settings of
        /// <see cref="LinkedWorktreeSettings"/>, for a command that runs in a new linked worktree
        /// before its mount writes them.
        /// </summary>
        public static string GetLinkedWorktreeConfigArguments()
        {
            return string.Join(" ", LinkedWorktreeSettings.Select(setting => $"-c {setting.Key}={setting.Value}"));
        }

        /// <summary>
        /// Return true when the sparse-checkout file of a new linked worktree is a copy of the cone
        /// file that VFS for Git manages in the primary enlistment. <c>git worktree add</c> makes
        /// such a copy. A linked worktree never uses the sparse index, so the copy has no use
        /// there. Other files are the user's, and they stay.
        /// </summary>
        /// <param name="primaryMode">The mode of the state file of the primary enlistment.</param>
        /// <param name="worktreeFile">The sparse-checkout file of the worktree, or null.</param>
        /// <param name="primaryFile">The sparse-checkout file of the primary enlistment, or null.</param>
        public static bool IsCopyOfManagedConeFile(SparseIndexMode primaryMode, byte[] worktreeFile, byte[] primaryFile)
        {
            return primaryMode == SparseIndexMode.On &&
                worktreeFile != null &&
                primaryFile != null &&
                worktreeFile.AsSpan().SequenceEqual(primaryFile);
        }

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
        /// <param name="countSparseFolders">Returns the number of folders of <c>gvfs sparse</c>.</param>
        /// <remarks>
        /// Linked worktrees do not stop enable: they never use the sparse index (see
        /// <see cref="LinkedWorktreeSettings"/>).
        /// </remarks>
        public static string GetEnableRefusal(
            bool gitSupportsSparseIndex,
            string gitBinPath,
            string gitVersion,
            string indexError,
            Func<int> countSparseFolders)
        {
            ArgumentNullException.ThrowIfNull(countSparseFolders);

            if (!gitSupportsSparseIndex)
            {
                return
                    $"Error: The Git that VFS for Git runs ('{gitBinPath}', version {gitVersion ?? "unknown"}) does not report " +
                    $"'{AutoSparseIndexConeManager.SparseIndexFeature}' in 'git version --build-options'. " +
                    "The sparse index needs a Git with this feature. Nothing was changed.";
            }

            if (indexError != null)
            {
                return $"Error: The index cannot be read: {indexError} Nothing was changed.";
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
