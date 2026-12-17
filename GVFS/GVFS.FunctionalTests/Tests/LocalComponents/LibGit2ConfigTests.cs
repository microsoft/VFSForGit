using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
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
        public void GroupedNativeReadReturnsAllLocalValuesIncludingEmptyAndNonAscii()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GitConfigSnapshot snapshot = ReadNativeSnapshot(this.repoRoot, MultiValueConfigKey);
                Assert.That(snapshot.GetValues(MultiValueConfigKey), Is.EqualTo(new[] { "rg.exe", string.Empty, NonAsciiValue }));
            });
        }

        [TestCase]
        public void GroupedNativeReadReturnsNoValuesWhenKeyMissing()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                ReadNativeSnapshot(this.repoRoot, MissingConfigKey).GetValues(MissingConfigKey).Count.ShouldEqual(0);
            });
        }

        [TestCase]
        public void GroupedNativeReadPreservesValuelessAndExplicitEmptyEntries()
        {
            GVFS.FunctionalTests.Tools.IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                File.AppendAllText(
                    Path.Combine(this.repoRoot, ".git", "config"),
                    "[gvfs]\n\tfunctionaltests-valueless\n\tfunctionaltests-valueless = \"\"\n");
                GitConfigSnapshot snapshot = ReadNativeSnapshot(this.repoRoot, "gvfs.functionaltests-valueless");
                Assert.That(snapshot.GetValues("gvfs.functionaltests-valueless"), Is.EqualTo(new string[] { null, string.Empty }));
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

                GitConfigSnapshot snapshot = ReadGitSnapshot(enlistment, "GVFS.BLOCKED-PROCESSES");
                Assert.That(snapshot.GetValues("gvfs.blocked-processes"), Is.EqualTo(expected));
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    NullTracer.Instance, enlistment, Timeout.InfiniteTimeSpan);
                BlockedProcessConfig options = provider.GetBlockedProcessOptions().CurrentValue;
                options.IsBlocked("environment.exe").ShouldEqual(source != "GIT_CONFIG_GLOBAL");
                options.IsBlocked("override.exe").ShouldEqual(source == "GIT_CONFIG_GLOBAL");
                options.IsBlocked("global.exe").ShouldEqual(source == "GIT_CONFIG_PARAMETERS");
                options.IsBlocked("local.exe").ShouldEqual(source != "GIT_CONFIG_COUNT");
            });
        }

        [TestCase]
        public void CanonicalMultivalueReadPreservesUnsupportedIncludeOrderAndValuelessEntries()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
                GVFSEnlistment enlistment = CreateConfigEnlistment(configuration.Directory);
                string included = Path.Combine(configuration.Directory, "included.config");
                File.WriteAllText(included, "[gvfs]\n\tblocked-processes = included.exe\n\tblocked-processes\n\tblocked-processes = \"\"\n");
                File.AppendAllText(
                    Path.Combine(enlistment.WorkingDirectoryRoot, ".git", "config"),
                    "[gvfs]\n\tblocked-processes = local.exe\n[remote \"origin\"]\n\turl = https://example.com/repo\n" +
                    "[includeIf \"hasconfig:remote.*.url:https://example.com/**\"]\n\tpath = " + included.Replace('\\', '/') + "\n");

                LibGit2Repo.TryGetConfigEntries(
                    NullTracer.Instance, enlistment.WorkingDirectoryRoot, new[] { "gvfs.blocked-processes" },
                    out Dictionary<string, List<string>> nativeEntries, out string error).ShouldBeFalse();
                nativeEntries.ShouldBeNull();
                error.ShouldContain("libgit2 does not evaluate like git");

                GitConfigSnapshot snapshot = ReadGitSnapshot(enlistment, "gvfs.blocked-processes");
                Assert.That(snapshot.GetValues("gvfs.blocked-processes"), Is.EqualTo(new[] { "local.exe", "included.exe", null, string.Empty }));
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    NullTracer.Instance, enlistment, Timeout.InfiniteTimeSpan);
                provider.GetBlockedProcessOptions().CurrentValue.IsBlocked("local.exe").ShouldBeFalse();
                provider.GetBlockedProcessOptions().CurrentValue.IsBlocked("included.exe").ShouldBeFalse();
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
        public void GroupedNativeReadRejectsInvalidKeyWithoutPartialValues()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                LibGit2Repo.TryGetConfigEntries(
                    NullTracer.Instance, this.repoRoot, new[] { StringConfigKey, "invalid" },
                    out Dictionary<string, List<string>> entries, out string error).ShouldBeFalse();
                entries.ShouldBeNull();
                error.ShouldContain("multivar config", "invalid");
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GroupedNativeReadPreservesScopeIncludeAndResetOrder(bool resetLocally)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
                GVFSEnlistment enlistment = CreateConfigEnlistment(Path.Combine(configuration.Directory, NonAsciiValue));
                File.WriteAllText(Path.Combine(configuration.Directory, "gitconfig"), "[gvfs]\n\tblocked-processes = system.exe\n");
                File.WriteAllText(
                    Path.Combine(configuration.Directory, "included.config"),
                    $"[gvfs]\n\tblocked-processes = {NonAsciiValue}\n",
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.WriteAllText(
                    configuration.GlobalConfigPath,
                    "[gvfs]\n\tblocked-processes = windirstat.exe\n[include]\n\tpath = included.config\n[gvfs]\n\tblocked-processes = rg.exe\n");
                File.AppendAllText(
                    Path.Combine(enlistment.WorkingDirectoryRoot, ".git", "config"),
                    "[gvfs]\n" + (resetLocally ? "\tblocked-processes = \"\"\n" : string.Empty) + "\tblocked-processes = local.exe\n");

                string[] expected = resetLocally
                    ? new[] { "system.exe", "windirstat.exe", NonAsciiValue, "rg.exe", string.Empty, "local.exe" }
                    : new[] { "system.exe", "windirstat.exe", NonAsciiValue, "rg.exe", "local.exe" };
                GitConfigSnapshot snapshot = ReadNativeSnapshot(enlistment.WorkingDirectoryRoot, "gvfs.blocked-processes");
                Assert.That(snapshot.GetValues("gvfs.blocked-processes"), Is.EqualTo(expected));
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    NullTracer.Instance, enlistment, Timeout.InfiniteTimeSpan);
                BlockedProcessConfig options = provider.GetBlockedProcessOptions().CurrentValue;
                options.IsBlocked("local.exe").ShouldBeTrue();
                options.IsBlocked("system.exe").ShouldEqual(!resetLocally);
                options.IsBlocked(NonAsciiValue).ShouldEqual(!resetLocally);
                options.IsBlocked("rg.exe").ShouldEqual(!resetLocally);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LiveBlocklistOptionsUseSharedOrderedSnapshotsAndRecover(bool useGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GVFSEnlistment enlistment = CreateConfigEnlistment(configuration.Directory);
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", useGit ? "1" : null);

                File.WriteAllText(configuration.GlobalConfigPath, "[gvfs]\n\tblocked-processes\n\tblocked-processes = global.exe\n");
                string local = Path.Combine(enlistment.WorkingDirectoryRoot, ".git", "config");
                string header = File.ReadAllText(local);
                File.WriteAllText(local, header + "[gvfs]\n\tblocked-processes = \"\"\n\tblocked-processes = rg.exe\n\tmax-retries = 2\n");
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    NullTracer.Instance, enlistment, Timeout.InfiniteTimeSpan);
                Microsoft.Extensions.Options.IOptionsMonitor<BlockedProcessConfig> options = provider.GetBlockedProcessOptions();
                BlockedProcessConfig initial = options.CurrentValue;
                initial.IsBlocked("rg.exe").ShouldBeTrue();
                initial.IsBlocked("global.exe").ShouldBeFalse();
                provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(2);
                int changes = 0;
                using IDisposable subscription = options.OnChange((value, name) => ++changes);

                File.WriteAllText(local, header + "[gvfs]\n\tblocked-processes = \"\"\n\tblocked-processes = RG.EXE;rg.exe\n\tmax-retries = 3\n");
                provider.Refresh();
                options.CurrentValue.ShouldBeSameAs(initial);
                changes.ShouldEqual(0);
                provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(3);

                File.WriteAllText(local, header + "[gvfs]\n\tblocked-processes = \"\"\n\tblocked-processes = invalid*.exe\n\tmax-retries = 4\n");
                provider.Refresh();
                options.CurrentValue.ShouldBeSameAs(initial);
                changes.ShouldEqual(0);
                provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(4);

                File.WriteAllText(local, "[gvfs\n");
                provider.Refresh();
                options.CurrentValue.ShouldBeSameAs(initial);
                provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(4);
                changes.ShouldEqual(0);

                File.WriteAllText(local, header + "[gvfs]\n\tblocked-processes = \"\"\n\tblocked-processes = scanner.exe\n");
                provider.Refresh();
                options.CurrentValue.IsBlocked("scanner.exe").ShouldBeTrue();
                options.CurrentValue.IsBlocked("rg.exe").ShouldBeFalse();
                initial.IsBlocked("rg.exe").ShouldBeTrue();
                changes.ShouldEqual(1);

                File.WriteAllText(configuration.GlobalConfigPath, string.Empty);
                File.WriteAllText(local, header);
                provider.Refresh();
                options.CurrentValue.ShouldBeSameAs(BlockedProcessConfig.Default);
                changes.ShouldEqual(2);
            });
        }

        private static GitConfigSnapshot ReadNativeSnapshot(string root, params string[] names)
        {
            LibGit2Repo.TryGetConfigEntries(
                NullTracer.Instance, root, names, out Dictionary<string, List<string>> entries, out string error).ShouldBeTrue(error);
            return GitConfigSnapshot.FromEntries(entries);
        }

        private static GitConfigSnapshot ReadGitSnapshot(GVFSEnlistment enlistment, params string[] names)
        {
            enlistment.CreateGitProcess(NullTracer.Instance).TryGetConfigEntries(
                GitConfigSnapshot.CreateGitPattern(names), readWithoutRepository: false, CancellationToken.None,
                out Dictionary<string, List<string>> entries, out string error).ShouldBeTrue(error);
            return GitConfigSnapshot.FromEntries(entries);
        }
    }
}
