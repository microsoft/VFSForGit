using GVFS.Common;
using System;
using System.Collections.Generic;

namespace GVFS.Hooks
{
    /// <summary>
    /// Decides if the pre-command hook stops a <c>git sparse-checkout</c> command, because VFS for
    /// Git manages the sparse-checkout file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <c>gvfs.auto-sparse-index</c> is true, the mount writes <c>info/sparse-checkout</c>
    /// from the modified paths and the paths that Git commands name, and it applies the cone to
    /// the index itself. A user command that changes the sparse-checkout state works against the
    /// mount:
    /// <list type="bullet">
    /// <item><c>set</c>, <c>add</c>, and <c>init</c> write a cone that the mount replaces at its
    /// next cone write. <c>init</c> also changes the Git config that VFS for Git manages.</item>
    /// <item><c>reapply</c> changes the index while the mount can apply the cone itself.</item>
    /// <item><c>disable</c> turns off the Git settings, but not <c>gvfs.auto-sparse-index</c>.</item>
    /// </list>
    /// The hook stops these subcommands. <c>list</c> and <c>check-rules</c> only read, so they
    /// run. Git itself stops <c>clean</c>, and the forms that leave cone mode or the sparse
    /// index, under a virtual file system. A subcommand that this class does not know runs, and
    /// Git reports it.
    /// </para>
    /// <para>
    /// The check uses the feature flag, not the header of the cone file. A hand edit can remove
    /// the header, and the mount then writes its cone again, so the file stays managed.
    /// </para>
    /// <para>
    /// The mount runs its own <c>git sparse-checkout reapply</c> with
    /// <c>COMMAND_HOOK_LOCK=true</c>, and Git then does not run the pre-command hook. Thus this
    /// guard never sees that command.
    /// </para>
    /// </remarks>
    internal static class SparseCheckoutCommandGuard
    {
        public const string SparseCheckoutCommand = "sparse-checkout";

        /// <summary>
        /// The line that tells the user how to turn the sparse index off.
        /// </summary>
        internal const string TurnOffLine =
            "To turn the sparse index off, use the 'gvfs sparse-index' command of a later version of VFS for Git.";

        // Git matches a subcommand exactly (see GitPathspecParser), so this set does too.
        private static readonly HashSet<string> StoppedSubcommands = new HashSet<string>(StringComparer.Ordinal)
        {
            "add",
            "disable",
            "init",
            "reapply",
            "set",
        };

        /// <summary>
        /// Return the error message when the hook must stop the command, or null.
        /// </summary>
        /// <param name="args">The hook arguments: the hook type, the command, and the command's arguments.</param>
        /// <param name="readFeatureFlag">
        /// Returns the value of <c>gvfs.auto-sparse-index</c>, or null when the hook cannot read
        /// it. Called only for a subcommand that this class stops, so that other commands do not
        /// pay for the config read.
        /// </param>
        public static string[] GetStopMessage(string[] args, Func<bool?> readFeatureFlag)
        {
            ArgumentNullException.ThrowIfNull(readFeatureFlag);

            ParsedGitCommand parsed = GitPathspecParser.ParseHookArgs(args);
            if (!string.Equals(parsed.Command, SparseCheckoutCommand, StringComparison.Ordinal) ||
                parsed.Subcommand == null ||
                !StoppedSubcommands.Contains(parsed.Subcommand))
            {
                return null;
            }

            bool? featureFlag = readFeatureFlag();
            if (featureFlag == false)
            {
                return null;
            }

            string command = $"'git {SparseCheckoutCommand} {parsed.Subcommand}'";
            List<string> lines = new List<string>();
            if (featureFlag == null)
            {
                // When the flag cannot be read, VFS for Git can manage the file. A command that
                // changes it can then make the index full, so the hook stops it.
                lines.Add($"Error: VFS for Git stopped {command}, because it cannot read {GVFSConstants.GitConfig.AutoSparseIndex}.");
                lines.Add("When this setting is true, VFS for Git manages the sparse-checkout file.");
                lines.Add($"Make sure that 'git config --get {GVFSConstants.GitConfig.AutoSparseIndex}' shows true or false, and then run the command again.");
                return lines.ToArray();
            }

            lines.Add($"Error: VFS for Git stopped {command}, because VFS for Git manages the sparse-checkout file of this enlistment ({GVFSConstants.GitConfig.AutoSparseIndex} is true).");
            switch (parsed.Subcommand)
            {
                case "reapply":
                    lines.Add("VFS for Git applies the cone to the index itself, with the settings that the virtual file system needs.");
                    break;

                case "disable":
                    lines.Add($"This command does not change {GVFSConstants.GitConfig.AutoSparseIndex}, so VFS for Git uses the sparse index again.");
                    break;

                case "init":
                    lines.Add("VFS for Git writes its own cone again at the next cone change, and it manages the Git config that this command changes.");
                    break;

                default:
                    lines.Add("VFS for Git writes its own cone again at the next cone change, so the change of this command does not stay.");
                    break;
            }

            lines.Add("VFS for Git adds the directories of the files that you change, and of the paths that Git commands name, to the cone.");
            lines.Add($"To show the cone, run 'git {SparseCheckoutCommand} list'.");
            lines.Add(TurnOffLine);
            return lines.ToArray();
        }
    }
}
