using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Mount;
using GVFS.PlatformLoader;
using NUnit.Framework;

namespace GVFS.CommandLine.Tests
{
    [TestFixture]
    public class MountPipeShutdownTests
    {
        internal const string MidReplyProbeArgument = "--mid-reply-shutdown-probe";
        private const string ServerReady = "ServerReady";
        private const string ReplyStarted = "ReplyStarted";

        [OneTimeSetUp]
        public void SetUp()
        {
            if (GVFSPlatform.Instance == null)
            {
                GVFSPlatformLoader.Initialize();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DisposalDuringAnUnreadReplyPreservesTheFailureExitCode(bool teardownDuringExit)
        {
            string mountPipeName = "gvfs-mid-reply-" + Guid.NewGuid().ToString("N");
            string telemetryPipeName = "gvfs-mid-reply-telemetry-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            using (NamedPipeServerStream telemetry = new NamedPipeServerStream(
                telemetryPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096))
            using (NamedPipeClientStream client = new NamedPipeClientStream(".", mountPipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                Task collectorConnected = telemetry.WaitForConnectionAsync(deadline.Token);
                ProcessStartInfo startInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "GVFS.CommandLine.Tests.exe"))
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                };
                startInfo.ArgumentList.Add(MidReplyProbeArgument);
                startInfo.ArgumentList.Add(mountPipeName);
                startInfo.ArgumentList.Add(telemetryPipeName);
                startInfo.ArgumentList.Add(teardownDuringExit.ToString());
                using (Process child = Process.Start(startInfo))
                {
                    try
                    {
                        Assert.That(await child.StandardOutput.ReadLineAsync(deadline.Token), Is.EqualTo(ServerReady));
                        await collectorConnected;
                        await client.ConnectAsync(deadline.Token);
                        await client.WriteAsync(Encoding.UTF8.GetBytes("reply\u0003"), deadline.Token);
                        Assert.That(await child.StandardOutput.ReadLineAsync(deadline.Token), Is.EqualTo(ReplyStarted));

                        // One byte proves that the large reply write started. Leave
                        // its remaining data unread when the child closes the server.
                        Assert.That(await client.ReadAsync(new byte[1], deadline.Token), Is.EqualTo(1));
                        await child.StandardInput.WriteLineAsync("exit");
                        string diagnostics = await child.StandardOutput.ReadToEndAsync(deadline.Token);
                        await child.WaitForExitAsync(deadline.Token);
                        Assert.That(child.ExitCode, Is.EqualTo(9), diagnostics);
                        Assert.That(diagnostics, Does.Not.Contain("Unhandled exception in connection handler"));
                    }
                    finally
                    {
                        if (!child.HasExited)
                        {
                            child.Kill(entireProcessTree: true);
                        }

                        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        internal static int RunMidReplyProbe(string mountPipeName, string telemetryPipeName, bool teardownDuringExit)
        {
            if (GVFSPlatform.Instance == null)
            {
                GVFSPlatformLoader.Initialize();
            }

            (JsonTracer tracer, MountProcessResources resources) = InProcessMountVerb.CreateTracer("synthetic-enlistment", "synthetic-mount", disableTelemetry: true);
            tracer.AddEventListener(new TelemetryDaemonEventListener("test", "synthetic-enlistment", "synthetic-mount", telemetryPipeName, tracer));
            tracer.AddDiagnosticConsoleEventListener(EventLevel.Error, Keywords.Any);
            tracer.RelatedEvent(11207, EventLevel.Informational, "Backlog",
                new EventMetadata { { "Data", new string('x', 1024 * 1024) } }, Keywords.Telemetry);
            NamedPipeServer server = NamedPipeServer.StartNewServer(mountPipeName, tracer, (requestTracer, request, connection) =>
            {
                Console.WriteLine(ReplyStarted);
                connection.TrySendResponse(new string('x', 1024 * 1024));
            });
            resources.SetMountPipe(server);
            Console.WriteLine(ServerReady);
            if (Console.ReadLine() != "exit")
            {
                return 1;
            }

            if (teardownDuringExit)
            {
                resources.RequestTeardown();
            }
            else
            {
                server.Dispose();
            }

            Environment.Exit((int)ReturnCode.AuthenticationError);
            return (int)ReturnCode.AuthenticationError;
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DisposalClosesActiveConnectionsAndAllowsANewServer(bool disposeFromHandler)
        {
            string pipeName = "gvfs-mount-shutdown-" + Guid.NewGuid().ToString("N");
            TaskCompletionSource<bool> received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                NamedPipeServer server = null;
                server = NamedPipeServer.StartNewServer(pipeName, NullTracer.Instance, (tracer, request, connection) =>
                {
                    if (disposeFromHandler)
                    {
                        server.Dispose();
                    }

                    received.TrySetResult(true);
                });
                using (server)
                using (NamedPipeClientStream client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    await client.ConnectAsync(deadline.Token);
                    await client.WriteAsync(Encoding.UTF8.GetBytes("request\u0003"), deadline.Token);
                    await received.Task.WaitAsync(deadline.Token);
                    server.Dispose();
                    int count = await client.ReadAsync(new byte[1], deadline.Token);
                    Assert.That(count, Is.Zero);

                    using (NamedPipeClientStream stopped = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                    {
                        Assert.ThrowsAsync<TimeoutException>(() => stopped.ConnectAsync(100, deadline.Token));
                    }

                    TaskCompletionSource<bool> replaced = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (NamedPipeServer replacement = NamedPipeServer.StartNewServer(pipeName, NullTracer.Instance, (tracer, request, connection) => replaced.TrySetResult(true)))
                    using (NamedPipeClientStream next = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                    {
                        await next.ConnectAsync(deadline.Token);
                        await next.WriteAsync(Encoding.UTF8.GetBytes("replacement\u0003"), deadline.Token);
                        await replaced.Task.WaitAsync(deadline.Token);
                    }
                }
            }
        }
    }
}
