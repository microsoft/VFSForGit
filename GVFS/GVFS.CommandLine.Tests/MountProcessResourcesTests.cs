using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GVFS.Common.Tracing;
using GVFS.Mount;
using NUnit.Framework;

namespace GVFS.CommandLine.Tests
{
    [TestFixture]
    public class MountProcessResourcesTests
    {
        [Test]
        [Category("ExceptionExpected")]
        public void AnUnexpectedMountExceptionKeepsItsFailureCleanup()
        {
            List<string> released = new List<string>();
            IOException failure = new IOException("Synthetic startup failure");
            using (MountProcessResources resources = CreateResources(released))
            {
                Assert.That(resources.TryBeginOperation(out MountProcessResources.Operation owner), Is.True);
                using (owner)
                {
                    Assert.That(
                        Assert.Throws<IOException>(() => resources.RunWithFailureCleanup(
                            () => throw failure,
                            () => released.Add("teardown"))),
                        Is.SameAs(failure));
                    Assert.That(resources.WaitForTeardown(TimeSpan.FromSeconds(5)), Is.True);
                    Assert.That(released, Is.EqualTo(new[] { "teardown", "pipe", "lock" }));
                }
            }
        }

        [Test]
        public void FailureReleasesTheMountPipeBeforeTheLock()
        {
            List<string> released = new List<string>();
            using (MountProcessResources resources = CreateResources(released))
            {
                Assert.That(resources.TryBeginOperation(out MountProcessResources.Operation owner), Is.True);
                using (owner)
                {
                    resources.RequestTeardown();
                    Assert.That(resources.WaitForTeardown(TimeSpan.FromSeconds(5)), Is.True);
                    Assert.That(released, Is.EqualTo(new[] { "pipe", "lock" }));
                    Assert.That(resources.TryBeginOperation(out _), Is.False);
                    Assert.That(owner.TryResume(), Is.False);
                }

                Assert.That(released.Count, Is.EqualTo(2));
            }
        }

