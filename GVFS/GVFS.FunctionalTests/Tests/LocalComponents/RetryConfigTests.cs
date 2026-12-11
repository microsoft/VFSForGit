using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.Platform.Windows;
using GVFS.Tests.Should;
using GVFS.FunctionalTests.Properties;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using IsolatedTestProcess = GVFS.FunctionalTests.Tools.IsolatedTestProcess;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    [TestFixture]
    public class RetryConfigTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void LogRotationUsesLiveMountOptionsWithoutAnotherReadLoop(bool useGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository("[gvfs]\n\tlog-rotation = false\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", useGit ? "1" : null);
                using MockTracer tracer = new MockTracer();
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                string path = Path.Combine(repo.WorkingDirectory, "logs", "gvfs_mount_process_20261207_120000.log");
                TraceEventMessage message = CreateRotationMessage(0);
                using (LogFileEventListener listener = CreateRotationListener(path, message, enabled: false))
                {
                    listener.SetRotationOptions(provider.GetLogRotationOptions());
                    for (int i = 0; i < 30; ++i)
                    {
                        listener.RecordMessage(CreateRotationMessage(i));
                    }

                    Directory.GetFiles(Path.GetDirectoryName(path)).Length.ShouldEqual(1);
                    string config = Path.Combine(repo.WorkingDirectory, ".git", "config");
                    File.WriteAllText(config, "[gvfs]\n\tlog-rotation = true\n");
                    provider.Refresh();
                    listener.RecordMessage(CreateRotationMessage(30));
                    Directory.GetFiles(Path.GetDirectoryName(path)).Length.ShouldEqual(2);
                    File.WriteAllText(config, "[gvfs]\n\tlog-rotation = invalid\n");
                    provider.Refresh();
                    provider.GetLogRotationOptions().CurrentValue.Enabled.ShouldBeTrue();
                    File.WriteAllText(config, "[gvfs]\n\tlog-rotation = false\n");
                    provider.Refresh();
                    for (int i = 31; i < 91; ++i)
                    {
                        listener.RecordMessage(CreateRotationMessage(i));
                    }

                    Directory.GetFiles(Path.GetDirectoryName(path)).Length.ShouldEqual(2);
                    File.WriteAllText(config, string.Empty);
                    provider.Refresh();
                    provider.GetLogRotationOptions().CurrentValue.Enabled.ShouldBeFalse();
                    File.WriteAllText(config, "[gvfs]\n\tlog-rotation = yes\n");
                    provider.Refresh();
                    listener.RecordMessage(CreateRotationMessage(91));
                    Directory.GetFiles(Path.GetDirectoryName(path)).Length.ShouldEqual(3);
                }

                CollectionAssert.AreEqual(Enumerable.Range(0, 92), ReadRotationSequences(Path.GetDirectoryName(path)));
            });
        }

        [TestCase]
        [Category("ExceptionExpected")]
        public void RealLogRotationPreservesCollisionHistoryAndActiveWriterLocks()
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(string.Empty);
                string directory = Path.Combine(repo.WorkingDirectory, "logs");
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "gvfs_mount_process_20261207_120000.log");
                File.WriteAllText(path, "base history");
                string active;
                string collision;
                using (LogFileEventListener listener = CreateRotationListener(path, CreateRotationMessage(0), enabled: true))
                {
                    active = Directory.GetFiles(directory).Single(file => file != path);
                    collision = active.Substring(0, active.Length - 4) + "_part000001.log";
                    File.WriteAllText(collision, "part history");
                    Assert.Throws<IOException>(() => File.Open(active, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
                    for (int i = 0; i < 100; ++i)
                    {
                        listener.RecordMessage(CreateRotationMessage(i));
                    }

                    string latest = Directory.GetFiles(directory).OrderByDescending(file => file, StringComparer.Ordinal).First();
                    Assert.Throws<IOException>(() => File.Open(latest, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
                    Directory.GetFiles(directory).Where(file => file != path && file != collision)
                        .All(file => new FileInfo(file).Length <= 4096).ShouldBeTrue();
                }

                File.ReadAllText(path).ShouldEqual("base history");
                File.ReadAllText(collision).ShouldEqual("part history");
                CollectionAssert.AreEqual(Enumerable.Range(0, 100), ReadRotationSequences(directory));
                File.WriteAllText(Path.Combine(directory, "parent-file"), "not a directory");
                Assert.Throws<IOException>(() => CreateRotationListener(
                    Path.Combine(directory, "parent-file", "log.log"), CreateRotationMessage(0), enabled: true));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LiveSnapshotBooleansMatchGitAcrossBothBackends(bool useGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(string.Empty);
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", useGit ? "1" : null);
                using MockTracer tracer = new MockTracer();
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                GitProcess git = new GitProcess(Settings.Default.PathToGit, repo.WorkingDirectory);
                bool accepted = false;
                foreach (string value in new[]
                {
                    null, "", "true", "YeS", "ON", "false", "No", "OFF", "2", "-2", "+0", "-0",
                    "0x10", "010", "1k", "0G", " 1", "2147483647", "-2147483648", "invalid",
                    " true ", "1 ", "08", "0x", "+", "1.0", "2147483648", "-2147483649", "2g", "k", "0xk",
                })
                {
                    string entry = value == null ? "log-rotation" : "log-rotation = \"" + value + "\"";
                    File.WriteAllText(Path.Combine(repo.WorkingDirectory, ".git", "config"), "[gvfs]\n\t" + entry + "\n");
                    bool valid = git.TryGetBoolFromConfig("gvfs.log-rotation", GitConfigBoolScope.Merged,
                        TimeSpan.FromSeconds(5), tracer, out bool? parsed, out string error);
                    provider.Refresh();
                    if (valid)
                    {
                        accepted = parsed ?? false;
                    }

                    provider.GetLogRotationOptions().CurrentValue.Enabled.ShouldEqual(accepted, "Raw value: " + value + "; Git error: " + error);
                }
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("ExceptionExpected")]
        public void LiveRetentionCleansClosedRotatedSegmentsAndPreservesTheActiveWriter(bool useGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(
                    "[gvfs]\nlog-rotation = false\nlog-max-bytes = 0\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", useGit ? "1" : null);
                using MockTracer tracer = new MockTracer();
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                string logs = Path.Combine(repo.WorkingDirectory, "logs");
                string path = Path.Combine(logs, "gvfs_mount_process_20261207_120000.log");
                using LogFileEventListener listener = CreateRotationListener(path, CreateRotationMessage(0), enabled: false);
                listener.SetRotationOptions(provider.GetLogRotationOptions());
                using LogRetentionController retention = new LogRetentionController(
                    logs, tracer, provider.GetLogRetentionOptions(), () => new WindowsLogRetentionDirectory(logs));
                for (int i = 0; i < 30; ++i)
                {
                    listener.RecordMessage(CreateRotationMessage(i));
                }

                Directory.GetFiles(logs).Length.ShouldEqual(1);
                string config = Path.Combine(repo.WorkingDirectory, ".git", "config");
                File.WriteAllText(config, "[gvfs]\nlog-rotation = true\nlog-max-bytes = 1g\n");
                provider.Refresh();
                provider.GetLogRotationOptions().CurrentValue.Enabled.ShouldBeTrue();
                provider.GetLogRetentionOptions().CurrentValue.MaximumBytes.ShouldEqual(1073741824L);
                WaitForRetentionSummary(tracer, 1073741824L);
                for (int i = 30; i < 60; ++i)
                {
                    listener.RecordMessage(CreateRotationMessage(i));
                }

                string[] segments = Directory.GetFiles(logs).OrderBy(file => file, StringComparer.Ordinal).ToArray();
                segments.Length.ShouldBeAtLeast(3);
                CollectionAssert.AreEqual(Enumerable.Range(0, 60), ReadRotationSequences(logs));
                string active = segments.Last();
                File.WriteAllText(config, "[gvfs]\nlog-rotation = true\nlog-max-bytes = 1\n");
                provider.Refresh();
                WaitForRetentionSummary(tracer, 1);
                Directory.GetFiles(logs).Length.ShouldEqual(1, "Live cleanup did not delete the closed rotated segments.");
                File.Exists(active).ShouldBeTrue();
                File.Exists(path).ShouldBeFalse();
                Assert.Throws<IOException>(() => File.Open(active, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
                listener.RecordMessage(CreateRotationMessage(60));
                ReadRotationSequences(logs).Last().ShouldEqual(60);
            });
        }

        private static void WaitForRetentionSummary(MockTracer tracer, long maximumBytes)
        {
            SpinWait.SpinUntil(
                () => tracer.SnapshotRelatedEvents().Any(entry =>
                    entry.Name == "LogRetentionSummary" && (long)entry.Metadata["MaximumBytes"] == maximumBytes),
                TimeSpan.FromSeconds(10)).ShouldBeTrue("Retention did not finish the pass for quota " + maximumBytes + ".");
        }

        private static TraceEventMessage CreateRotationMessage(int sequence)
        {
            return new TraceEventMessage(11409)
            {
                EventName = "RotationRecord",
                Level = EventLevel.Informational,
                Keywords = Keywords.Any,
                Payload = "{\"Sequence\":" + sequence + ",\"Text\":\"" + new string('\u00e9', 128) + "\"}",
            };
        }

        private static LogFileEventListener CreateRotationListener(string path, TraceEventMessage source, bool enabled)
        {
            return new LogFileEventListener(
                source.TracepointId, path, EventLevel.Verbose, Keywords.Any, null, enabled, 4096,
                (file, mode) => File.Open(file, mode, FileAccess.ReadWrite, FileShare.Read),
                File.Delete,
                directory => Directory.CreateDirectory(directory),
                () => DateTime.UtcNow);
        }

        private static int[] ReadRotationSequences(string directory)
        {
            List<int> sequences = new List<int>();
            foreach (string path in Directory.GetFiles(directory).OrderBy(file => file, StringComparer.Ordinal))
            {
                foreach (string line in Tools.GVFSHelpers.ReadAllTextFromWriteLockedFile(path).Split('\n'))
                {
                    if (line.Contains("] RotationRecord ", StringComparison.Ordinal))
                    {
                        using JsonDocument document = JsonDocument.Parse(line.Substring(line.IndexOf('{')));
                        sequences.Add(document.RootElement.GetProperty("Sequence").GetInt32());
                    }
                }
            }

            return sequences.ToArray();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RuntimePoliciesRefreshTogetherThroughBothGitBackends(bool useGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(
                    "[gvfs]\n\tstatus-cache-backoff-seconds = 9\n\tmax-active-enumerations = 20\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", useGit ? "1" : null);
                using MockTracer tracer = new MockTracer();
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                IOptionsMonitor<GitStatusCacheConfig> status = provider.GetStatusCacheOptions();
                IOptionsMonitor<ActiveEnumerationConfig> enumerations = provider.GetActiveEnumerationOptions();
                status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(9));
                enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(20);
                string config = Path.Combine(repo.WorkingDirectory, ".git", "config");
                File.WriteAllText(config,
                    "[gvfs]\n\tstatus-cache-backoff-seconds = 0\n\tmax-active-enumerations = 1\n");
                provider.Refresh();
                status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.Zero);
                enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(1);
                File.WriteAllText(config,
                    "[gvfs]\n\tstatus-cache-backoff-seconds = -1\n\tmax-active-enumerations = 0\n");
                provider.Refresh();
                status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.Zero);
                enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(0);
                File.WriteAllText(config,
                    "[gvfs]\n\tstatus-cache-backoff-seconds = 3\n\tmax-active-enumerations = invalid\n");
                provider.Refresh();
                status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(3));
                enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(0);
                File.WriteAllText(config, string.Empty);
                provider.Refresh();
                status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(2));
                enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(0);
            });
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void LiveOptionsRetainRepositoryValuesWhenRepositoryPathsAreUnavailable(bool useGit, bool metadataOnly)
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository other = new RetryConfigTestRepository("[gvfs]\n\tmax-retries = 99\n");
                using RetryConfigTestRepository repo = new RetryConfigTestRepository("[gvfs]\n\tmax-retries = 2\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", useGit ? "1" : null);
                Environment.SetEnvironmentVariable("GIT_DIR", Path.Combine(other.WorkingDirectory, ".git"));
                using MockTracer tracer = new MockTracer();
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                IOptionsMonitor<RetryConfig> options = provider.GetRetryOptions();
                options.CurrentValue.MaxRetries.ShouldEqual(2);
                RetryConfig accepted = options.CurrentValue;
                string path = metadataOnly ? Path.Combine(repo.WorkingDirectory, ".git") : repo.WorkingDirectory;
                string unavailable = path + ".unavailable";
                Directory.Move(path, unavailable);
                try
                {
                    provider.Refresh();
                    options.CurrentValue.ShouldBeSameAs(accepted);
                    provider.LastFailure.ShouldContain(metadataOnly ? "metadata path is unavailable" : "backing directory is unavailable");
                }
                finally
                {
                    Directory.Move(unavailable, path);
                }

                File.WriteAllText(Path.Combine(repo.WorkingDirectory, ".git", "config"),
                    "[gvfs]\n\tmax-retries = 3\n");
                provider.Refresh();
                options.CurrentValue.MaxRetries.ShouldEqual(3);
            });
        }

        [TestCase]
        public void GroupedGitReaderPreservesUtf8PresenceAndLastScalarWithoutNearMatches()
        {
            IsolatedTestProcess.Run(() =>
            {
                const string Value = "caf\u00e9 \u6771\u4eac \U0001F600";
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(
                    "[gvfs]\n\ttest-label = first\n\ttest-label = \"" + Value + "\"\n" +
                    "\ttest-bare\n\ttest-empty = \"\"\n\ttest-label-extra = excluded\n");
                GitProcess git = new ConfigEnlistment(repo.WorkingDirectory).CreateGitProcess(NullTracer.Instance);
                string pattern = GitConfigSnapshot.CreateGitPattern(
                    new[] { "GVFS.TEST-LABEL", "gvfs.test-bare", "gvfs.test-empty", "gvfs.test-absent" });
                git.TryGetConfigEntries(pattern, CancellationToken.None,
                    out Dictionary<string, List<string>> entries, out string error).ShouldBeTrue(error);
                entries["gvfs.test-label"].Count.ShouldEqual(2);
                entries["gvfs.test-label"][1].ShouldEqual(Value);
                entries["gvfs.test-bare"][0].ShouldBeNull();
                entries["gvfs.test-empty"][0].ShouldEqual(string.Empty);
                entries.ContainsKey("gvfs.test-absent").ShouldBeFalse();
                entries.ContainsKey("gvfs.test-label-extra").ShouldBeFalse();
            });
        }

        [TestCase]
        [Category("ExceptionExpected")]
        public void FallbackDiagnosticFailuresDoNotPreventTheInitialGitRead()
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(
                    "[includeIf \"onbranch:main\"]\n\tpath = missing.gitconfig\n[gvfs]\n\tmax-retries = 11\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
                using MockTracer tracer = new ThrowingFallbackTracer();
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(11);
                provider.LastFailure.ShouldContain("FallbackDiagnostics");
            });
        }

        [TestCase]
        public void LiveOptionsObserveIncludesPrecedenceRemovalAndRecovery()
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(string.Empty);
                using MockTracer tracer = new MockTracer();
                string global = Path.Combine(Environment.GetEnvironmentVariable("HOME"), ".gitconfig");
                string included = Path.Combine(repo.WorkingDirectory, "included.gitconfig");
                string local = Path.Combine(repo.WorkingDirectory, ".git", "config");
                File.WriteAllText(global, "[include]\n\tpath = " + included.Replace('\\', '/') + "\n");
                Enlistment enlistment = new ConfigEnlistment(repo.WorkingDirectory);
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(tracer, enlistment, Timeout.InfiniteTimeSpan);
                IOptionsMonitor<RetryConfig> options = provider.GetRetryOptions();
                options.CurrentValue.MaxRetries.ShouldEqual(RetryConfig.DefaultMaxRetries);

                File.WriteAllText(included, "[gvfs]\n\tmax-retries = 2\n\ttimeout-seconds = 3\n\tread-timeout-seconds = 0\n");
                provider.Refresh();
                options.CurrentValue.MaxRetries.ShouldEqual(2);
                options.CurrentValue.Timeout.ShouldEqual(TimeSpan.FromSeconds(3));
                options.CurrentValue.ReadTimeout.ShouldEqual(Timeout.InfiniteTimeSpan);

                File.AppendAllText(local, "[gvfs]\n\tmax-retries = 4\n");
                provider.Refresh();
                options.CurrentValue.MaxRetries.ShouldEqual(4);
                RetryConfig valid = options.CurrentValue;

                File.WriteAllText(local, "[gvfs\n");
                provider.Refresh();
                options.CurrentValue.ShouldBeSameAs(valid);

                File.WriteAllText(local, string.Empty);
                provider.Refresh();
                options.CurrentValue.MaxRetries.ShouldEqual(2);
                File.Delete(included);
                provider.Refresh();
                options.CurrentValue.MaxRetries.ShouldEqual(RetryConfig.DefaultMaxRetries);
                options.CurrentValue.Timeout.ShouldEqual(TimeSpan.FromSeconds(RetryConfig.DefaultTimeoutSeconds));
                options.CurrentValue.ReadTimeout.ShouldEqual(TimeSpan.FromSeconds(RetryConfig.DefaultReadTimeoutSeconds));
            });
        }

        [TestCase]
        public void LiveOptionsReevaluateBranchDependentIncludes()
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(string.Empty);
                using MockTracer tracer = new MockTracer();
                string included = Path.Combine(repo.WorkingDirectory, "branch.gitconfig");
                File.WriteAllText(included, "[gvfs]\n\tmax-retries = 12\n");
                File.AppendAllText(
                    Path.Combine(repo.WorkingDirectory, ".git", "config"),
                    "[includeIf \"onbranch:main\"]\n\tpath = " + included.Replace('\\', '/') + "\n");
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                IOptionsMonitor<RetryConfig> options = provider.GetRetryOptions();
                options.CurrentValue.MaxRetries.ShouldEqual(12);

                File.WriteAllText(Path.Combine(repo.WorkingDirectory, ".git", "HEAD"), "ref: refs/heads/other\n");
                provider.Refresh();
                options.CurrentValue.MaxRetries.ShouldEqual(RetryConfig.DefaultMaxRetries);
                File.WriteAllText(Path.Combine(repo.WorkingDirectory, ".git", "HEAD"), "ref: refs/heads/main\n");
                provider.Refresh();
                options.CurrentValue.MaxRetries.ShouldEqual(12);
            });
        }

        [TestCase]
        public void LiveOptionsRespectEnvironmentConfigurationThroughTheBoundedGitReader()
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository("[gvfs]\n\tmax-retries = 2\n");
                using MockTracer tracer = new MockTracer();
                string[] variables = { "GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_0", "GIT_CONFIG_VALUE_0" };
                string[] originals = Array.ConvertAll(variables, Environment.GetEnvironmentVariable);
                try
                {
                    Environment.SetEnvironmentVariable(variables[0], "1");
                    Environment.SetEnvironmentVariable(variables[1], "gvfs.max-retries");
                    Environment.SetEnvironmentVariable(variables[2], "3");
                    using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                        tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                    IOptionsMonitor<RetryConfig> options = provider.GetRetryOptions();
                    options.CurrentValue.MaxRetries.ShouldEqual(3);

                    Environment.SetEnvironmentVariable(variables[2], "4");
                    provider.Refresh();
                    options.CurrentValue.MaxRetries.ShouldEqual(4);
                    Environment.SetEnvironmentVariable(variables[0], "0");
                    provider.Refresh();
                    options.CurrentValue.MaxRetries.ShouldEqual(2);
                }
                finally
                {
                    for (int i = 0; i < variables.Length; ++i)
                    {
                        Environment.SetEnvironmentVariable(variables[i], originals[i]);
                    }
                }
            });
        }

        [TestCase]
        public void LiveOptionsRejectTruncatedGitOutputWithoutReplacingThePolicy()
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository("[gvfs]\n\tmax-retries = 2\n");
                using MockTracer tracer = new MockTracer();
                Enlistment enlistment = new ConfigEnlistment(repo.WorkingDirectory);
                using GitConfigOptionsProvider provider =
                    new GitConfigOptionsProvider(tracer, enlistment, Timeout.InfiniteTimeSpan);
                IOptionsMonitor<RetryConfig> options = provider.GetRetryOptions();
                RetryConfig initial = options.CurrentValue;
                File.WriteAllText(Path.Combine(repo.WorkingDirectory, ".git", "config"),
                    "[includeIf \"onbranch:main\"]\n\tpath = missing.gitconfig\n" +
                    "[gvfs]\n\tmax-retries = \"" + new string(' ', 70_000) + "3\"\n");

                provider.Refresh();
                options.CurrentValue.ShouldBeSameAs(initial);
                provider.LastFailure.ShouldContain("read limit");
            });
        }

        [TestCase]
        public void LiveOptionsRefreshTheNativeGroupAndRecordItsAcceptedValues()
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(
                    "[gvfs]\n\tmax-retries = 2\n\ttimeout-seconds = 3\n\tread-timeout-seconds = 4\n");
                using MockTracer tracer = new MockTracer();
                string original = Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM");
                try
                {
                    Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
                    using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                        tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                    IOptionsMonitor<RetryConfig> options = provider.GetRetryOptions();
                    File.WriteAllText(Path.Combine(repo.WorkingDirectory, ".git", "config"),
                        "[gvfs]\n\tmax-retries = 5\n\ttimeout-seconds = 6\n\tread-timeout-seconds = 0\n");
                    provider.Refresh();
                    options.CurrentValue.MaxRetries.ShouldEqual(5);
                    options.CurrentValue.Timeout.ShouldEqual(TimeSpan.FromSeconds(6));
                    options.CurrentValue.ReadTimeout.ShouldEqual(Timeout.InfiniteTimeSpan);
                    tracer.RelatedEventNames.Contains("RetryConfig_ReadWithGit").ShouldBeFalse();
                    int loaded = tracer.RelatedEventNames.FindLastIndex(name => name == "RetryConfig_LoadedRetryConfig");
                    tracer.RelatedEventMetadata[loaded]["MaxRetries"].ShouldEqual(5);
                    tracer.RelatedEventMetadata[loaded]["Timeout"].ShouldEqual(TimeSpan.FromSeconds(6));
                    tracer.RelatedEventMetadata[loaded]["ReadTimeout"].ShouldEqual(Timeout.InfiniteTimeSpan);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", original);
                }
            });
        }

        [TestCase]
        public void LiveOptionsRetainThePolicyAfterTransientNativeReadFailuresAndRecover()
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(
                    "[gvfs]\n\tmax-retries = 2\n\ttimeout-seconds = 3\n\tread-timeout-seconds = 4\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", null);
                LibGit2Repo.EnvironmentChangesGitConfig().ShouldBeFalse();
                using MockTracer tracer = new MockTracer();
                ConfigEnlistment enlistment = new ConfigEnlistment(repo.WorkingDirectory);
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, enlistment, Timeout.InfiniteTimeSpan);
                IOptionsMonitor<RetryConfig> options = provider.GetRetryOptions();
                RetryConfig accepted = options.CurrentValue;
                accepted.MaxRetries.ShouldEqual(2);
                accepted.Timeout.ShouldEqual(TimeSpan.FromSeconds(3));
                accepted.ReadTimeout.ShouldEqual(TimeSpan.FromSeconds(4));
                enlistment.GitProcessCreations.ShouldEqual(0);
                int changes = 0;
                using IDisposable subscription = options.OnChange((value, name) => ++changes);
                string configPath = Path.Combine(repo.WorkingDirectory, ".git", "config");

                using (FileStream configLock = new FileStream(configPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    for (int attempt = 0; attempt < 2; ++attempt)
                    {
                        provider.Refresh();
                        options.CurrentValue.ShouldBeSameAs(accepted);
                        provider.LastFailure.ShouldContain("Read:");
                        GitConfigReadRetry.IsTransientFileAccessError(provider.LastFailure).ShouldBeTrue();
                        enlistment.GitProcessCreations.ShouldEqual(0);
                        tracer.RelatedEventNames.Contains("RetryConfig_ReadWithGit").ShouldBeFalse();
                        changes.ShouldEqual(0);
                        tracer.RelatedWarningEvents.Count.ShouldEqual(1);
                        MockTracer.RecordedEvent[] failures = Array.FindAll(
                            tracer.SnapshotRelatedEvents(), entry => entry.Name == "GitConfigOptionsFailure");
                        failures.Length.ShouldEqual(1);
                        failures[0].Metadata["FailureCategory"].ShouldEqual("Read");
                    }
                }

                File.WriteAllText(configPath,
                    "[gvfs]\n\tmax-retries = 5\n\ttimeout-seconds = 6\n\tread-timeout-seconds = 0\n");
                provider.Refresh();
                options.CurrentValue.MaxRetries.ShouldEqual(5);
                options.CurrentValue.Timeout.ShouldEqual(TimeSpan.FromSeconds(6));
                options.CurrentValue.ReadTimeout.ShouldEqual(Timeout.InfiniteTimeSpan);
                changes.ShouldEqual(1);
                enlistment.GitProcessCreations.ShouldEqual(0);
                tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            });
        }

        [TestCase]
        public void LiveOptionsReadLinkedWorktreeConfiguration()
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository(
                    "[extensions]\n\tworktreeConfig = true\n[gvfs]\n\tmax-retries = 2\n");
                using MockTracer tracer = new MockTracer();
                string root = Path.Combine(repo.WorkingDirectory, "linked");
                string admin = Path.Combine(repo.WorkingDirectory, ".git", "worktrees", "linked");
                Directory.CreateDirectory(root);
                Directory.CreateDirectory(admin);
                File.WriteAllText(Path.Combine(root, ".git"), "gitdir: " + admin.Replace('\\', '/') + "\n");
                File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
                File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(root, ".git").Replace('\\', '/') + "\n");
                File.WriteAllText(Path.Combine(admin, "HEAD"), "ref: refs/heads/main\n");
                string worktreeConfig = Path.Combine(admin, "config.worktree");
                File.WriteAllText(worktreeConfig, "[gvfs]\n\tmax-retries = 3\n");
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, new ConfigEnlistment(root), Timeout.InfiniteTimeSpan);
                IOptionsMonitor<RetryConfig> options = provider.GetRetryOptions();
                options.CurrentValue.MaxRetries.ShouldEqual(3);

                File.WriteAllText(worktreeConfig, "[gvfs]\n\tmax-retries = 4\n");
                provider.Refresh();
                options.CurrentValue.MaxRetries.ShouldEqual(4);
            });
        }

        [TestCase]
        public void UserConfigThatGitDoesNotReadIsReadWithGit()
        {
            IsolatedTestProcess.Run(() =>
            {
                string[] variables = { "HOMEDRIVE", "HOMEPATH", "USERPROFILE" };
                string[] originalValues = Array.ConvertAll(variables, Environment.GetEnvironmentVariable);
                using (IsolatedLibGit2Config machineConfig = new IsolatedLibGit2Config())
                {
                    // Git reads only HOME\.gitconfig. libgit2 also checks USERPROFILE\.gitconfig.
                    string emptyHome = Path.Combine(machineConfig.Directory, "home");
                    string profile = Path.Combine(machineConfig.Directory, "profile");
                    Directory.CreateDirectory(emptyHome);
                    Directory.CreateDirectory(profile);
                    File.WriteAllText(Path.Combine(profile, ".gitconfig"), "[gvfs]\n\ttimeout-seconds = 1\n");
                    try
                    {
                        Environment.SetEnvironmentVariable("HOME", emptyHome);
                        Environment.SetEnvironmentVariable("HOMEDRIVE", null);
                        Environment.SetEnvironmentVariable("HOMEPATH", null);
                        Environment.SetEnvironmentVariable("USERPROFILE", profile);
                        IsolatedLibGit2Config.ResetUserSearchPathsFromEnvironment();

                        string missingWorkingDirectory = Path.Combine(machineConfig.Directory, "missing");
                        using MockTracer tracer = new MockTracer();
                        RetryConfig.ConfigStringReader readWithLibGit2 = RetryConfig.CreateLibGit2Reader(tracer, missingWorkingDirectory);
                        GitProcess git = new GitProcess(Settings.Default.PathToGit, workingDirectoryRoot: null);
                        RetryConfig.ConfigStringReader readWithGit = (string name, out string value, out string error) =>
                            git.GetFromConfig(name).TryParseAsString(out value, out error);

                        readWithLibGit2("gvfs.timeout-seconds", out string _, out string libGit2Error).ShouldBeFalse();
                        libGit2Error.ShouldContain("libgit2 reads the global config file", Path.Combine(profile, ".gitconfig"));
                        readWithGit("gvfs.timeout-seconds", out string gitValue, out string gitError).ShouldBeTrue(gitError);
                        gitValue.ShouldBeNull();

                        RetryConfig config = RetryConfig.LoadFromGitConfig(tracer, RetryConfig.WithGitFallback(tracer, readWithLibGit2, readWithGit));
                        config.Timeout.ShouldEqual(TimeSpan.FromSeconds(RetryConfig.DefaultTimeoutSeconds));
                    }
                    finally
                    {
                        for (int i = 0; i < variables.Length; ++i)
                        {
                            Environment.SetEnvironmentVariable(variables[i], originalValues[i]);
                        }
                    }
                }
            });
        }

        [TestCase]
        public void LibGit2AndGitReadTheSameRepositoryValues()
        {
            IsolatedTestProcess.Run(() =>
            {
                using (RetryConfigTestRepository repo = new RetryConfigTestRepository("[gvfs]\n\tmax-retries = 7\n\tmax-retries = 8\n\ttimeout-seconds = 31\n\tread-timeout-seconds = 32\n"))
                {
                    using MockTracer tracer = new MockTracer();
                    RetryConfig libGit2Config = RetryConfig.LoadFromGitConfig(tracer, RetryConfig.CreateLibGit2Reader(tracer, repo.WorkingDirectory));
                    RetryConfig gitConfig = RetryConfig.LoadFromGitConfig(tracer, new GitProcess(Settings.Default.PathToGit, repo.WorkingDirectory));

                    libGit2Config.MaxRetries.ShouldEqual(8);
                    gitConfig.MaxRetries.ShouldEqual(8);
                    libGit2Config.Timeout.ShouldEqual(TimeSpan.FromSeconds(31));
                    gitConfig.Timeout.ShouldEqual(TimeSpan.FromSeconds(31));
                    libGit2Config.ReadTimeout.ShouldEqual(TimeSpan.FromSeconds(32));
                    gitConfig.ReadTimeout.ShouldEqual(TimeSpan.FromSeconds(32));
                }
            });
        }

        [TestCase]
        public void ConfigWithAnIncludeConditionLibGit2IgnoresIsReadWithGit()
        {
            IsolatedTestProcess.Run(() =>
            {
                using (RetryConfigTestRepository repo = new RetryConfigTestRepository(string.Empty))
                {
                    string includedPath = Path.Combine(repo.WorkingDirectory, "included.gitconfig");
                    File.WriteAllText(includedPath, "[gvfs]\n\tmax-retries = 12\n");
                    File.AppendAllText(
                        Path.Combine(repo.WorkingDirectory, ".git", "config"),
                        "[remote \"origin\"]\n\turl = https://example.com/repo\n" +
                        "[includeIf \"hasconfig:remote.*.url:https://example.com/**\"]\n\tpath = " + includedPath.Replace('\\', '/') + "\n");

                    using MockTracer tracer = new MockTracer();
                    RetryConfig.ConfigStringReader readWithLibGit2 = RetryConfig.CreateLibGit2Reader(tracer, repo.WorkingDirectory);
                    GitProcess git = new GitProcess(Settings.Default.PathToGit, repo.WorkingDirectory);
                    RetryConfig.ConfigStringReader readWithGit = (string name, out string value, out string error) =>
                        git.GetFromConfig(name).TryParseAsString(out value, out error);

                    readWithLibGit2("gvfs.max-retries", out string _, out string libGit2Error).ShouldBeFalse();
                    libGit2Error.ShouldContain("libgit2 does not evaluate like git: includeif.hasconfig:remote.*.url:https://example.com/**.path");

                    RetryConfig config = RetryConfig.LoadFromGitConfig(tracer, RetryConfig.WithGitFallback(tracer, readWithLibGit2, readWithGit));
                    config.MaxRetries.ShouldEqual(12);
                    tracer.RelatedWarningEvents.Count.ShouldEqual(0);
                }
            });
        }

        // Each layout makes libgit2 evaluate the include differently from Git.
        [TestCase("onbranch:main", false)]
        [TestCase("onbranch:main", true)]
        [TestCase("gitdir:<git dir without drive>", false)]
        [TestCase("gitdir/i:<git dir without drive>", false)]
        public void IncludeLayoutsLibGit2EvaluatesDifferentlyAreReadWithGit(string condition, bool headOnBranch)
        {
            IsolatedTestProcess.Run(() =>
            {
                using (RetryConfigTestRepository repo = new RetryConfigTestRepository(string.Empty))
                {
                    if (!headOnBranch)
                    {
                        File.WriteAllText(Path.Combine(repo.WorkingDirectory, ".git", "HEAD"), new string('1', 40) + "\n");
                    }

                    string gitDir = Path.Combine(repo.WorkingDirectory, ".git").Replace('\\', '/') + "/";
                    string includedPath = Path.Combine(repo.WorkingDirectory, "included.gitconfig");
                    File.WriteAllText(includedPath, "[gvfs]\n\tmax-retries = 13\n");
                    File.AppendAllText(
                        Path.Combine(repo.WorkingDirectory, ".git", "config"),
                        "[includeIf \"" + condition.Replace("<git dir without drive>", gitDir.Substring(2)) + "\"]\n\tpath = " +
                        includedPath.Replace('\\', '/') + "\n");

                    using MockTracer tracer = new MockTracer();
                    RetryConfig.ConfigStringReader readWithLibGit2 = RetryConfig.CreateLibGit2Reader(tracer, repo.WorkingDirectory);
                    GitProcess git = new GitProcess(Settings.Default.PathToGit, repo.WorkingDirectory);
                    RetryConfig.ConfigStringReader readWithGit = (string name, out string value, out string error) =>
                        git.GetFromConfig(name).TryParseAsString(out value, out error);

                    readWithLibGit2("gvfs.max-retries", out string _, out string libGit2Error).ShouldBeFalse();
                    libGit2Error.ShouldContain("libgit2 does not evaluate like git");

                    readWithGit("gvfs.max-retries", out string gitValue, out string gitError).ShouldBeTrue(gitError);
                    RetryConfig config = RetryConfig.LoadFromGitConfig(tracer, RetryConfig.WithGitFallback(tracer, readWithLibGit2, readWithGit));
                    config.MaxRetries.ShouldEqual(gitValue == null ? RetryConfig.DefaultMaxRetries : int.Parse(gitValue));
                    config.MaxRetries.ShouldEqual(headOnBranch && condition.StartsWith("onbranch:") ? 13 : RetryConfig.DefaultMaxRetries);
                    tracer.RelatedWarningEvents.Count.ShouldEqual(0);
                }
            });
        }

        private sealed class ThrowingFallbackTracer : MockTracer
        {
            public override void RelatedEvent([TracepointId] int tracepointId, EventLevel level, string name, EventMetadata metadata)
            {
                if (name == "RetryConfig_ReadWithGit")
                {
                    throw new InvalidOperationException("The fallback diagnostic sink failed.");
                }

                base.RelatedEvent(tracepointId, level, name, metadata);
            }
        }

        private sealed class ConfigEnlistment : Enlistment
        {
            public ConfigEnlistment(string root)
                : base(root, root, root, "https://example.com/repo", Settings.Default.PathToGit, false, authentication: null)
            {
                this.GitObjectsRoot = Path.Combine(root, ".git", "objects");
                this.LocalObjectsRoot = this.GitObjectsRoot;
                this.GitPackRoot = Path.Combine(this.GitObjectsRoot, "pack");
            }

            public override string GitObjectsRoot { get; protected set; }
            public override string LocalObjectsRoot { get; protected set; }
            public override string GitPackRoot { get; protected set; }

            public int GitProcessCreations { get; private set; }

            public override GitProcess CreateGitProcess(ITracer tracer)
            {
                ++this.GitProcessCreations;
                return base.CreateGitProcess(tracer);
            }
        }
    }
}
