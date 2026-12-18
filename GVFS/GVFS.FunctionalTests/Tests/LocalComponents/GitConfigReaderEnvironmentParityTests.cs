using GVFS.Common;
using GVFS.Common.Git;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    /// <summary>
    /// Compares the merged reads of <see cref="GitConfigReader"/> with <c>git config --get-regexp</c>
    /// when the environment supplies or selects Git config. The reader reads with the real git2.dll and
    /// applies GIT_CONFIG_COUNT and GIT_CONFIG_PARAMETERS itself, so each test also asserts that it did
    /// not start git.exe. The selected files have non-ASCII paths.
    /// </summary>
    [TestFixture]
    public class GitConfigReaderEnvironmentParityTests
    {
        private const string NonAsciiDirectory = "caf\u00e9_\u65e5\u672c";
        private const string Pattern = "^probe\\.";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private static readonly string[] Keys =
        {
            "probe.src", "probe.xdg", "probe.sys", "probe.pd", "probe.mv", "probe.local", "probe.flag",
            "probe.Sub Section.key", "probe.new", "probe.\u00fc.k",
        };

        [TestCase("GIT_CONFIG_GLOBAL", true)]
        [TestCase("GIT_CONFIG_GLOBAL", false)]
        [TestCase("GIT_CONFIG_GLOBAL=/dev/null", true)]
        [TestCase("GIT_CONFIG_GLOBAL=/dev/null", false)]
        [TestCase("GIT_CONFIG_NOSYSTEM", true)]
        [TestCase("GIT_CONFIG_NOSYSTEM", false)]
        [TestCase("GIT_CONFIG_SYSTEM", true)]
        [TestCase("GIT_CONFIG_SYSTEM", false)]
        [TestCase("GIT_CONFIG_SYSTEM=/dev/null", true)]
        [TestCase("GIT_CONFIG_COUNT", true)]
        [TestCase("GIT_CONFIG_COUNT", false)]
        [TestCase("GIT_CONFIG_PARAMETERS", true)]
        [TestCase("GIT_CONFIG_PARAMETERS", false)]
        [TestCase("GIT_COMMON_DIR", true)]
        public void MergedReadsMatchGitForEachVariable(string scenario, bool inRepository)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                string files = WriteConfigFiles(configuration);
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, NonAsciiDirectory, "repo"));
                File.AppendAllText(
                    Path.Combine(enlistment.WorkingDirectoryBackingRoot, ".git", "config"),
                    "[probe]\n\tlocal = local\n\tmv = l\n\tflag\n[probe \"Sub Section\"]\n\tkey = sub\n[probe \"\u00fc\"]\n\tk = local\n",
                    Utf8NoBom);
                if (!inRepository)
                {
                    enlistment = new GVFSEnlistment(
                        Path.Combine(configuration.Directory, "missing"), "https://example.com/repo",
                        GVFS.FunctionalTests.Properties.Settings.Default.PathToGit, authentication: null);
                }

                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
                switch (scenario)
                {
                    case "GIT_CONFIG_GLOBAL":
                        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", Path.Combine(files, "alt.gitconfig"));
                        break;
                    case "GIT_CONFIG_GLOBAL=/dev/null":
                        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", "/dev/null");
                        break;
                    case "GIT_CONFIG_NOSYSTEM":
                        // libgit2 finds the isolated system file through its search path.
                        break;
                    case "GIT_CONFIG_SYSTEM":
                        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
                        Environment.SetEnvironmentVariable("GIT_CONFIG_SYSTEM", Path.Combine(files, "alt-system.gitconfig"));
                        break;
                    case "GIT_CONFIG_SYSTEM=/dev/null":
                        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
                        Environment.SetEnvironmentVariable("GIT_CONFIG_SYSTEM", "/dev/null");
                        break;
                    case "GIT_CONFIG_COUNT":
                        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "3");
                        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "probe.mv");
                        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "count \u00e9");
                        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_1", "Probe.Sub Section.KEY");
                        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_1", "count-sub");
                        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_2", "probe.\u00fc.k");
                        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_2", string.Empty);
                        break;
                    case "GIT_CONFIG_PARAMETERS":
                        Environment.SetEnvironmentVariable(
                            "GIT_CONFIG_PARAMETERS",
                            "'probe.mv'='it'\\''s' 'probe.flag'='false' 'probe.new' 'probe.Sub Section.key=old style'");
                        break;
                    case "GIT_COMMON_DIR":
                        GVFSEnlistment common = CreateEnlistment(Path.Combine(files, "common"));
                        File.AppendAllText(
                            Path.Combine(common.WorkingDirectoryBackingRoot, ".git", "config"),
                            "[probe]\n\tlocal = common \u00e9\n\tmv = c\n",
                            Utf8NoBom);
                        Environment.SetEnvironmentVariable("GIT_COMMON_DIR", Path.Combine(common.WorkingDirectoryBackingRoot, ".git"));
                        break;
                    default:
                        throw new ArgumentException(scenario);
                }

                AssertReadsMatchGit(enlistment, inRepository);
            });
        }

        [TestCase]
        public void MultiValueOrderAcrossLocalWorktreeAndEnvironmentMatchesGit()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                try
                {
                    AssertWorktreeOrderMatchesGit(configuration);
                }
                finally
                {
                    // Git writes object files as read-only, so the directory delete needs writable files.
                    foreach (string file in Directory.EnumerateFiles(configuration.Directory, "*", SearchOption.AllDirectories))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }
                }
            });
        }

        private static void AssertWorktreeOrderMatchesGit(IsolatedLibGit2Config configuration)
        {
            WriteConfigFiles(configuration);
            GVFSEnlistment main = CreateEnlistment(Path.Combine(configuration.Directory, NonAsciiDirectory, "main"));
            string mainRoot = main.WorkingDirectoryBackingRoot;
            RunGit(mainRoot, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "init").ExitCode.ShouldEqual(0);
            string worktreeEnlistment = Path.Combine(configuration.Directory, NonAsciiDirectory, "wt");
            string worktreeRoot = Path.Combine(worktreeEnlistment, "src");
            RunGit(mainRoot, "worktree", "add", "-q", "--detach", worktreeRoot).ExitCode.ShouldEqual(0);
            RunGit(mainRoot, "config", "extensions.worktreeConfig", "true").ExitCode.ShouldEqual(0);
            File.AppendAllText(
                Path.Combine(mainRoot, ".git", "config"),
                "[probe]\n\tmv = l1\n\tlocal = main\n[include]\n\tpath = inc.cfg\n[probe]\n\tmv = l2\n",
                Utf8NoBom);
            File.WriteAllText(Path.Combine(mainRoot, ".git", "inc.cfg"), "[probe]\n\tmv = linc\n", Utf8NoBom);
            RunGit(worktreeRoot, "config", "--worktree", "--add", "probe.mv", "w1").ExitCode.ShouldEqual(0);
            RunGit(worktreeRoot, "config", "--worktree", "--add", "probe.mv", "w2").ExitCode.ShouldEqual(0);
            RunGit(worktreeRoot, "config", "--worktree", "probe.local", "worktree").ExitCode.ShouldEqual(0);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
            Environment.SetEnvironmentVariable("GIT_CONFIG_PARAMETERS", "'probe.mv'='p1'");
            GVFSEnlistment worktree = new GVFSEnlistment(
                worktreeEnlistment, "https://example.com/repo", GVFS.FunctionalTests.Properties.Settings.Default.PathToGit,
                authentication: null);

            Dictionary<string, List<string>> actual = AssertReadsMatchGit(worktree, inRepository: true);

            Assert.That(actual["probe.mv"], Is.EqualTo(new[] { "x", "g1", "l1", "linc", "l2", "w1", "w2", "p1" }));
            Assert.That(actual["probe.local"], Is.EqualTo(new[] { "main", "worktree" }));
        }

        [TestCase("GIT_CONFIG_COUNT", 4, 30)]
        [TestCase("GIT_CONFIG_GLOBAL", 2, 30)]
        [TestCase("GIT_CONFIG_SYSTEM", 1, 13)]
        [TestCase("GIT_CONFIG_NOSYSTEM", 1, 30)]
        public void MountOptionsFollowEnvironmentConfigWithoutGit(string variable, int expectedMaxRetries, int expectedTimeoutSeconds)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, NonAsciiDirectory, "repo"));
                File.WriteAllText(configuration.GlobalConfigPath, "[gvfs]\n\tmax-retries = 1\n");
                File.WriteAllText(Path.Combine(configuration.Directory, "gitconfig"), "[gvfs]\n\ttimeout-seconds = 17\n");
                string files = Path.Combine(configuration.Directory, NonAsciiDirectory);
                File.WriteAllText(Path.Combine(files, "alt.gitconfig"), "[gvfs]\n\tmax-retries = 2\n");
                File.WriteAllText(Path.Combine(files, "alt-system.gitconfig"), "[gvfs]\n\ttimeout-seconds = 13\n");
                File.AppendAllText(Path.Combine(enlistment.WorkingDirectoryBackingRoot, ".git", "config"), "[gvfs]\n\tread-timeout-seconds = 21\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
                switch (variable)
                {
                    case "GIT_CONFIG_COUNT":
                        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "1");
                        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "GVFS.Max-Retries");
                        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "4");
                        break;
                    case "GIT_CONFIG_GLOBAL":
                        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", Path.Combine(files, "alt.gitconfig"));
                        break;
                    case "GIT_CONFIG_SYSTEM":
                        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
                        Environment.SetEnvironmentVariable("GIT_CONFIG_SYSTEM", Path.Combine(files, "alt-system.gitconfig"));
                        break;
                }

                using MockTracer tracer = new MockTracer();
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(tracer, enlistment, Timeout.InfiniteTimeSpan);
                provider.Refresh();

                RetryConfig options = provider.GetRetryOptions().CurrentValue;
                options.MaxRetries.ShouldEqual(expectedMaxRetries);
                options.MaxRetries.ShouldEqual(ReadIntWithGit(enlistment, "gvfs.max-retries", RetryConfig.DefaultMaxRetries));
                ((int)options.Timeout.TotalSeconds).ShouldEqual(expectedTimeoutSeconds);
                ((int)options.Timeout.TotalSeconds).ShouldEqual(ReadIntWithGit(enlistment, "gvfs.timeout-seconds", RetryConfig.DefaultTimeoutSeconds));
                ((int)options.ReadTimeout.TotalSeconds).ShouldEqual(21);
                ((int)options.ReadTimeout.TotalSeconds).ShouldEqual(ReadIntWithGit(enlistment, "gvfs.read-timeout-seconds", RetryConfig.DefaultReadTimeoutSeconds));
                tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldBeFalse("The mount options read with git.exe.");
            });
        }

        [TestCase]
        public void ALockedFileThatGitDoesNotReadIsReadWithGit()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                string files = WriteConfigFiles(configuration);
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, "repo"));
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
                Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", Path.Combine(files, "alt.gitconfig"));
                using MockTracer tracer = new MockTracer();
                string value;
                string error;

                // git.exe does not read the XDG file when GIT_CONFIG_GLOBAL is set, but libgit2 opens it.
                using (new FileStream(Path.Combine(configuration.Directory, "xdg", "git", "config"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    new GitConfigReader(tracer, enlistment, tracer).TryGetString("probe.src", out value, out error).ShouldBeTrue(error);
                }

                value.ShouldEqual("alt \u00e9");
                int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
                (fallback >= 0).ShouldBeTrue("The reader did not read with git.exe.");
                tracer.RelatedEventMetadata[fallback]["Reason"].ShouldEqual("LibGit2Failure");
                ((string)tracer.RelatedEventMetadata[fallback]["LibGit2Error"]).ShouldContain("which git does not read", "Reason: ");
            });
        }

        [TestCase]
        public void ALockedFileThatAnIgnoredFileIncludesIsReadWithGit()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                string files = WriteConfigFiles(configuration);
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, "repo"));
                string included = Path.Combine(configuration.Directory, "xdg-included.gitconfig");
                File.WriteAllText(included, "[probe]\n\txdgIncluded = yes\n", Utf8NoBom);
                File.AppendAllText(
                    Path.Combine(configuration.Directory, "xdg", "git", "config"),
                    "[include]\n\tpath = " + included.Replace('\\', '/') + "\n",
                    Utf8NoBom);
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
                Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", Path.Combine(files, "alt.gitconfig"));
                using MockTracer tracer = new MockTracer();
                string value;
                string error;

                // git.exe does not read the XDG file when GIT_CONFIG_GLOBAL is set, but libgit2 opens
                // it and the file that it includes.
                using (new FileStream(included, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    new GitConfigReader(tracer, enlistment, tracer).TryGetString("probe.src", out value, out error).ShouldBeTrue(error);
                }

                value.ShouldEqual("alt \u00e9");
                int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
                (fallback >= 0).ShouldBeTrue("The reader did not read with git.exe.");
                tracer.RelatedEventMetadata[fallback]["Reason"].ShouldEqual("LibGit2Failure");
                ((string)tracer.RelatedEventMetadata[fallback]["LibGit2Error"]).ShouldContain("that file has an include", "Reason: ");
            });
        }

        [TestCase]
        public void ALockedFileThatGitReadsIsNotReadWithGitEvenAtAnIgnoredPath()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                WriteConfigFiles(configuration);
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, "repo"));
                string xdg = Path.Combine(configuration.Directory, "xdg", "git", "config");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");

                // GIT_CONFIG_GLOBAL selects the XDG file, so git.exe reads it as global config.
                Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", xdg);
                using MockTracer tracer = new MockTracer();
                string error;
                using (new FileStream(xdg, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    new GitConfigReader(tracer, enlistment, tracer).TryGetString("probe.xdg", out _, out error).ShouldBeFalse();
                }

                error.ShouldContain("being used by another process");
                tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldBeFalse("A transient failure must not start git.exe.");
            });
        }

        [TestCase]
        public void AnIncludeInAFileGitDoesNotReadDoesNotSelectGit()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                WriteConfigFiles(configuration);
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, "repo"));
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
                const string HasConfigInclude = "[includeIf \"hasconfig:remote.*.url:https://example.com/**\"]\n\tpath = never.gitconfig\n";

                // libgit2 reads the ProgramData file, and git.exe does not.
                File.AppendAllText(Path.Combine(configuration.Directory, "config"), HasConfigInclude);
                using (MockTracer tracer = new MockTracer())
                {
                    new GitConfigReader(tracer, enlistment, tracer).TryGetString("probe.src", out string value, out string error).ShouldBeTrue(error);
                    value.ShouldEqual("home");
                    tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldBeFalse("The reader read with git.exe.");
                }

                File.AppendAllText(configuration.GlobalConfigPath, HasConfigInclude);
                using (MockTracer tracer = new MockTracer())
                {
                    new GitConfigReader(tracer, enlistment, tracer).TryGetString("probe.src", out string value, out string error).ShouldBeTrue(error);
                    value.ShouldEqual("home");
                    int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
                    (fallback >= 0).ShouldBeTrue("The reader did not read with git.exe.");
                    ((string)tracer.RelatedEventMetadata[fallback]["LibGit2Error"]).ShouldContain("includeif.hasconfig:");
                }
            });
        }

        [TestCase]
        public void AnIncludeWithoutAValueIsReadWithGit()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, "repo"));
                File.WriteAllText(configuration.GlobalConfigPath, "[include]\n\tpath\n[probe]\n\tsrc = home\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
                using MockTracer tracer = new MockTracer();

                // git.exe fails for the include. libgit2 would ignore it.
                new GitConfigReader(tracer, enlistment, tracer).TryGetString("probe.src", out string value, out string error).ShouldBeFalse();

                value.ShouldBeNull();
                int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
                (fallback >= 0).ShouldBeTrue("The reader did not read with git.exe.");
                ((string)tracer.RelatedEventMetadata[fallback]["LibGit2Error"]).ShouldContain("include.path = <no value>");
            });
        }

        [TestCase]
        public void TheGitBackendHonorsGitCommonDirOnlyForARepository()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                string files = WriteConfigFiles(configuration);
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(files, "repo"));
                GVFSEnlistment common = CreateEnlistment(Path.Combine(files, "common"));
                File.AppendAllText(Path.Combine(common.WorkingDirectoryBackingRoot, ".git", "config"), "[probe]\n\tlocal = common\n");
                GVFSEnlistment missing = new GVFSEnlistment(
                    Path.Combine(configuration.Directory, "missing"), "https://example.com/repo",
                    GVFS.FunctionalTests.Properties.Settings.Default.PathToGit, authentication: null);
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
                Environment.SetEnvironmentVariable("GIT_COMMON_DIR", Path.Combine(common.WorkingDirectoryBackingRoot, ".git"));
                using MockTracer tracer = new MockTracer();

                CreateGitReader(tracer, enlistment, requiresRepository: true)
                    .TryGetString("probe.local", out string value, out string error).ShouldBeTrue(error);
                value.ShouldEqual("common");

                // Without a repository, git.exe must not read the repository that GIT_COMMON_DIR names.
                CreateGitReader(tracer, missing, requiresRepository: false)
                    .TryGetString("probe.local", out value, out error).ShouldBeTrue(error);
                value.ShouldBeNull();
            });
        }

        [TestCase]
        public void UserFilesAreNotComparedWhenGitConfigGlobalSelectsTheGlobalFile()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                string files = WriteConfigFiles(configuration);

                // Without GIT_CONFIG_GLOBAL, libgit2 finds USERPROFILE\.gitconfig and git.exe finds no
                // global file, so the user-file check fails the libgit2 read.
                string emptyHome = Path.Combine(configuration.Directory, "home");
                string profile = Path.Combine(configuration.Directory, "profile");
                Directory.CreateDirectory(emptyHome);
                Directory.CreateDirectory(profile);
                File.WriteAllText(Path.Combine(profile, ".gitconfig"), "[probe]\n\tsrc = profile\n");
                Environment.SetEnvironmentVariable("HOME", emptyHome);
                Environment.SetEnvironmentVariable("HOMEDRIVE", null);
                Environment.SetEnvironmentVariable("HOMEPATH", null);
                Environment.SetEnvironmentVariable("USERPROFILE", profile);
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
                IsolatedLibGit2Config.ResetUserSearchPathsFromEnvironment();
                string missingWorkingDirectory = Path.Combine(configuration.Directory, "missing");
                using MockTracer tracer = new MockTracer();
                GitConfigReader.CreateLibGit2Backend(tracer, missingWorkingDirectory, requiresRepository: false)(
                    new[] { "probe.src" }, CancellationToken.None, out _, out string error).ShouldBeFalse();
                error.ShouldContain("libgit2 reads the global config file");

                Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", Path.Combine(files, "alt.gitconfig"));
                GitConfigReader.CreateLibGit2Backend(tracer, missingWorkingDirectory, requiresRepository: false)(
                    new[] { "probe.src" }, CancellationToken.None, out Dictionary<string, List<string>> entries, out error).ShouldBeTrue(error);
                Assert.That(entries["probe.src"], Is.EqualTo(new[] { "alt \u00e9" }));
            });
        }

        [TestCase]
        public void AnIncludeFromTheEnvironmentIsReadWithGit()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                string files = WriteConfigFiles(configuration);
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, "repo"));
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
                Environment.SetEnvironmentVariable(
                    "GIT_CONFIG_PARAMETERS",
                    "'include.path'='" + Path.Combine(files, "alt.gitconfig").Replace('\\', '/') + "'");
                using MockTracer tracer = new MockTracer();

                new GitConfigReader(tracer, enlistment, tracer).TryGetString("probe.src", out string value, out string error).ShouldBeTrue(error);

                value.ShouldEqual("alt \u00e9");
                int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
                (fallback >= 0).ShouldBeTrue("The reader did not read with git.exe.");
                tracer.RelatedEventMetadata[fallback]["Reason"].ShouldEqual("Environment");
            });
        }

        [TestCase]
        public void GitConfigIsReadWithGit()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, "repo"));
                string file = Path.Combine(configuration.Directory, "only.gitconfig");
                File.WriteAllText(file, "[probe]\n\tonly = file\n");
                File.AppendAllText(Path.Combine(enlistment.WorkingDirectoryBackingRoot, ".git", "config"), "[probe]\n\tonly = local\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG", file);
                using MockTracer tracer = new MockTracer();

                new GitConfigReader(tracer, enlistment, tracer).TryGetString("probe.only", out string value, out string error).ShouldBeTrue(error);

                value.ShouldEqual("file");
                int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
                (fallback >= 0).ShouldBeTrue("The reader did not read with git.exe.");
                tracer.RelatedEventMetadata[fallback]["Reason"].ShouldEqual("Environment");
            });
        }

        /// <summary>
        /// Writes a global, XDG, system, and ProgramData file where libgit2 finds them, and the
        /// alternative global and system files in a directory with a non-ASCII name. git.exe does not
        /// read the ProgramData file or, because of GIT_CONFIG_NOSYSTEM or GIT_CONFIG_SYSTEM, the
        /// isolated system file. Returns the directory of the alternative files.
        /// </summary>
        private static string WriteConfigFiles(IsolatedLibGit2Config configuration)
        {
            File.WriteAllText(configuration.GlobalConfigPath, "[probe]\n\tsrc = home\n\tmv = g1\n", Utf8NoBom);
            string xdg = Path.Combine(configuration.Directory, "xdg", "git");
            Directory.CreateDirectory(xdg);
            File.WriteAllText(Path.Combine(xdg, "config"), "[probe]\n\txdg = xdg\n\tmv = x\n", Utf8NoBom);
            File.WriteAllText(Path.Combine(configuration.Directory, "gitconfig"), "[probe]\n\tsys = isolated-system\n", Utf8NoBom);
            File.WriteAllText(Path.Combine(configuration.Directory, "config"), "[probe]\n\tpd = programdata\n\tmv = pd\n", Utf8NoBom);

            string files = Path.Combine(configuration.Directory, NonAsciiDirectory);
            Directory.CreateDirectory(files);
            File.WriteAllText(Path.Combine(files, "alt.gitconfig"), "[probe]\n\tsrc = alt \u00e9\n\tmv = a\n", Utf8NoBom);
            File.WriteAllText(Path.Combine(files, "alt-system.gitconfig"), "[probe]\n\tsys = alt-system\n\tmv = s\n", Utf8NoBom);
            return files;
        }

        private static Dictionary<string, List<string>> AssertReadsMatchGit(GVFSEnlistment enlistment, bool inRepository)
        {
            GitResult git = RunGit(
                inRepository ? enlistment.WorkingDirectoryBackingRoot : Environment.SystemDirectory,
                "config", "--includes", "--null", "--get-regexp", Pattern);
            (git.ExitCode == 0 || git.ExitCode == 1).ShouldBeTrue($"git exit {git.ExitCode}: {git.Errors}");
            Dictionary<string, List<string>> expected = ParseGitEntries(git.Output);

            using MockTracer tracer = new MockTracer();
            GitConfigReader reader = new GitConfigReader(tracer, enlistment, tracer, requiresRepository: inRepository);
            reader.TryRead(Keys, CancellationToken.None, out GitConfigSnapshot snapshot, out string error).ShouldBeTrue(error);
            tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldBeFalse("The reader read with git.exe.");

            Dictionary<string, List<string>> actual = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            List<string> mismatches = new List<string>();
            foreach (string key in Keys)
            {
                string name = GitConfigSnapshot.NormalizeName(key);
                List<string> values = snapshot.GetValues(key).ToList();
                if (values.Count > 0)
                {
                    actual.Add(name, values);
                }

                expected.TryGetValue(name, out List<string> gitValues);
                if (!values.SequenceEqual(gitValues ?? new List<string>()))
                {
                    mismatches.Add($"{name}: git [{Describe(gitValues)}], reader [{Describe(values)}]");
                }
            }

            Assert.That(mismatches, Is.Empty);
            return actual;
        }

        private static GitConfigReader CreateGitReader(MockTracer tracer, GVFSEnlistment enlistment, bool requiresRepository)
        {
            // A libgit2 failure makes the reader read with git.exe.
            return new GitConfigReader(
                tracer,
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>> entries, out string error) =>
                {
                    entries = null;
                    error = "libgit2 is not used by this test";
                    return false;
                },
                GitConfigReader.CreateGitBackend(tracer, enlistment, requiresRepository),
                new System.Collections.Hashtable());
        }

        private static int ReadIntWithGit(GVFSEnlistment enlistment, string key, int defaultValue)
        {
            GitResult git = RunGit(enlistment.WorkingDirectoryBackingRoot, "config", key);
            (git.ExitCode == 0 || git.ExitCode == 1).ShouldBeTrue($"git exit {git.ExitCode}: {git.Errors}");
            return git.ExitCode == 0 ? int.Parse(git.Output.Trim()) : defaultValue;
        }

        private static Dictionary<string, List<string>> ParseGitEntries(string output)
        {
            Dictionary<string, List<string>> entries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = entry.IndexOf('\n');
                string key = separator < 0 ? entry : entry.Substring(0, separator);
                if (!entries.TryGetValue(key, out List<string> values))
                {
                    values = new List<string>();
                    entries.Add(key, values);
                }

                values.Add(separator < 0 ? null : entry.Substring(separator + 1));
            }

            return entries;
        }

        private static string Describe(IEnumerable<string> values)
        {
            return values == null ? string.Empty : string.Join(", ", values.Select(value => value == null ? "<no value>" : "'" + value + "'"));
        }

        private static GVFSEnlistment CreateEnlistment(string enlistmentRoot)
        {
            string workingDirectory = Path.Combine(enlistmentRoot, "src");
            Directory.CreateDirectory(workingDirectory);
            RunGit(workingDirectory, "init", "-q").ExitCode.ShouldEqual(0);
            return new GVFSEnlistment(
                enlistmentRoot, "https://example.com/repo", GVFS.FunctionalTests.Properties.Settings.Default.PathToGit,
                authentication: null);
        }

        private static GitResult RunGit(string workingDirectory, params string[] arguments)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(GVFS.FunctionalTests.Properties.Settings.Default.PathToGit)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom,
            };
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using Process process = Process.Start(startInfo);
            string output = process.StandardOutput.ReadToEnd();
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return new GitResult(process.ExitCode, output, errors);
        }

        private sealed record GitResult(int ExitCode, string Output, string Errors);
    }
}
