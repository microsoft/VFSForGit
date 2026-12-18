using GVFS.CommandLine;
using GVFS.Common;
using GVFS.Common.Tracing;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    [TestFixture]
    public class PathInspectionTelemetryTests
    {
        [TestCase("Complete")]
        [TestCase("Unavailable")]
        public async Task RelativePathsAndObjectIdsReachTheCollectorForMountedAndUnmountedReports(string mountStatus)
        {
            string pipeName = "inspect-telemetry-result-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            using (StringWriter errors = new StringWriter())
            {
                Task<string> receive = ReadEvent(server, deadline.Token);
                PathInspection report = new PathInspection
                {
                    WorkingTree = @"C:\private-user\repo\src",
                    RelativePath = "folder/file.txt",
                    State = "Complete",
                    Mount = new MountPathInspection { Status = mountStatus },
                    Index = new IndexPathInspection { Status = "Complete" },
                    StartedUtc = DateTime.UtcNow.AddSeconds(-1),
                    CompletedUtc = DateTime.UtcNow,
                    CommandError = "private-error",
                };
                const string sha = "0123456789012345678901234567890123456789";
                report.Index.Entries.Add(new InspectionEntry { Path = report.RelativePath, Kind = "File", Sha = sha });
                new CollectingInspectVerb(pipeName).RecordTelemetry(report, 0, errors);
                string received = await receive;
                string[] lines = received.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.That(lines.Length, Is.EqualTo(1));
                Assert.That(lines[0].Length, Is.LessThan(8192));
                TelemetryDaemonEventListener.PipeMessage message = TelemetryDaemonEventListener.PipeMessage.FromJson(lines[0]);
                Assert.That(message.Payload.Json.Length, Is.LessThanOrEqualTo(3000));
                using (JsonDocument json = JsonDocument.Parse(message.Payload.Json))
                {
                    Assert.That(json.RootElement.GetProperty("Path").GetString(), Is.EqualTo("folder/file.txt"));
                    Assert.That(json.RootElement.GetProperty("MountStatus").GetString(), Is.EqualTo(mountStatus));
                    Assert.That(json.RootElement.GetProperty("ExitCode").GetInt32(), Is.EqualTo(0));
                    JsonElement index = json.RootElement.GetProperty("Records").EnumerateObject()
                        .Select(property => property.Value).Single(record => record.GetProperty("Source").GetString() == "Index");
                    Assert.That(index.GetProperty("Sha").GetString(), Is.EqualTo(sha));
                }

                Assert.That(received, Does.Not.Contain("private"));
                Assert.That(errors.ToString(), Is.Empty);
            }
        }

        [TestCase]
        public async Task DiscoveryFailureReachesTheCollectorWithoutChangingEvidenceOrExitCode()
        {
            string directory = Path.Combine(Path.GetTempPath(), "inspect-telemetry-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string pipeName = "inspect-telemetry-" + Guid.NewGuid().ToString("N");
                using (CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                using (StringWriter output = new StringWriter())
                using (StringWriter errors = new StringWriter())
                {
                    Task<string> receive = ReadEvent(server, deadline.Token);
                    CollectingInspectVerb verb = new CollectingInspectVerb(pipeName) { TargetPath = directory };
                    Assert.That(verb.Run(output, errors), Is.EqualTo(3));
                    using (JsonDocument evidence = JsonDocument.Parse(output.ToString()))
                    {
                        Assert.That(evidence.RootElement.GetProperty("State").GetString(), Is.EqualTo("Failed"));
                        Assert.That(evidence.RootElement.GetProperty("FileSystem").GetProperty("Entries").GetArrayLength(), Is.GreaterThan(0));
                    }

                    string received = await receive;
                    string[] lines = received.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    Assert.That(lines.Length, Is.EqualTo(1));
                    TelemetryDaemonEventListener.PipeMessage message = TelemetryDaemonEventListener.PipeMessage.FromJson(lines[0]);
                    Assert.That(message.EventName, Is.EqualTo("PathInspection"));
                    Assert.That(message.TracepointId, Is.EqualTo(11430));
                    using (JsonDocument payload = JsonDocument.Parse(message.Payload.Json))
                    {
                        Assert.That(payload.RootElement.GetProperty("State").GetString(), Is.EqualTo("Failed"));
                        Assert.That(payload.RootElement.GetProperty("ExitCode").GetInt32(), Is.EqualTo(3));
                        Assert.That(payload.RootElement.GetProperty("PathAvailable").GetBoolean(), Is.False);
                    }

                    Assert.That(received, Does.Not.Contain(directory));
                    Assert.That(errors.ToString(), Does.StartWith("Path inspection failed:"));
                }
            }
            finally
            {
                Directory.Delete(directory);
            }
        }

        [TestCase]
        public async Task ConfiguredWriteDeadlineStopsACollectorThatDoesNotRead()
        {
            string pipeName = "inspect-telemetry-blocked-" + Guid.NewGuid().ToString("N");
            using (CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 128, 128))
            using (QueuedPipeStringWriter writer = new QueuedPipeStringWriter(
                () => new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous),
                eventSink: null,
                writeTimeout: TimeSpan.FromMilliseconds(100)))
            {
                Task connected = server.WaitForConnectionAsync(deadline.Token);
                writer.Start();
                writer.TryEnqueue(new string('x', 1024 * 1024));
                await connected;
                Stopwatch elapsed = Stopwatch.StartNew();
                Task stop = Task.Run(writer.Stop);
                try
                {
                    await stop.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
                }
                finally
                {
                    server.Dispose();
                    await stop.WaitAsync(deadline.Token);
                }
            }
        }

        private static async Task<string> ReadEvent(NamedPipeServerStream server, CancellationToken cancellationToken)
        {
            await server.WaitForConnectionAsync(cancellationToken);
            using (StreamReader reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true))
            {
                return await reader.ReadToEndAsync(cancellationToken);
            }
        }

        private sealed class CollectingInspectVerb : InspectVerb
        {
            private readonly string pipeName;

            public CollectingInspectVerb(string pipeName)
            {
                this.pipeName = pipeName;
            }

            internal override TelemetryDaemonEventListener CreateTelemetryListener(JsonTracer tracer)
            {
                return new TelemetryDaemonEventListener("test", null, null, this.pipeName, tracer, writeTimeout: TimeSpan.FromMilliseconds(500));
            }
        }
    }
}
