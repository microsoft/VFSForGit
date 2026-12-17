using System.CommandLine;
using System.Runtime.CompilerServices;
using GVFS.Common;
using GVFS.PlatformLoader;
using System;

[assembly: InternalsVisibleTo("GVFS.CommandLine.Tests")]

namespace GVFS.Mount
{
    public class Program
    {
        private const string GitConfigParameters = "GIT_CONFIG_PARAMETERS";

        public static int Main(string[] args)
        {
            // `git -c` gives its one-time settings to child processes in GIT_CONFIG_PARAMETERS.
            // A mount that a Git hook starts inherits them. Remove them before any Git config
            // read, so that they do not apply for the life of the mount.
            bool removedGitConfigParameters = RemoveGitConfigParameters();

            GVFSPlatformLoader.Initialize();

            RootCommand rootCommand = InProcessMountVerb.BuildRootCommand(removedGitConfigParameters);

            // The root command's action catches MountAbortedException and maps it to
            // its ReturnCode. Any other exception that escapes the action is caught
            // by System.CommandLine itself, which still returns a nonzero code (1).
            // Either way, Invoke()'s result is the real outcome of the mount attempt,
            // so it must become our process exit code instead of being discarded.
            int exitCode = rootCommand.Parse(args).Invoke();

            if (exitCode != (int)ReturnCode.Success)
            {
                // Calling Environment.Exit() is required, to force all background threads to exit as well
                Environment.Exit(exitCode);
            }

            return exitCode;
        }

        internal static RootCommand BuildRootCommand() => InProcessMountVerb.BuildRootCommand();

        private static bool RemoveGitConfigParameters()
        {
            // An environment block can contain the same name more than once, so repeat the
            // removal until no entry remains.
            bool removed = false;
            for (int attempt = 0; attempt < 8 && Environment.GetEnvironmentVariable(GitConfigParameters) != null; attempt++)
            {
                Environment.SetEnvironmentVariable(GitConfigParameters, null);
                removed = true;
            }

            return removed;
        }
    }
}