        [Test]
        public void FailureRetainsResourcesUntilOtherStartupOrRequestWorkFinishes()
        {
            List<string> released = new List<string>();
            using (MountProcessResources resources = CreateResources(released))
            {
                Assert.That(resources.TryBeginOperation(out MountProcessResources.Operation owner), Is.True);
                using (owner)
                using (MountProcessResources.Operation other = Task.Run(() =>
                {
                    Assert.That(resources.TryBeginOperation(out MountProcessResources.Operation operation), Is.True);
                    return operation;
                }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult())
                {
                    resources.RequestTeardown(() => released.Add("teardown"));
                    Assert.That(released, Is.Empty);
                    Assert.That(resources.TryBeginOperation(out _), Is.False);
                    other.Dispose();
                    Assert.That(resources.WaitForTeardown(TimeSpan.FromSeconds(5)), Is.True);
                    Assert.That(released, Is.EqualTo(new[] { "teardown", "pipe", "lock" }));
                }
            }
        }

        [Test]
        public async Task PausedCoordinatorDoesNotRetainResourcesDuringAWorkerFailure()
        {
            List<string> released = new List<string>();
            using (MountProcessResources resources = CreateResources(released))
            {
                Assert.That(resources.TryBeginOperation(out MountProcessResources.Operation coordinator), Is.True);
                using (coordinator)
                {
                    coordinator.Pause();
                    await Task.Run(() =>
                    {
                        Assert.That(resources.TryBeginOperation(out MountProcessResources.Operation owner), Is.True);
                        using (owner)
                        {
                            resources.RequestTeardown();
                        }
                    });
                    Assert.That(resources.WaitForTeardown(TimeSpan.FromSeconds(5)), Is.True);
                    Assert.That(released, Is.EqualTo(new[] { "pipe", "lock" }));
                    Assert.That(coordinator.TryResume(), Is.False);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("ExceptionExpected")]
        public void FailedTeardownRetainsTheMountLockAndReportsTheFailure(bool failDuringTeardown)
        {
            List<string> released = new List<string>();
            bool failClose = true;
            using (JsonTracer tracer = new JsonTracer(11206, "test", "resources", disableTelemetry: true))
            using (DiagnosticListener diagnostics = new DiagnosticListener())
            using (MountProcessResources resources = new MountProcessResources(tracer))
            {
                tracer.AddEventListener(diagnostics);
                resources.SetMountLock(new CallbackDisposable(() => released.Add("lock")));
                Action failure = () =>
                {
                    if (failClose)
                    {
                        failClose = false;
                        throw new IOException("Synthetic pipe close failure");
                    }
                };

                if (failDuringTeardown)
                {
                    resources.SetMountPipe(new CallbackDisposable(() => released.Add("pipe")));
                    resources.RequestTeardown(failure);
                }
                else
                {
                    resources.SetMountPipe(new CallbackDisposable(() =>
                    {
                        failure();
                        released.Add("pipe");
                    }));
                    resources.RequestTeardown();
                }

                Assert.That(resources.WaitForTeardown(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(released, Is.Empty);
                Assert.That(diagnostics.Messages.Count, Is.EqualTo(1));
                Assert.That(diagnostics.Messages[0].Payload, Does.Contain("Synthetic pipe close failure"));
            }
        }

        [Test]
        public void AResourceCreatedDuringFailureClosesBeforeTheMountLock()
        {
            List<string> released = new List<string>();
            using (MountProcessResources resources = new MountProcessResources(NullTracer.Instance))
            {
                resources.SetMountLock(new CallbackDisposable(() => released.Add("lock")));
                MountProcessResources.Operation other = Task.Run(() =>
                {
                    Assert.That(resources.TryBeginOperation(out MountProcessResources.Operation operation), Is.True);
                    return operation;
                }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                using (other)
                {
                    resources.RequestTeardown();
                    resources.SetMountPipe(new CallbackDisposable(() => released.Add("late pipe")));
                    Assert.That(released, Is.Empty);
                    other.Dispose();
                    Assert.That(resources.WaitForTeardown(TimeSpan.FromSeconds(5)), Is.True);
                    Assert.That(released, Is.EqualTo(new[] { "late pipe", "lock" }));
                }
            }
        }

        [Test]
        public void ASecondFatalWorkerDoesNotRetainItsLeaseWhileParked()
        {
            List<string> released = new List<string>();
            using (MountProcessResources resources = CreateResources(released))
            using (ManualResetEventSlim entered = new ManualResetEventSlim())
            using (ManualResetEventSlim failAgain = new ManualResetEventSlim())
            using (ManualResetEventSlim parked = new ManualResetEventSlim())
            using (ManualResetEventSlim finish = new ManualResetEventSlim())
            {
                Assert.That(resources.TryBeginOperation(out MountProcessResources.Operation owner), Is.True);
                using (owner)
                {
                    Task other = Task.Run(() =>
                    {
                        Assert.That(resources.TryBeginOperation(out MountProcessResources.Operation operation), Is.True);
                        using (operation)
                        {
                            entered.Set();
                            Assert.That(failAgain.Wait(TimeSpan.FromSeconds(5)), Is.True);
                            resources.EndCurrentThreadOperations();
                            parked.Set();
                            Assert.That(finish.Wait(TimeSpan.FromSeconds(5)), Is.True);
                        }
                    });
                    try
                    {
                        Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                        resources.RequestTeardown();
                        Assert.That(released, Is.Empty);
                        failAgain.Set();
                        Assert.That(parked.Wait(TimeSpan.FromSeconds(5)), Is.True);
                        Assert.That(resources.WaitForTeardown(TimeSpan.FromSeconds(5)), Is.True);
                        Assert.That(released, Is.EqualTo(new[] { "pipe", "lock" }));
                    }
                    finally
                    {
                        failAgain.Set();
                        finish.Set();
                        other.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    }
                }
            }
        }

        private static MountProcessResources CreateResources(List<string> released)
        {
            MountProcessResources resources = new MountProcessResources(NullTracer.Instance);
            resources.SetMountLock(new CallbackDisposable(() => released.Add("lock")));
            resources.SetMountPipe(new CallbackDisposable(() => released.Add("pipe")));
            return resources;
        }

        private sealed class CallbackDisposable : IDisposable
        {
            private readonly Action callback;

            public CallbackDisposable(Action callback)
            {
                this.callback = callback;
            }

            public void Dispose()
            {
                this.callback();
            }
        }

        private sealed class DiagnosticListener : EventListener
        {
            public DiagnosticListener()
                : base(EventLevel.Warning, Keywords.Any, eventSink: null)
            {
            }

            public List<TraceEventMessage> Messages { get; } = new List<TraceEventMessage>();

            protected override void RecordMessageInternal(TraceEventMessage message)
            {
                this.Messages.Add(message);
            }
        }
    }
}
