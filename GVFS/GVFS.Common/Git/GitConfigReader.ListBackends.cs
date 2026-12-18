#nullable enable

using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.Common.Git
{
    public sealed partial class GitConfigReader
    {
        internal const string WorktreeConfigExtension = "extensions.worktreeConfig";

        /// <summary>The name of the local config file in the common git directory.</summary>
        internal const string LocalConfigName = "config";

        private delegate bool TryListLocal(out Dictionary<string, List<string>>? entries, out string? error);

        private delegate bool TryListFileEntries(string path, out Dictionary<string, List<string>>? entries, out string? error);

        internal static TryListConfigEntries CreateLibGit2ListBackend(ITracer tracer, Enlistment enlistment)
        {
            return (GitConfigScope? scope, string? configFile, out Dictionary<string, List<string>>? entries, out string? error) =>
                TryListLevelOrFile(
                    enlistment,
                    scope,
                    configFile,
                    (out Dictionary<string, List<string>>? local, out string? localError) =>
                        LibGit2Repo.TryListLocalConfig(tracer, enlistment.WorkingDirectoryBackingRoot, out local, out localError),
                    (string path, out Dictionary<string, List<string>>? file, out string? fileError) =>
                        LibGit2Repo.TryListConfigFile(tracer, path, out file, out fileError),
                    out entries,
                    out error);
        }

        internal static TryListConfigEntries CreateGitListBackend(ITracer tracer, Enlistment enlistment)
        {
            return CreateGitListBackend(
                enlistment,
                () => enlistment.CreateGitProcess(tracer),
                () => (enlistment as GVFSEnlistment)?.DotGitRoot);
        }

        /// <param name="getCommonGitDir">
        /// Returns the common git directory whose config file git lists for the local level, or null to
        /// let <c>git config --local</c> find it.
        /// </param>
        private static TryListConfigEntries CreateGitListBackend(Enlistment enlistment, Func<GitProcess> createGitProcess, Func<string?> getCommonGitDir)
        {
            return (GitConfigScope? scope, string? configFile, out Dictionary<string, List<string>>? entries, out string? error) =>
            {
                GitProcess git = createGitProcess();
                return TryListLevelOrFile(
                    enlistment,
                    scope,
                    configFile,
                    (out Dictionary<string, List<string>>? local, out string? localError) =>
                    {
                        // git config --local follows an inherited GIT_COMMON_DIR, and libgit2 does not.
                        // A GVFS enlistment knows its common git directory, so list that file.
                        string? commonGitDir = getCommonGitDir();
                        if (commonGitDir != null)
                        {
                            string localConfigPath = Path.Combine(commonGitDir, LocalConfigName);
                            if (!File.Exists(localConfigPath))
                            {
                                local = null;
                                localError = $"The local config '{localConfigPath}' does not exist.";
                                return false;
                            }

                            return git.TryListConfigFile(localConfigPath, out local, out localError);
                        }

                        return git.TryListLocalConfig(out local, out localError);
                    },
                    (string path, out Dictionary<string, List<string>>? file, out string? fileError) =>
                    {
                        // git runs in another directory, so resolve a relative path here.
                        string fullPath = Path.GetFullPath(path);

                        // git fails for a missing file, and the reader lists it as empty.
                        if (!File.Exists(fullPath))
                        {
                            file = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                            fileError = null;
                            return true;
                        }

                        return git.TryListConfigFile(fullPath, out file, out fileError);
                    },
                    out entries,
                    out error);
            };
        }

        /// <summary>
        /// Lists a file, the local level, or the worktree level with one backend. Like git, the worktree
        /// level is config.worktree when the local config, without includes, enables extensions.worktreeConfig.
        /// </summary>
        private static bool TryListLevelOrFile(
            Enlistment enlistment,
            GitConfigScope? scope,
            string? configFile,
            TryListLocal listLocal,
            TryListFileEntries listFile,
            out Dictionary<string, List<string>>? entries,
            out string? error)
        {
            if (configFile != null)
            {
                return listFile(configFile, out entries, out error);
            }

            if (!Directory.Exists(enlistment.WorkingDirectoryBackingRoot))
            {
                entries = null;
                error = GitProcess.MissingWorkingDirectoryError(enlistment.WorkingDirectoryBackingRoot);
                return false;
            }

            if (!listLocal(out entries, out error))
            {
                return false;
            }

            if (scope != GitConfigScope.Worktree)
            {
                return true;
            }

            if (!GitConfigSnapshot.FromListing(entries!).TryGetBool(WorktreeConfigExtension, out bool? enabled, out error))
            {
                entries = null;
                return false;
            }

            if (enabled != true)
            {
                entries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                return true;
            }

            string? worktreeConfigPath = GetWorktreeConfigPath(enlistment, out error);
            if (worktreeConfigPath == null)
            {
                entries = null;
                return false;
            }

            return listFile(worktreeConfigPath, out entries, out error);
        }

        /// <summary>
        /// Returns the path of the config.worktree file of the enlistment's worktree.
        /// </summary>
        private static string? GetWorktreeConfigPath(Enlistment enlistment, out string? error)
        {
            error = null;
            if (enlistment is GVFSEnlistment gvfsEnlistment)
            {
                return gvfsEnlistment.WorktreeConfigPath;
            }

            string dotGit = Path.Combine(enlistment.WorkingDirectoryBackingRoot, GVFSConstants.DotGit.Root);
            if (Directory.Exists(dotGit))
            {
                return Path.Combine(dotGit, GVFSConstants.DotGit.WorktreeConfigName);
            }

            GVFSEnlistment.WorktreeInfo? worktree = GVFSEnlistment.TryGetWorktreeInfo(enlistment.WorkingDirectoryBackingRoot, out error);
            if (worktree == null)
            {
                error = "Could not find the git directory of the worktree" + (error == null ? "." : ": " + error);
                return null;
            }

            return Path.Combine(worktree.WorktreeGitDir, GVFSConstants.DotGit.WorktreeConfigName);
        }
    }
}
