using GVFS.Common;
using GVFS.Common.NamedPipes;
using NUnit.Framework;
using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Principal;
using GVFS.Platform.Windows;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    [TestFixture]
    public class PathInspectionClientTests
    {
        [TestCase(TokenImpersonationLevel.Identification, true)]
        [TestCase(TokenImpersonationLevel.Anonymous, false)]
        public async Task InspectionRequiresAnIdentifiedCurrentUser(TokenImpersonationLevel level, bool expected)
        {
            string pipeName = "gvfs-inspect-identity-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource timeout = new CancellationTokenSource(10000))
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            using (NamedPipeClientStream client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, level))
            {
                Task connected = client.ConnectAsync(timeout.Token);
                await server.WaitForConnectionAsync(timeout.Token);
                await connected;
                Assert.That(new WindowsPlatform().IsPipeServerCurrentUser(client, out string serverError), Is.True, serverError);
                bool allowed = new WindowsPlatform().IsPipeClientCurrentUser(server, out string error);
                Assert.That(allowed, Is.EqualTo(expected), error);
                if (!expected) { Assert.That(error, Is.Not.Empty); }
            }
        }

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

        [TestCase("Mounting")]
        [TestCase("Unmounting")]
        public async Task NonReadyMountDoesNotReceiveAnInspection(string state)
        {
            string pipeName = "gvfs-inspect-test-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource timeout = new CancellationTokenSource(10000))
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                Task serve = Task.Run(async () =>
                {
                    await server.WaitForConnectionAsync(timeout.Token);
                    await ReadAsync(server, timeout.Token);
                    await WriteAsync(server, "{\"MountStatus\":\"" + state + "\",\"SupportsPathInspection\":true}", timeout.Token);
                    Assert.That(await server.ReadAsync(new byte[1], timeout.Token), Is.EqualTo(0));
                });
                Assert.That((await PathInspectionClient.QueryAsync(pipeName, "file.txt")).Status, Is.EqualTo("Busy"));
                await serve;
            }
        }

        [TestCase("not-json")]
        [TestCase("null")]
        public async Task InvalidStatusResponseDoesNotLookLikeAnEmptySnapshot(string response)
        {
            string pipeName = "gvfs-inspect-test-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource timeout = new CancellationTokenSource(10000))
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                Task serve = Task.Run(async () =>
                {
                    await server.WaitForConnectionAsync(timeout.Token);
                    await ReadAsync(server, timeout.Token);
                    await WriteAsync(server, response, timeout.Token);
                });
                MountPathInspection result = await PathInspectionClient.QueryAsync(pipeName, "file.txt");
                Assert.That(result.Status, Is.EqualTo("Unavailable"));
                Assert.That(result.Error, Is.Not.Empty);
                await serve;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ConnectedSilentMountTimesOutWithinTheRequestBudget(bool afterNegotiation)
        {
            string pipeName = "gvfs-inspect-test-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource timeout = new CancellationTokenSource(10000))
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                Task serve = Task.Run(async () =>
                {
                    await server.WaitForConnectionAsync(timeout.Token);
                    await ReadAsync(server, timeout.Token);
                    if (afterNegotiation)
                    {
                        await WriteAsync(server, "{\"MountStatus\":\"Ready\",\"SupportsPathInspection\":true}", timeout.Token);
                        await ReadAsync(server, timeout.Token);
                    }

                    Assert.That(await server.ReadAsync(new byte[1], timeout.Token), Is.EqualTo(0));
                });
                System.Diagnostics.Stopwatch timer = System.Diagnostics.Stopwatch.StartNew();
                MountPathInspection result = await PathInspectionClient.QueryAsync(pipeName, "file.txt");
                Assert.That(result.Status, Is.EqualTo("TimedOut"));
                Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(8)));
                await serve;
            }
        }

        [TestCase("WrongHeader")]
        [TestCase("WrongVersion")]
        [TestCase("NullProjection")]
        [TestCase("NullEntry")]
        [TestCase("NoBody")]
        [TestCase("MissingEntries")]
        [TestCase("AncestorFile")]
        [TestCase("FolderSuffix")]
        [TestCase("FolderDoubleSlash")]
        [TestCase("Oversized")]
        [TestCase("EarlyClose")]
        public async Task InvalidInspectionFramesRemainAnUnavailableSource(string scenario)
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
                    await ReadAsync(server, timeout.Token);
                    if (scenario == "EarlyClose")
                    {
                        server.Disconnect();
                        return;
                    }

                    MountPathInspection response = new MountPathInspection { Path = "folder/file.txt", Status = "Complete" };
                    if (scenario == "WrongVersion") { response.SchemaVersion = 2; }
                    if (scenario == "NullProjection") { response.Projection = null; }
                    if (scenario == "NullEntry") { response.Projection.Entries.Add(null); }
                    if (scenario == "AncestorFile")
                    {
                        response.ModifiedPaths.Status = "Complete";
                        response.ModifiedPaths.Entries.Add(new InspectionEntry { Path = "folder", Kind = "File" });
                    }
                    if (scenario == "FolderSuffix" || scenario == "FolderDoubleSlash")
                    {
                        response.ModifiedPaths.Status = "Complete";
                        response.ModifiedPaths.Entries.Add(new InspectionEntry
                        {
                            Path = scenario == "FolderSuffix" ? "folder" : "folder//",
                            Kind = "RecursiveFolder",
                        });
                    }
                    string message = scenario == "WrongHeader" ? "UnexpectedResponse"
                        : new NamedPipeMessages.Message("InspectPathResponse", GVFSJsonOptions.Serialize(response)).ToString();
                    if (scenario == "Oversized") { message = new string('x', 1024 * 1024 + 1); }
                    if (scenario == "NoBody") { message = "InspectPathResponse"; }
                    if (scenario == "MissingEntries")
                    {
                        message = new NamedPipeMessages.Message("InspectPathResponse",
                            "{\"SchemaVersion\":1,\"Path\":\"folder/file.txt\",\"Status\":\"Complete\",\"Projection\":{\"Status\":\"Complete\",\"Entries\":[]},\"ModifiedPaths\":{\"Status\":\"Complete\"}}").ToString();
                    }
                    try
                    {
                        await WriteAsync(server, message, timeout.Token);
                    }
                    catch (IOException) when (scenario == "Oversized")
                    {
                        // The client can close the pipe as soon as the frame exceeds its limit.
                    }
                });
                MountPathInspection result = await PathInspectionClient.QueryAsync(pipeName, "folder/file.txt");
                Assert.That(result.Status, Is.EqualTo("Unavailable"), scenario);
                Assert.That(result.Error, Is.Not.Empty);
                await serve;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MountFailureRetainsDetailsWithoutPuttingAStackInTheSummary(bool supportsInspection)
        {
            string pipeName = "gvfs-inspect-failed-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource timeout = new CancellationTokenSource(10000))
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                Task serve = Task.Run(async () =>
                {
                    await server.WaitForConnectionAsync(timeout.Token);
                    await ReadAsync(server, timeout.Token);
                    await WriteAsync(server, GVFSJsonOptions.Serialize(new NamedPipeMessages.GetStatus.Response
                    {
                        MountStatus = "MountFailed",
                        SupportsPathInspection = supportsInspection,
                        MountError = "Original cause\n   at Fake.Frame()",
                    }), timeout.Token);
                });
                MountPathInspection result = await PathInspectionClient.QueryAsync(pipeName, "file.txt");
                Assert.That(result.Status, Is.EqualTo("Failed"));
                Assert.That(result.Error, Is.EqualTo("Original cause"));
                Assert.That(result.DiagnosticDetails, Does.Contain("Fake.Frame"));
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
