using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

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
    /// Enable sets <c>gvfs.auto-sparse-index</c> first. Until the other settings and the cone file
    /// exist, the mount then only warns and does not change the cone, and the projection can read
    /// a sparse index. If the flag came last, an interrupted enable could leave the Git settings
    /// and a cone file without the flag. Git could then write a sparse index that the projection
    /// refuses.
    /// </para>
    /// <para>
    /// Disable makes the index full before it changes a setting, and it removes the flag last,
    /// for the same reason. It uses <c>git config --local</c>, not <c>--worktree</c>, because
    /// <c>--worktree</c> fails when another worktree exists and <c>extensions.worktreeConfig</c>
    /// is off.
    /// </para>
    /// </remarks>
    public static class SparseIndexOptIn
    {
        public const string VerbName = "sparse-index";
        public const string EnableOption = "--enable";
        public const string DisableOption = "--disable";
        public const string StatusOption = "--status";

        public const string CoreSparseCheckoutConeName = "core.sparsecheckoutcone";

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
            new KeyValuePair<string, string>(Git.GitConfigSetting.CoreSparseCheckoutName, "true"),
            new KeyValuePair<string, string>(CoreSparseCheckoutConeName, "true"),
            new KeyValuePair<string, string>(Git.GitConfigSetting.IndexSparseName, "true"),
        };

        /// <summary>The settings that disable removes, in order. The flag is last.</summary>
        public static readonly IReadOnlyList<string> DisableSettings = new List<string>
        {
            Git.GitConfigSetting.IndexSparseName,
            CoreSparseCheckoutConeName,
            Git.GitConfigSetting.CoreSparseCheckoutName,
            GVFSConstants.GitConfig.AutoSparseIndex,
        };

        /// <summary>The state of the mount's cone manager, as the verb sees it.</summary>
        public enum ConeManagerState
        {
            /// <summary>No mount answers on the pipe.</summary>
            NotMounted,

            /// <summary>The mount is not ready (mounting, unmounting, or failed).</summary>
            MountNotReady,

            /// <summary>The mount manages the cone.</summary>
            Active,

            /// <summary>The mount runs, but it does not manage the cone.</summary>
            NotActive,

            /// <summary>The mount does not know the request (an older version).</summary>
            Unknown,
        }

        /// <summary>How disable makes the index full.</summary>
        public enum DisableMethod
        {
            /// <summary>Nothing is on. Disable does nothing.</summary>
            AlreadyOff,

            /// <summary>
            /// The mount's cone manager widens the cone to every top-level directory and applies
            /// it, with the feature still on. Then the verb unmounts and turns the settings off.
            /// </summary>
            WidenThroughMount,

            /// <summary>
            /// The verb unmounts when necessary and runs
            /// <see cref="ExpandIndexWithoutMountArguments"/> when the index has sparse-directory
            /// entries. This works also with a Git that does not support the sparse index, for
            /// example after the mount refused to start.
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
        /// Return the reason that enable must not run, or null.
        /// </summary>
        /// <param name="gitSupportsSparseIndex">The Git of the enlistment reports <see cref="AutoSparseIndexConeManager.SparseIndexFeature"/>.</param>
        /// <param name="gitBinPath">The Git of the enlistment, which the mount runs.</param>
        /// <param name="gitVersion">The version of that Git, or null when it is not known.</param>
        /// <param name="isWorktree">The verb runs in a linked worktree.</param>
        /// <param name="hasLinkedWorktrees">The enlistment has linked worktrees.</param>
        /// <param name="sparseFolderCount">The number of folders of <c>gvfs sparse</c>.</param>
        public static string GetEnableRefusal(bool gitSupportsSparseIndex, string gitBinPath, string gitVersion, bool isWorktree, bool hasLinkedWorktrees, int sparseFolderCount)
        {
            if (isWorktree)
            {
                return "Error: 'gvfs sparse-index' does not support a linked worktree. Run it in the primary enlistment.";
            }

            if (!gitSupportsSparseIndex)
            {
                return
                    $"Error: The Git that VFS for Git runs ('{gitBinPath}', version {gitVersion ?? "unknown"}) does not report " +
                    $"'{AutoSparseIndexConeManager.SparseIndexFeature}' in 'git version --build-options'. " +
                    "The sparse index needs a Git with this feature. Nothing was changed.";
            }

            if (hasLinkedWorktrees)
            {
                return "Error: This enlistment has linked worktrees, and the sparse index does not support worktrees yet. Nothing was changed.";
            }

            if (sparseFolderCount > 0)
            {
                return
                    $"Error: This enlistment uses 'gvfs sparse' ({sparseFolderCount} folders). " +
                    "The sparse index cannot be used with it. To use the sparse index, run 'gvfs sparse --disable' first. Nothing was changed.";
            }

            return null;
        }

        /// <summary>
        /// Return true when no part of the sparse index is on: the flag, a Git setting, the cone
        /// file, or a sparse-directory entry in the index. <c>core.sparseCheckout</c> with a file
        /// that is not in cone mode is the state of an enlistment that VFS for Git created before
        /// 2018, and it does not count.
        /// </summary>
        public static bool IsOff(bool? autoSparseIndex, bool coneModeSetting, bool indexSparse, ConeFileKind coneFile, bool indexIsSparse)
        {
            return autoSparseIndex == false &&
                !coneModeSetting &&
                !indexSparse &&
                coneFile != ConeFileKind.Cone &&
                coneFile != ConeFileKind.Unreadable &&
                !indexIsSparse;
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
        /// Return the widen paths that make the cone include every directory: each top-level
        /// directory with a trailing '/', in requests of at most
        /// <see cref="AutoSparseIndexConeManager.MaxWidenPaths"/> paths.
        /// </summary>
        /// <exception cref="ArgumentException">A directory is not a path that a widen request can carry.</exception>
        public static List<List<string>> GetWidenAllRequests(IReadOnlyList<string> topLevelDirectories)
        {
            ArgumentNullException.ThrowIfNull(topLevelDirectories);

            List<List<string>> requests = new List<List<string>>();
            List<string> current = null;
            foreach (string directory in topLevelDirectories)
            {
                string path = directory + GVFSConstants.GitPathSeparatorString;
                if (!ConePathspecResolver.IsValidGitPath(path) || !ConePatternSet.IsValidDirectory(directory))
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

        /// <summary>The lines of <c>gvfs sparse-index --status</c>.</summary>
        public static List<string> FormatStatus(
            bool? autoSparseIndex,
            bool coreSparseCheckout,
            bool coreSparseCheckoutCone,
            bool indexSparse,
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
            lines.Add($"{GVFSConstants.GitConfig.AutoSparseIndex}: {FormatFlag(autoSparseIndex)}");
            lines.Add(
                $"Git settings: {Git.GitConfigSetting.CoreSparseCheckoutName}={FormatBool(coreSparseCheckout)}, " +
                $"{CoreSparseCheckoutConeName}={FormatBool(coreSparseCheckoutCone)}, {Git.GitConfigSetting.IndexSparseName}={FormatBool(indexSparse)}");
            lines.Add($"Git: '{gitBinPath}', version {gitVersion ?? "unknown"}, {(gitSupportsSparseIndex ? "supports" : "does not support")} the sparse index ('{AutoSparseIndexConeManager.SparseIndexFeature}')");
            lines.Add("Cone: " + FormatCone(coneFile, cone));
            lines.Add("Index: " + FormatIndex(index, indexError));
            lines.Add("Mount: " + FormatConeManager(coneManager));
            return lines;
        }

        private static string FormatFlag(bool? value)
        {
            return value.HasValue ? FormatBool(value.Value) : "not readable";
        }

        private static string FormatBool(bool value)
        {
            return value ? "true" : "false";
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

            StringBuilder builder = new StringBuilder();
            builder.AppendFormat(CultureInfo.InvariantCulture, "{0} entries (version {1}), ", index.EntryCount, index.Version);
            builder.Append(index.IsSparse
                ? string.Format(CultureInfo.InvariantCulture, "sparse: {0} sparse-directory entries", index.SparseDirectoryCount)
                : "full: no sparse-directory entries");
            return builder.ToString();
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
