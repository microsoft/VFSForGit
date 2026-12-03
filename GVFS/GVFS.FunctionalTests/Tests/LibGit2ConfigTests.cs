using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using GitProcess = GVFS.FunctionalTests.Tools.GitProcess;

namespace GVFS.FunctionalTests.Tests
{
    /// <summary>
    /// Exercises the real libgit2 (git2.dll) config-read path in <see cref="LibGit2Repo"/>
    /// against a plain on-disk git repository. This is a regression guard for the
    /// "get_string called on a live config object" failure, which no mock-based unit
    /// test can catch because it only manifests through the native P/Invoke.
    /// </summary>
    [TestFixture]
    public class LibGit2ConfigTests
    {
        private const string StringConfigKey = "gvfs.functionaltests-teststring";
        private const string StringConfigValue = "libgit2-value-42";
        private const string BoolConfigKey = "gvfs.functionaltests-testbool";
        private const string MissingConfigKey = "gvfs.functionaltests-missing";
        private const string MultiValueConfigKey = "gvfs.functionaltests-multivalue";
        private const string NonAsciiValue = "caf\u00e9_\u65e5\u672c\u8a9e.exe";

        private string repoRoot;

        [OneTimeSetUp]
        public void CreateRepo()
        {
            this.repoRoot = Path.Combine(Path.GetTempPath(), "GVFS.LibGit2ConfigTests_" + Path.GetRandomFileName());
            Directory.CreateDirectory(this.repoRoot);

            GitProcess.Invoke(this.repoRoot, "init");
            GitProcess.Invoke(this.repoRoot, "config user.name \"Functional Test User\"");
            GitProcess.Invoke(this.repoRoot, "config user.email \"functional@test.com\"");
            GitProcess.Invoke(this.repoRoot, $"config {StringConfigKey} {StringConfigValue}");
            GitProcess.Invoke(this.repoRoot, $"config {BoolConfigKey} true");
            File.AppendAllText(
                Path.Combine(this.repoRoot, ".git", "config"),
                $"[gvfs]\n\tfunctionaltests-multivalue = rg.exe\n\tfunctionaltests-multivalue = \"\"\n\tfunctionaltests-multivalue = {NonAsciiValue}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        [OneTimeTearDown]
        public void DeleteRepo()
        {
            if (this.repoRoot != null)
            {
                RepositoryHelpers.DeleteTestDirectory(this.repoRoot);
            }
        }

        [TestCase]
        public void GetConfigStringReturnsValueFromLiveConfig()
        {
            // Before the snapshot fix this threw LibGit2Exception
            // ("get_string called on a live config object") and callers silently
            // fell back to their default value.
            using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
            {
                repo.GetConfigString(StringConfigKey).ShouldEqual(StringConfigValue);
            }
        }

        [TestCase]
        public void GetConfigStringReturnsNullWhenKeyMissing()
        {
            using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
            {
                repo.GetConfigString(MissingConfigKey).ShouldBeNull();
            }
        }

        [TestCase]
        public void GetConfigBoolReturnsValueFromLiveConfig()
        {
            using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
            {
                repo.GetConfigBool(BoolConfigKey).ShouldEqual(true);
            }
        }

        [TestCase]
        public void GetConfigValuesReturnsAllLocalValuesIncludingEmptyAndNonAscii()
        {
            using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
            {
                Assert.That(repo.GetConfigValues(MultiValueConfigKey), Is.EqualTo(new[] { "rg.exe", string.Empty, NonAsciiValue }));
            }
        }

        [TestCase]
        public void GetConfigValuesReturnsEmptyArrayWhenKeyMissing()
        {
            using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
            {
                repo.GetConfigValues(MissingConfigKey).Length.ShouldEqual(0);
            }
        }

        [TestCase]
        public void GetConfigValuesRejectsInvalidKey()
        {
            using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
            {
                Assert.Throws<LibGit2Exception>(() => repo.GetConfigValues("invalid"));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GetConfigValuesPreservesScopeIncludeAndResetOrder(bool resetLocally)
        {
            string root = Path.Combine(this.repoRoot, NonAsciiValue + "_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            GitProcess.InvokeProcess(root, "init").ExitCode.ShouldEqual(0);

            string emptyConfig = Path.Combine(root, "empty.config");
            string systemConfig = Path.Combine(root, "system.config");
            string globalConfig = Path.Combine(root, "global.config");
            File.WriteAllText(emptyConfig, string.Empty);
            File.WriteAllText(systemConfig, "[gvfs]\n\tblocked-processes = system.exe\n");
            File.WriteAllText(
                Path.Combine(root, "included.config"),
                $"[gvfs]\n\tblocked-processes = {NonAsciiValue}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.WriteAllText(
                globalConfig,
                "[gvfs]\n\tblocked-processes = windirstat.exe\n[include]\n\tpath = included.config\n[gvfs]\n\tblocked-processes = rg.exe\n");
            File.AppendAllText(
                Path.Combine(root, ".git", "config"),
                "[gvfs]\n" + (resetLocally ? "\tblocked-processes = \"\"\n" : string.Empty) + "\tblocked-processes = local.exe\n");

            using (ScopedConfigRepo repo = new ScopedConfigRepo(root, emptyConfig, systemConfig, globalConfig))
            {
                string[] expected = resetLocally
                    ? new[] { "system.exe", "windirstat.exe", NonAsciiValue, "rg.exe", string.Empty, "local.exe" }
                    : new[] { "system.exe", "windirstat.exe", NonAsciiValue, "rg.exe", "local.exe" };
                Assert.That(repo.GetConfigValues("gvfs.blocked-processes"), Is.EqualTo(expected));
            }
        }

        private class ScopedConfigRepo : LibGit2Repo
        {
            public ScopedConfigRepo(string repoRoot, string emptyConfig, string systemConfig, string globalConfig)
                : base(NullTracer.Instance, repoRoot)
            {
                // libgit2 resolves relative includes from slash-normalized backend paths.
                emptyConfig = emptyConfig.Replace('\\', '/');
                systemConfig = systemConfig.Replace('\\', '/');
                globalConfig = globalConfig.Replace('\\', '/');
                Native.Config.GetConfig(out IntPtr config, this.RepoHandle).ShouldEqual(Native.ResultCode.Success);
                try
                {
                    // Replace only this repo's native backends. Never modify machine or user configuration.
                    AddConfigFile(config, emptyConfig, ConfigLevel.ProgramData, this.RepoHandle, force: 1).ShouldEqual(Native.ResultCode.Success);
                    AddConfigFile(config, systemConfig, ConfigLevel.System, this.RepoHandle, force: 1).ShouldEqual(Native.ResultCode.Success);
                    AddConfigFile(config, emptyConfig, ConfigLevel.Xdg, this.RepoHandle, force: 1).ShouldEqual(Native.ResultCode.Success);
                    AddConfigFile(config, globalConfig, ConfigLevel.Global, this.RepoHandle, force: 1).ShouldEqual(Native.ResultCode.Success);
                }
                finally
                {
                    Native.Config.Free(config);
                }
            }

            private enum ConfigLevel
            {
                ProgramData = 1,
                System = 2,
                Xdg = 3,
                Global = 4,
            }

            [DllImport(GVFS.Common.GVFSConstants.LibGit2LibraryName, EntryPoint = "git_config_add_file_ondisk", CallingConvention = CallingConvention.Cdecl)]
            private static extern Native.ResultCode AddConfigFile(
                IntPtr config,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
                ConfigLevel level,
                IntPtr repo,
                int force);
        }
    }
}
