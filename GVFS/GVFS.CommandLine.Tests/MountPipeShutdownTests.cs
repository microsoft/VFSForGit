using System;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.PlatformLoader;
using NUnit.Framework;

namespace GVFS.CommandLine.Tests
{
    [TestFixture]
    public class MountPipeShutdownTests
    {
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
