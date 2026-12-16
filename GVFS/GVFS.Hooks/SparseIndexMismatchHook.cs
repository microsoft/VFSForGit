using GVFS.Common.Sparse;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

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
        private static readonly string[] UnknownMismatch =
        {
            "The sparse-index settings in the Git config do not agree with the sparse-index state of this enlistment.",
            $"To show the details, run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.StatusOption}'.",
        };

        /// <summary>
        /// Return the lines of the mismatch file, or null when it does not exist. When the file
        /// cannot be read, or it is too large or empty, return general lines.
        /// </summary>
        public static string[] ReadLines(string path, Func<string, byte[]> readAllBytes, Action<string> trace)
        {
            ArgumentNullException.ThrowIfNull(readAllBytes);
            trace = trace ?? (message => { });

            byte[] content;
            try
            {
                content = readAllBytes(path);
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                trace($"cannot read {path}: {e.Message}");
                return UnknownMismatch;
            }

            if (content.Length > SparseIndexState.MaxMismatchFileBytes)
            {
                trace($"{path} is larger than {SparseIndexState.MaxMismatchFileBytes} bytes");
                return UnknownMismatch;
            }

            string[] lines = Encoding.UTF8.GetString(content)
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .ToArray();
            return lines.Length > 0 ? lines : UnknownMismatch;
        }

        /// <summary>
        /// Return the lines that the hook writes for <paramref name="mismatch"/>, and whether it
        /// stops the command.
        /// </summary>
        /// <param name="kind">The kind of the command (see <see cref="ConeCommandClassifier"/>).</param>
        /// <param name="command">The Git command, for the message.</param>
        /// <param name="mismatch">The lines of the mismatch file.</param>
        /// <param name="stop">True when the hook must stop the command.</param>
        public static string[] GetMessage(ConeCommandKind kind, string command, string[] mismatch, out bool stop)
        {
            ArgumentNullException.ThrowIfNull(mismatch);

            stop = kind != ConeCommandKind.Other;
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
