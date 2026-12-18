using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    /// <summary>
    /// Compares <see cref="GitConfigReader"/> with git.exe on the same repository, with each backend.
    /// The libgit2 cases use the real git2.dll, a non-ASCII repository path, and non-ASCII keys and values.
    /// </summary>
    [TestFixture]
    public class GitConfigReaderParityTests
    {
        private const string NonAsciiDirectory = "caf\u00e9_\u65e5\u672c";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private static readonly string[] StringKeys =
        {
            "probe.flag", "probe.empty", "probe.quoted", "probe.esc", "probe.trail", "probe.cont", "probe.uni",
            "probe.multi", "probe.shadow", "probe.globalOnly", "probe.fromInclude", "probe.CamelKey", "probe.camelkey",
            "probe.MiXed Sub.key", "probe.mixed sub.key", "probe.oldsub.key", "probe.OldSub.key", "probe.\u00fc.k",
            "probe.a.b*c(d)[e].k", "probe.mv", "probe.gflag", "probe.vl", "probe.gitdirMatch", "probe.missing", "probe.intK",
            "PROBE.flag", "Probe.MiXed Sub.KEY", "probe..k", "probe.p+q?r|s{1}t^u$v\\w.k", "probe.nl", "probe.incWin",
            "core.virtualizeobjects",
            "probe.host.example:8080.org._git.repo.k", "probe.HOST.example:8080.org._git.repo.k",
        };

        private static readonly string[] BoolKeys =
        {
            "probe.flag", "probe.empty", "probe.bTrue", "probe.bOn", "probe.bOne", "probe.bEmpty", "probe.bBad",
            "probe.quoted", "probe.vl", "probe.gflag", "probe.intK", "probe.missing",
        };

        [TestCase(false)]
        [TestCase(true)]
        public void StringReadsMatchGit(bool readWithGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GVFSEnlistment enlistment = CreateProbeEnlistment(configuration);
                using MockTracer tracer = new MockTracer();
                GitConfigSnapshot snapshot = ReadAll(tracer, enlistment, readWithGit, StringKeys);
                List<string> mismatches = new List<string>();
                foreach (string key in StringKeys)
                {
                    GitResult git = RunGit(enlistment.WorkingDirectoryBackingRoot, "config", key);
                    string expected = git.ExitCode == 0 ? StripFinalLineBreak(git.Output) : null;
                    if (git.ExitCode != 0 && git.ExitCode != 1)
                    {
                        mismatches.Add($"{key}: git exit {git.ExitCode}: {git.Errors}");
                        continue;
                    }

                    // git config prints an empty line for a key without a value, as TryGetString returns.
                    string actual = snapshot.TryGetValue(key, out string raw) ? raw ?? string.Empty : null;
                    if (actual != expected)
                    {
                        mismatches.Add($"{key}: git '{expected ?? "<unset>"}', reader '{actual ?? "<unset>"}'");
                    }
                }

                Assert.That(mismatches, Is.Empty);
                AssertBackend(tracer, readWithGit);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BoolReadsMatchGit(bool readWithGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GVFSEnlistment enlistment = CreateProbeEnlistment(configuration);
                using MockTracer tracer = new MockTracer();
                GitConfigSnapshot snapshot = ReadAll(tracer, enlistment, readWithGit, BoolKeys);
                List<string> mismatches = new List<string>();
                foreach (string key in BoolKeys)
                {
                    GitResult git = RunGit(enlistment.WorkingDirectoryBackingRoot, "config", "--type=bool", key);
                    bool gitSucceeded = git.ExitCode == 0 || (git.ExitCode == 1 && string.IsNullOrWhiteSpace(git.Errors));
                    bool? expected = git.ExitCode == 0 ? bool.Parse(git.Output.Trim()) : null;
                    bool readerSucceeded = snapshot.TryGetBool(key, out bool? actual, out string error);
                    if (readerSucceeded != gitSucceeded || actual != expected)
                    {
                        mismatches.Add($"{key}: git exit {git.ExitCode} '{git.Output.Trim()}', reader {readerSucceeded} '{actual}' {error}");
                    }
                }

                Assert.That(mismatches, Is.Empty);
                AssertBackend(tracer, readWithGit);
            });
        }

        [TestCase]
        public void BoolReadsUseGitForAnIncludeThatLibGit2Skips()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                GVFSEnlistment enlistment = CreateEnlistment(configuration.Directory);
                string included = Path.Combine(configuration.Directory, "hasconfig.gitconfig");
                File.WriteAllText(included, "[probe]\n\tflag = true\n");
                File.AppendAllText(
                    Path.Combine(enlistment.WorkingDirectoryBackingRoot, ".git", "config"),
                    "[probe]\n\tflag = false\n[remote \"origin\"]\n\turl = https://example.com/repo\n" +
                    "[includeIf \"hasconfig:remote.*.url:https://example.com/**\"]\n\tpath = " + included.Replace('\\', '/') + "\n");
                using MockTracer tracer = new MockTracer();

                new GitConfigReader(tracer, enlistment, tracer, new Hashtable()).GetBoolOrDefault("probe.flag", false).ShouldBeTrue();

                int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
                (fallback >= 0).ShouldBeTrue("The reader did not read with git.exe.");
                tracer.RelatedEventMetadata[fallback]["Reason"].ShouldEqual("LibGit2Failure");
                ((string)tracer.RelatedEventMetadata[fallback]["LibGit2Error"]).ShouldContain("includeif.hasconfig:");
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReadsWithoutARepositoryUseOnlyUserConfigAndIgnoreAnInheritedGitDir(bool readWithGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                File.WriteAllText(configuration.GlobalConfigPath, "[probe]\n\tglobalOnly = global\n");
                GVFSEnlistment other = CreateEnlistment(Path.Combine(configuration.Directory, "other"));
                File.AppendAllText(Path.Combine(other.WorkingDirectoryBackingRoot, ".git", "config"), "[probe]\n\tother = other\n");
                System.Environment.SetEnvironmentVariable("GIT_DIR", Path.Combine(other.WorkingDirectoryBackingRoot, ".git"));
                GVFSEnlistment missing = new GVFSEnlistment(
                    Path.Combine(configuration.Directory, "missing"), "https://example.com/repo",
                    GVFS.FunctionalTests.Properties.Settings.Default.PathToGit, authentication: null);
                Directory.Exists(missing.WorkingDirectoryBackingRoot).ShouldBeFalse();
                using MockTracer tracer = new MockTracer();

                GitConfigReader preClone = CreateReader(tracer, missing, readWithGit, requiresRepository: false);
                preClone.TryGetString("probe.globalOnly", out string value, out string error).ShouldBeTrue(error);
                value.ShouldEqual("global");
                preClone.TryGetString("probe.other", out value, out error).ShouldBeTrue(error);
                value.ShouldBeNull();
                AssertBackend(tracer, readWithGit);

                CreateReader(tracer, missing, readWithGit).TryGetString("probe.globalOnly", out value, out error).ShouldBeFalse();
                value.ShouldBeNull();
                error.ShouldContain("does not exist");
            });
        }

        private static GitConfigReader CreateReader(ITracer tracer, Enlistment enlistment, bool readWithGit, bool requiresRepository = true)
        {
            if (!readWithGit)
            {
                return new GitConfigReader(tracer, enlistment, tracer, new Hashtable(), requiresRepository: requiresRepository);
            }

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
                new Hashtable());
        }

        /// <summary>
        /// Reads every key in one libgit2 snapshot or one git.exe process, so that each case starts
        /// one git.exe process per key only for the reference values.
        /// </summary>
        private static GitConfigSnapshot ReadAll(ITracer tracer, Enlistment enlistment, bool readWithGit, string[] keys)
        {
            CreateReader(tracer, enlistment, readWithGit).TryRead(keys, CancellationToken.None, out GitConfigSnapshot snapshot, out string error)
                .ShouldBeTrue(error);
            return snapshot;
        }

        private static void AssertBackend(MockTracer tracer, bool readWithGit)
        {
            int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
            if (readWithGit)
            {
                (fallback >= 0).ShouldBeTrue("The reader did not read with git.exe.");
                tracer.RelatedEventMetadata[fallback]["Reason"].ShouldEqual("LibGit2Failure");
            }
            else
            {
                fallback.ShouldEqual(-1, "The reader read with git.exe.");
            }
        }

        private static GVFSEnlistment CreateProbeEnlistment(IsolatedLibGit2Config configuration)
        {
            File.WriteAllText(
                configuration.GlobalConfigPath,
                "[probe]\n\tmv = g1\n\tmv = g2\n\tglobalOnly = g\n\tshadow = global\n\tgflag\n",
                Utf8NoBom);

            GVFSEnlistment enlistment = CreateEnlistment(Path.Combine(configuration.Directory, NonAsciiDirectory));
            string dotGit = Path.Combine(enlistment.WorkingDirectoryBackingRoot, ".git");
            File.AppendAllText(
                Path.Combine(dotGit, "config"),
                "[probe]\n" +
                "\tflag\n" +
                "\tempty =\n" +
                "\tquoted = \"a b\" ; comment\n" +
                "\tesc = a\\tb\\\"c\\\\d\n" +
                "\ttrail = x   \n" +
                "\tcont = a\\\nb\n" +
                "\tuni = caf\u00e9 \u00fc \u65e5\u672c\n" +
                "\tmulti = 1\n" +
                "\tmulti = 2\n" +
                "\tbTrue = yes\n" +
                "\tbOn = on\n" +
                "\tbOne = 1\n" +
                "\tbEmpty =\n" +
                "\tbBad = maybe\n" +
                "\tintK = 10k\n" +
                "\tCamelKey = v\n" +
                "\tshadow = local\n" +
                "\tmv = l1\n" +
                "\tvl\n" +
                "\tnl = \"a\\nb\"\n" +
                "\tincWin = local\n" +
                "[include]\n\tpath = inc.cfg\n" +
                "[probe]\n\tmv = l2\n" +
                "[probe \"MiXed Sub\"]\n\tKey = sub\n" +
                "[probe.OldSub]\n\tkey = old\n" +
                "[probe \"\u00fc\"]\n\tk = nonascii-sub\n" +
                "[probe \"a.b*c(d)[e]\"]\n\tk = regex-sub\n" +
                "[probe \"p+q?r|s{1}t^u$v\\\\w\"]\n\tk = ere-sub\n" +
                "[probe \"\"]\n\tk = empty-sub\n" +
                "[probe \"host.example:8080.org._git.repo\"]\n\tk = encoded-url-sub\n" +
                "[includeIf \"gitdir:**/" + NonAsciiDirectory + "/enlistment/src/.git/\"]\n\tpath = gitdir.cfg\n",
                Utf8NoBom);
            File.WriteAllText(Path.Combine(dotGit, "inc.cfg"), "[probe]\n\tfromInclude = yes\n\tmv = linc\n\tincWin = include\n", Utf8NoBom);
            File.WriteAllText(Path.Combine(dotGit, "gitdir.cfg"), "[probe]\n\tgitdirMatch = main-gitdir\n", Utf8NoBom);
            return enlistment;
        }

        private static GVFSEnlistment CreateEnlistment(string root)
        {
            string enlistmentRoot = Path.Combine(root, "enlistment");
            string workingDirectory = Path.Combine(enlistmentRoot, "src");
            Directory.CreateDirectory(workingDirectory);
            RunGit(workingDirectory, "init", "-q").ExitCode.ShouldEqual(0);
            return new GVFSEnlistment(
                enlistmentRoot, "https://example.com/repo", GVFS.FunctionalTests.Properties.Settings.Default.PathToGit,
                authentication: null);
        }

        private static string StripFinalLineBreak(string output)
        {
            return output.EndsWith("\n") ? output.Substring(0, output.Length - 1) : output;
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
