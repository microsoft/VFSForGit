using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Prefetch.Pipeline;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.FileSystem;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace GVFS.UnitTests.Git
{
    [TestFixture]
    public class GitObjectsTests
    {
        private const string EmptySha = "0000000000000000000000000000000000000000";
        private const string RealSha = "78981922613b2afb6025042ff6bd878ac1994e85";
        private readonly byte[] realData = new byte[]
        {
            0x78, 0x01, 0x4B, 0xCA, 0xC9, 0x4F, 0x52, 0x30, 0x62,
            0x48, 0xE4, 0x02, 0x00, 0x0E, 0x64, 0x02, 0x5D
        };
        private readonly List<string> openedPaths = new List<string>();
        private readonly Dictionary<string, MemoryStream> pathsToData = new Dictionary<string, MemoryStream>();

        [TestCase]
        public void CommitDownloadCustomHandlerMarksLocalRejections()
        {
            RetryCircuitBreaker.Reset();
            try
            {
                MockTracer tracer = new MockTracer();
                MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
                using (GitObjectsHttpRequestor requestor = new GitObjectsHttpRequestor(
                    tracer,
                    enlistment,
                    new CacheServerInfo("mock://cache", "Synthetic", false),
                    new RetryConfig()))
                {
                    GitObjects objects = new GVFSGitObjects(
                        new GVFSContext(tracer, new MockFileSystemWithCallbacks(), null, enlistment),
                        requestor);
                    RetryCircuitBreaker.Configure(1, 30000);
                    RetryCircuitBreaker.RecordFailure();
                    Assert.That(objects.TryDownloadCommit(RealSha), Is.False);
                    Assert.That(tracer.RelatedErrorEvents.Count, Is.EqualTo(1));
                    Assert.That(tracer.RelatedErrorEvents[0], Does.Contain("\"FailureCategory\":\"CircuitBreakerOpen\""));
                    Assert.That(tracer.RelatedErrorEvents[0], Does.Contain("\"Operation\":\"DownloadAndSaveObjects\""));
                }
            }
            finally
            {
                RetryCircuitBreaker.Reset();
            }
        }

        [TestCase]
        public void WriteLooseObject_DetectsDataNotCompressed()
        {
            ITracer tracer = new MockTracer();
            GVFSEnlistment enlistment = new MockGVFSEnlistment();
            MockFileSystemWithCallbacks filesystem = new MockFileSystemWithCallbacks();
            GVFSContext context = new GVFSContext(tracer, filesystem, null, enlistment);

            GitObjects gitObjects = new GVFSGitObjects(context, null);

            this.openedPaths.Clear();
            filesystem.OnOpenFileStream = this.OnOpenFileStream;
            filesystem.OnFileExists = this.OnFileExists;

            bool foundException = false;

            try
            {
                using (Stream stream = new MemoryStream())
                {
                    stream.Write(new byte[] { 0, 1, 2, 3, 4 }, 0, 5);
                    stream.Position = 0;
                    gitObjects.WriteLooseObject(stream, EmptySha, true, new byte[128]);
                }
            }
            catch (RetryableException ex)
            {
                foundException = true;
                ex.Message.ShouldContain($"Requested object with hash {EmptySha} but received data that failed decompression.");
            }

            foundException.ShouldBeTrue("Failed to throw RetryableException");
            this.openedPaths.Count.ShouldEqual(1, "Incorrect number of opened paths (one to write temp file)");
            this.openedPaths[0].IndexOf(EmptySha.Substring(2)).ShouldBeAtMost(-1, "Should not have written to the loose object location");
        }

        [TestCase]
        public void WriteLooseObject_DetectsIncorrectData()
        {
            ITracer tracer = new MockTracer();
            GVFSEnlistment enlistment = new MockGVFSEnlistment();
            MockFileSystemWithCallbacks filesystem = new MockFileSystemWithCallbacks();
            GVFSContext context = new GVFSContext(tracer, filesystem, null, enlistment);

            GitObjects gitObjects = new GVFSGitObjects(context, null);

            this.openedPaths.Clear();
            filesystem.OnOpenFileStream = this.OnOpenFileStream;
            filesystem.OnFileExists = this.OnFileExists;

            bool foundException = false;

            try
            {
                using (Stream stream = new MemoryStream())
                {
                    stream.Write(this.realData, 0, this.realData.Length);
                    stream.Position = 0;
                    gitObjects.WriteLooseObject(stream, EmptySha, true, new byte[128]);
                }
            }
            catch (SecurityException ex)
            {
                foundException = true;
                ex.Message.ShouldContain($"Requested object with hash {EmptySha} but received object with hash");
            }

            foundException.ShouldBeTrue("Failed to throw SecurityException");
            this.openedPaths.Count.ShouldEqual(1, "Incorrect number of opened paths (one to write temp file)");
            this.openedPaths[0].IndexOf(EmptySha.Substring(2)).ShouldBeAtMost(-1, "Should not have written to the loose object location");
        }

        [TestCase]
        public void WriteLooseObject_Success()
        {
            ITracer tracer = new MockTracer();
            GVFSEnlistment enlistment = new MockGVFSEnlistment();
            MockFileSystemWithCallbacks filesystem = new MockFileSystemWithCallbacks();
            GVFSContext context = new GVFSContext(tracer, filesystem, null, enlistment);

            GitObjects gitObjects = new GVFSGitObjects(context, null);

            this.openedPaths.Clear();
            filesystem.OnOpenFileStream = this.OnOpenFileStream;
            filesystem.OnFileExists = this.OnFileExists;

            bool moved = false;
            filesystem.OnMoveFile = (path1, path2) => { moved = true; };

            using (Stream stream = new MemoryStream())
            {
                stream.Write(this.realData, 0, this.realData.Length);
                stream.Position = 0;
                gitObjects.WriteLooseObject(stream, RealSha, true, new byte[128]);
            }

            this.openedPaths.Count.ShouldEqual(2, "Incorrect number of opened paths");
            moved.ShouldBeTrue("File was not moved");
        }

        [TestCase]
        public void PrefetchFailureTelemetryReportsOnlyRequestAuthority()
        {
            const string RequestUrl = "https://user:secret@cache.example:8443/gvfs/prefetch?token=sensitive";
            MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            TestPrefetchRequestor requestor = new TestPrefetchRequestor(
                tracer,
                enlistment,
                HttpStatusCode.ServiceUnavailable,
                new Uri(RequestUrl));
            GitObjects gitObjects = new GVFSGitObjects(
                new GVFSContext(tracer, new MockFileSystemWithCallbacks(), null, enlistment),
                requestor);

            gitObjects.TryDownloadPrefetchPacks(
                gitProcess: null,
                latestTimestamp: 0,
                trustPackIndexes: false,
                out List<string> _)
                .ShouldEqual(false);

            tracer.StartActivityTracer.RelatedWarningEvents.Count.ShouldEqual(1);
            tracer.StartActivityTracer.RelatedWarningEvents[0].ShouldContain("\"PrefetchEndpointUrl\":\"cache.example:8443\"");
            tracer.StartActivityTracer.RelatedWarningEvents[0].IndexOf("user", StringComparison.Ordinal).ShouldEqual(-1);
            tracer.StartActivityTracer.RelatedWarningEvents[0].IndexOf("secret", StringComparison.Ordinal).ShouldEqual(-1);
            tracer.StartActivityTracer.RelatedWarningEvents[0].IndexOf("sensitive", StringComparison.Ordinal).ShouldEqual(-1);
        }

        [TestCase]
        public void UnsupportedPrefetchTelemetryReportsOnlyRequestAuthority()
        {
            const string RequestUrl = "https://user:secret@cache.example:8443/gvfs/prefetch?token=sensitive";
            MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            TestPrefetchRequestor requestor = new TestPrefetchRequestor(
                tracer,
                enlistment,
                HttpStatusCode.NotFound,
                new Uri(RequestUrl));
            GitObjects gitObjects = new GVFSGitObjects(
                new GVFSContext(tracer, new MockFileSystemWithCallbacks(), null, enlistment),
                requestor);

            gitObjects.TryDownloadPrefetchPacks(
                gitProcess: null,
                latestTimestamp: 0,
                trustPackIndexes: false,
                out List<string> _)
                .ShouldEqual(false);

            EventMetadata metadata = tracer.StartActivityTracer.RelatedEventMetadata[0];
            metadata["PrefetchEndpointUrl"].ShouldEqual("cache.example:8443");
        }

        [TestCase]
        public void PrefetchPackTelemetryCorrelatesResponseAndRetrySummary()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            TestPrefetchGitObjects objects = new TestPrefetchGitObjects(tracer, enlistment, requestor);

            objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes).ShouldEqual(true);
            indexes.Count.ShouldEqual(1);
            MockTracer activity = tracer.StartActivityTracer;
            int packIndex = activity.RelatedEventNames.IndexOf("Receiving Pack/Index");
            (packIndex >= 0).ShouldEqual(true);
            EventMetadata pack = activity.RelatedEventMetadata[packIndex];
            pack["ResponseId"].ShouldEqual(requestor.ResponseId);
            pack["RequestId"].ShouldEqual(requestor.RequestId);
            pack["PackBytes"].ShouldEqual(1L);
            ((activity.RelatedEventKeywords[packIndex] & Keywords.Telemetry) != 0).ShouldEqual(true);
            EventMetadata start = tracer.StartMetadata.Single(metadata => metadata != null && metadata.ContainsKey("RequestId"));
            EventMetadata stop = activity.StopMetadata.Single();
            start["RequestId"].ShouldEqual(requestor.RequestId);
            stop["RequestId"].ShouldEqual(requestor.RequestId);
            stop["Success"].ShouldEqual(true);
            tracer.SnapshotRelatedEvents().Any(record => record.Name.StartsWith("NetworkBody", StringComparison.Ordinal))
                .ShouldEqual(false);
        }

        [TestCase]
        public async Task PrefetchHeaderFailureDrainsEarlierPackWorkBeforeRetry()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream initialResponse = CreatePrefetchResponse(2);
            using HeaderFailureStream firstResponse = new HeaderFailureStream(initialResponse.ToArray());
            requestor.Streams.Enqueue(firstResponse);
            requestor.Streams.Enqueue(CreatePrefetchResponse(0));
            TaskCompletionSource<bool> flush = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TestPrefetchGitObjects objects = new TestPrefetchGitObjects(tracer, enlistment, requestor)
            {
                FirstFlush = flush.Task,
            };
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> _));
            try
            {
                await firstResponse.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                requestor.Requests.Count.ShouldEqual(1);
                prefetch.IsCompleted.ShouldEqual(false);
            }
            finally
            {
                flush.TrySetResult(true);
            }

            (await prefetch.WaitAsync(TimeSpan.FromSeconds(5))).ShouldEqual(true);
            requestor.Requests.Count.ShouldEqual(2);
            requestor.Requests[1].Query.ShouldEqual("?lastPackTimestamp=1");
            objects.Moves.ShouldEqual(2);
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void InterruptedResponseAlsoReportsPackFinalizationFailure()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream initial = CreatePrefetchResponse(2);
            requestor.Streams.Enqueue(new HeaderFailureStream(initial.ToArray()));
            requestor.Streams.Enqueue(CreatePrefetchResponse(0));
            TestPrefetchGitObjects objects = new TestPrefetchGitObjects(tracer, enlistment, requestor)
            {
                FirstFlush = Task.FromException(new FileWriteException("pack finalization failed", new IOException("device failure"))),
            };

            objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> _).ShouldEqual(false);
            tracer.StartActivityTracer.RelatedWarningEvents.ShouldContain(
                warning => warning.Contains("pack finalization failed", StringComparison.Ordinal) &&
                    warning.Contains("response was interrupted", StringComparison.Ordinal));
            requestor.Requests.Count.ShouldEqual(1);
            tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"].ShouldEqual(0L);
        }

        [TestCase(".pack")]
        [TestCase(".idx")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void RequiredBarrierFailureStopsPublicationAndNetworkRetries(string extension)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                BarrierFailure = path => path.EndsWith(extension, StringComparison.Ordinal) ? new Win32Exception(112) : null,
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);

            Assert.That(indexes, Is.Empty);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(fileSystem.Writers.All(stream => !stream.CanWrite), Is.True);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(0L));
            Assert.That(tracer.StartActivityTracer.RelatedErrorEvents.Single(), Does.Contain("Win32Exception (112)"));
        }

        [TestCase(".pack")]
        [TestCase(".idx")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void LocalWriteFailureDoesNotFallBackToIndexGeneration(string extension)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                WriteFailure = path => path.EndsWith(extension, StringComparison.Ordinal) ? new IOException("quota exceeded") : null,
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);

            Assert.That(indexes, Is.Empty);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void LocalIndexBarrierFailureFailsIndexPackBeforePublication()
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess gitProcess = new MockGitProcess();
            gitProcess.SetExpectedCommandResult("index-pack ", () => new GitProcess.Result("", "", 0), matchPrefix: true);
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                BarrierFailure = _ => new Win32Exception(5),
            };
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, new MockGVFSEnlistment()), null);

            GitProcess.Result result = objects.IndexPackFile("mock:\\pack.pack", gitProcess);

            Assert.That(result.ExitCodeIsFailure, Is.True);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(tracer.RelatedWarningEvents.Any(warning => warning.Contains("Win32Exception (5)", StringComparison.Ordinal)), Is.True);
            Assert.That(fileSystem.Writers.All(stream => !stream.CanWrite), Is.True);
            Assert.That(fileSystem.DeletedPaths, Does.Not.Contain("mock:\\pack.idx"));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void CloseFailureStopsPublication()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            CompletionFileSystem fileSystem = new CompletionFileSystem { CloseFailure = new IOException("close failed") };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);

            Assert.That(indexes, Is.Empty);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void SuppliedIndexNetworkFailureStillBuildsAnIndexAndRetriesAfterTheAcceptedPack()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(1);
            requestor.Streams.Enqueue(new IndexFailureStream(response.ToArray()));
            requestor.Streams.Enqueue(CreatePrefetchResponse(0));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.True);

            Assert.That(indexes, Has.Count.EqualTo(1));
            Assert.That(objects.IndexCalls, Is.EqualTo(1));
            Assert.That(requestor.Requests, Has.Count.EqualTo(2));
            Assert.That(requestor.Requests[1].Query, Is.EqualTo("?lastPackTimestamp=1"));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void WriteFailurePreservesSourceCloseAndCleanupErrors()
        {
            using MockTracer tracer = new MockTracer();
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                CloseFailure = new IOException("close failed"),
                DeleteFailure = new IOException("cleanup failed"),
            };
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, new MockGVFSEnlistment()), null);
            using Stream source = new FailedReadStream();

            Assert.That(objects.TryWriteTempFile(tracer, source, "mock:\\pack.pack", out long _, out Task completion), Is.False);
            AggregateException failure = Assert.ThrowsAsync<AggregateException>(async () => await completion);

            Assert.That(failure.ToString(), Does.Contain("source failed").And.Contain("close failed").And.Contain("cleanup failed"));
            Assert.That(fileSystem.Writers.Single().CanWrite, Is.False);
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void FailedLaterPackDoesNotAdvanceTheAcceptedCheckpoint()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(2, 2));
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                BarrierFailure = path => path.Contains("prefetch-2-", StringComparison.Ordinal) ? new Win32Exception(112) : null,
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);

            Assert.That(indexes, Has.Count.EqualTo(1));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(2));
            Assert.That(fileSystem.Moves.All(path => path.Contains("prefetch-1-", StringComparison.Ordinal)), Is.True);
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(1L));
        }

        [TestCase]
        public void CanceledPackCompletionDoesNotPublishOrReportSuccess()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            TestPrefetchGitObjects objects = new TestPrefetchGitObjects(tracer, enlistment, requestor)
            {
                FirstFlush = Task.FromCanceled(new CancellationToken(canceled: true)),
            };

            Assert.Throws<TaskCanceledException>(() => objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> _));

            Assert.That(objects.Moves, Is.Zero);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
        }

        [TestCase]
        public async Task LocalIndexGenerationWaitsForPackCompletion()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            using ManualResetEventSlim release = new ManualResetEventSlim();
            TaskCompletionSource<bool> entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = _ =>
                {
                    entered.TrySetResult(true);
                    Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
                },
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, false, out List<string> _));
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(objects.IndexCalls, Is.Zero);
                Assert.That(fileSystem.Writers.Single().CanWrite, Is.True);
            }
            finally
            {
                release.Set();
            }

            Assert.That(await prefetch.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(objects.IndexCalls, Is.EqualTo(1));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(2));
        }

        [TestCase]
        public async Task EarlierBarrierDoesNotBlockLaterDownloads()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(2, 2));
            using ManualResetEventSlim release = new ManualResetEventSlim();
            TaskCompletionSource<bool> laterPack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = path =>
                {
                    if (path.Contains("prefetch-1-", StringComparison.Ordinal) && path.EndsWith(".pack", StringComparison.Ordinal))
                    {
                        Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
                    }
                    else if (path.Contains("prefetch-2-", StringComparison.Ordinal))
                    {
                        laterPack.TrySetResult(true);
                    }
                },
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> _));
            try
            {
                await laterPack.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(prefetch.IsCompleted, Is.False);
            }
            finally
            {
                release.Set();
            }

            Assert.That(await prefetch.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(4));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void SinglePackWritePropagatesAnAsynchronousBarrierFailure()
        {
            using MockTracer tracer = new MockTracer();
            Win32Exception nativeFailure = new Win32Exception(112);
            CompletionFileSystem fileSystem = new CompletionFileSystem { BarrierFailure = _ => nativeFailure };
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, new MockGVFSEnlistment()), null);
            using MemoryStream source = new MemoryStream(new byte[] { 1 });

            FileWriteException failure = Assert.Throws<FileWriteException>(() => objects.WriteTempPackFile(source));

            Assert.That(failure.InnerException, Is.SameAs(nativeFailure));
            Assert.That(fileSystem.Writers.Single().CanWrite, Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void PackConsumersDoNotRetryLocalCompletionFailures(bool batch)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment)
            {
                ContentType = GVFSConstants.MediaTypes.PackFileMediaType,
            };
            requestor.Streams.Enqueue(new MemoryStream(new byte[] { 1 }));
            CompletionFileSystem fileSystem = new CompletionFileSystem { BarrierFailure = _ => new Win32Exception(112) };
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, enlistment), requestor);
            if (batch)
            {
                using BlockingCollection<string> input = new BlockingCollection<string>();
                using BlockingCollection<string> output = new BlockingCollection<string>();
                input.Add(RealSha);
                input.CompleteAdding();
                BatchObjectDownloadStage stage = new BatchObjectDownloadStage(1, 1, input, output, tracer, enlistment, requestor, objects);
                stage.Start();
                stage.WaitForCompletion();
                Assert.That(stage.HasFailures, Is.True);
                Assert.That(stage.AvailablePacks, Is.Empty);
            }
            else
            {
                Assert.That(objects.TryDownloadCommit(RealSha), Is.False);
            }

            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            Assert.That(fileSystem.Moves, Is.Empty);
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void TemporaryPackCancellationPropagatesWithoutAFailureWarning()
        {
            using MockTracer tracer = new MockTracer();
            MockFileSystemWithCallbacks filesystem = new MockFileSystemWithCallbacks
            {
                OnOpenFileStream = (path, mode, access) => new MemoryStream(),
                OnFileExists = path => false,
            };
            GitObjects objects = new GVFSGitObjects(
                new GVFSContext(tracer, filesystem, null, new MockGVFSEnlistment()), null);
            using Stream canceled = new CanceledReadStream();

            Assert.Throws<OperationCanceledException>(() => objects.TryWriteTempFile(
                tracer, canceled, "mock:\\canceled.pack", out long _, out Task _, throwOnError: false));
            tracer.RelatedWarningEvents.Count.ShouldEqual(0);
        }

        private sealed class CanceledReadStream : MemoryStream
        {
            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new OperationCanceledException();
            }
        }

        private static MemoryStream CreatePrefetchResponse(ushort declaredPacks, int actualPacks = 1)
        {
            MemoryStream response = new MemoryStream();
            using (BinaryWriter writer = new BinaryWriter(response, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(new byte[] { (byte)'G', (byte)'P', (byte)'R', (byte)'E', (byte)' ', 1 });
                writer.Write(declaredPacks);
                for (int i = 0; i < Math.Min(declaredPacks, actualPacks); i++)
                {
                    writer.Write((long)i + 1);
                    writer.Write(1L);
                    writer.Write(1L);
                    writer.Write((byte)1);
                    writer.Write((byte)2);
                }
            }

            response.Position = 0;
            return response;
        }

        private sealed class FailedReadStream : MemoryStream
        {
            public override int Read(byte[] buffer, int offset, int count) => throw new IOException("source failed");
        }

        private sealed class IndexFailureStream : MemoryStream
        {
            public IndexFailureStream(byte[] data) : base(data)
            {
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (this.Position == 33)
                {
                    throw new IOException("index network read failed");
                }

                return base.ReadAsync(buffer, cancellationToken);
            }
        }

        private class CompletionFileSystem : PrefetchFileSystem
        {
            private readonly Dictionary<string, byte[]> files = new Dictionary<string, byte[]>();

            public CompletionFileSystem()
            {
                this.OnFileExists = path =>
                {
                    lock (this.files)
                    {
                        return this.files.ContainsKey(path);
                    }
                };
                this.OnOpenFileStream = (path, mode, access) =>
                {
                    if (access == FileAccess.Read)
                    {
                        lock (this.files)
                        {
                            return new MemoryStream(this.files[path]);
                        }
                    }

                    CompletionWriteStream stream = new CompletionWriteStream(path, this);
                    lock (this.files)
                    {
                        this.files[path] = Array.Empty<byte>();
                        this.Writers.Add(stream);
                    }

                    return stream;
                };
                this.OnMoveFile = (source, target) =>
                {
                    lock (this.files)
                    {
                        this.Moves.Add(target);
                    }
                };
            }

            public Func<string, Exception> BarrierFailure { get; set; }
            public Func<string, Exception> WriteFailure { get; set; }
            public Action<string> Barrier { get; set; }
            public Exception CloseFailure { get; set; }
            public Exception DeleteFailure { get; set; }
            public List<CompletionWriteStream> Writers { get; } = new List<CompletionWriteStream>();
            public List<string> Moves { get; } = new List<string>();
            public List<string> DeletedPaths { get; } = new List<string>();

            public override void FlushFileBuffers(Stream stream)
            {
                string path = ((CompletionWriteStream)stream).Path;
                this.Barrier?.Invoke(path);
                Exception failure = this.BarrierFailure?.Invoke(path);
                if (failure != null)
                {
                    throw failure;
                }
            }

            public override void DeleteFile(string path)
            {
                if (this.DeleteFailure != null)
                {
                    throw this.DeleteFailure;
                }

                lock (this.files)
                {
                    this.DeletedPaths.Add(path);
                    this.files.Remove(path);
                }
            }

            public class CompletionWriteStream : MemoryStream
            {
                private readonly CompletionFileSystem fileSystem;
                private bool closed;

                public CompletionWriteStream(string path, CompletionFileSystem fileSystem)
                {
                    this.Path = path;
                    this.fileSystem = fileSystem;
                }

                public string Path { get; }

                public override void Write(byte[] buffer, int offset, int count)
                {
                    Exception failure = this.fileSystem.WriteFailure?.Invoke(this.Path);
                    if (failure != null)
                    {
                        throw failure;
                    }

                    base.Write(buffer, offset, count);
                }

                protected override void Dispose(bool disposing)
                {
                    if (!this.closed)
                    {
                        this.closed = true;
                        lock (this.fileSystem.files)
                        {
                            this.fileSystem.files[this.Path] = this.ToArray();
                        }

                        base.Dispose(disposing);
                        if (this.fileSystem.CloseFailure != null)
                        {
                            throw this.fileSystem.CloseFailure;
                        }
                    }
                }
            }
        }

        private class CompletingPrefetchGitObjects : GVFSGitObjects
        {
            private int indexCalls;

            public CompletingPrefetchGitObjects(MockTracer tracer, MockGVFSEnlistment enlistment,
                GitObjectsHttpRequestor requestor, CompletionFileSystem fileSystem)
                : base(new GVFSContext(tracer, fileSystem, null, enlistment), requestor)
            {
            }

            public int IndexCalls => this.indexCalls;

            public override GitProcess.Result IndexPackFile(string packfilePath, GitProcess gitProcess)
            {
                Interlocked.Increment(ref this.indexCalls);
                return new GitProcess.Result("", "", 0);
            }

            public override string[] ReadPackFileNames(string packFolderPath, string prefixFilter = "") => Array.Empty<string>();
        }

        private class HeaderFailureStream : MemoryStream
        {
            public HeaderFailureStream(byte[] data) : base(data)
            {
            }

            public TaskCompletionSource<bool> Failed { get; } = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (this.Position == this.Length)
                {
                    this.Failed.TrySetResult(true);
                    throw new IOException("Next prefetch header failed");
                }

                return base.ReadAsync(buffer, cancellationToken);
            }
        }

        private class StreamingPrefetchRequestor : GitObjectsHttpRequestor
        {
            public StreamingPrefetchRequestor(MockTracer tracer, MockGVFSEnlistment enlistment)
                : base(tracer, enlistment, new CacheServerInfo("mock://cache/server", "cache"), new RetryConfig(1))
            {
            }

            public Queue<Stream> Streams { get; } = new Queue<Stream>();
            public List<Uri> Requests { get; } = new List<Uri>();
            public string ResponseId { get; private set; }
            public long RequestId { get; private set; }
            public string ContentType { get; set; } = GVFSConstants.MediaTypes.PrefetchPackFilesAndIndexesMediaType;

            protected override GitEndPointResponseData SendProtocolRequest(
                RetryConfig retryConfig,
                long requestId, Uri requestUri, HttpMethod httpMethod, string requestContent,
                CancellationToken cancellationToken, MediaTypeWithQualityHeaderValue acceptType = null)
            {
                this.RequestId = requestId;
                this.Requests.Add(requestUri);
                GitEndPointResponseData response = new GitEndPointResponseData(
                    HttpStatusCode.OK, this.ContentType,
                    new HttpResponseStream(this.Streams.Dequeue(), this.RetryConfig.ReadTimeout,
                        cancellationToken, this.Tracer, new EventMetadata { { "RequestId", requestId } }),
                    null, null);
                this.ResponseId = response.ResponseId;
                return response;
            }
        }

        private class TestPrefetchGitObjects : GVFSGitObjects
        {
            private int moves;
            private int writes;

            public TestPrefetchGitObjects(MockTracer tracer, MockGVFSEnlistment enlistment, GitObjectsHttpRequestor requestor)
                : this(tracer, enlistment, requestor, new PrefetchFileSystem())
            {
            }

            private TestPrefetchGitObjects(MockTracer tracer, MockGVFSEnlistment enlistment,
                GitObjectsHttpRequestor requestor, MockFileSystemWithCallbacks filesystem)
                : base(new GVFSContext(tracer, filesystem, null, enlistment), requestor)
            {
                filesystem.OnOpenFileStream = (path, mode, access) => new MemoryStream();
                filesystem.OnMoveFile = (source, target) => Interlocked.Increment(ref this.moves);
                filesystem.OnFileExists = path => false;
            }

            public Task FirstFlush { get; set; } = Task.CompletedTask;
            public int Moves => this.moves;

            public override bool TryWriteTempFile(ITracer tracer, Stream source, string tempFilePath,
                out long fileLength, out Task flushTask, bool throwOnError = false)
            {
                fileLength = source.Length;
                source.CopyTo(Stream.Null);
                flushTask = ++this.writes == 1 ? this.FirstFlush : Task.CompletedTask;
                return true;
            }

            public override string[] ReadPackFileNames(string packFolderPath, string prefixFilter = "") => Array.Empty<string>();
        }

        private class PrefetchFileSystem : MockFileSystemWithCallbacks
        {
            public override void MoveAndOverwriteFile(string sourceFileName, string destinationFileName)
            {
                this.OnMoveFile(sourceFileName, destinationFileName);
            }
        }

        private Stream OnOpenFileStream(string path, FileMode mode, FileAccess access)
        {
            this.openedPaths.Add(path);

            if (this.pathsToData.TryGetValue(path, out MemoryStream stream))
            {
                this.pathsToData[path] = new MemoryStream(stream.ToArray());
            }
            else
            {
                this.pathsToData[path] = new MemoryStream();
            }

            return this.pathsToData[path];
        }

        private bool OnFileExists(string path)
        {
            return this.pathsToData.TryGetValue(path, out _);
        }

        private class TestPrefetchRequestor : GitObjectsHttpRequestor
        {
            private readonly HttpStatusCode statusCode;
            private readonly Uri requestUri;

            public TestPrefetchRequestor(
                ITracer tracer,
                Enlistment enlistment,
                HttpStatusCode statusCode,
                Uri requestUri)
                : base(tracer, enlistment, new CacheServerInfo("https://cache.example/server", "cache"), new RetryConfig(0))
            {
                this.statusCode = statusCode;
                this.requestUri = requestUri;
            }

            public override RetryWrapper<GitObjectTaskResult>.InvocationResult TrySendProtocolRequest(
                long requestId,
                Func<int, GitEndPointResponseData, RetryWrapper<GitObjectTaskResult>.CallbackResult> onSuccess,
                Action<RetryWrapper<GitObjectTaskResult>.ErrorEventArgs> onFailure,
                HttpMethod method,
                Func<Uri> endPointGenerator,
                Func<string> requestBodyGenerator,
                CancellationToken cancellationToken,
                MediaTypeWithQualityHeaderValue acceptType = null,
                bool retryOnFailure = true,
                Func<Uri> fallbackEndPointGenerator = null,
                RetryConfig retryConfig = null)
            {
                return new RetryWrapper<GitObjectTaskResult>.InvocationResult(
                    tryCount: 1,
                    new GitObjectsHttpException(this.statusCode, "Test failure"),
                    new GitObjectTaskResult(this.statusCode, this.requestUri));
            }
        }
    }
}
