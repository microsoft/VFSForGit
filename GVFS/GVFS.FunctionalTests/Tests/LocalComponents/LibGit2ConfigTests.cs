using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using GitProcess = GVFS.FunctionalTests.Tools.GitProcess;

namespace GVFS.FunctionalTests.Tests.LocalComponents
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
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
                {
                    Assert.That(repo.GetConfigValues(MultiValueConfigKey), Is.EqualTo(new[] { "rg.exe", string.Empty, NonAsciiValue }));
                }
            });
        }

        [TestCase]
        public void GetConfigValuesReturnsEmptyArrayWhenKeyMissing()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
                {
                    repo.GetConfigValues(MissingConfigKey).Length.ShouldEqual(0);
                }
            });
        }

        [TestCase]
        public void GetConfigValuesPreservesValuelessAndExplicitEmptyEntries()
        {
            GVFS.FunctionalTests.Tools.IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                File.AppendAllText(
                    Path.Combine(this.repoRoot, ".git", "config"),
                    "[gvfs]\n\tfunctionaltests-valueless\n\tfunctionaltests-valueless = \"\"\n");
                using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
                {
                    Assert.That(repo.GetConfigValues("gvfs.functionaltests-valueless"), Is.EqualTo(new string[] { null, string.Empty }));
                }
            });
        }

        [TestCase("GIT_CONFIG_GLOBAL")]
        [TestCase("GIT_CONFIG_PARAMETERS")]
        [TestCase("GIT_CONFIG_COUNT")]
        public void CanonicalMultivalueReadHonorsEnvironmentConfiguration(string source)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GVFSEnlistment enlistment = CreateConfigEnlistment(configuration.Directory);
                File.WriteAllText(configuration.GlobalConfigPath, "[gvfs]\n\tblocked-processes = global.exe\n");
                File.AppendAllText(Path.Combine(enlistment.WorkingDirectoryRoot, ".git", "config"), "[gvfs]\n\tblocked-processes = local.exe\n");
                string[] expected;
                if (source == "GIT_CONFIG_GLOBAL")
                {
                    string overridePath = Path.Combine(configuration.Directory, "override.config");
                    File.WriteAllText(overridePath, "[gvfs]\n\tblocked-processes = override.exe\n");
                    Environment.SetEnvironmentVariable(source, overridePath);
                    expected = new[] { "override.exe", "local.exe" };
                }
                else if (source == "GIT_CONFIG_PARAMETERS")
                {
                    Environment.SetEnvironmentVariable(source, "'gvfs.blocked-processes=environment.exe'");
                    expected = new[] { "global.exe", "local.exe", "environment.exe" };
                }
                else
                {
                    Environment.SetEnvironmentVariable(source, "2");
                    Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "gvfs.blocked-processes");
                    Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", string.Empty);
                    Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_1", "gvfs.blocked-processes");
                    Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_1", "environment.exe");
                    expected = new[] { "global.exe", "local.exe", string.Empty, "environment.exe" };
                }

                using (GitRepo repo = new GitRepo(NullTracer.Instance, enlistment, new PhysicalFileSystem()))
                {
                    repo.TryGetConfigValues("GVFS.BLOCKED-PROCESSES", out string[] values).ShouldBeTrue();
                    Assert.That(values, Is.EqualTo(expected));
                }
            });
        }

        [TestCase]
        public void CanonicalMultivalueReadPreservesUnsupportedIncludeOrderAndValuelessEntries()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GVFSEnlistment enlistment = CreateConfigEnlistment(configuration.Directory);
                string included = Path.Combine(configuration.Directory, "included.config");
                File.WriteAllText(included, "[gvfs]\n\tblocked-processes = included.exe\n\tblocked-processes\n\tblocked-processes = \"\"\n");
                File.AppendAllText(
                    Path.Combine(enlistment.WorkingDirectoryRoot, ".git", "config"),
                    "[gvfs]\n\tblocked-processes = local.exe\n[remote \"origin\"]\n\turl = https://example.com/repo\n" +
                    "[includeIf \"hasconfig:remote.*.url:https://example.com/**\"]\n\tpath = " + included.Replace('\\', '/') + "\n");

                using (LibGit2Repo native = new LibGit2Repo(NullTracer.Instance, enlistment.WorkingDirectoryRoot))
                {
                    LibGit2Exception error = Assert.Throws<LibGit2Exception>(() => native.GetConfigValues("gvfs.blocked-processes"));
                    error.Message.ShouldContain("libgit2 does not evaluate like git");
                }

                using (GitRepo repo = new GitRepo(NullTracer.Instance, enlistment, new PhysicalFileSystem()))
                {
                    repo.TryGetConfigValues("gvfs.blocked-processes", out string[] values).ShouldBeTrue();
                    Assert.That(values, Is.EqualTo(new[] { "local.exe", "included.exe", null, string.Empty }));
                }
            });
        }

        private static GVFSEnlistment CreateConfigEnlistment(string root)
        {
            string enlistmentRoot = Path.Combine(root, "enlistment");
            string workingDirectory = Path.Combine(enlistmentRoot, "src");
            Directory.CreateDirectory(workingDirectory);
            GitProcess.InvokeProcess(workingDirectory, "init").ExitCode.ShouldEqual(0);
            return new GVFSEnlistment(
                enlistmentRoot, "https://example.com/repo", GVFS.FunctionalTests.Properties.Settings.Default.PathToGit,
                authentication: null);
        }

        [TestCase]
        public void GetConfigValuesRejectsInvalidKey()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using (LibGit2Repo repo = new LibGit2Repo(NullTracer.Instance, this.repoRoot))
                {
                    LibGit2Exception error = Assert.Throws<LibGit2Exception>(() => repo.GetConfigValues("invalid"));
                    error.Message.ShouldContain("multivar config", "invalid");
                }
            });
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
