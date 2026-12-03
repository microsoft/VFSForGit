using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GitConfigOptionsMonitorTests
    {
        [TestCase]
        public void RefreshPublishesACompletePolicyAndOnlyNotifiesForChanges()
        {
            using MockTracer tracer = new MockTracer();
            RetryConfig initial = new RetryConfig(1, TimeSpan.FromSeconds(2));
            RetryConfig candidate = initial;
            using GitConfigOptionsMonitor<RetryConfig> monitor = CreateMonitor(
                tracer,
                initial,
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = candidate;
                    error = null;
                    return true;
                });
            List<RetryConfig> changes = new List<RetryConfig>();
            using (monitor.OnChange((value, name) => changes.Add(value)))
            {
                candidate = new RetryConfig(1, TimeSpan.FromSeconds(2));
                monitor.Refresh();
                changes.Count.ShouldEqual(0);

                candidate = new RetryConfig(3, TimeSpan.FromSeconds(4)) { ReadTimeout = TimeSpan.FromSeconds(5) };
                monitor.Refresh();
                changes.Count.ShouldEqual(1);
                changes[0].ShouldBeSameAs(candidate);
                monitor.CurrentValue.ShouldBeSameAs(candidate);
                monitor.CurrentValue.MaxAttempts.ShouldEqual(4);
                monitor.CurrentValue.Timeout.ShouldEqual(TimeSpan.FromSeconds(4));
                monitor.CurrentValue.ReadTimeout.ShouldEqual(TimeSpan.FromSeconds(5));
                initial.MaxRetries.ShouldEqual(1);
                initial.Timeout.ShouldEqual(TimeSpan.FromSeconds(2));
            }

            candidate = new RetryConfig(6);
            monitor.Refresh();
            changes.Count.ShouldEqual(1);
            monitor.CurrentValue.ShouldBeSameAs(candidate);
        }

        [TestCase]
        public void InvalidReloadRetainsTheLastPolicyAndReportsAnErrorOnceUntilRecovery()
        {
            using MockTracer tracer = new MockTracer();
            Dictionary<string, string> values = new Dictionary<string, string>
            {
                { GVFSConstants.GitConfig.MaxRetriesConfig, "2" },
                { GVFSConstants.GitConfig.TimeoutSecondsConfig, "3" },
                { GVFSConstants.GitConfig.ReadTimeoutSecondsConfig, "4" },
            };
            RetryConfig.ConfigStringReader readConfig = (string name, out string value, out string error) =>
            {
                values.TryGetValue(name, out value);
                error = null;
                return true;
            };
            RetryConfig.TryLoadFromGitConfig(readConfig, out RetryConfig initial, out _).ShouldBeTrue();
            using GitConfigOptionsMonitor<RetryConfig> monitor = CreateMonitor(
                tracer,
                initial,
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                    RetryConfig.TryLoadFromGitConfig(readConfig, out value, out error));

            values[GVFSConstants.GitConfig.MaxRetriesConfig] = "9";
            values[GVFSConstants.GitConfig.TimeoutSecondsConfig] = "invalid";
            monitor.Refresh();
            monitor.Refresh();
            monitor.CurrentValue.ShouldBeSameAs(initial);
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            tracer.RelatedWarningEvents[0].ShouldContain("gvfs.timeout-seconds", "last valid values");

            values[GVFSConstants.GitConfig.TimeoutSecondsConfig] = "5";
            values[GVFSConstants.GitConfig.ReadTimeoutSecondsConfig] = "0";
            monitor.Refresh();
            monitor.CurrentValue.MaxRetries.ShouldEqual(9);
            monitor.CurrentValue.Timeout.ShouldEqual(TimeSpan.FromSeconds(5));
            monitor.CurrentValue.ReadTimeout.ShouldEqual(Timeout.InfiniteTimeSpan);

            values[GVFSConstants.GitConfig.TimeoutSecondsConfig] = "invalid";
            monitor.Refresh();
            tracer.RelatedWarningEvents.Count.ShouldEqual(2);
            values.Clear();
            monitor.Refresh();
            monitor.CurrentValue.MaxRetries.ShouldEqual(RetryConfig.DefaultMaxRetries);
            monitor.CurrentValue.Timeout.ShouldEqual(TimeSpan.FromSeconds(RetryConfig.DefaultTimeoutSeconds));
            monitor.CurrentValue.ReadTimeout.ShouldEqual(TimeSpan.FromSeconds(RetryConfig.DefaultReadTimeoutSeconds));
        }

        [TestCase]
        public void PollingObservesAtomicConfigReplacementWithoutReopeningTheMonitor()
        {
            using RetryConfigTestRepository repo = new RetryConfigTestRepository("[gvfs]\n\tmax-retries = 1\n");
            using MockTracer tracer = new MockTracer();
            RetryConfig.ConfigStringReader reader = RetryConfig.CreateLibGit2Reader(tracer, repo.WorkingDirectory);
            using GitConfigOptionsMonitor<RetryConfig> monitor = new GitConfigOptionsMonitor<RetryConfig>(
                tracer,
                RetryConfig.LoadFromGitConfig(tracer, reader),
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                    RetryConfig.TryLoadFromGitConfig(reader, out value, out error),
                SameValues,
                TimeSpan.FromMilliseconds(20));
            using ManualResetEventSlim changed = new ManualResetEventSlim();
            using IDisposable subscription = monitor.OnChange((value, name) => changed.Set());

            string path = Path.Combine(repo.WorkingDirectory, ".git", "config");
            File.WriteAllText(path + ".replacement", "[gvfs]\n\tmax-retries = 4\n\ttimeout-seconds = 7\n\tread-timeout-seconds = 8\n");
            File.Move(path + ".replacement", path, overwrite: true);

            changed.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue("The background refresh did not observe the changed config.");
            monitor.CurrentValue.MaxRetries.ShouldEqual(4);
            monitor.CurrentValue.Timeout.ShouldEqual(TimeSpan.FromSeconds(7));
            monitor.CurrentValue.ReadTimeout.ShouldEqual(TimeSpan.FromSeconds(8));
            tracer.RelatedWarningEvents.Count.ShouldEqual(0);
        }

        [TestCase]
        public void ReadFailuresDoNotPublishAndAValidReadCanRecover()
        {
            using MockTracer tracer = new MockTracer();
            RetryConfig initial = new RetryConfig(2);
            bool fails = true;
            using GitConfigOptionsMonitor<RetryConfig> monitor = CreateMonitor(
                tracer,
                initial,
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = new RetryConfig(4);
                    error = "The config file is unreadable.";
                    return !fails;
                });

            monitor.Refresh();
            monitor.CurrentValue.ShouldBeSameAs(initial);
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            fails = false;
            monitor.Refresh();
            monitor.CurrentValue.MaxRetries.ShouldEqual(4);
        }

        [TestCase]
        public void DisposeCancelsAnActiveReadAndWaitsForTheWorker()
        {
            using MockTracer tracer = new MockTracer();
            using ManualResetEventSlim reading = new ManualResetEventSlim();
            using ManualResetEventSlim canceled = new ManualResetEventSlim();
            using GitConfigOptionsMonitor<RetryConfig> monitor = new GitConfigOptionsMonitor<RetryConfig>(
                tracer,
                new RetryConfig(),
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = null;
                    error = null;
                    reading.Set();
                    cancellation.WaitHandle.WaitOne();
                    canceled.Set();
                    cancellation.ThrowIfCancellationRequested();
                    return false;
                },
                SameValues,
                TimeSpan.FromMilliseconds(20));

            reading.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            monitor.Dispose();
            canceled.IsSet.ShouldBeTrue();
            tracer.RelatedWarningEvents.Count.ShouldEqual(0);
            tracer.RelatedErrorEvents.Count.ShouldEqual(0);
        }

        private static GitConfigOptionsMonitor<RetryConfig> CreateMonitor(
            MockTracer tracer,
            RetryConfig initial,
            GitConfigOptionsMonitor<RetryConfig>.TryReadOptions read)
        {
            return new GitConfigOptionsMonitor<RetryConfig>(tracer, initial, read, SameValues, Timeout.InfiniteTimeSpan);
        }

        private static bool SameValues(RetryConfig left, RetryConfig right)
        {
            return left.MaxRetries == right.MaxRetries && left.Timeout == right.Timeout && left.ReadTimeout == right.ReadTimeout;
        }
    }
}
