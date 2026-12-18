using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace GVFS.Hooks
{
    public partial class Program
    {
        /// <summary>
        /// Creates a reader for the Git config of the current command. libgit2 reads the working
        /// directory in process, and applies the GIT_CONFIG_* environment that the command exports,
        /// such as GIT_CONFIG_PARAMETERS for "git -c". When libgit2 cannot read as git.exe does, the
        /// parent Git's executable reads the config.
        /// </summary>
        /// <param name="getParentPid">Returns the parent Git process ID. Called only for a git.exe read.</param>
        private static GitConfigReader CreateConfigReader(Func<int> getParentPid)
        {
            // See ConfigReadMaxAttempts for why the retry budget is small here.
            return new GitConfigReader(
                NullTracer.Instance,
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>> entries, out string error) =>
                    LibGit2Repo.TryGetConfigEntries(
                        NullTracer.Instance, normalizedCurrentDirectory, names, ConfigReadMaxAttempts, out entries, out error),
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>> entries, out string error) =>
                {
                    string pattern = GitConfigSnapshot.CreateGitPattern(names);
                    ProcessResult result = ReadGitConfig(
                        getParentPid(), string.Join(", ", names), gitPath => GitCommandResolver.CreateConfigEntriesQuery(gitPath, pattern));
                    return GitCommandResolver.TryParseConfigEntries(result, out entries, out error);
                });
        }

        private static bool ConfigurationAllowsHydrationStatus(string[] args)
        {
            return CreateConfigReader(() => TryGetParentPid(args, out int pid) ? pid : throw new InvalidOperationException("Git did not supply the process Id."))
                .GetBoolOrDefault(GVFSConstants.GitConfig.ShowHydrationStatus, GVFSConstants.GitConfig.ShowHydrationStatusDefault);
        }

        /// <summary>
        /// Reads the alias keys that can name <paramref name="command"/>. The reader looks up the
        /// possible names in process. A command with a dot needs a list of all alias keys, which
        /// the parent Git's executable reads.
        /// </summary>
        private static bool TryReadAliasKeys(Lazy<int> parentPid, string command, out IEnumerable<string> keys, out string error)
        {
            string[] names = GitCommandResolver.GetAliasKeyNames(command);
            if (names == null)
            {
                return GitCommandResolver.TryParseAliasKeyOutput(ReadGitAliasKeys(parentPid.Value), out keys, out error);
            }

            keys = Array.Empty<string>();
            error = null;
            if (names.Length == 0)
            {
                return true;
            }

            if (!CreateConfigReader(() => parentPid.Value).TryRead(names, CancellationToken.None, out GitConfigSnapshot snapshot, out string readError))
            {
                error = "Unable to read Git aliases: " + readError;
                return false;
            }

            keys = names.Where(name => snapshot.TryGetValue(name, out _)).ToArray();
            return true;
        }
    }
}
