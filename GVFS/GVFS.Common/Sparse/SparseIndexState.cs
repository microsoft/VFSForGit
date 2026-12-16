using GVFS.Common.Git;
using System;
using System.Collections.Generic;
using System.IO;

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
        public SparseIndexRequest(bool? autoSparseIndex, bool? coreSparseCheckout, bool? coreSparseCheckoutCone, bool? indexSparse)
        {
            this.AutoSparseIndex = autoSparseIndex;
            this.CoreSparseCheckout = coreSparseCheckout;
            this.CoreSparseCheckoutCone = coreSparseCheckoutCone;
            this.IndexSparse = indexSparse;
        }

        public bool? AutoSparseIndex { get; }

        public bool? CoreSparseCheckout { get; }

        public bool? CoreSparseCheckoutCone { get; }

        public bool? IndexSparse { get; }

        /// <summary>True when a setting cannot be read.</summary>
        public bool HasUnreadableSetting =>
            this.AutoSparseIndex == null || this.CoreSparseCheckout == null || this.CoreSparseCheckoutCone == null || this.IndexSparse == null;

        /// <summary>
        /// Read the settings with <paramref name="readBool"/>, which returns the value of a key,
        /// null when it is not set, and throws when it cannot read it.
        /// </summary>
        public static SparseIndexRequest Read(Func<string, bool?> readBool)
        {
            ArgumentNullException.ThrowIfNull(readBool);

            return new SparseIndexRequest(
                ReadOne(readBool, GVFSConstants.GitConfig.AutoSparseIndex),
                ReadOne(readBool, GitConfigSetting.CoreSparseCheckoutName),
                ReadOne(readBool, GitConfigSetting.CoreSparseCheckoutConeName),
                ReadOne(readBool, GitConfigSetting.IndexSparseName));
        }

        private static bool? ReadOne(Func<string, bool?> readBool, string key)
        {
            try
            {
                return readBool(key) ?? false;
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                return null;
            }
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
    /// mount lock, and a mount holds that lock while it runs, so the file does not change while a
    /// mount runs. The mount refuses to start when the Git config does not agree with the file
    /// (see <see cref="GetMismatch"/>). Thus a running mount always does what the file records.
    /// While the mount runs, it checks the Git config again when the config file changes, and it
    /// writes <see cref="GVFSConstants.DotGVFS.SparseIndexMismatch"/> when they do not agree.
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

        private const string EnableCommand = "'gvfs " + SparseIndexOptIn.VerbName + " " + SparseIndexOptIn.EnableOption + "'";
        private const string DisableCommand = "'gvfs " + SparseIndexOptIn.VerbName + " " + SparseIndexOptIn.DisableOption + "'";

        /// <summary>Return the path of the state file in the primary <c>.gvfs</c> folder.</summary>
        public static string GetRecordPath(string primaryDotGVFSRoot)
        {
            return Path.Combine(primaryDotGVFSRoot, GVFSConstants.DotGVFS.SparseIndexState);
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

            return string.Equals(content.Trim(), OnContent, StringComparison.Ordinal) ? SparseIndexMode.On : SparseIndexMode.Unreadable;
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
        /// Return null when the Git config agrees with the state file. Otherwise return the lines
        /// that describe the problem and how to correct it.
        /// </summary>
        /// <remarks>
        /// When the file records "on", every setting that <c>gvfs sparse-index --enable</c> sets
        /// must be true. When there is no file, only <c>gvfs.auto-sparse-index</c> must be false:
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
                    if (request.AutoSparseIndex == false)
                    {
                        return null;
                    }

                    if (request.AutoSparseIndex == null)
                    {
                        return new[]
                        {
                            $"The sparse index is off for this enlistment, but VFS for Git cannot read {GVFSConstants.GitConfig.AutoSparseIndex}.",
                            $"To keep the sparse index off, run 'git config --unset {GVFSConstants.GitConfig.AutoSparseIndex}'. To turn it on, run {EnableCommand}.",
                        };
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

                    return new[]
                    {
                        $"The sparse index is on for this enlistment, but these Git settings are not true: {string.Join(", ", notTrue)}. Only {EnableCommand} and {DisableCommand} change these settings.",
                        $"To keep the sparse index on, run {EnableCommand}. To turn it off, run {DisableCommand}.",
                    };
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
