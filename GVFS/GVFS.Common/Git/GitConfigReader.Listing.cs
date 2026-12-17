#nullable enable

using GVFS.Common.Tracing;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;

namespace GVFS.Common.Git
{
    /// <summary>
    /// A level of the repository configuration that <see cref="GitConfigReader"/> can list.
    /// </summary>
    public enum GitConfigScope
    {
        /// <summary>
        /// The repository config, like <c>git config --local</c>. A linked worktree reads the shared
        /// config of the repository.
        /// </summary>
        Local,

        /// <summary>
        /// The config.worktree file of the current worktree. Git reads this file only when the
        /// local config enables extensions.worktreeConfig, so without the extension the level is empty.
        /// </summary>
        Worktree,
    }

    public sealed partial class GitConfigReader
    {
        private readonly TryListConfigEntries? listWithLibGit2;
        private readonly TryListConfigEntries? listWithGit;

        /// <param name="listWithLibGit2">Lists a level or file in process.</param>
        /// <param name="listWithGit">Lists a level or file with git.exe.</param>
        internal GitConfigReader(
            ITracer? tracer,
            TryReadConfigEntries readWithLibGit2,
            TryReadConfigEntries readWithGit,
            TryListConfigEntries listWithLibGit2,
            TryListConfigEntries listWithGit,
            IDictionary? environment = null,
            Action<Exception>? reportDiagnosticFailure = null)
            : this(tracer, readWithLibGit2, readWithGit, environment, reportDiagnosticFailure)
        {
            this.listWithLibGit2 = listWithLibGit2 ?? throw new ArgumentNullException(nameof(listWithLibGit2));
            this.listWithGit = listWithGit ?? throw new ArgumentNullException(nameof(listWithGit));
        }

        /// <summary>
        /// Lists every value of every key of a file when <paramref name="configFile"/> is set, else of
        /// the level that <paramref name="scope"/> selects. Values are in Git order, without include
        /// files. A missing file lists as empty. A key without a value has a null value.
        /// </summary>
        internal delegate bool TryListConfigEntries(
            GitConfigScope? scope,
            string? configFile,
            out Dictionary<string, List<string>>? entries,
            out string? error);

        /// <summary>
        /// Lists one level like <c>git config --local --list</c>. The listing does not include the
        /// entries of include files, as git does not.
        /// </summary>
        /// <remarks>
        /// <c>git config --worktree</c> reads the local config when the repository has no linked worktree
        /// and fails when it has one, unless extensions.worktreeConfig is enabled.
        /// <see cref="GitConfigScope.Worktree"/> lists only config.worktree, and is empty without the extension.
        /// git.exe ignores the values of GIT_CONFIG_COUNT, GIT_CONFIG_PARAMETERS, GIT_CONFIG_GLOBAL, and
        /// GIT_CONFIG_NOSYSTEM for a level, and libgit2 reads no environment variables. So the reader
        /// uses git.exe only when libgit2 fails, not because of the environment. For a GVFS enlistment,
        /// the git.exe fallback lists the local config file of the common git directory, so that an
        /// inherited GIT_COMMON_DIR cannot select another config.
        /// </remarks>
        internal bool TryList(GitConfigScope scope, out GitConfigSnapshot snapshot, out string? error)
        {
            if (scope != GitConfigScope.Local && scope != GitConfigScope.Worktree)
            {
                throw new ArgumentOutOfRangeException(nameof(scope));
            }

            return this.TryListCore(scope, null, scope == GitConfigScope.Local ? "--local" : "--worktree", out snapshot, out error);
        }

        /// <summary>
        /// Lists a config file like <c>git config --file &lt;path&gt; --list</c>, without include files.
        /// Unlike git, a missing file lists as empty. A relative path is relative to the current directory.
        /// </summary>
        internal bool TryListFile(string path, out GitConfigSnapshot snapshot, out string? error)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new ArgumentException("The path must not be empty.", nameof(path));
            }

            return this.TryListCore(null, path, "--file " + Path.GetFileName(path), out snapshot, out error);
        }

        /// <summary>
        /// Reads the value that <c>git config --local &lt;name&gt;</c> prints, for the level that
        /// <paramref name="scope"/> selects. <paramref name="value"/> is null when the key is unset
        /// in that level, and empty for a key without a value. When the key has several values,
        /// the last value wins. Throws <see cref="ArgumentException"/> for a name that is not a
        /// valid Git configuration key.
        /// </summary>
        public bool TryGetString(GitConfigScope scope, string name, out string? value, out string? error)
        {
            GitConfigSnapshot.NormalizeName(name);
            value = null;
            if (!this.TryList(scope, out GitConfigSnapshot snapshot, out error))
            {
                return false;
            }

            if (snapshot.TryGetValue(name, out string? raw))
            {
                value = raw ?? string.Empty;
            }

            return true;
        }

        private bool TryListCore(
            GitConfigScope? scope,
            string? configFile,
            string description,
            out GitConfigSnapshot snapshot,
            out string? error)
        {
            if (this.listWithLibGit2 == null || this.listWithGit == null)
            {
                throw new InvalidOperationException("This reader cannot list configuration.");
            }

            snapshot = null!;
            try
            {
                if (!this.listWithLibGit2(scope, configFile, out Dictionary<string, List<string>>? entries, out error))
                {
                    // Unlike a merged read, a listing uses git.exe after a transient failure too. libgit2
                    // opens include targets, which git's listing does not read, so the failure can come
                    // from a file that git.exe does not need.
                    this.TraceFallback(new[] { description }, "LibGit2Failure", error);
                    if (!this.listWithGit(scope, configFile, out entries, out error))
                    {
                        return false;
                    }
                }

                snapshot = GitConfigSnapshot.FromListing(entries!);
                error = null;
                return true;
            }
            catch (Exception e) when (e is IOException || e is Win32Exception || e is GitConfigProcessException)
            {
                string detail = e.InnerException == null ? e.Message : e.Message + " " + e.InnerException.Message;
                error = $"Error while listing config ({description}): {detail}";
                return false;
            }
        }
    }
}
