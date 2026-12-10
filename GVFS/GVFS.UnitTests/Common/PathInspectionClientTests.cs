using GVFS.Common;
using GVFS.Common.NamedPipes;
using NUnit.Framework;
using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class PathInspectionClientTests
    {
        [TestCase]
        public async Task OldMountReceivesOnlyTheExistingStatusRequest()
        {
            string pipeName = "gvfs-inspect-test-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource timeout = new CancellationTokenSource(10000))
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                Task serve = Task.Run(async () =>
                {
                    await server.WaitForConnectionAsync(timeout.Token);
                    Assert.That(await ReadAsync(server, timeout.Token), Is.EqualTo("GetStatus"));
                    await WriteAsync(server, "{\"MountStatus\":\"Ready\"}", timeout.Token);
                    byte[] probe = new byte[1];
                    Assert.That(await server.ReadAsync(probe, timeout.Token), Is.EqualTo(0), "An old mount must not receive the new request.");
                });
                MountPathInspection result = await PathInspectionClient.QueryAsync(pipeName, "folder/file.txt");
                Assert.That(result.Status, Is.EqualTo("Unsupported"));
                await serve;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReadsACompatibleMountAndRejectsMismatchedPaths(bool mismatch)
        {
            string pipeName = "gvfs-inspect-test-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource timeout = new CancellationTokenSource(10000))
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                Task serve = Task.Run(async () =>
                {
                    await server.WaitForConnectionAsync(timeout.Token);
                    await ReadAsync(server, timeout.Token);
                    await WriteAsync(server, "{\"MountStatus\":\"Ready\",\"SupportsPathInspection\":true}", timeout.Token);
                    string request = await ReadAsync(server, timeout.Token);
                    Assert.That(request, Does.StartWith("InspectPath"));
                    string response = GVFSJsonOptions.Serialize(new MountPathInspection
                    {
                        Path = mismatch ? "different/file.txt" : "folder/file.txt",
                        Status = "Complete",
                        ProjectionGeneration = 42,
                    });
                    await WriteAsync(server, new NamedPipeMessages.Message("InspectPathResponse", response).ToString(), timeout.Token);
                });
                MountPathInspection result = await PathInspectionClient.QueryAsync(pipeName, "folder/file.txt");
                Assert.That(result.Status, Is.EqualTo(mismatch ? "Unavailable" : "Complete"));
                if (!mismatch)
                {
                    Assert.That(result.ProjectionGeneration, Is.EqualTo(42));
                }

                await serve;
            }
        }

        private static async Task<string> ReadAsync(Stream stream, CancellationToken token)
        {
            StringBuilder result = new StringBuilder();
            byte[] buffer = new byte[1];
            while (await stream.ReadAsync(buffer, token) != 0 && buffer[0] != 3)
            {
                result.Append((char)buffer[0]);
            }

            return result.ToString();
        }

        private static Task WriteAsync(Stream stream, string message, CancellationToken token)
        {
            return stream.WriteAsync(Encoding.UTF8.GetBytes(message + "\x03"), token).AsTask();
        }
    }
}
