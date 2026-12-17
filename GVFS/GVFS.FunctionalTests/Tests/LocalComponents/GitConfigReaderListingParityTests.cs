using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    /// <summary>
    /// Compares the level and file listings of <see cref="GitConfigReader"/> with <c>git config --list -z</c>
    /// on the same repository, with each backend. The libgit2 cases use the real git2.dll, a non-ASCII
    /// repository path, and non-ASCII subsections and values.
    /// </summary>
    [TestFixture]
    public class GitConfigReaderListingParityTests
    {
        private const string NonAsciiDirectory = "caf\u00e9_\u65e5\u672c";
        private const string NonAsciiValue = "caf\u00e9 \u00fc \u65e5\u672c";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        [TestCase(false)]
        [TestCase(true)]
        public void LocalListingMatchesGitAndDoesNotExpandIncludes(bool listWithGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using Repository repository = Repository.Create(configuration);
                using MockTracer tracer = new MockTracer();
                GitConfigReader reader = CreateReader(tracer, repository.Primary, listWithGit);

                reader.TryList(GitConfigScope.Local, out GitConfigSnapshot snapshot, out string error).ShouldBeTrue(error);

                AssertMatchesGit(snapshot, RunGit(repository.PrimaryRoot, "config", "--local", "--list", "-z"));
                Assert.That(snapshot.GetValues("probe.flag"), Is.EqualTo(new string[] { null }));
                snapshot.GetValues("probe.uni").ShouldMatchInOrder(NonAsciiValue);
                snapshot.GetValues("probe.\u00fc Sub.key").ShouldMatchInOrder("nonascii-sub");
                snapshot.GetValues("probe.multi").ShouldMatchInOrder("1", "2");
                snapshot.GetValues("probe.fromInclude").ShouldBeEmpty();
                AssertBackend(tracer, listWithGit);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FileListingMatchesGitAndAMissingFileIsEmpty(bool listWithGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using Repository repository = Repository.Create(configuration);
                using MockTracer tracer = new MockTracer();
                GitConfigReader reader = CreateReader(tracer, repository.Primary, listWithGit);
                string configFile = Path.Combine(repository.PrimaryRoot, ".git", "config");

                reader.TryListFile(configFile, out GitConfigSnapshot snapshot, out string error).ShouldBeTrue(error);
                reader.TryListFile(Path.Combine(repository.PrimaryRoot, ".git", "missing.cfg"), out GitConfigSnapshot missing, out error).ShouldBeTrue(error);

                AssertMatchesGit(snapshot, RunGit(repository.PrimaryRoot, "config", "--file", configFile, "--list", "-z"));
                snapshot.GetValues("probe.fromInclude").ShouldBeEmpty();
                missing.Names.ShouldBeEmpty();
                AssertBackend(tracer, listWithGit);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LinkedWorktreeWithoutWorktreeConfigListsTheSharedConfig(bool listWithGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using Repository repository = Repository.Create(configuration);

                // Git reads extensions.worktreeConfig without includes, so an include that enables it does not count.
                string dotGit = Path.Combine(repository.PrimaryRoot, ".git");
                File.WriteAllText(Path.Combine(dotGit, "extension.cfg"), "[extensions]\n\tworktreeConfig = true\n", Utf8NoBom);
                File.AppendAllText(Path.Combine(dotGit, "config"), "[include]\n\tpath = extension.cfg\n", Utf8NoBom);
                File.WriteAllText(Path.Combine(repository.WorktreeGitDir, "config.worktree"), "[probe]\n\tshadow = wt\n", Utf8NoBom);
                using MockTracer tracer = new MockTracer();
                GitConfigReader reader = CreateReader(tracer, repository.Worktree, listWithGit);

                reader.TryList(GitConfigScope.Local, out GitConfigSnapshot local, out string error).ShouldBeTrue(error);
                reader.TryList(GitConfigScope.Worktree, out GitConfigSnapshot worktree, out error).ShouldBeTrue(error);
                reader.TryGetString(GitConfigScope.Local, "probe.uni", out string value, out error).ShouldBeTrue(error);

                AssertMatchesGit(local, RunGit(repository.WorktreeRoot, "config", "--local", "--list", "-z"));
                value.ShouldEqual(NonAsciiValue);

                // Without extensions.worktreeConfig, git fails for --worktree in a repository with a linked
                // worktree. The reader lists the worktree level as empty, because git reads no config.worktree.
                RunGit(repository.WorktreeRoot, "config", "probe.shadow").ExitCode.ShouldEqual(1);
                RunGit(repository.WorktreeRoot, "config", "--worktree", "--list", "-z").ExitCode.ShouldEqual(128);
                worktree.Names.ShouldBeEmpty();
                AssertBackend(tracer, listWithGit);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LinkedWorktreeWithWorktreeConfigListsConfigWorktree(bool listWithGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using Repository repository = Repository.Create(configuration);
                RunGit(repository.PrimaryRoot, "config", "--local", "extensions.worktreeConfig", "true").ExitCode.ShouldEqual(0);
                File.WriteAllText(
                    Path.Combine(repository.WorktreeGitDir, "config.worktree"),
                    "[probe]\n\tshadow = wt\n\twtFlag\n\twtUni = " + NonAsciiValue + "\n[include]\n\tpath = ../../inc.cfg\n",
                    Utf8NoBom);
                RunGit(repository.PrimaryRoot, "config", "--local", "probe.shadow", "shared").ExitCode.ShouldEqual(0);
                using MockTracer tracer = new MockTracer();
                GitConfigReader reader = CreateReader(tracer, repository.Worktree, listWithGit);
                GitConfigReader primaryReader = CreateReader(tracer, repository.Primary, listWithGit);

                reader.TryList(GitConfigScope.Worktree, out GitConfigSnapshot worktree, out string error).ShouldBeTrue(error);
                reader.TryList(GitConfigScope.Local, out GitConfigSnapshot local, out error).ShouldBeTrue(error);
                primaryReader.TryList(GitConfigScope.Worktree, out GitConfigSnapshot primaryWorktree, out error).ShouldBeTrue(error);

                AssertMatchesGit(worktree, RunGit(repository.WorktreeRoot, "config", "--worktree", "--list", "-z"));
                worktree.GetValues("probe.shadow").ShouldMatchInOrder("wt");
                Assert.That(worktree.GetValues("probe.wtFlag"), Is.EqualTo(new string[] { null }));
                worktree.GetValues("probe.wtUni").ShouldMatchInOrder(NonAsciiValue);
                worktree.GetValues("probe.fromInclude").ShouldBeEmpty();
                AssertMatchesGit(local, RunGit(repository.WorktreeRoot, "config", "--local", "--list", "-z"));
                local.GetValues("probe.shadow").ShouldMatchInOrder("shared");

                // The primary worktree has no config.worktree file. git fails to read it, and the reader lists it as empty.
                RunGit(repository.PrimaryRoot, "config", "--worktree", "--list", "-z").ExitCode.ShouldEqual(128);
                primaryWorktree.Names.ShouldBeEmpty();
                AssertBackend(tracer, listWithGit);
            });
        }

        [TestCase]
        public void RequiredSettingsWriteTheListedConfigWhenGitCommonDirSelectsAnother()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using Repository repository = Repository.Create(configuration);
                string other = Path.Combine(configuration.Directory, "other");
                Directory.CreateDirectory(other);
                RunGit(other, "init", "-q").ExitCode.ShouldEqual(0);
                RunGit(other, "config", "--local", "probe.required", "on").ExitCode.ShouldEqual(0);
                RunGit(other, "config", "--local", "core.autocrlf", "true").ExitCode.ShouldEqual(0);
                RunGit(repository.PrimaryRoot, "config", "--local", "core.autocrlf", "false").ExitCode.ShouldEqual(0);
                string otherConfig = File.ReadAllText(Path.Combine(other, ".git", "config"));
                using MockTracer tracer = new MockTracer();

                // The test sets GIT_COMMON_DIR for this process, so that git.exe children inherit it.
                Environment.SetEnvironmentVariable("GIT_COMMON_DIR", Path.Combine(other, ".git"));
                try
                {
                    RequiredGitConfig.TrySetRequiredSettings(
                        repository.Primary,
                        new Dictionary<string, string> { { "core.autocrlf", "false" }, { "probe.required", "on" } },
                        out string error).ShouldBeTrue(error);
                    CreateReader(tracer, repository.Primary, listWithGit: true)
                        .TryList(GitConfigScope.Local, out GitConfigSnapshot local, out error).ShouldBeTrue(error);
                    local.GetValues("probe.uni").ShouldMatchInOrder(NonAsciiValue);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("GIT_COMMON_DIR", null);
                }

                RunGit(repository.PrimaryRoot, "config", "--local", "probe.required").Output.Trim().ShouldEqual("on");
                RunGit(repository.PrimaryRoot, "config", "--local", "core.autocrlf").Output.Trim().ShouldEqual("false");
                File.ReadAllText(Path.Combine(other, ".git", "config")).ShouldEqual(otherConfig);
            });
        }

        [TestCase]
        public void ALockedIncludeInAnInactiveWorktreeConfigDoesNotFailTheListing()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using Repository repository = Repository.Create(configuration);
                string dotGit = Path.Combine(repository.PrimaryRoot, ".git");
                string worktreeConfig = Path.Combine(dotGit, "config.worktree");
                string locked = Path.Combine(dotGit, "locked.cfg");
                File.WriteAllText(locked, "[probe]\n\tfromLocked = yes\n", Utf8NoBom);
                File.WriteAllText(worktreeConfig, "[core]\n\tautocrlf = true\n[include]\n\tpath = locked.cfg\n", Utf8NoBom);
                using MockTracer tracer = new MockTracer();

                // libgit2 can report the locked include as a transient failure, and git's listing does not
                // open it. Either way, the listing and the required settings must succeed.
                using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    new GitConfigReader(tracer, repository.Primary, tracer, new Hashtable())
                        .TryListFile(worktreeConfig, out GitConfigSnapshot snapshot, out string error).ShouldBeTrue(error);
                    snapshot.GetValues("core.autocrlf").ShouldMatchInOrder("true");
                    snapshot.GetValues("probe.fromLocked").ShouldBeEmpty();

                    RequiredGitConfig.TrySetRequiredSettings(
                        repository.Primary,
                        new Dictionary<string, string> { { "core.autocrlf", "false" } },
                        out error).ShouldBeTrue(error);
                }

                RunGit(repository.PrimaryRoot, "config", "--file", worktreeConfig, "--list").Output.ShouldNotContain(false, "autocrlf");
            });
        }

        private static GitConfigReader CreateReader(ITracer tracer, GVFSEnlistment enlistment, bool listWithGit)
        {
            GitConfigReader.TryListConfigEntries failingLibGit2 =
                (GitConfigScope? scope, string configFile, out Dictionary<string, List<string>> entries, out string error) =>
                {
                    entries = null;
                    error = "The test lists with git.exe.";
                    return false;
                };
            GitConfigReader.TryListConfigEntries unexpectedGit =
                (GitConfigScope? scope, string configFile, out Dictionary<string, List<string>> entries, out string error) =>
                {
                    Assert.Fail("The reader must not list with git.exe.");
                    entries = null;
                    error = null;
                    return false;
                };
            return new GitConfigReader(
                tracer,
                GitConfigReader.CreateLibGit2Backend(tracer, enlistment.WorkingDirectoryBackingRoot, requiresRepository: true),
                GitConfigReader.CreateGitBackend(tracer, enlistment, requiresRepository: true),
                listWithGit ? failingLibGit2 : GitConfigReader.CreateLibGit2ListBackend(tracer, enlistment),
                listWithGit ? GitConfigReader.CreateGitListBackend(tracer, enlistment) : unexpectedGit,
                new Hashtable());
        }

        private static void AssertBackend(MockTracer tracer, bool listWithGit)
        {
            tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldEqual(listWithGit);
        }

        /// <summary>
        /// Asserts that the snapshot has the keys of <c>git config --list -z</c> output, with the same values in the same order.
        /// </summary>
        private static void AssertMatchesGit(GitConfigSnapshot snapshot, GitResult git)
        {
            git.ExitCode.ShouldEqual(0, git.Errors);
            List<KeyValuePair<string, string>> gitEntries = git.Output.Split('\0')
                .Where(entry => entry.Length > 0)
                .Select(entry => entry.IndexOf('\n') < 0
                    ? new KeyValuePair<string, string>(entry, null)
                    : new KeyValuePair<string, string>(entry.Substring(0, entry.IndexOf('\n')), entry.Substring(entry.IndexOf('\n') + 1)))
                .ToList();
            Assert.That(gitEntries, Is.Not.Empty);

            List<string> mismatches = new List<string>();
            foreach (IGrouping<string, KeyValuePair<string, string>> key in gitEntries.GroupBy(entry => entry.Key))
            {
                string[] expected = key.Select(entry => entry.Value).ToArray();
                string[] actual = snapshot.GetValues(key.Key).ToArray();
                if (!expected.SequenceEqual(actual))
                {
                    mismatches.Add($"{key.Key}: git [{string.Join(", ", expected)}], reader [{string.Join(", ", actual)}]");
                }
            }

            foreach (string name in snapshot.Names.Except(gitEntries.Select(entry => entry.Key)))
            {
                mismatches.Add($"{name}: only in the reader");
            }

            Assert.That(mismatches, Is.Empty);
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

        /// <summary>
        /// A repository under a non-ASCII path, with a linked worktree. Its local config has a key without
        /// a value, a non-ASCII value and subsection, a key with two values, and an include.
        /// </summary>
        private sealed class Repository : System.IDisposable
        {
            private string root;

            public string PrimaryRoot { get; private set; }

            public string WorktreeRoot { get; private set; }

            public string WorktreeGitDir { get; private set; }

            public GVFSEnlistment Primary { get; private set; }

            public GVFSEnlistment Worktree { get; private set; }

            public static Repository Create(IsolatedLibGit2Config configuration)
            {
                string root = Path.Combine(configuration.Directory, NonAsciiDirectory);
                string enlistmentRoot = Path.Combine(root, "enlistment");
                string primaryRoot = Path.Combine(enlistmentRoot, "src");
                string worktreeRoot = Path.Combine(root, "wt");
                Directory.CreateDirectory(primaryRoot);
                RunGit(primaryRoot, "init", "-q").ExitCode.ShouldEqual(0);
                RunGit(primaryRoot, "-c", "user.name=test", "-c", "user.email=test@example.com", "commit", "-q", "--allow-empty", "-m", "initial")
                    .ExitCode.ShouldEqual(0);
                RunGit(primaryRoot, "worktree", "add", "-q", "--detach", worktreeRoot).ExitCode.ShouldEqual(0);

                string dotGit = Path.Combine(primaryRoot, ".git");
                File.AppendAllText(
                    Path.Combine(dotGit, "config"),
                    "[probe]\n" +
                    "\tflag\n" +
                    "\tuni = " + NonAsciiValue + "\n" +
                    "\tmulti = 1\n" +
                    "[include]\n\tpath = inc.cfg\n" +
                    "[probe]\n\tmulti = 2\n" +
                    "[probe \"\u00fc Sub\"]\n\tKey = nonascii-sub\n",
                    Utf8NoBom);
                File.WriteAllText(Path.Combine(dotGit, "inc.cfg"), "[probe]\n\tfromInclude = yes\n\tmulti = included\n", Utf8NoBom);

                GVFSEnlistment.WorktreeInfo worktreeInfo = GVFSEnlistment.TryGetWorktreeInfo(worktreeRoot);
                worktreeInfo.ShouldNotBeNull();
                string gitPath = GVFS.FunctionalTests.Properties.Settings.Default.PathToGit;
                return new Repository
                {
                    root = root,
                    PrimaryRoot = primaryRoot,
                    WorktreeRoot = worktreeRoot,
                    WorktreeGitDir = worktreeInfo.WorktreeGitDir,
                    Primary = new GVFSEnlistment(enlistmentRoot, "https://example.com/repo", gitPath, authentication: null),
                    Worktree = GVFSEnlistment.CreateForWorktree(enlistmentRoot, gitPath, authentication: null, worktreeInfo, repoUrl: "https://example.com/repo"),
                };
            }

            /// <summary>
            /// Git writes object files as read-only, so the isolated directory cannot be deleted until
            /// the attribute is removed.
            /// </summary>
            public void Dispose()
            {
                foreach (string file in Directory.EnumerateFiles(this.root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
            }
        }
    }
}
