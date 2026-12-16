using GVFS.Common.Sparse;
using System;
using System.Collections.Generic;

namespace GVFS.Hooks
{
    /// <summary>
    /// Decides what the pre-command hook does when the mount reports that the sparse-index
    /// settings in the Git config do not agree with the sparse-index state file (see
    /// <see cref="SparseIndexState"/> and <see cref="SparseIndexStateMonitor"/>).
    /// </summary>
    /// <remarks>
    /// The hooks and the mount both follow the state file, so they agree with each other. But the
    /// Git settings also change what Git itself does, and the user who changed them can expect a
    /// different mode. Thus a command that writes the index (or unstages files) stops before Git
    /// runs, as it does when the hook cannot prepare the sparse index. Other commands run, and the
    /// hook writes a warning.
    /// </remarks>
    internal static class SparseIndexMismatchHook
    {
        private const string ResetCommand = "reset";

        /// <summary>
        /// Return the lines that the hook writes for <paramref name="mismatch"/>, and whether it
        /// stops the command.
        /// </summary>
        /// <remarks>
        /// The command is classified as if a cone were managed, so that an unstage command also
        /// stops when the sparse index is off but the flag was set by hand. Every <c>git reset</c>
        /// stops, also the forms that the cone requests do not prepare (for example <c>-p</c> or
        /// <c>--pathspec-from-file</c>), because they change the index too.
        /// </remarks>
        /// <param name="command">The Git command, in lowercase, without a "git-" prefix.</param>
        /// <param name="args">The hook arguments: the hook type, the command, and the command's arguments.</param>
        /// <param name="mismatch">The lines of the mismatch file (see <see cref="SparseIndexState.ReadMismatchFile"/>).</param>
        /// <param name="stop">True when the hook must stop the command.</param>
        public static string[] GetMessage(string command, string[] args, string[] mismatch, out bool stop)
        {
            ArgumentNullException.ThrowIfNull(mismatch);

            stop = string.Equals(command, ResetCommand, StringComparison.Ordinal) ||
                ConeCommandClassifier.Classify(command, args, () => true) != ConeCommandKind.Other;
            List<string> lines = new List<string>();
            if (stop)
            {
                lines.Add($"Error: VFS for Git stopped 'git {command}', because the sparse-index settings do not agree. Git did not run the command.");
            }
            else
            {
                lines.Add("Warning: The sparse-index settings do not agree. Git runs this command, but VFS for Git stops commands that write the index.");
            }

            lines.AddRange(mismatch);
            return lines.ToArray();
        }
    }
}
