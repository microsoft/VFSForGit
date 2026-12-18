using GVFS.Common;
using GVFS.Common.Git;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace GVFS.UnitTests.Mock.Git
{
    /// <summary>
    /// Points libgit2's global, XDG, system, and ProgramData config search paths at an empty
    /// temporary directory, so a test does not read the machine's config. It also sets HOME and
    /// XDG_CONFIG_HOME, so git.exe and the libgit2 reader agree on the global and XDG files, and it
    /// removes the variables that supply or select other config files (see
    /// <see cref="SelectedConfigVariables"/>) until it is disposed. GIT_CONFIG_NOSYSTEM stays, so a
    /// test controls whether git.exe and libgit2 read a system file. The search paths last only while
    /// libgit2 stays initialized, so this object holds a libgit2 reference until it is disposed. Unit
    /// tests run sequentially, so other tests do not observe the change.
    /// </summary>
    public sealed class IsolatedLibGit2Config : IDisposable
    {
        private const int SetSearchPathOption = 5;
        private const int XdgLevel = 3;

        // GIT_CONFIG_LEVEL_PROGRAMDATA, SYSTEM, XDG, and GLOBAL.
        private static readonly int[] ConfigLevels = { 1, 2, XdgLevel, 4 };

        private static readonly string[] SelectedConfigVariables =
        {
            "GIT_CONFIG", "GIT_CONFIG_COUNT", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM", "GIT_COMMON_DIR",
        };

        private readonly string originalHome = Environment.GetEnvironmentVariable("HOME");
        private readonly string originalXdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        private readonly string[] originalSelectedConfig = Array.ConvertAll(SelectedConfigVariables, Environment.GetEnvironmentVariable);

        public IsolatedLibGit2Config()
        {
            this.Directory = Path.Combine(Path.GetTempPath(), "IsolatedLibGit2Config_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(this.Directory);
            string xdgConfigHome = Path.Combine(this.Directory, "xdg");
            Environment.SetEnvironmentVariable("HOME", this.Directory);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", xdgConfigHome);
            foreach (string variable in SelectedConfigVariables)
            {
                Environment.SetEnvironmentVariable(variable, null);
            }

            LibGit2Repo.Native.Init();
            foreach (int level in ConfigLevels)
            {
                string path = level == XdgLevel ? Path.Combine(xdgConfigHome, "git") : this.Directory;
                if (SetSearchPath(SetSearchPathOption, level, path) != 0)
                {
                    throw new InvalidOperationException("git_libgit2_opts failed: " + LibGit2Repo.Native.GetLastError());
                }
            }
        }

        public string Directory { get; }

        public string GlobalConfigPath => Path.Combine(this.Directory, ".gitconfig");

        /// <summary>
        /// Makes libgit2 find the global and XDG config from the current environment variables.
        /// The caller must hold a libgit2 reference.
        /// </summary>
        public static void ResetUserSearchPathsFromEnvironment()
        {
            SetSearchPath(SetSearchPathOption, XdgLevel, null);
            SetSearchPath(SetSearchPathOption, 4, null);
        }

        /// <summary>
        /// Selects the backend that a <see cref="GitConfigReader"/> on the process environment uses.
        /// For git.exe, sets GIT_CONFIG_SYSTEM to a relative path, which only git.exe can resolve.
        /// The path names no file, so git.exe reads no system config. For libgit2, removes the
        /// variable, so libgit2 reads the isolated system directory.
        /// </summary>
        public static void SelectGitBackend(bool useGit)
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
            Environment.SetEnvironmentVariable("GIT_CONFIG_SYSTEM", useGit ? "gvfs-test-missing-system-config" : null);
        }

        public void Dispose()
        {
            foreach (int level in ConfigLevels)
            {
                SetSearchPath(SetSearchPathOption, level, null);
            }

            LibGit2Repo.Native.Shutdown();
            Environment.SetEnvironmentVariable("HOME", this.originalHome);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", this.originalXdgConfigHome);
            for (int i = 0; i < SelectedConfigVariables.Length; ++i)
            {
                Environment.SetEnvironmentVariable(SelectedConfigVariables[i], this.originalSelectedConfig[i]);
            }
            System.IO.Directory.Delete(this.Directory, recursive: true);
        }

        [DllImport(GVFSConstants.LibGit2LibraryName, EntryPoint = "git_libgit2_opts")]
        private static extern int SetSearchPath(int option, int level, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    }
}
