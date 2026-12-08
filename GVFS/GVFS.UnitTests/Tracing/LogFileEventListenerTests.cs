using GVFS.Common.Tracing;
using GVFS.Common.Git;
using GVFS.UnitTests.Category;
using NUnit.Framework;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace GVFS.UnitTests.Tracing
{
    [TestFixture]
    public class LogFileEventListenerTests
    {
        private const string LogPath = @"mock:\logs\gvfs_mount_process_20261021_120000.log";

        [TestCase]
        public void DefaultLimitIs64MiB()
        {
            Assert.That(LogFileEventListener.DefaultMaxSegmentBytes, Is.EqualTo(67_108_864));
        }

        [TestCase]
        public void DisabledModeAppendsWithoutHeadersOrSegments()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            files.Add(LogPath, "existing\r\n");
            using (LogFileEventListener listener = CreateListener(files, maxBytes: 1, enabled: false))
            {
                for (int i = 0; i < 20; ++i)
                {
                    listener.RecordMessage(Record(i));
                }
            }

            Assert.That(files.Files.Count, Is.EqualTo(1));
            Assert.That(files.Files[LogPath].GetText(), Does.StartWith("existing\r\n"));
            Assert.That(files.Files[LogPath].GetText(), Does.Not.Contain("LogSegmentContext"));
            Assert.That(files.Files[LogPath].GetText(), Does.Not.Contain("LogRotation"));
            Assert.That(files.GetSequences(), Is.EqualTo(Enumerable.Range(0, 20)));
            Assert.That(files.Modes, Is.EqualTo(new[] { FileMode.OpenOrCreate }));
        }

        [TestCase(false, 0)]
        [TestCase(true, 0)]
        [TestCase(false, 1)]
        [TestCase(true, 1)]
        public void ExactBoundaryIncludesUtf8BytesAndNewlines(bool multibyte, int bytesOverLimit)
        {
            const int Limit = 2048;
            MemoryLogFiles files = new MemoryLogFiles();
            using (LogFileEventListener listener = CreateListener(files, maxBytes: Limit))
            {
                long headerBytes = files.Files[LogPath].Length;
                listener.RecordMessage(Record(0));
                long recordBytes = files.Files[LogPath].Length - headerBytes;
                string unicode = multibyte ? "\u00e9\u4e2d\ud83d\ude00" : string.Empty;
                string payload = new string('x', (int)(Limit - files.Files[LogPath].Length - recordBytes) - Encoding.UTF8.GetByteCount(unicode) + bytesOverLimit) + unicode;
                // Retain the measured payload so the filler accounts for every remaining byte.
                payload += "{\"Sequence\":0}";
                listener.RecordMessage(new TraceEventMessage(11404)
                {
                    EventName = "Record",
                    Payload = payload,
                    Level = EventLevel.Informational,
                    Keywords = Keywords.Any,
                });

                Assert.That(files.Files.Count, Is.EqualTo(bytesOverLimit == 0 ? 1 : 2));
                Assert.That(files.Files[files.Paths.Last()].GetText(), Does.EndWith(payload + Environment.NewLine));
                Assert.That(files.Files.Values.All(file => file.ToArray().Length <= Limit), Is.True);
                if (bytesOverLimit != 0)
                {
                    return;
                }

                Assert.That(files.Files[LogPath].Length, Is.EqualTo(Limit));
                listener.RecordMessage(Record(1));
                Assert.That(files.Files.Count, Is.EqualTo(2));
                Assert.That(files.Files[LogPath].ToArray().Length, Is.EqualTo(Limit));
                Assert.That(files.Files.Values.All(file => file.ToArray().Length <= Limit), Is.True);
                Assert.That(files.Files.Values.Any(file => file.GetText().Contains("Oversized")), Is.False);
            }
        }

        [TestCase]
        public void RecordsRemainCompleteAndOrderedAcrossManySegments()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            using (LogFileEventListener listener = CreateListener(files, maxBytes: 4096))
            {
                for (int i = 0; i < 20_000; ++i)
                {
                    listener.RecordMessage(Record(i));
                }
            }

            Assert.That(files.Files.Count, Is.GreaterThan(100));
            Assert.That(files.GetSequences(), Is.EqualTo(Enumerable.Range(0, 20_000)));
            Assert.That(files.Files.Values.All(file => file.ToArray().Length <= 4096), Is.True);
            Assert.That(files.Files.Values.All(file => file.GetText().EndsWith(Environment.NewLine, StringComparison.Ordinal)), Is.True);
            Assert.That(files.Files.Values.All(file => file.IsDisposed), Is.True);
        }

        [TestCase]
        public void EverySegmentContainsBoundedOriginalIdentityAndLinks()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            using (LogFileEventListener listener = CreateListener(files, maxBytes: 1024))
            {
                listener.RecordMessage(new TraceEventMessage(11405)
                {
                    EventName = "OriginalStartup",
                    Opcode = EventOpcode.Start,
                    Level = EventLevel.Informational,
                    Keywords = Keywords.Any,
                    Payload = "{\"OrdinaryData\":\"do not replay\"}",
                });
                for (int i = 0; i < 100; ++i)
                {
                    listener.RecordMessage(Record(i));
                }
            }

            string[] identityKeys = { "ProcessId", "ProcessName", "Version", "ProcessStartTimeUtc", "LogStartTimeUtc" };
            Dictionary<string, string> identity = new Dictionary<string, string>();
            string previous = null;
            for (int i = 0; i < files.Paths.Count; ++i)
            {
                string firstLine = files.Files[files.Paths[i]].GetText().Split(new[] { Environment.NewLine }, StringSplitOptions.None)[0];
                Assert.That(Encoding.UTF8.GetByteCount(firstLine), Is.LessThan(1024));
                Assert.That(firstLine, Does.Contain("] LogSegmentContext "));
                using (JsonDocument document = JsonDocument.Parse(firstLine.Substring(firstLine.IndexOf('{'))))
                {
                    JsonElement root = document.RootElement;
                    foreach (string key in identityKeys)
                    {
                        string value = root.GetProperty(key).ToString();
                        Assert.That(value, Is.Not.Empty);
                        if (i == 0)
                        {
                            identity.Add(key, value);
                        }
                        else
                        {
                            Assert.That(value, Is.EqualTo(identity[key]));
                        }
                    }

                    Assert.That(root.GetProperty("OriginalLogFile").GetString(), Is.EqualTo(Path.GetFileName(LogPath)));
                    Assert.That(root.GetProperty("Segment").GetString(), Is.EqualTo(Path.GetFileName(files.Paths[i])));
                    Assert.That(root.GetProperty("PreviousSegment").GetString(), Is.EqualTo(previous));
                    Assert.That(root.GetProperty("Part").GetInt64(), Is.EqualTo(i));
                }

                previous = Path.GetFileName(files.Paths[i]);
            }

            Assert.That(string.Concat(files.Files.Values.Select(file => file.GetText())).Split("] OriginalStartup ").Length - 1, Is.EqualTo(1));
        }

        [TestCase]
        public void OversizedRecordsGetOneSegmentEachAndAnExplicitExceptionRecord()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            using (LogFileEventListener listener = CreateListener(files, maxBytes: 1024))
            {
                for (int i = 0; i < 3; ++i)
                {
                    TraceEventMessage record = Record(i);
                    record.Payload = "{\"Sequence\":" + i + ",\"Text\":\"" + new string('x', 4096) + "\"}";
                    listener.RecordMessage(record);
                }

                Assert.That(files.Files.Count, Is.EqualTo(3));
                Assert.That(files.Files.Values.All(file => file.GetText().Split("] Record ").Length - 1 == 1), Is.True);
                Assert.That(files.Files.Values.All(file => file.GetText().Split("] LogRotationOversizedRecord ").Length - 1 == 1), Is.True);
                listener.RecordMessage(Record(3));
                Assert.That(files.Files.Count, Is.EqualTo(4));
                Assert.That(files.Files[files.Paths[3]].Length, Is.LessThanOrEqualTo(1024));
            }

            Assert.That(files.GetSequences(), Is.EqualTo(Enumerable.Range(0, 4)));
        }

        [TestCase]
        public void ConcurrentProducersDoNotLoseDuplicateOrReorderTheirRecords()
        {
            const int Producers = 4;
            const int RecordsPerProducer = 500;
            MemoryLogFiles files = new MemoryLogFiles();
            using (LogFileEventListener listener = CreateListener(files, maxBytes: 2048))
            {
                Thread[] threads = new Thread[Producers];
                for (int producer = 0; producer < Producers; ++producer)
                {
                    int id = producer;
                    threads[producer] = new Thread(() =>
                    {
                        for (int i = 0; i < RecordsPerProducer; ++i)
                        {
                            listener.RecordMessage(Record((id * RecordsPerProducer) + i));
                        }
                    });
                    threads[producer].Start();
                }

                foreach (Thread thread in threads)
                {
                    Assert.That(thread.Join(TimeSpan.FromSeconds(20)), Is.True);
                }
            }

            int[] sequences = files.GetSequences().ToArray();
            Assert.That(sequences.OrderBy(value => value), Is.EqualTo(Enumerable.Range(0, Producers * RecordsPerProducer)));
            for (int producer = 0; producer < Producers; ++producer)
            {
                Assert.That(sequences.Where(value => value / RecordsPerProducer == producer),
                    Is.EqualTo(Enumerable.Range(producer * RecordsPerProducer, RecordsPerProducer)));
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ExistingPartFilesAreNotTruncatedAndCollisionGuidStaysInTheBasename()
        {
            string path = LogPath.Replace(".log", "_0123456789abcdef0123456789abcdef.log");
            string firstCollision = path.Replace(".log", "_part000001.log");
            string secondCollision = path.Replace(".log", "_part000002.log");
            MemoryLogFiles files = new MemoryLogFiles();
            files.Add(firstCollision, "first collision");
            files.Add(secondCollision, "second collision");
            using (LogFileEventListener listener = CreateListener(files, maxBytes: 1024, path: path))
            {
                listener.RecordMessage(Record(0));
                listener.RecordMessage(new TraceEventMessage(11406)
                {
                    EventName = "Record",
                    Payload = new string('x', 1024),
                    Level = EventLevel.Informational,
                    Keywords = Keywords.Any,
                });
                Assert.That(files.Files.ContainsKey(path.Replace(".log", "_part000003.log")), Is.True);
            }

            Assert.That(files.Files[firstCollision].GetText(), Is.EqualTo("first collision"));
            Assert.That(files.Files[secondCollision].GetText(), Is.EqualTo("second collision"));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void InitialFilenameCollisionCreatesANewInvocationWithoutAnOverwrite(bool alreadyHasGuid)
        {
            string path = alreadyHasGuid ? LogPath.Replace(".log", "_0123456789abcdef0123456789abcdef.log") : LogPath;
            MemoryLogFiles files = new MemoryLogFiles();
            files.Add(path, "previous invocation");
            using (LogFileEventListener listener = CreateListener(files, path: path))
            {
                listener.RecordMessage(Record(0));
            }

            Assert.That(files.Files[path].GetText(), Is.EqualTo("previous invocation"));
            string newPath = files.Paths.Last();
            Assert.That(newPath, Does.StartWith(LogPath.Substring(0, LogPath.Length - 4) + "_"));
            Assert.That(Guid.TryParseExact(Path.GetFileNameWithoutExtension(newPath).Split('_').Last(), "N", out _), Is.True);
            Assert.That(Path.GetFileNameWithoutExtension(newPath).Split('_').Length, Is.EqualTo(6));
            Assert.That(files.Files[newPath].GetText(), Does.Contain("\"OriginalLogFile\":\"" + Path.GetFileName(newPath) + "\""));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void InitialOpenFailureUsesTheListenerFailureSink()
        {
            MemoryLogFiles files = new MemoryLogFiles { OpenError = _ => new IOException("initial open failure") };
            RecordingSink sink = new RecordingSink();
            Assert.Throws<IOException>(() => CreateListener(files, sink));
            Assert.That(sink.Failures.Single(), Does.Contain("initial open failure"));
        }

        [TestCase("write")]
        [TestCase("flush")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void InitialContextFailureIsReportedAndRetriesWithoutAbortingStartup(string operation)
        {
            MemoryLogFiles files = new MemoryLogFiles
            {
                OnCreate = (path, stream) =>
                {
                    stream.FailWrite = operation == "write";
                    stream.FailFlush = operation == "flush";
                },
            };
            RecordingSink sink = new RecordingSink();
            using (LogFileEventListener listener = CreateListener(files, sink))
            {
                Assert.That(sink.Failures.Any(error => error.Contains(operation + " failure")), Is.True);
                Assert.That(files.Files[LogPath].IsDisposed, Is.False);
                files.Files[LogPath].FailWrite = false;
                files.Files[LogPath].FailFlush = false;
                listener.RecordMessage(Record(0));
                Assert.That(files.GetSequences(), Is.EqualTo(new[] { 0 }));
                Assert.That(sink.Recoveries, Is.EqualTo(1));
            }

            Assert.That(files.Files[LogPath].IsDisposed, Is.True);
        }

        [TestCase("open")]
        [TestCase("write")]
        [TestCase("flush")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ReplacementFailureKeepsThePreviousWriterAndRetries(string operation)
        {
            MemoryLogFiles files = new MemoryLogFiles();
            RecordingSink sink = new RecordingSink();
            using (LogFileEventListener listener = CreateListener(files, sink, maxBytes: 1024))
            {
                listener.RecordMessage(Record(0));
                files.OpenError = path => operation == "open" && path != LogPath ? new IOException("replacement open failure") : null;
                files.OnCreate = (path, stream) =>
                {
                    stream.FailWrite = operation == "write";
                    stream.FailFlush = operation == "flush";
                };

                TraceEventMessage largeRecord = Record(1);
                largeRecord.Payload = "{\"Sequence\":1,\"Text\":\"" + new string('x', 1024) + "\"}";
                listener.RecordMessage(largeRecord);
                Assert.That(files.Files[LogPath].IsDisposed, Is.False);
                Assert.That(files.Files[LogPath].GetText(), Does.Contain("\"Sequence\":1"));
                Assert.That(sink.Failures, Is.Not.Empty);

                files.OpenError = null;
                files.OnCreate = null;
                files.UtcNow += TimeSpan.FromSeconds(5);
                listener.RecordMessage(Record(2));
                Assert.That(files.Files[LogPath].IsDisposed, Is.True);
                Assert.That(sink.Recoveries, Is.GreaterThan(0));
                Assert.That(files.Paths.Last(), Is.EqualTo(LogPath.Replace(".log", "_part000001.log")));
                Assert.That(files.Files[files.Paths.Last()].GetText(), Does.Contain("\"PreviousSegment\":\"" + Path.GetFileName(LogPath) + "\""));
                Assert.That(files.Files[files.Paths.Last()].GetText(), Does.Contain("\"Part\":1"));
            }

            Assert.That(files.GetSequences(), Is.EqualTo(Enumerable.Range(0, 3)));
            Assert.That(files.Files.Values.All(file => file.IsDisposed), Is.True);
        }

        [TestCase("write")]
        [TestCase("flush")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void RecordFailuresUseTheListenerFailureSink(string operation)
        {
            MemoryLogFiles files = new MemoryLogFiles();
            RecordingSink sink = new RecordingSink();
            using (LogFileEventListener listener = CreateListener(files, sink))
            {
                TestStream stream = files.Files[LogPath];
                stream.FailWrite = operation == "write";
                stream.FailFlush = operation == "flush";
                listener.RecordMessage(Record(0));
                Assert.That(sink.Failures.Last(), Does.Contain(operation + " failure"));
                stream.FailWrite = false;
                stream.FailFlush = false;
                listener.RecordMessage(Record(1));
                Assert.That(sink.Recoveries, Is.GreaterThan(0));
                if (operation == "flush")
                {
                    Assert.That(files.GetSequences(), Is.EqualTo(new[] { 0, 1 }));
                }
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void RepeatedRolloverFailuresAreDeduplicatedAndRecoveryDoesNotRecurse()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            using (JsonTracer tracer = new JsonTracer(11401, "test", "test", disableTelemetry: true))
            {
                CapturingListener capture = new CapturingListener();
                tracer.AddEventListener(capture);
                LogFileEventListener listener = CreateListener(files, tracer, maxBytes: 1024);
                tracer.AddEventListener(listener);
                files.OpenError = path => path == LogPath ? null : new IOException("rollover failure");
                for (int i = 0; i < 100; ++i)
                {
                    listener.RecordMessage(Record(i));
                }

                Assert.That(files.GetSequences(), Is.EqualTo(Enumerable.Range(0, 100)));
                Assert.That(capture.Messages.Count(message => message.EventName == "TraceEventListenerFailure"), Is.EqualTo(1));
                Assert.That(capture.Messages.Single(message => message.EventName == "TraceEventListenerFailure").Level, Is.EqualTo(EventLevel.Warning));
                files.OpenError = null;
                files.UtcNow += TimeSpan.FromSeconds(5);
                listener.RecordMessage(Record(100));
                Assert.That(capture.Messages.Count(message => message.EventName == "TraceEventListenerRecovery"), Is.EqualTo(1));
                Assert.That(files.GetSequences(), Is.EqualTo(Enumerable.Range(0, 101)));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DisposalWaitsForTheCompletePendingWriteOrRollover(bool duringRollover)
        {
            MemoryLogFiles files = new MemoryLogFiles();
            RecordingSink sink = new RecordingSink();
            using (ManualResetEventSlim rolloverEntered = new ManualResetEventSlim())
            using (ManualResetEventSlim releaseRollover = new ManualResetEventSlim())
            using (ManualResetEventSlim disposeStarted = new ManualResetEventSlim())
            using (ManualResetEventSlim disposeFinished = new ManualResetEventSlim())
            using (LogFileEventListener listener = CreateListener(files, sink, maxBytes: duringRollover ? 1024 : 8192))
            {
                listener.RecordMessage(Record(0));
                Action pause = () =>
                {
                    rolloverEntered.Set();
                    releaseRollover.Wait();
                };
                if (duringRollover)
                {
                    files.OnCreate = (path, stream) => pause();
                }
                else
                {
                    files.Files[LogPath].BeforeFlush = pause;
                }

                TraceEventMessage largeRecord = Record(1);
                largeRecord.Payload = "{\"Sequence\":1,\"Text\":\"" + new string('x', 1024) + "\"}";
                Thread writer = new Thread(() => listener.RecordMessage(largeRecord));
                Thread disposer = new Thread(() =>
                {
                    disposeStarted.Set();
                    listener.Dispose();
                    disposeFinished.Set();
                });

                writer.Start();
                try
                {
                    Assert.That(rolloverEntered.Wait(TimeSpan.FromSeconds(10)), Is.True);
                    disposer.Start();
                    Assert.That(disposeStarted.Wait(TimeSpan.FromSeconds(10)), Is.True);
                    Assert.That(disposeFinished.Wait(TimeSpan.FromMilliseconds(100)), Is.False);
                }
                finally
                {
                    releaseRollover.Set();
                    Assert.That(writer.Join(TimeSpan.FromSeconds(10)), Is.True);
                    if (disposer.ThreadState != ThreadState.Unstarted)
                    {
                        Assert.That(disposer.Join(TimeSpan.FromSeconds(10)), Is.True);
                    }
                }

                listener.RecordMessage(Record(2));
                Assert.That(files.GetSequences(), Is.EqualTo(new[] { 0, 1 }));
                Assert.That(files.Files.Values.All(file => file.IsDisposed), Is.True);
                Assert.That(sink.Failures, Is.Empty);
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void DisposalFailureIsReportedAndTheStreamStillCloses()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            RecordingSink sink = new RecordingSink();
            LogFileEventListener listener = CreateListener(files, sink);
            files.Files[LogPath].FailFlush = true;
            listener.Dispose();
            listener.Dispose();
            Assert.That(sink.Failures.Single(), Does.Contain("flush failure"));
            Assert.That(files.Files[LogPath].IsDisposed, Is.True);
        }

        [TestCase(80, 128)]
        [TestCase(183, 1)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void InitialCollisionsAreBoundedAndParentPathErrorsAreNotCollisions(int errorCode, int expectedAttempts)
        {
            MemoryLogFiles files = new MemoryLogFiles
            {
                OpenError = _ => new IOException("creation failure", unchecked((int)0x80070000) | errorCode),
            };
            Assert.Throws<IOException>(() => CreateListener(files));
            Assert.That(files.OpenAttempts, Is.EqualTo(expectedAttempts));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void RolloverFailuresBackOffAndLeaveOneLocalWarning()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            RecordingSink sink = new RecordingSink();
            using (LogFileEventListener listener = CreateListener(files, sink, maxBytes: 1024))
            {
                listener.RecordMessage(Record(0));
                files.OpenError = _ => new IOException("collision", unchecked((int)0x80070050));
                for (int i = 1; i < 100; ++i)
                {
                    listener.RecordMessage(Record(i));
                }

                Assert.That(files.OpenAttempts, Is.EqualTo(129));
                Assert.That(sink.Failures.Count, Is.EqualTo(1));
                Assert.That(files.Files[LogPath].GetText().Split("] LogRotationFailed ").Length - 1, Is.EqualTo(1));
                Assert.That(files.GetSequences(), Is.EqualTo(Enumerable.Range(0, 100)));
                files.OpenError = null;
                files.UtcNow += TimeSpan.FromSeconds(5);
                listener.RecordMessage(Record(100));
                Assert.That(sink.Recoveries, Is.EqualTo(1));
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void AFailedCleanupLeavesOnlyAnUnreadyPartAndDoesNotDeleteExistingHistory()
        {
            MemoryLogFiles files = new MemoryLogFiles { FailDelete = true };
            using (LogFileEventListener listener = CreateListener(files, maxBytes: 1024))
            {
                listener.RecordMessage(Record(0));
                files.OnCreate = (path, stream) => stream.FailFlush = true;
                TraceEventMessage record = Record(1);
                record.Payload = "{\"Sequence\":1,\"Text\":\"" + new string('x', 1024) + "\"}";
                listener.RecordMessage(record);
                string failedPart = LogPath.Replace(".log", "_part000001.log");
                using (MemoryStream stream = new MemoryStream(files.Files[failedPart].ToArray()))
                {
                    Assert.That(LogFileDiscovery.IsCompleteSegment(stream), Is.False);
                }

                Assert.That(files.Files[LogPath].GetText(), Does.Contain("cleanup failure"));
                Assert.That(files.Files[LogPath].IsDisposed, Is.False);
                files.OnCreate = null;
                files.UtcNow += TimeSpan.FromSeconds(5);
                listener.RecordMessage(Record(2));
                Assert.That(files.Paths.Last(), Is.EqualTo(LogPath.Replace(".log", "_part000002.log")));
                Assert.That(files.GetSequences(), Is.EqualTo(new[] { 0, 1, 2 }));
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void FailureAndRecoveryNotificationsKeepWriteOrderAcrossConcurrentProducers()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            using (ManualResetEventSlim failureEntered = new ManualResetEventSlim())
            using (ManualResetEventSlim releaseFailure = new ManualResetEventSlim())
            {
                RecordingSink sink = new RecordingSink
                {
                    BeforeFailure = () =>
                    {
                        failureEntered.Set();
                        releaseFailure.Wait();
                    },
                };
                using (LogFileEventListener listener = CreateListener(files, sink, maxBytes: 1024))
                {
                    listener.RecordMessage(Record(0));
                    files.OpenError = _ => new IOException("replacement failure");
                    TraceEventMessage record = Record(1);
                    record.Payload = "{\"Sequence\":1,\"Text\":\"" + new string('x', 1024) + "\"}";
                    Thread failingProducer = new Thread(() => listener.RecordMessage(record));
                    failingProducer.Start();
                    try
                    {
                        Assert.That(failureEntered.Wait(TimeSpan.FromSeconds(10)), Is.True);
                        files.OpenError = null;
                        files.UtcNow += TimeSpan.FromSeconds(5);
                        listener.RecordMessage(Record(2));
                        Assert.That(sink.Recoveries, Is.EqualTo(0));
                    }
                    finally
                    {
                        releaseFailure.Set();
                        Assert.That(failingProducer.Join(TimeSpan.FromSeconds(10)), Is.True);
                    }

                    Assert.That(sink.Events, Is.EqualTo(new[] { "failure", "recovery" }));
                    Assert.That(files.GetSequences(), Is.EqualTo(new[] { 0, 1, 2 }));
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TracerActivatesRotationOnlyThroughTheSharedMountOptions(bool enabled)
        {
            MemoryLogFiles files = new MemoryLogFiles();
            using (TestJsonTracer tracer = new TestJsonTracer(files))
            {
                Moq.Mock<Microsoft.Extensions.Options.IOptionsMonitor<LogRotationOptions>> options =
                    new Moq.Mock<Microsoft.Extensions.Options.IOptionsMonitor<LogRotationOptions>>();
                options.SetupGet(monitor => monitor.CurrentValue).Returns(new LogRotationOptions(enabled));
                tracer.AddLogFileEventListener(LogPath, EventLevel.Verbose, Keywords.Any);
                Assert.That(files.Files[LogPath].GetText(), Is.Empty);
                tracer.SetLogRotationOptions(options.Object);
                tracer.WriteStartEvent((EventMetadata)null, Keywords.Any);
                Assert.That(files.Files[LogPath].GetText().Contains("LogSegmentContext"), Is.EqualTo(enabled));
            }
        }

        [TestCase]
        public void TracersWithoutMountOptionsKeepAppendingBeyondTheSegmentLimit()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            using (TestJsonTracer tracer = new TestJsonTracer(files))
            {
                tracer.AddLogFileEventListener(LogPath, EventLevel.Verbose, Keywords.Any);
                for (int i = 0; i < 100; ++i)
                {
                    tracer.WriteStartEvent((EventMetadata)null, Keywords.Any);
                }

                Assert.That(files.Files.Count, Is.EqualTo(1));
                Assert.That(files.Files[LogPath].Length, Is.GreaterThan(2048));
                Assert.That(files.Files[LogPath].GetText(), Does.Not.Contain("LogSegmentContext"));
                Assert.That(files.Files[LogPath].GetText(), Does.Not.Contain("LogRotation"));
            }
        }

        [TestCase]
        public void SharedLiveOptionsEnableDisableAndRecoverWithoutNewReadsOrRecordReplay()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            Dictionary<string, string> values = new Dictionary<string, string> { ["gvfs.log-rotation"] = "false" };
            bool readSucceeds = true;
            int reads = 0;
            using (GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                NullTracer.Instance,
                new[] { LogRotationOptions.CreateOptionsRegistration() },
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string error) =>
                {
                    ++reads;
                    Assert.That(names, Is.EqualTo(new[] { "gvfs.log-rotation" }));
                    snapshot = new GitConfigSnapshot(values);
                    error = readSucceeds ? null : "read failed";
                    return readSucceeds;
                },
                Timeout.InfiniteTimeSpan,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(2),
                loadInitial: true))
            using (LogFileEventListener listener = CreateListener(files, enabled: false, maxBytes: 1024))
            {
                listener.SetRotationOptions(provider.GetLogRotationOptions());
                for (int i = 0; i < 20; ++i)
                {
                    listener.RecordMessage(Record(i));
                }

                Assert.That(reads, Is.EqualTo(1));
                Assert.That(files.Files.Count, Is.EqualTo(1));
                string original = files.Files[LogPath].GetText();
                Assert.That(original, Does.Not.Contain("LogSegmentContext"));
                values["gvfs.log-rotation"] = "true";
                provider.Refresh();
                listener.RecordMessage(Record(20));
                Assert.That(files.Files.Count, Is.EqualTo(2));
                Assert.That(files.Files[LogPath].GetText(), Does.StartWith(original));
                Assert.That(files.Files[files.Paths.Last()].GetText(), Does.Contain("\"LogStartTimeUtc\":\"2026-12-07T00:00:00.0000000Z\""));
                values["gvfs.log-rotation"] = "invalid";
                provider.Refresh();
                Assert.That(provider.GetLogRotationOptions().CurrentValue.Enabled, Is.True);
                listener.RecordMessage(Record(21));
                readSucceeds = false;
                values["gvfs.log-rotation"] = "false";
                provider.Refresh();
                Assert.That(provider.GetLogRotationOptions().CurrentValue.Enabled, Is.True);
                readSucceeds = true;
                provider.Refresh();
                for (int i = 22; i < 60; ++i)
                {
                    listener.RecordMessage(Record(i));
                }

                Assert.That(files.Files.Count, Is.EqualTo(2));
                values.Clear();
                provider.Refresh();
                Assert.That(provider.GetLogRotationOptions().CurrentValue.Enabled, Is.False);
                listener.RecordMessage(Record(60));
                values["gvfs.log-rotation"] = "yes";
                provider.Refresh();
                listener.RecordMessage(Record(61));
                Assert.That(files.Files.Count, Is.EqualTo(3));
                Assert.That(files.GetSequences(), Is.EqualTo(Enumerable.Range(0, 62)));
                Assert.That(reads, Is.EqualTo(7));
            }
        }

        [TestCase]
        public void LiveOptionsCanEnableAnEmptyListenerBeforeItsFirstRecord()
        {
            MemoryLogFiles files = new MemoryLogFiles();
            Moq.Mock<Microsoft.Extensions.Options.IOptionsMonitor<LogRotationOptions>> options =
                new Moq.Mock<Microsoft.Extensions.Options.IOptionsMonitor<LogRotationOptions>>();
            options.SetupGet(monitor => monitor.CurrentValue).Returns(new LogRotationOptions(true));
            using (LogFileEventListener listener = CreateListener(files, enabled: false))
            {
                listener.SetRotationOptions(options.Object);
                listener.RecordMessage(Record(0));
                Assert.That(files.Files[LogPath].GetText().Split(Environment.NewLine)[0], Does.Contain("LogSegmentContext"));
                Assert.That(files.GetSequences(), Is.EqualTo(new[] { 0 }));
            }
        }

        private static LogFileEventListener CreateListener(
            MemoryLogFiles files,
            IEventListenerEventSink sink = null,
            long maxBytes = 2048,
            bool enabled = true,
            string path = LogPath)
        {
            return new LogFileEventListener(11403, path, EventLevel.Verbose, Keywords.Any, sink, enabled, maxBytes, files.Open, files.Delete, _ => { }, () => files.UtcNow);
        }

        private static TraceEventMessage Record(int sequence)
        {
            return new TraceEventMessage(11407)
            {
                EventName = "Record",
                Level = EventLevel.Informational,
                Keywords = Keywords.Any,
                Payload = "{\"Sequence\":" + sequence + "}",
            };
        }

        private class RecordingSink : IEventListenerEventSink
        {
            public ConcurrentQueue<string> Failures { get; } = new ConcurrentQueue<string>();
            public int Recoveries { get; private set; }
            public ConcurrentQueue<string> Events { get; } = new ConcurrentQueue<string>();
            public Action BeforeFailure { get; set; }

            public void OnListenerFailure(GVFS.Common.Tracing.EventListener listener, string errorMessage)
            {
                this.BeforeFailure?.Invoke();
                this.Failures.Enqueue(errorMessage);
                this.Events.Enqueue("failure");
            }

            public void OnListenerRecovery(GVFS.Common.Tracing.EventListener listener)
            {
                ++this.Recoveries;
                this.Events.Enqueue("recovery");
            }
        }

        private class CapturingListener : GVFS.Common.Tracing.EventListener
        {
            public CapturingListener()
                : base(EventLevel.Verbose, Keywords.Any, null)
            {
            }

            public List<TraceEventMessage> Messages { get; } = new List<TraceEventMessage>();

            protected override void RecordMessageInternal(TraceEventMessage message)
            {
                this.Messages.Add(message);
            }
        }

        private class TestJsonTracer : JsonTracer
        {
            private readonly MemoryLogFiles files;

            public TestJsonTracer(MemoryLogFiles files)
                : base(11408, "test", "test", disableTelemetry: true)
            {
                this.files = files;
            }

            protected override LogFileEventListener CreateLogFileEventListener(string logFilePath, EventLevel maxVerbosity, Keywords keywordFilter)
            {
                return CreateListener(this.files, this, enabled: false);
            }
        }

        private class MemoryLogFiles
        {
            public Dictionary<string, TestStream> Files { get; } = new Dictionary<string, TestStream>();
            public List<string> Paths { get; } = new List<string>();
            public List<FileMode> Modes { get; } = new List<FileMode>();
            public Func<string, Exception> OpenError { get; set; }
            public Action<string, TestStream> OnCreate { get; set; }
            public DateTime UtcNow { get; set; } = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
            public int OpenAttempts { get; private set; }
            public bool FailDelete { get; set; }

            public void Delete(string path)
            {
                if (this.FailDelete)
                {
                    throw new IOException("cleanup failure");
                }

                this.Files.Remove(path);
                this.Paths.Remove(path);
            }

            public void Add(string path, string text)
            {
                TestStream stream = new TestStream();
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                stream.Write(bytes, 0, bytes.Length);
                this.Files.Add(path, stream);
                this.Paths.Add(path);
            }

            public Stream Open(string path, FileMode mode)
            {
                ++this.OpenAttempts;
                Exception error = this.OpenError?.Invoke(path);
                if (error != null)
                {
                    throw error;
                }

                this.Modes.Add(mode);
                if (this.Files.TryGetValue(path, out TestStream existing))
                {
                    if (mode == FileMode.CreateNew)
                    {
                        throw new IOException("file already exists", unchecked((int)0x80070050));
                    }

                    return existing;
                }

                TestStream stream = new TestStream();
                this.OnCreate?.Invoke(path, stream);
                this.Files.Add(path, stream);
                this.Paths.Add(path);
                return stream;
            }

            public IEnumerable<int> GetSequences()
            {
                foreach (string path in this.Paths)
                {
                    foreach (string line in this.Files[path].GetText().Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        const string Marker = "] Record ";
                        int index = line.IndexOf(Marker, StringComparison.Ordinal);
                        if (index >= 0)
                        {
                            using (JsonDocument document = JsonDocument.Parse(line.Substring(line.IndexOf('{', index + Marker.Length))))
                            {
                                yield return document.RootElement.GetProperty("Sequence").GetInt32();
                            }
                        }
                    }
                }
            }
        }

        private class TestStream : MemoryStream
        {
            public bool FailWrite { get; set; }
            public bool FailFlush { get; set; }
            public bool IsDisposed { get; private set; }
            public Action BeforeFlush { get; set; }

            public string GetText()
            {
                return Encoding.UTF8.GetString(this.ToArray());
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (this.FailWrite)
                {
                    throw new IOException("write failure");
                }

                base.Write(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (this.FailWrite)
                {
                    throw new IOException("write failure");
                }

                base.Write(buffer);
            }

            public override void Flush()
            {
                this.BeforeFlush?.Invoke();
                if (this.FailFlush)
                {
                    throw new IOException("flush failure");
                }

                base.Flush();
            }

            protected override void Dispose(bool disposing)
            {
                this.IsDisposed = true;
                base.Dispose(disposing);
            }
        }
    }
}
