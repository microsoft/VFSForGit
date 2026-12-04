using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GVFS.Common;
using GVFS.Common.Tracing;
using GVFS.CommandLine;
using GVFS.Mount;
using NUnit.Framework;

namespace GVFS.CommandLine.Tests
{
    [TestFixture]
    public class FatalMountTelemetryTests
    {
        internal const string ExitProbeArgument = "--fatal-telemetry-exit-probe";
        private const string QueuedSignal = "Queued";
        private const string FailureMessage = "Synthetic fatal startup error";

        [Test]
        public async Task FatalExitDeliversQueuedErrorWithoutTracerDisposal()
        {
            string pipeName = "gvfs-fatal-telemetry-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            using (NamedPipeServerStream server = CreateServer(pipeName))
            {
                Task connection = server.WaitForConnectionAsync(deadline.Token);
                using Process child = StartExitProbe(pipeName);
                try
                {
                    Assert.That(await child.StandardOutput.ReadLineAsync(deadline.Token), Is.EqualTo(QueuedSignal));
                    await connection;

                    // The child queues more than the pipe buffer before it exits.
                    // Start reads only after both events enter the delivery queue.
                    using (StreamReader reader = new StreamReader(server))
                    {
                        string telemetry = await reader.ReadToEndAsync(deadline.Token);
                        TelemetryDaemonEventListener.PipeMessage[] messages = telemetry
                            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            .Select(TelemetryDaemonEventListener.PipeMessage.FromJson)
                            .ToArray();
                        TelemetryDaemonEventListener.PipeMessage error = messages.SingleOrDefault(message => message.EventName == "Error");
                        Assert.That(error, Is.Not.Null, "The fatal error must reach the pipe before process exit.");
                        Assert.That(error.Payload.MountId, Is.EqualTo("synthetic-mount"));
                        Assert.That(error.Payload.Json, Does.Contain(FailureMessage));
                        TelemetryDaemonEventListener.PipeMessage summary = messages.Single(message => message.EventName == "TelemetrySummary");
                        using (JsonDocument payload = JsonDocument.Parse(summary.Payload.Json))
                        {
                            Assert.That(payload.RootElement.GetProperty("ObservedCount").GetInt64(), Is.EqualTo(2));
                        }
                    }

                    await child.WaitForExitAsync(deadline.Token);
                    Assert.That(child.ExitCode, Is.EqualTo(9));
                    string diagnostics = await child.StandardOutput.ReadToEndAsync(deadline.Token);
                    Assert.That(diagnostics, Does.Contain("MountLockReleased"));
                }
                finally
                {
                    await StopExitProbe(child);
                }
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task FatalExitRemainsBoundedWithoutResponsiveShutdown(bool blockedCollector, bool blockedTeardown)
        {
            string pipeName = "gvfs-fatal-telemetry-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            using (NamedPipeServerStream server = blockedCollector ? CreateServer(pipeName) : null)
            {
                Task connection = server?.WaitForConnectionAsync(deadline.Token);
                using Process child = StartExitProbe(pipeName, fillQueue: blockedCollector, blockTeardown: blockedTeardown);
                try
                {
                    Assert.That(await child.StandardOutput.ReadLineAsync(deadline.Token), Is.EqualTo(QueuedSignal));
                    if (connection != null)
                    {
                        await connection;
                    }

                    // Keep the connected server open without reads until the child exits.
                    ReturnCode observedCode = await Task.Run(() => MountVerb.WaitForMountFailureExit(child)).WaitAsync(deadline.Token);
                    Assert.That((int)observedCode, Is.EqualTo(9));
                    await child.WaitForExitAsync(deadline.Token);
                    Assert.That(child.ExitCode, Is.EqualTo(9));
                    string diagnostics = await child.StandardOutput.ReadToEndAsync(deadline.Token);
                    if (blockedCollector)
                    {
                        Assert.That(diagnostics, Does.Contain("Telemetry pipe flush timed out"));
                    }
                    else
                    {
                        Assert.That(diagnostics, Does.Not.Contain("Telemetry pipe flush timed out"));
                    }

                    if (blockedTeardown)
                    {
                        Assert.That(diagnostics, Does.Contain("Mount teardown timed out"));
                        Assert.That(diagnostics, Does.Not.Contain("MountLockReleased"));
                    }
                    else
                    {
                        Assert.That(diagnostics, Does.Not.Contain("Mount teardown timed out"));
                        Assert.That(diagnostics, Does.Contain("MountPipeClosed"));
                        Assert.That(diagnostics, Does.Contain("MountLockReleased"));
                        Assert.That(diagnostics.IndexOf("MountPipeClosed", StringComparison.Ordinal),
                            Is.LessThan(diagnostics.IndexOf("MountLockReleased", StringComparison.Ordinal)));
                        if (blockedCollector)
                        {
                            Assert.That(diagnostics.IndexOf("MountLockReleased", StringComparison.Ordinal),
                                Is.LessThan(diagnostics.IndexOf("Telemetry pipe flush timed out", StringComparison.Ordinal)));
                        }
                    }
                }
                finally
                {
                    await StopExitProbe(child);
                }
            }
        }

        internal static int RunExitProbe(string pipeName, bool fillQueue, bool blockTeardown)
        {
            (JsonTracer tracer, MountProcessResources resources) = InProcessMountVerb.CreateTracer("synthetic-enlistment", "synthetic-mount", disableTelemetry: true);
            tracer.AddEventListener(new TelemetryDaemonEventListener("test", "synthetic-enlistment", "synthetic-mount", pipeName, tracer));
            tracer.AddEventListener(new ProbeDiagnosticListener());
            resources.SetMountPipe(new ProbeMountResource("MountPipeClosed"));
            resources.SetMountLock(new ProbeMountResource("MountLockReleased"));
            tracer.RelatedEvent(11203,
                EventLevel.Informational,
                "Backlog",
                new EventMetadata { { "Data", new string('x', 1024 * 1024) } },
                Keywords.Telemetry);
            for (int i = 0; i < 2; ++i)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.SetTelemetryAggregation("SyntheticStartup", TelemetryFailureCategory.NetworkUnavailable, "Failed");
                tracer.RelatedError(11204, metadata, FailureMessage);
            }

            if (fillQueue)
            {
                for (int i = 0; i < 1000; ++i)
                {
                    tracer.RelatedEvent(11205, EventLevel.Informational, "Pending", null, Keywords.Telemetry);
                }
            }

            Console.WriteLine(QueuedSignal);
            resources.RequestTeardown(blockTeardown
                ? () =>
                {
                    using ManualResetEventSlim neverReleased = new ManualResetEventSlim();
                    neverReleased.Wait();
                }
                : null);

            Environment.Exit((int)ReturnCode.AuthenticationError);
            return (int)ReturnCode.AuthenticationError;
        }

        private static NamedPipeServerStream CreateServer(string pipeName)
        {
            return new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096);
        }

        private static Process StartExitProbe(string pipeName, bool fillQueue = false, bool blockTeardown = false)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "GVFS.CommandLine.Tests.exe"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
            };
            startInfo.ArgumentList.Add(ExitProbeArgument);
            startInfo.ArgumentList.Add(pipeName);
            startInfo.ArgumentList.Add(fillQueue.ToString());
            startInfo.ArgumentList.Add(blockTeardown.ToString());
            return Process.Start(startInfo);
        }

        private static async Task StopExitProbe(Process child)
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        private sealed class ProbeDiagnosticListener : EventListener
        {
            public ProbeDiagnosticListener()
                : base(EventLevel.Warning, Keywords.Any, eventSink: null)
            {
            }

            protected override void RecordMessageInternal(TraceEventMessage message)
            {
                if (message.EventName == "Warning")
                {
                    Console.WriteLine(message.Payload);
                }
            }

        }

        private sealed class ProbeMountResource : IDisposable
        {
            private readonly string signal;

            public ProbeMountResource(string signal)
            {
                this.signal = signal;
            }

            public void Dispose()
            {
                Console.WriteLine(this.signal);
            }
        }
    }
}
