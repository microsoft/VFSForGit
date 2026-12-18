using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    [NonParallelizable]
    public class GitConfigOptionsMonitorTests
    {
        [TestCase]
        public void RefreshPublishesACompletePolicyAndOnlyNotifiesForChanges()
        {
            using MockTracer tracer = new MockTracer();
            RetryConfig initial = new RetryConfig(1, TimeSpan.FromSeconds(2));
            RetryConfig candidate = initial;
            using MockGitConfigOptionsMonitor monitor = CreateMonitor(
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
            using MockGitConfigOptionsMonitor monitor = CreateMonitor(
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
            tracer.RelatedWarningEvents[0].ShouldContain("gvfs.timeout-seconds", "last accepted options");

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
            GitConfigReader configReader = TestGitConfigReader.LibGit2Only(tracer, repo.WorkingDirectory);
            RetryConfig.ConfigStringReader reader = configReader.TryGetString;
            string[] names =
            {
                GVFSConstants.GitConfig.MaxRetriesConfig,
                GVFSConstants.GitConfig.TimeoutSecondsConfig,
                GVFSConstants.GitConfig.ReadTimeoutSecondsConfig,
            };
            using MockGitConfigOptionsMonitor monitor = new MockGitConfigOptionsMonitor(
                tracer,
                RetryConfig.LoadFromGitConfig(tracer, reader),
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    // Read every key from one snapshot, as the options provider does, so that a poll
                    // cannot combine values from before and after the replacement.
                    value = null;
                    return configReader.TryRead(names, cancellation, out GitConfigSnapshot snapshot, out error) &&
                        RetryConfig.TryLoadFromGitConfig(snapshot.ReadString, out value, out error);
                },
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
        }

        [TestCase]
        public void ReadFailuresDoNotPublishAndAValidReadCanRecover()
        {
            using MockTracer tracer = new MockTracer();
            RetryConfig initial = new RetryConfig(2);
            bool fails = true;
            using MockGitConfigOptionsMonitor monitor = CreateMonitor(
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
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void DisposeCancelsAnActiveReadAndWaitsForTheWorker()
        {
            using MockTracer tracer = new MockTracer();
            using ManualResetEventSlim reading = new ManualResetEventSlim();
            using ManualResetEventSlim canceled = new ManualResetEventSlim();
            using ManualResetEventSlim finish = new ManualResetEventSlim();
            using ManualResetEventSlim disposed = new ManualResetEventSlim();
            using ManualResetEventSlim completed = new ManualResetEventSlim();
            using MockGitConfigOptionsMonitor monitor = new MockGitConfigOptionsMonitor(
                tracer,
                new RetryConfig(),
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = null;
                    error = null;
                    reading.Set();
                    cancellation.WaitHandle.WaitOne();
                    canceled.Set();
                    try
                    {
                        finish.Wait();
                        cancellation.ThrowIfCancellationRequested();
                        return false;
                    }
                    finally
                    {
                        completed.Set();
                    }
                },
                SameValues,
                TimeSpan.FromMilliseconds(20));

            reading.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            monitor.RequestStop();
            canceled.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            completed.IsSet.ShouldBeFalse();
            Task stopping = Task.Run(() =>
            {
                monitor.Dispose();
                disposed.Set();
            });
            try
            {
                canceled.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
                disposed.Wait(TimeSpan.FromMilliseconds(100)).ShouldBeFalse();
            }
            finally
            {
                finish.Set();
                stopping.GetAwaiter().GetResult();
            }

            completed.IsSet.ShouldBeTrue();
            tracer.RelatedWarningEvents.Count.ShouldEqual(0);
            tracer.RelatedErrorEvents.Count.ShouldEqual(0);
        }

        [TestCase("io")]
        [TestCase("native")]
        [TestCase("unexpected")]
        [TestCase("diagnostics")]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void PollingContainsReaderExceptionsAndRecovers(string kind)
        {
            using MockTracer tracer = kind == "diagnostics" ? new ThrowingTracer() : new MockTracer();
            using ManualResetEventSlim failed = new ManualResetEventSlim();
            using ManualResetEventSlim changed = new ManualResetEventSlim();
            int fail = 1;
            RetryConfig initial = new RetryConfig(1);
            using MockGitConfigOptionsMonitor monitor = new MockGitConfigOptionsMonitor(
                tracer,
                initial,
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = new RetryConfig(2);
                    error = null;
                    if (Volatile.Read(ref fail) != 0)
                    {
                        failed.Set();
                        throw kind switch
                        {
                            "io" => new IOException("The config file is unavailable."),
                            "native" => new GitConfigProcessException(new Win32Exception(2)),
                            _ => new InvalidOperationException("The reader failed."),
                        };
                    }

                    return true;
                },
                SameValues,
                TimeSpan.FromMilliseconds(20));
            using IDisposable subscription = monitor.OnChange((value, name) => changed.Set());

            failed.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            monitor.CurrentValue.ShouldBeSameAs(initial);
            Volatile.Write(ref fail, 0);
            changed.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            monitor.CurrentValue.MaxRetries.ShouldEqual(2);
            monitor.Dispose();
            tracer.RelatedErrorEvents.Count.ShouldEqual(0);
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void ObserverExceptionsDoNotStopPublicationOrOtherObservers()
        {
            using MockTracer tracer = new MockTracer();
            RetryConfig candidate = new RetryConfig(1);
            using MockGitConfigOptionsMonitor monitor = CreateMonitor(
                tracer, candidate,
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = candidate;
                    error = null;
                    return true;
                });
            using IDisposable throwing = monitor.OnChange((value, name) => throw new InvalidOperationException("Observer failed."));
            int notifications = 0;
            using IDisposable healthy = monitor.OnChange((value, name) => ++notifications);

            candidate = new RetryConfig(2);
            Assert.DoesNotThrow(() => monitor.Refresh());
            monitor.CurrentValue.ShouldBeSameAs(candidate);
            notifications.ShouldEqual(1);
            candidate = new RetryConfig(3);
            monitor.Refresh();
            notifications.ShouldEqual(2);
            monitor.LastFailure.ShouldContain("Observer");
            tracer.RelatedErrorEvents.Count.ShouldEqual(0);
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void DiagnosticExceptionsCannotEscapeEvenWhenTheFallbackSinkFails()
        {
            using ThrowingTracer tracer = new ThrowingTracer();
            RetryConfig candidate = new RetryConfig(1);
            using MockGitConfigOptionsMonitor monitor = CreateMonitor(
                tracer, candidate,
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = candidate;
                    error = null;
                    return true;
                });
            using ThrowingWriter writer = new ThrowingWriter();
            TextWriter original = Console.Error;
            try
            {
                Console.SetError(writer);
                candidate = new RetryConfig(2);
                Assert.DoesNotThrow(() => monitor.Refresh());
                monitor.CurrentValue.ShouldBeSameAs(candidate);
                monitor.LastFailure.ShouldContain("sinks are unavailable");
                Assert.DoesNotThrow(() => monitor.Dispose());
            }
            finally
            {
                Console.SetError(original);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void ExpiredReadsRetainThePolicyWhetherTheyThrowOrReturn(bool returns)
        {
            using MockTracer tracer = new MockTracer();
            RetryConfig initial = new RetryConfig(1);
            using MockGitConfigOptionsMonitor monitor = new MockGitConfigOptionsMonitor(
                tracer, initial,
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = new RetryConfig(2);
                    error = null;
                    cancellation.WaitHandle.WaitOne();
                    if (!returns)
                    {
                        cancellation.ThrowIfCancellationRequested();
                    }

                    return true;
                },
                SameValues, Timeout.InfiniteTimeSpan, TimeSpan.FromMilliseconds(25), TimeSpan.FromSeconds(2));

            monitor.Refresh();
            monitor.Refresh();
            monitor.CurrentValue.ShouldBeSameAs(initial);
            monitor.LastFailure.ShouldContain("ReadTimeout");
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
        }

        [TestCase]
        public void ReloadErrorTelemetryAndRetainedStateDoNotContainRawUnboundedValues()
        {
            using MockTracer tracer = new MockTracer();
            using MockGitConfigOptionsMonitor monitor = CreateMonitor(
                tracer, new RetryConfig(1),
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = null;
                    error = "SECRET" + new string('x', 100_000);
                    return false;
                });

            monitor.Refresh();
            monitor.Refresh();
            Assert.That(monitor.LastFailure.Length, Is.LessThanOrEqualTo(2100));
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            MockTracer.RecordedEvent[] events = tracer.SnapshotRelatedEvents();
            events.Length.ShouldEqual(1);
            tracer.RelatedEventKeywords[0].ShouldEqual(Keywords.Telemetry);
            events[0].Metadata.ContainsKey("Error").ShouldBeFalse();
            events[0].Metadata["FailureCategory"].ShouldEqual("Read");
            GVFSJsonOptions.Serialize(events[0].Metadata).Contains("SECRET").ShouldBeFalse();
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void DisposeDoesNotWaitForeverForANonCooperativeReader()
        {
            using MockTracer tracer = new MockTracer();
            using ManualResetEventSlim reading = new ManualResetEventSlim();
            using ManualResetEventSlim release = new ManualResetEventSlim();
            using ManualResetEventSlim completed = new ManualResetEventSlim();
            using MockGitConfigOptionsMonitor monitor = new MockGitConfigOptionsMonitor(
                tracer, new RetryConfig(1),
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    reading.Set();
                    release.Wait();
                    value = new RetryConfig(2);
                    error = null;
                    completed.Set();
                    return true;
                },
                SameValues, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(50));
            try
            {
                reading.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
                monitor.Dispose();
                completed.IsSet.ShouldBeFalse();
                monitor.LastFailure.ShouldContain("shutdown deadline");
            }
            finally
            {
                release.Set();
                completed.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
                monitor.Dispose();
            }

            monitor.CurrentValue.MaxRetries.ShouldEqual(1);
        }

        [TestCase]
        public void AnObserverCanDisposeTheMonitorOnTheWorkerThread()
        {
            using MockTracer tracer = new MockTracer();
            using ManualResetEventSlim changed = new ManualResetEventSlim();
            using ManualResetEventSlim allowRead = new ManualResetEventSlim();
            using MockGitConfigOptionsMonitor monitor = new MockGitConfigOptionsMonitor(
                tracer, new RetryConfig(1),
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    allowRead.Wait(cancellation);
                    value = new RetryConfig(2);
                    error = null;
                    return true;
                },
                SameValues, TimeSpan.FromMilliseconds(20));
            using IDisposable subscription = monitor.OnChange((value, name) =>
            {
                monitor.Dispose();
                changed.Set();
            });
            allowRead.Set();
            changed.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            monitor.Dispose();
            monitor.CurrentValue.MaxRetries.ShouldEqual(2);
            tracer.RelatedErrorEvents.Count.ShouldEqual(0);
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void CancellationCallbackFailuresDoNotEscapeShutdown()
        {
            using MockTracer tracer = new MockTracer();
            using ManualResetEventSlim reading = new ManualResetEventSlim();
            using MockGitConfigOptionsMonitor monitor = new MockGitConfigOptionsMonitor(
                tracer, new RetryConfig(1),
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = null;
                    error = null;
                    using CancellationTokenRegistration registration =
                        cancellation.Register(() => throw new IOException("Cancellation callback failed."));
                    reading.Set();
                    cancellation.WaitHandle.WaitOne();
                    cancellation.ThrowIfCancellationRequested();
                    return false;
                },
                SameValues, TimeSpan.FromMilliseconds(20));

            reading.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            Assert.DoesNotThrow(() => monitor.Dispose());
            monitor.CurrentValue.MaxRetries.ShouldEqual(1);
            monitor.LastFailure.ShouldContain("Shutdown");
            tracer.RelatedErrorEvents.Count.ShouldEqual(0);
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void DeadlineCallbackFailuresDoNotEscapeTheTimerOrStopRecovery()
        {
            using MockTracer tracer = new MockTracer();
            using ManualResetEventSlim timedOut = new ManualResetEventSlim();
            using ManualResetEventSlim changed = new ManualResetEventSlim();
            using ManualResetEventSlim callbackStarted = new ManualResetEventSlim();
            int fail = 1;
            RetryConfig initial = new RetryConfig(1);
            tracer.RelatedEventCallback = (name, metadata) =>
            {
                if (name == "GitConfigOptionsFailure" && (string)metadata["FailureCategory"] == "ReadTimeout")
                {
                    timedOut.Set();
                }
            };
            using MockGitConfigOptionsMonitor monitor = new MockGitConfigOptionsMonitor(
                tracer, initial,
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = new RetryConfig(2);
                    error = null;
                    if (Volatile.Read(ref fail) != 0)
                    {
                        using CancellationTokenRegistration registration =
                            cancellation.Register(() =>
                            {
                                callbackStarted.Set();
                                throw new IOException("Deadline callback failed.");
                            });
                        cancellation.WaitHandle.WaitOne();
                        callbackStarted.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
                        cancellation.ThrowIfCancellationRequested();
                    }

                    return true;
                },
                SameValues, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(25), TimeSpan.FromSeconds(2));
            using IDisposable subscription = monitor.OnChange((value, name) => changed.Set());

            timedOut.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            monitor.CurrentValue.ShouldBeSameAs(initial);
            Volatile.Write(ref fail, 0);
            changed.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            monitor.CurrentValue.MaxRetries.ShouldEqual(2);
            monitor.Dispose();
            Array.Exists(tracer.SnapshotRelatedEvents(),
                item => item.Metadata.TryGetValue("FailureCategory", out object category) &&
                    (string)category == "DeadlineCancellation").ShouldBeTrue();
            tracer.RelatedErrorEvents.Count.ShouldEqual(0);
        }

        private sealed class ThrowingTracer : MockTracer
        {
            public override void RelatedEvent([TracepointId] int tracepointId, EventLevel level, string name, EventMetadata metadata)
            {
                throw new InvalidOperationException("The diagnostic sink is unavailable.");
            }

            public override void RelatedEvent([TracepointId] int tracepointId, EventLevel level, string name, EventMetadata metadata, Keywords keywords)
            {
                throw new InvalidOperationException("The diagnostic sink is unavailable.");
            }
        }

        private sealed class ThrowingWriter : TextWriter
        {
            public override Encoding Encoding => Encoding.UTF8;

            public override void WriteLine(string value)
            {
                throw new IOException("The diagnostic sink is unavailable.");
            }
        }

        private static MockGitConfigOptionsMonitor CreateMonitor(
            MockTracer tracer,
            RetryConfig initial,
            MockGitConfigOptionsMonitor.TryReadOptions read)
        {
            return new MockGitConfigOptionsMonitor(tracer, initial, read, SameValues, Timeout.InfiniteTimeSpan);
        }

        private static bool SameValues(RetryConfig left, RetryConfig right)
        {
            return left.MaxRetries == right.MaxRetries && left.Timeout == right.Timeout && left.ReadTimeout == right.ReadTimeout;
        }
    }
}
