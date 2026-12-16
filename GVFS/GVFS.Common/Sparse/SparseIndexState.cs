using GVFS.Common.Git;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace GVFS.Common.Sparse
{
    /// <summary>The sparse-index mode of an enlistment, as its state file records it.</summary>
    public enum SparseIndexMode
    {
        /// <summary>The state file does not exist. This is the default.</summary>
        Off,

        /// <summary>The state file records that the sparse index is on.</summary>
        On,

        /// <summary>The state file cannot be read, or its content is not valid.</summary>
        Unreadable,
    }

    /// <summary>
    /// The sparse-index settings in the Git config. A null value cannot be read. An unset value is
    /// false.
    /// </summary>
    public sealed class SparseIndexRequest
    {
        public SparseIndexRequest(bool? autoSparseIndex, bool? coreSparseCheckout, bool? coreSparseCheckoutCone, bool? indexSparse, string readError = null)
        {
            this.AutoSparseIndex = autoSparseIndex;
            this.CoreSparseCheckout = coreSparseCheckout;
            this.CoreSparseCheckoutCone = coreSparseCheckoutCone;
            this.IndexSparse = indexSparse;
            this.ReadError = readError;
        }

        public bool? AutoSparseIndex { get; }

        public bool? CoreSparseCheckout { get; }

        public bool? CoreSparseCheckoutCone { get; }

        public bool? IndexSparse { get; }

        /// <summary>The first read error, or null.</summary>
        public string ReadError { get; }

        /// <summary>True when a setting cannot be read.</summary>
        public bool HasUnreadableSetting =>
            this.AutoSparseIndex == null || this.CoreSparseCheckout == null || this.CoreSparseCheckoutCone == null || this.IndexSparse == null;

        /// <summary>Return a request in which no setting can be read, because of <paramref name="error"/>.</summary>
        public static SparseIndexRequest Unreadable(string error)
        {
            return new SparseIndexRequest(null, null, null, null, error);
        }

        /// <summary>
        /// Read the settings with <paramref name="readBool"/>, which returns the value of a key,
        /// null when it is not set, and throws when it cannot read it.
        /// </summary>
        public static SparseIndexRequest Read(Func<string, bool?> readBool)
        {
            ArgumentNullException.ThrowIfNull(readBool);

            string readError = null;
            bool? ReadOne(string key)
            {
                try
                {
                    return readBool(key) ?? false;
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    readError = readError ?? $"{key}: {e.Message}";
                    return null;
                }
            }

            bool? autoSparseIndex = ReadOne(GVFSConstants.GitConfig.AutoSparseIndex);
            bool? coreSparseCheckout = ReadOne(GitConfigSetting.CoreSparseCheckoutName);
            bool? coreSparseCheckoutCone = ReadOne(GitConfigSetting.CoreSparseCheckoutConeName);
            bool? indexSparse = ReadOne(GitConfigSetting.IndexSparseName);
            return new SparseIndexRequest(autoSparseIndex, coreSparseCheckout, coreSparseCheckoutCone, indexSparse, readError);
        }
    }

    /// <summary>
    /// The state file of the sparse index, and the check that the Git config agrees with it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Several processes must agree whether the sparse index is on: the mount (the cone manager
    /// and the projection) reads it once when it starts, and the hooks read it for every Git
    /// command. The Git config can change at any time, for example with <c>git config</c> or an
    /// editor, and then these processes would disagree. Thus the Git config is only a request.
    /// The state file <see cref="GVFSConstants.DotGVFS.SparseIndexState"/> is the fact, and
    /// every reader uses it.
    /// </para>
    /// <para>
    /// Only <c>gvfs sparse-index</c> writes and deletes the file. It does this while it holds the
    /// mount lock, and a mount holds that lock while it runs, so the verb does not change the file
    /// while a mount runs. The mount refuses to start when the Git config does not agree with the
    /// file (see <see cref="GetMismatch"/>). Thus a running mount does what the file records.
    /// While the mount runs, it checks the Git config and the file again when one of them changes
    /// (see <see cref="SparseIndexStateMonitor"/>), and it writes
    /// <see cref="GVFSConstants.DotGVFS.SparseIndexMismatch"/> when they do not agree.
    /// </para>
    /// <para>
    /// The file does not exist by default, so an enlistment without it behaves as before.
    /// </para>
    /// </remarks>
    public static class SparseIndexState
    {
        /// <summary>The content of the state file when the sparse index is on.</summary>
        public const string OnContent = "on";

        /// <summary>The mismatch file is not read when it is larger than this.</summary>
        public const int MaxMismatchFileBytes = 8 * 1024;

        /// <summary>The state file is not read when it is larger than this.</summary>
        public const int MaxRecordFileBytes = 64;

        private const string EnableCommand = "'gvfs " + SparseIndexOptIn.VerbName + " " + SparseIndexOptIn.EnableOption + "'";
        private const string DisableCommand = "'gvfs " + SparseIndexOptIn.VerbName + " " + SparseIndexOptIn.DisableOption + "'";
        private const string StatusCommand = "'gvfs " + SparseIndexOptIn.VerbName + " " + SparseIndexOptIn.StatusOption + "'";

        private static readonly string[] UnknownMismatch =
        {
            "The sparse-index settings in the Git config do not agree with the sparse-index state of this enlistment.",
            $"To show the details, run {StatusCommand}.",
        };

        /// <summary>Return the path of the state file in the primary <c>.gvfs</c> folder.</summary>
        public static string GetRecordPath(string primaryDotGVFSRoot)
        {
            return Path.Combine(primaryDotGVFSRoot, GVFSConstants.DotGVFS.SparseIndexState);
        }

        /// <summary>
        /// Return the sparse-index mode of an enlistment. A linked worktree never uses the sparse
        /// index, so its mode is off, and <paramref name="readPrimaryRecord"/> does not run. The
        /// primary enlistment uses the mode of its state file.
        /// </summary>
        public static SparseIndexMode GetEnlistmentMode(bool isLinkedWorktree, Func<SparseIndexMode> readPrimaryRecord)
        {
            ArgumentNullException.ThrowIfNull(readPrimaryRecord);
            return isLinkedWorktree ? SparseIndexMode.Off : readPrimaryRecord();
        }

        /// <summary>
        /// Return null when the Git config of a linked worktree agrees with its mode, which is
        /// always off. Otherwise return the lines that describe the problem and how to correct
        /// it. Only <c>gvfs.auto-sparse-index</c> matters, as for an enlistment without the state
        /// file, and a flag that cannot be read agrees. The verb does not run in a linked
        /// worktree. A remount of the worktree writes its settings again, so the message names
        /// the remount.
        /// </summary>
        public static string[] GetLinkedWorktreeMismatch(SparseIndexRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.AutoSparseIndex != true)
            {
                return null;
            }

            return new[]
            {
                $"{GVFSConstants.GitConfig.AutoSparseIndex} is true in this linked worktree, but a linked worktree does not use the sparse index.",
                "To correct the setting, run 'gvfs unmount' and 'gvfs mount' in this worktree.",
            };
        }

        /// <summary>Read the sparse-index mode of <paramref name="enlistment"/> (see <see cref="GetEnlistmentMode"/>).</summary>
        public static SparseIndexMode ReadEnlistmentMode(GVFSEnlistment enlistment)
        {
            ArgumentNullException.ThrowIfNull(enlistment);
            return GetEnlistmentMode(enlistment.IsWorktree, () => ReadRecordFile(enlistment.PrimaryDotGVFSRoot));
        }

        /// <summary>Return the path of the mismatch file in the <c>.gvfs</c> folder of the mount.</summary>
        public static string GetMismatchPath(string dotGVFSRoot)
        {
            return Path.Combine(dotGVFSRoot, GVFSConstants.DotGVFS.SparseIndexMismatch);
        }

        /// <summary>Return the mode for the content of the state file, or for null when it does not exist.</summary>
        public static SparseIndexMode ParseRecord(string content)
        {
            if (content == null)
            {
                return SparseIndexMode.Off;
            }

            // A byte order mark is not content, as for File.ReadAllText, so that every reader agrees.
            return string.Equals(content.TrimStart('\uFEFF').Trim(), OnContent, StringComparison.Ordinal) ? SparseIndexMode.On : SparseIndexMode.Unreadable;
        }

        /// <summary>
        /// Read the state file with <paramref name="readAllText"/>, which returns null or throws
        /// <see cref="FileNotFoundException"/> or <see cref="DirectoryNotFoundException"/> when the
        /// file does not exist. Any other read error gives <see cref="SparseIndexMode.Unreadable"/>.
        /// </summary>
        public static SparseIndexMode ReadRecord(string path, Func<string, string> readAllText)
        {
            ArgumentNullException.ThrowIfNull(readAllText);

            try
            {
                return ParseRecord(readAllText(path));
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return SparseIndexMode.Off;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return SparseIndexMode.Unreadable;
            }
        }

        /// <summary>
        /// Read the state file of the enlistment from disk, at most
        /// <see cref="MaxRecordFileBytes"/> bytes.
        /// </summary>
        public static SparseIndexMode ReadRecordFile(string primaryDotGVFSRoot)
        {
            return ReadRecord(GetRecordPath(primaryDotGVFSRoot), path => DecodeOrNull(ReadSmallFile(path, MaxRecordFileBytes)));
        }

        /// <summary>
        /// Read the mismatch file from disk, at most <see cref="MaxMismatchFileBytes"/> bytes. See
        /// <see cref="ReadMismatchLines"/>.
        /// </summary>
        public static string[] ReadMismatchFile(string path)
        {
            return ReadMismatchLines(path, filePath => ReadSmallFile(filePath, MaxMismatchFileBytes));
        }

        /// <summary>
        /// Return the lines of the mismatch file, or null when it does not exist. When the file
        /// cannot be read, or it is empty or too large, return general lines, so that a caller
        /// that stops index writers on a mismatch also stops them then. Control and format
        /// characters become '?', because the lines go to a terminal.
        /// </summary>
        /// <param name="path">The path of the mismatch file.</param>
        /// <param name="readSmallFile">
        /// Returns the bytes of the file, or null when it does not exist. Throws
        /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when it cannot read it.
        /// </param>
        public static string[] ReadMismatchLines(string path, Func<string, byte[]> readSmallFile)
        {
            ArgumentNullException.ThrowIfNull(readSmallFile);

            byte[] content;
            try
            {
                content = readSmallFile(path);
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return UnknownMismatch;
            }

            if (content == null)
            {
                return null;
            }

            string[] lines = Encoding.UTF8.GetString(content)
                .Split('\n')
                .Select(line => ReplaceControlCharacters(line.Trim()))
                .Where(line => line.Length > 0)
                .ToArray();
            return lines.Length > 0 ? lines : UnknownMismatch;
        }

        /// <summary>
        /// Read at most <paramref name="maxBytes"/> bytes of a regular file. Return null when the
        /// file does not exist. Throw <see cref="IOException"/> when the file is larger, or when it
        /// is a directory, a reparse point, or a device.
        /// </summary>
        public static byte[] ReadSmallFile(string path, int maxBytes)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return null;
            }

            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                throw new IOException($"'{path}' is not a regular file");
            }

            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] buffer = new byte[maxBytes + 1];
                int length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                if (length > maxBytes)
                {
                    throw new IOException($"'{path}' is larger than {maxBytes} bytes");
                }

                return buffer.AsSpan(0, length).ToArray();
            }
        }

        /// <summary>
        /// The lines for a state file that changed while the mount runs. Only
        /// <c>gvfs sparse-index</c> changes it, and only while no mount runs.
        /// </summary>
        public static string[] GetRecordChangedLines(SparseIndexMode mountRecord, SparseIndexMode currentRecord, string recordPath)
        {
            return new[]
            {
                $"The sparse-index state file '{recordPath}' changed while VFS for Git was mounted (it was {FormatMode(mountRecord)}, and now it is {FormatMode(currentRecord)}). Only 'gvfs {SparseIndexOptIn.VerbName}' changes it.",
                $"To keep the sparse index on, run {EnableCommand}. To turn it off, run {DisableCommand}.",
            };
        }

        private static string FormatMode(SparseIndexMode mode)
        {
            switch (mode)
            {
                case SparseIndexMode.On:
                    return "on";
                case SparseIndexMode.Off:
                    return "off";
                default:
                    return "not readable";
            }
        }

        private static string DecodeOrNull(byte[] content)
        {
            return content == null ? null : Encoding.UTF8.GetString(content);
        }

        private static string ReplaceControlCharacters(string line)
        {
            StringBuilder result = new StringBuilder(line.Length);
            foreach (char character in line)
            {
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(character);
                result.Append(char.IsControl(character) || category == UnicodeCategory.Format ? '?' : character);
            }

            return result.ToString();
        }

        /// <summary>
        /// Return null when the Git config agrees with the state file. Otherwise return the lines
        /// that describe the problem and how to correct it.
        /// </summary>
        /// <remarks>
        /// When the file records "on", every setting that <c>gvfs sparse-index --enable</c> sets
        /// must be true. When there is no file, only <c>gvfs.auto-sparse-index</c> must not be true:
        /// versions of VFS for Git before 2018 set <c>core.sparseCheckout</c>, and Git uses
        /// <c>index.sparse</c> only with a cone-mode sparse-checkout file (see
        /// <see cref="SparseIndexGitSupportGuard"/>).
        /// </remarks>
        /// <param name="record">The mode that the state file records.</param>
        /// <param name="request">The settings in the Git config.</param>
        /// <param name="recordPath">The path of the state file, for the message.</param>
        public static string[] GetMismatch(SparseIndexMode record, SparseIndexRequest request, string recordPath)
        {
            ArgumentNullException.ThrowIfNull(request);

            switch (record)
            {
                case SparseIndexMode.Unreadable:
                    return new[]
                    {
                        $"VFS for Git cannot read the sparse-index state file '{recordPath}'.",
                        $"To turn the sparse index off, run {DisableCommand}. To turn it on, run {EnableCommand}.",
                    };

                case SparseIndexMode.Off:
                    // A flag that cannot be read agrees, as its default did before: an enlistment
                    // that never turned the sparse index on must not stop because the config
                    // cannot be read for a moment.
                    if (request.AutoSparseIndex != true)
                    {
                        return null;
                    }

                    return new[]
                    {
                        $"{GVFSConstants.GitConfig.AutoSparseIndex} is true, but the sparse index is off for this enlistment. Only {EnableCommand} turns the sparse index on.",
                        $"To turn the sparse index on, run {EnableCommand}. To keep it off, run 'git config --unset {GVFSConstants.GitConfig.AutoSparseIndex}' or {DisableCommand}.",
                    };

                default:
                    List<string> notTrue = new List<string>();
                    AddIfNotTrue(notTrue, GVFSConstants.GitConfig.AutoSparseIndex, request.AutoSparseIndex);
                    AddIfNotTrue(notTrue, GitConfigSetting.CoreSparseCheckoutName, request.CoreSparseCheckout);
                    AddIfNotTrue(notTrue, GitConfigSetting.CoreSparseCheckoutConeName, request.CoreSparseCheckoutCone);
                    AddIfNotTrue(notTrue, GitConfigSetting.IndexSparseName, request.IndexSparse);
                    if (notTrue.Count == 0)
                    {
                        return null;
                    }

                    List<string> lines = new List<string>
                    {
                        $"The sparse index is on for this enlistment, but these Git settings are not true: {string.Join(", ", notTrue)}. Only {EnableCommand} and {DisableCommand} change these settings.",
                    };
                    if (request.ReadError != null)
                    {
                        lines.Add("VFS for Git cannot read the Git config: " + request.ReadError);
                    }

                    lines.Add($"To keep the sparse index on, run {EnableCommand}. To turn it off, run {DisableCommand}.");
                    return lines.ToArray();
            }
        }

        private static void AddIfNotTrue(List<string> notTrue, string name, bool? value)
        {
            if (value == null)
            {
                notTrue.Add(name + " (cannot be read)");
            }
            else if (!value.Value)
            {
                notTrue.Add(name);
            }
        }
    }
}
