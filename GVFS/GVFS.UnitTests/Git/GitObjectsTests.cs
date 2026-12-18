using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Maintenance;
using GVFS.Common.Prefetch.Pipeline;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.FileSystem;
using GVFS.UnitTests.Mock.Git;
using GVFS.UnitTests.Prefetch;
using NUnit.Framework;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace GVFS.UnitTests.Git
{
    [TestFixture]
    public class GitObjectsTests
    {
        [SetUp]
        public void ResetRetryState() => RetryCircuitBreaker.Reset();

        [TearDown]
        public void ClearRetryState() => RetryCircuitBreaker.Reset();

        [TestCase("header", true)]
        [TestCase("length", true)]
        [TestCase("overflow", true)]
        [TestCase("range", true)]
        [TestCase("tail", true)]
        [TestCase("header", false)]
        [TestCase("tail", false)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void OrdinaryFramingFailureKeepsTheCompletePredecessor(string damage, bool trustIndex)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(2, 2);
            byte[] bytes = response.ToArray();
            switch (damage)
            {
                case "header": bytes = bytes.Take(45).ToArray(); break;
                case "length": BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(42), -1); break;
                case "overflow": BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(42), long.MaxValue - 1); break;
                case "range": BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(34), 253402300800); break;
                case "tail": bytes = bytes.Append((byte)255).ToArray(); break;
            }
            requestor.Streams.Enqueue(new MemoryStream(bytes));
            requestor.Streams.Enqueue(CreatePrefetchResponse(0));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, trustIndex, out List<string> indexes), Is.True);
            Assert.That(indexes, Has.Count.EqualTo(1));
            Assert.That(objects.IndexCalls, Is.EqualTo(trustIndex ? 0 : 1));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(2));
            Assert.That(fileSystem.Paths.Any(path => path.EndsWith(".incomplete", StringComparison.Ordinal)), Is.False);
            Assert.That(requestor.Requests, Has.Count.EqualTo(2));
            Assert.That(requestor.Requests[1].Query, Is.EqualTo("?lastPackTimestamp=1"));
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(1L));
        }

        [Test]
        [Category(CategoryConstants.ExceptionExpected)]
        public void FailedPublicationKeepsItsMarkerWhenTheDestinationPackSurvives()
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess process = new MockGitProcess();
            process.SetExpectedCommandResult("config ", () => new GitProcess.Result("false", "", 0), matchPrefix: true);
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(process);
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(1);
            byte[] bytes = response.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), 20);
            requestor.Streams.Enqueue(new MemoryStream(bytes));
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                MoveFailureForPath = (source, target) => target.EndsWith(".idx", StringComparison.Ordinal)
                    ? new Win32Exception(5, "index publication failed") : null,
                DeleteFailureForPath = path => Path.GetDirectoryName(path) == enlistment.GitPackRoot
                    && path.EndsWith(".pack", StringComparison.Ordinal)
                    ? new IOException("rollback pack deletion blocked") : null,
            };
            string baseline = Path.Combine(enlistment.GitPackRoot, "prefetch-5-existing.pack");
            fileSystem.AddFile(baseline, new byte[] { 1 });
            fileSystem.AddFile(Path.ChangeExtension(baseline, ".idx"), new byte[] { 2 });
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem)
            {
                PackFiles = fileSystem.PackFiles,
            };

            Assert.That(objects.TryDownloadPrefetchPacks(null, 5, true, out List<string> indexes), Is.False);
            Assert.That(indexes, Is.Empty);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            string destination = fileSystem.Moves.Single(path => path.EndsWith(".pack", StringComparison.Ordinal));
            Assert.That(fileSystem.FileExists(destination), Is.True);
            Assert.That(fileSystem.FileExists(Path.ChangeExtension(destination, ".incomplete")), Is.True);
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(5L));

            requestor.Streams.Enqueue(new MemoryStream(new byte[] { 0 }));
            requestor.Streams.Enqueue(new MemoryStream(new byte[] { 0 }));
            using GitRepo repository = new GitRepo(tracer, TestGitConfigReader.FromValues(tracer, new Dictionary<string, string>
            {
                { GVFSConstants.GitConfig.TrustPackIndexes, "false" },
                { GVFSConstants.GitConfig.ValidatePrefetchPacks, "false" },
            }));
            PrefetchStep step = new PrefetchStep(new GVFSContext(tracer, fileSystem, repository, enlistment), objects, requireCacheLock: false);
            Assert.That(step.TryPrefetchCommitsAndTrees(out string _, process), Is.False);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(requestor.Requests, Has.Count.EqualTo(3));
            Assert.That(requestor.Requests.Skip(1).All(uri => uri.Query == "?lastPackTimestamp=5"), Is.True);
            Assert.That(fileSystem.FileExists(Path.ChangeExtension(destination, ".incomplete")), Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void AttemptCleanupPreservesStagingAfterPublicationStarts(bool failIndexMove)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                MoveFailureForPath = (source, target) => target.EndsWith(failIndexMove ? ".idx" : ".pack", StringComparison.Ordinal)
                    ? new IOException("publication transfer failed") : null,
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);
            string[] stagedIndexes = fileSystem.Paths.Where(path => path.Contains("tempPacks", StringComparison.Ordinal)
                && path.EndsWith(".idx", StringComparison.Ordinal)).ToArray();
            Assert.That(stagedIndexes, Has.Length.EqualTo(1));
            Assert.That(fileSystem.DeletedPaths, Does.Not.Contain(stagedIndexes[0]));
            string stagedPack = Path.ChangeExtension(stagedIndexes[0], ".pack");
            Assert.That(fileSystem.FileExists(stagedPack), Is.EqualTo(!failIndexMove));
            Assert.That(fileSystem.DeletedPaths, Does.Not.Contain(stagedPack));
            string marker = Path.Combine(enlistment.GitPackRoot, Path.ChangeExtension(Path.GetFileName(stagedPack), ".incomplete"));
            Assert.That(fileSystem.FileExists(marker), Is.True);
            Assert.That(indexes, Is.Empty);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void WriterSelfCleanupRemainsRetryableDuringAttemptCleanup(bool truncateIndex)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(1);
            requestor.Streams.Enqueue(new MemoryStream(response.ToArray().Take(truncateIndex ? 33 : 32).ToArray()));
            requestor.Streams.Enqueue(CreatePrefetchResponse(0));
            CompletionFileSystem fileSystem = new CompletionFileSystem { ThrowOnMissingAttributes = true };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.True);
            Assert.That(requestor.Requests, Has.Count.EqualTo(2));
            Assert.That(requestor.Requests[1].Query, Is.EqualTo("?lastPackTimestamp=0"));
            Assert.That(fileSystem.Paths.Any(path => path.Contains("tempPacks", StringComparison.Ordinal)), Is.False);
            Assert.That(tracer.StartActivityTracer.RelatedWarningEvents.Any(
                warning => warning.Contains("\"Phase\":\"StagingCleanup\"", StringComparison.Ordinal)), Is.False);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(indexes, Is.Empty);
        }

        [Test]
        [Category(CategoryConstants.ExceptionExpected)]
        public void OrdinaryTransferCleanupFailureStopsRetryButKeepsTheAcceptedPrefix()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(2, 2);
            requestor.Streams.Enqueue(new WaitAtOffsetStream(
                response.ToArray(), 59, Task.FromException(new IOException("second index transfer reset"))));
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                DeleteFailureForPath = path => Path.GetFileName(path).StartsWith("prefetch-2-", StringComparison.Ordinal)
                    && path.EndsWith(".pack", StringComparison.Ordinal) ? new IOException("cleanup sharing violation") : null,
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            Assert.That(indexes, Has.Count.EqualTo(1));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(2));
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(1L));
            Assert.That(tracer.StartActivityTracer.RelatedErrorEvents.Single(),
                Does.Contain("second index transfer reset").And.Contain("cleanup sharing violation"));
        }

        [TestCase(false, true, true, true, true, 0)]
        [TestCase(true, false, false, true, true, 0)]
        [TestCase(true, true, false, true, false, 0)]
        [TestCase(true, false, true, true, true, 1)]
        [TestCase(true, true, true, false, false, 0)]
        [TestCase(true, false, true, false, true, 1)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void PrefetchContentChecksRespectTheGateAndTrustPolicy(
            bool validate, bool damagePack, bool damageIndex, bool trustIndex, bool success, int indexCalls)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            PackTestData data = PackTestData.Create();
            if (damagePack) data.Pack[12] ^= 1;
            if (damageIndex) data.Index[data.Index.Length - 1] ^= 1;
            requestor.Streams.Enqueue(CreateValidatedPrefetchResponse(1, data));
            requestor.Streams.Enqueue(CreateValidatedPrefetchResponse(1, data));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, trustIndex, out List<string> indexes, validate), Is.EqualTo(success));
            Assert.That(objects.IndexCalls, Is.EqualTo(indexCalls));
            Assert.That(indexes, Has.Count.EqualTo(success ? 1 : 0));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(success ? 2 : 0));
            EventMetadata completion = tracer.StartActivityTracer.StopMetadata.Single();
            Assert.That(completion["ValidatePackContents"], Is.EqualTo(validate));
            Assert.That(completion["trustPackIndexes"], Is.EqualTo(trustIndex));
            Assert.That(completion["SuppliedIndexFallbacks"], Is.EqualTo(validate && trustIndex && damageIndex && !damagePack ? 1L : 0L));
            Assert.That(completion["LatestPrefetchPackTimestamp"], Is.EqualTo(success ? 1L : 0L));
            if (validate && damagePack)
            {
                Assert.That(tracer.StartActivityTracer.RelatedWarningEvents.Any(
                    warning => warning.Contains("\"Phase\":\"PackValidation\"", StringComparison.Ordinal)), Is.True);
                Assert.That(fileSystem.Paths.Any(path => path.Contains("tempPacks", StringComparison.Ordinal)), Is.False);
                Assert.That(fileSystem.DeletedPaths.Count(
                    path => path.Contains("tempPacks", StringComparison.Ordinal) && path.EndsWith(".pack", StringComparison.Ordinal)), Is.EqualTo(2));
                Assert.That(fileSystem.DeletedPaths.Count(
                    path => path.Contains("tempPacks", StringComparison.Ordinal) && path.EndsWith(".idx", StringComparison.Ordinal)), Is.EqualTo(trustIndex ? 2 : 0));
            }
        }

        [TestCase(0, false)]
        [TestCase(0, true)]
        [TestCase(1, false)]
        [TestCase(1, true)]
        [TestCase(2, false)]
        [TestCase(2, true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void SurplusResponseBytesNeverPublishTheLastPair(int indexMode, bool validate)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            PackTestData pair = PackTestData.Create();
            using MemoryStream response = CreateValidatedPrefetchResponse(1, pair);
            byte[] bytes = response.ToArray();
            if (indexMode == 2)
            {
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), -1);
                bytes = bytes.Take(32 + pair.Pack.Length).ToArray();
            }
            bytes = bytes.Append((byte)255).ToArray();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(new MemoryStream(bytes));
            requestor.Streams.Enqueue(new MemoryStream(bytes));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, indexMode != 1, out List<string> indexes, validate), Is.False);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(indexes, Is.Empty);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(0L));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void MismatchedCompleteIndexUsesOnlyTheControlledRecoveryPath(bool cleanupFails, bool misleadingExistence)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            PackTestData pair = new PackTestData(PackTestData.Create().Pack, PackTestData.Create(1).Index);
            requestor.Streams.Enqueue(CreateValidatedPrefetchResponse(1, pair));
            bool deletedBeforeGeneration = false;
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                DeleteFailureForPath = path => cleanupFails && path.Contains("tempPacks", StringComparison.Ordinal)
                    && path.EndsWith(".idx", StringComparison.Ordinal)
                    ? new IOException("validation cleanup failed") : null,
            };
            if (misleadingExistence)
            {
                fileSystem.OnFileExists = path => !path.Contains("tempPacks", StringComparison.Ordinal)
                    && fileSystem.Paths.Contains(path);
            }
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem)
            {
                IndexResult = path =>
                {
                    deletedBeforeGeneration = fileSystem.DeletedPaths.Contains(Path.ChangeExtension(path, ".idx"));
                    return new GitProcess.Result("", "", 0);
                },
            };
            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes, validatePackContents: true), Is.EqualTo(!cleanupFails));
            Assert.That(objects.IndexCalls, Is.EqualTo(cleanupFails ? 0 : 1));
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            Assert.That(indexes, Has.Count.EqualTo(cleanupFails ? 0 : 1));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(cleanupFails ? 0 : 2));
            if (!cleanupFails) Assert.That(deletedBeforeGeneration, Is.True);
            string warning = tracer.StartActivityTracer.RelatedWarningEvents.Single(
                value => value.Contains("\"Phase\":\"SuppliedIndexValidation\"", StringComparison.Ordinal));
            Assert.That(warning, Does.Contain("\"ValidationStatus\":\"Malformed\""));
            Assert.That(warning, Does.Contain(cleanupFails ? "\"RecoveryAction\":\"AbortLocalIO\"" : "\"RecoveryAction\":\"GenerateLocalIndex\""));
            if (cleanupFails) Assert.That(warning, Does.Contain("validation cleanup failed"));
        }

        [TestCase(2, 10L, false)]
        [TestCase(2, 20L, false)]
        [TestCase(12, 10L, false)]
        [TestCase(2, 10L, true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public async Task TimestampDisorderNeverPublishesOrBecomesTheNextInvocationCheckpoint(int packCount, long lastTimestamp, bool invalidLastLength)
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess process = new MockGitProcess();
            process.SetExpectedCommandResult("config ", () => new GitProcess.Result("false", "", 0), matchPrefix: true);
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(process);
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse((ushort)packCount, packCount);
            byte[] bytes = response.ToArray();
            for (int i = 0; i < packCount; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8 + (26 * i)), i == packCount - 1 ? lastTimestamp : 20 + i);
            }
            if (invalidLastLength) BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16 + (26 * (packCount - 1))), -1);
            requestor.Streams.Enqueue(new MemoryStream(bytes));
            requestor.Streams.Enqueue(new MemoryStream(bytes));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            string baseline = Path.Combine(enlistment.GitPackRoot, "prefetch-5-existing.pack");
            fileSystem.AddFile(baseline, new byte[] { 1 });
            fileSystem.AddFile(Path.ChangeExtension(baseline, ".idx"), new byte[] { 2 });
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem)
            {
                PackFiles = fileSystem.PackFiles,
            };
            Task<bool> first = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 5, true, out List<string> indexes)
                ? throw new AssertionException("A disordered response succeeded.") : indexes.Count == 0);
            Assert.That(await first.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(fileSystem.Paths.Any(path => path.Contains("tempPacks", StringComparison.Ordinal)), Is.False);
            Assert.That(requestor.Requests[1].Query, Is.EqualTo("?lastPackTimestamp=5"));
            Assert.That(fileSystem.Paths.Any(path => path.EndsWith(".incomplete", StringComparison.Ordinal)), Is.False);
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(5L));

            requestor.Streams.Enqueue(new MemoryStream(new byte[] { 0 }));
            requestor.Streams.Enqueue(new MemoryStream(new byte[] { 0 }));
            using GitRepo repository = new GitRepo(tracer, TestGitConfigReader.FromValues(tracer, new Dictionary<string, string>
            {
                { GVFSConstants.GitConfig.TrustPackIndexes, "false" },
                { GVFSConstants.GitConfig.ValidatePrefetchPacks, "false" },
            }));
            PrefetchStep step = new PrefetchStep(new GVFSContext(tracer, fileSystem, repository, enlistment), objects, requireCacheLock: false);
            Assert.That(step.TryPrefetchCommitsAndTrees(out string _, enlistment.CreateGitProcess()), Is.False);
            Assert.That(requestor.Requests.Skip(2).All(uri => uri.Query == "?lastPackTimestamp=5"), Is.True);
            Assert.That(fileSystem.Paths.Any(path => path.EndsWith(".incomplete", StringComparison.Ordinal)), Is.False);
        }

        [Test]
        public async Task CompletePairsStayUnpublishedUntilResponseParsingEnds()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(2, 2);
            TaskCompletionSource<bool> release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using WaitAtOffsetStream stream = new WaitAtOffsetStream(response.ToArray(), 34, release.Task);
            requestor.Streams.Enqueue(stream);
            TestPrefetchGitObjects objects = new TestPrefetchGitObjects(tracer, enlistment, requestor);
            List<string> indexes = null;
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, true, out indexes));
            bool succeeded = false;
            try
            {
                await stream.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(objects.Moves, Is.Zero);
                Assert.That(prefetch.IsCompleted, Is.False);
            }
            finally
            {
                release.TrySetResult(true);
                succeeded = await prefetch.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.That(succeeded, Is.True);
            Assert.That(objects.Moves, Is.EqualTo(4));
            Assert.That(indexes, Has.Count.EqualTo(2));
        }

        [Test]
        [Category(CategoryConstants.ExceptionExpected)]
        public async Task RawPackCompletionFailureCannotOrphanThisAttemptsSuppliedIndex()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            TaskCompletionSource<bool> indexOpened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> indexBarrierEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> packCleaned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> indexClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> releaseIndex = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int prematureIndexDeletion = 0;
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                WriterOpened = path =>
                {
                    if (path.EndsWith(".idx", StringComparison.Ordinal)) indexOpened.TrySetResult(true);
                },
                Barrier = path =>
                {
                    if (path.EndsWith(".pack", StringComparison.Ordinal))
                        indexOpened.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                    else if (path.EndsWith(".idx", StringComparison.Ordinal))
                    {
                        indexBarrierEntered.TrySetResult(true);
                        releaseIndex.Task.GetAwaiter().GetResult();
                    }
                },
                BarrierFailure = path => path.EndsWith(".pack", StringComparison.Ordinal) ? new Win32Exception(112) : null,
                FileDeleted = path =>
                {
                    if (path.EndsWith(".pack", StringComparison.Ordinal)) packCleaned.TrySetResult(true);
                    if (path.EndsWith(".idx", StringComparison.Ordinal) && !indexClosed.Task.IsCompleted)
                        Interlocked.Exchange(ref prematureIndexDeletion, 1);
                },
                WriterClosed = path =>
                {
                    if (path.EndsWith(".idx", StringComparison.Ordinal)) indexClosed.TrySetResult(true);
                },
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            List<string> indexes = null;
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, true, out indexes));
            bool succeeded = true;
            try
            {
                await Task.WhenAll(indexBarrierEntered.Task, packCleaned.Task).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(prefetch.IsCompleted, Is.False);
                Assert.That(fileSystem.DeletedPaths.Any(path => path.EndsWith(".idx", StringComparison.Ordinal)), Is.False);
            }
            finally
            {
                releaseIndex.TrySetResult(true);
                succeeded = (await Task.WhenAll(prefetch, indexClosed.Task).WaitAsync(TimeSpan.FromSeconds(10)))[0];
            }
            Assert.That(succeeded, Is.False);
            Assert.That(indexOpened.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(Volatile.Read(ref prematureIndexDeletion), Is.Zero);
            Assert.That(fileSystem.Paths.Any(path => path.Contains("tempPacks", StringComparison.Ordinal)), Is.False);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(indexes, Is.Empty);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
        }

        [Test]
        [Category(CategoryConstants.ExceptionExpected)]
        public void AttemptCleanupPreservesAFileThatFailedExclusiveCreation()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            byte[] existing = new byte[] { 7, 8, 9 };
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                CollisionForPath = path => path.EndsWith(".idx", StringComparison.Ordinal) ? existing : null,
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);
            string collision = fileSystem.Paths.Single();
            Assert.That(collision.EndsWith(".idx", StringComparison.Ordinal), Is.True);
            using Stream unchanged = fileSystem.OpenFileStream(collision, FileMode.Open, FileAccess.Read, FileShare.Read, false);
            using MemoryStream copy = new MemoryStream();
            unchanged.CopyTo(copy);
            Assert.That(copy.ToArray(), Is.EqualTo(existing));
            Assert.That(fileSystem.DeletedPaths, Does.Not.Contain(collision));
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(indexes, Is.Empty);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
        }

        [TestCase(".pack")]
        [TestCase(".idx")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void RejectedAttemptCleanupFailuresAreObservableAndTerminal(string extension)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(3, 3);
            byte[] bytes = response.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(60), 0);
            requestor.Streams.Enqueue(new MemoryStream(bytes));
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                DeleteFailureForPath = path => path.Contains("tempPacks", StringComparison.Ordinal)
                    && path.EndsWith(extension, StringComparison.Ordinal) ? new IOException("staging deletion denied") : null,
            };
            fileSystem.OnFileExists = _ => false;
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(indexes, Is.Empty);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            Assert.That(tracer.StartActivityTracer.RelatedWarningEvents.Count(
                warning => warning.Contains("\"Phase\":\"StagingCleanup\"", StringComparison.Ordinal)
                    && warning.Contains("\"RecoveryAction\":\"AbortLocalIO\"", StringComparison.Ordinal)
                    && warning.Contains("staging deletion denied", StringComparison.Ordinal)), Is.EqualTo(2));
            string[] remaining = fileSystem.Paths.Where(path => path.Contains("tempPacks", StringComparison.Ordinal)).ToArray();
            Assert.That(remaining, Has.Length.EqualTo(2));
            Assert.That(remaining.All(path => path.EndsWith(extension, StringComparison.Ordinal)), Is.True);
            string otherExtension = extension == ".pack" ? ".idx" : ".pack";
            Assert.That(fileSystem.DeletedPaths.Count(path => path.Contains("tempPacks", StringComparison.Ordinal)
                && path.EndsWith(otherExtension, StringComparison.Ordinal)), Is.EqualTo(2));
            string error = tracer.StartActivityTracer.RelatedErrorEvents.Single();
            foreach (string path in remaining) Assert.That(error, Does.Contain(Path.GetFileName(path)));
        }

        [Test]
        [Category(CategoryConstants.ExceptionExpected)]
        public async Task InvalidIndexRecoveryBoundsProcessesWithoutHoldingWriterAdmission()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            PackTestData pair = PackTestData.Create();
            pair.Index[pair.Index.Length - 1] ^= 1;
            requestor.Streams.Enqueue(CreateValidatedPrefetchResponse(1, Enumerable.Repeat(pair, 12).ToArray()));
            TaskCompletionSource<bool> started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> validationEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> releaseValidation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> allValidated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ConcurrentDictionary<string, int> opens = new ConcurrentDictionary<string, int>();
            object peakLock = new object();
            int active = 0;
            int writers = 0;
            int peak = 0;
            int activeValidations = 0;
            int validationPeak = 0;
            int indexValidations = 0;
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                WriterOpened = path =>
                {
                    if ((path.EndsWith(".pack", StringComparison.Ordinal) || path.EndsWith(".idx", StringComparison.Ordinal))
                        && Interlocked.Increment(ref writers) == 24) received.TrySetResult(true);
                },
                ReadFailureForPath = path =>
                {
                    if (opens.AddOrUpdate(path, 1, (_, count) => count + 1) != 2) return null;
                    if (path.EndsWith(".pack", StringComparison.Ordinal))
                    {
                        int count = Interlocked.Increment(ref activeValidations);
                        lock (peakLock) validationPeak = Math.Max(validationPeak, count);
                        if (count == 2) validationEntered.TrySetResult(true);
                        try { releaseValidation.Task.GetAwaiter().GetResult(); }
                        finally { Interlocked.Decrement(ref activeValidations); }
                    }
                    else if (path.EndsWith(".idx", StringComparison.Ordinal) && Interlocked.Increment(ref indexValidations) == 12)
                    {
                        allValidated.TrySetResult(true);
                    }
                    return null;
                },
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem)
            {
                IndexResult = _ =>
                {
                    int count = Interlocked.Increment(ref active);
                    lock (peakLock) peak = Math.Max(peak, count);
                    if (count == 2) started.TrySetResult(true);
                    try { release.Task.GetAwaiter().GetResult(); }
                    finally { Interlocked.Decrement(ref active); }
                    return new GitProcess.Result("", "", 0);
                },
            };
            using MockTracer validationTracer = new MockTracer();
            using StreamingPrefetchRequestor validationRequestor = new StreamingPrefetchRequestor(validationTracer, enlistment);
            validationRequestor.Streams.Enqueue(CreateValidatedPrefetchResponse(1, PackTestData.Create()));
            CompletingPrefetchGitObjects validationObjects = new CompletingPrefetchGitObjects(
                validationTracer, enlistment, validationRequestor, new CompletionFileSystem());
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> _, validatePackContents: true));
            Task<bool> validationOnly = null;
            bool succeeded = false;
            try
            {
                await Task.WhenAll(validationEntered.Task, received.Task).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(activeValidations, Is.EqualTo(2));
                Assert.That(objects.IndexCalls, Is.Zero);
                releaseValidation.TrySetResult(true);
                await Task.WhenAll(started.Task, allValidated.Task).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(objects.IndexCalls, Is.EqualTo(2));
                Assert.That(active, Is.EqualTo(2));
                Assert.That(prefetch.IsCompleted, Is.False);
                validationOnly = Task.Run(() => validationObjects.TryDownloadPrefetchPacks(
                    null, 0, true, out List<string> _, validatePackContents: true));
                Assert.That(await validationOnly.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
                Assert.That(validationObjects.IndexCalls, Is.Zero);
            }
            finally
            {
                releaseValidation.TrySetResult(true);
                release.TrySetResult(true);
                succeeded = await prefetch.WaitAsync(TimeSpan.FromSeconds(10));
                if (validationOnly != null) await validationOnly.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.That(succeeded, Is.True);
            Assert.That(peak, Is.EqualTo(2));
            Assert.That(validationPeak, Is.EqualTo(2));
            Assert.That(objects.IndexCalls, Is.EqualTo(12));
        }

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void IncompleteIndexFramingNeverPublishesTheCurrentPair(bool trustIndex, bool validate)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreateValidatedPrefetchResponse(1, PackTestData.Create());
            byte[] truncated = response.ToArray().SkipLast(1).ToArray();
            requestor.Streams.Enqueue(new MemoryStream(truncated));
            requestor.Streams.Enqueue(new MemoryStream(truncated));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, trustIndex, out List<string> indexes, validate), Is.False);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(indexes, Is.Empty);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(0L));
        }

        [TestCase(false, false, 0)]
        [TestCase(false, true, 0)]
        [TestCase(true, false, 0)]
        [TestCase(true, true, 0)]
        [TestCase(false, false, 1)]
        [TestCase(false, true, 1)]
        [TestCase(true, false, 1)]
        [TestCase(true, true, 1)]
        [TestCase(false, false, 2)]
        [TestCase(false, true, 2)]
        [TestCase(true, false, 2)]
        [TestCase(true, true, 2)]
        [Category(CategoryConstants.ExceptionExpected)]
        public async Task StreamingPackRequiresLocalIndexGenerationAndCompletion(bool trustIndex, bool validate, int failureStage)
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess process = new MockGitProcess();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(process);
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment) { ContentType = "text/html" };
            PackTestData pair = PackTestData.Create();
            requestor.Streams.Enqueue(CreateStreamingPrefetchResponse(pair));
            requestor.Streams.Enqueue(CreateStreamingPrefetchResponse(pair));
            TaskCompletionSource<bool> generationEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> indexBarrierEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim releaseGeneration = new ManualResetEventSlim();
            using ManualResetEventSlim releaseBarrier = new ManualResetEventSlim();
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = path =>
                {
                    if (path.EndsWith(".tempidx", StringComparison.Ordinal))
                    {
                        indexBarrierEntered.TrySetResult(true);
                        Assert.That(releaseBarrier.Wait(TimeSpan.FromSeconds(10)), Is.True);
                    }
                },
                BarrierFailure = path => failureStage == 2 && path.EndsWith(".tempidx", StringComparison.Ordinal)
                    ? new Win32Exception(112) : null,
            };
            int incompletePackAtGeneration = 0;
            process.SetExpectedCommandResult("index-pack ", () =>
            {
                CompletionFileSystem.CompletionWriteStream[] packs = fileSystem.SnapshotWriters()
                    .Where(writer => writer.Path.EndsWith(".pack", StringComparison.Ordinal)).ToArray();
                if (packs.Length == 0 || packs.Any(writer => writer.CanWrite || writer.ToArray().Length == 0))
                {
                    Interlocked.Exchange(ref incompletePackAtGeneration, 1);
                }
                generationEntered.TrySetResult(true);
                Assert.That(releaseGeneration.Wait(TimeSpan.FromSeconds(10)), Is.True);
                return new GitProcess.Result("", failureStage == 1 ? "pack rejected" : "", failureStage == 1 ? 128 : 0);
            }, matchPrefix: true);
            GitObjects indexObjects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, enlistment), null);
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem)
            {
                IndexResult = path => indexObjects.IndexPackFile(path, process),
            };
            List<string> indexes = null;
            bool succeeded = false;
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, trustIndex, out indexes, validate));
            try
            {
                await generationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(prefetch.IsCompleted, Is.False);
                Assert.That(fileSystem.Moves, Is.Empty);
                Assert.That(fileSystem.DeletedPaths, Is.Empty);
                releaseGeneration.Set();
                if (failureStage != 1)
                {
                    await indexBarrierEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.That(prefetch.IsCompleted, Is.False);
                    Assert.That(fileSystem.Moves, Is.Empty);
                    Assert.That(fileSystem.DeletedPaths, Is.Empty);
                }
            }
            finally
            {
                releaseGeneration.Set();
                releaseBarrier.Set();
                succeeded = await prefetch.WaitAsync(TimeSpan.FromSeconds(10));
            }

            Assert.That(succeeded, Is.EqualTo(failureStage == 0));
            Assert.That(Volatile.Read(ref incompletePackAtGeneration), Is.Zero);
            Assert.That(objects.IndexCalls, Is.EqualTo(failureStage == 1 ? 2 : 1));
            Assert.That(requestor.Requests, Has.Count.EqualTo(failureStage == 1 ? 2 : 1));
            Assert.That(indexes, Has.Count.EqualTo(failureStage == 0 ? 1 : 0));
            Assert.That(fileSystem.Moves.Count(path => Path.GetDirectoryName(path) == enlistment.GitPackRoot),
                Is.EqualTo(failureStage == 0 ? 2 : 0));
            Assert.That(fileSystem.Paths.Any(path => path.Contains("tempPacks", StringComparison.Ordinal)), Is.False);
            EventMetadata completion = tracer.StartActivityTracer.StopMetadata.Single();
            Assert.That(completion["LatestPrefetchPackTimestamp"], Is.EqualTo(failureStage == 0 ? 1L : 0L));
            Assert.That(completion["BytesDownloaded"], Is.EqualTo((long)pair.Pack.Length * requestor.Requests.Count));
            MockTracer.RecordedEvent[] received = tracer.StartActivityTracer.SnapshotRelatedEvents()
                .Where(record => record.Name == "Receiving Pack/Index").ToArray();
            Assert.That(received, Has.Length.EqualTo(requestor.Requests.Count));
            Assert.That(received.All(record => (long)record.Metadata["PackBytes"] == -1L
                && !(bool)record.Metadata["PackLengthKnown"]), Is.True);
            if (failureStage == 2)
            {
                Assert.That(tracer.StartActivityTracer.RelatedErrorEvents.Single(), Does.Contain("Win32Exception (112)"));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task StreamingTerminalPackDefersTheFinitePrefixUntilTransportEof(bool trustIndex)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreateStreamingPrefetchResponse(PackTestData.Create(), withPredecessor: true, absentLength: 0);
            TaskCompletionSource<bool> releaseEof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using WaitAtOffsetStream stream = new WaitAtOffsetStream(response.ToArray(), response.Length, releaseEof.Task);
            requestor.Streams.Enqueue(stream);
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            List<string> indexes = null;
            bool succeeded = false;
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, trustIndex, out indexes));
            try
            {
                await stream.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(prefetch.IsCompleted, Is.False);
                Assert.That(fileSystem.Moves, Is.Empty);
                Assert.That(fileSystem.DeletedPaths, Is.Empty);
            }
            finally
            {
                releaseEof.TrySetResult(true);
                succeeded = await prefetch.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.That(succeeded, Is.True);
            Assert.That(objects.IndexCalls, Is.EqualTo(trustIndex ? 1 : 2));
            Assert.That(indexes, Has.Count.EqualTo(2));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(4));
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(2L));
        }

        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void EmptyOrTruncatedStreamingPackNeverStartsIndexGeneration(bool empty, bool validate)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreateStreamingPrefetchResponse(PackTestData.Create());
            byte[] bytes = response.ToArray().Take(empty ? 32 : (int)response.Length - 1).ToArray();
            requestor.Streams.Enqueue(new MemoryStream(bytes));
            requestor.Streams.Enqueue(new MemoryStream(bytes));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes, validate), Is.False);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(requestor.Requests, Has.Count.EqualTo(2));
            Assert.That(indexes, Is.Empty);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(fileSystem.Paths.Any(path => path.Contains("tempPacks", StringComparison.Ordinal)), Is.False);
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(0L));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void StreamingTransportFailureNeverIndexesOrPublishesTheCurrentPair(bool withPredecessor)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreateStreamingPrefetchResponse(PackTestData.Create(), withPredecessor);
            byte[] bytes = response.ToArray();
            requestor.Streams.Enqueue(new WaitAtOffsetStream(
                bytes, bytes.Length, Task.FromException(new IOException("terminal transport read failed"))));
            if (withPredecessor)
            {
                using MemoryStream retry = CreateStreamingPrefetchResponse(PackTestData.Create());
                byte[] retryBytes = retry.ToArray();
                BinaryPrimitives.WriteInt64LittleEndian(retryBytes.AsSpan(8), 2L);
                bytes = retryBytes;
            }
            requestor.Streams.Enqueue(new WaitAtOffsetStream(
                bytes, bytes.Length, Task.FromException(new IOException("terminal transport read failed"))));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(requestor.Requests, Has.Count.EqualTo(2));
            Assert.That(requestor.Requests[1].Query, Is.EqualTo(withPredecessor ? "?lastPackTimestamp=1" : "?lastPackTimestamp=0"));
            Assert.That(indexes, Has.Count.EqualTo(withPredecessor ? 1 : 0));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(withPredecessor ? 2 : 0));
            Assert.That(fileSystem.Paths.Any(path => path.Contains("tempPacks", StringComparison.Ordinal)), Is.False);
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(withPredecessor ? 1L : 0L));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ContentFailurePublishesOnlyTheAcceptedPrefix(bool badFirst)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            PackTestData good = PackTestData.Create();
            PackTestData bad = PackTestData.Create();
            bad.Pack[12] ^= 1;
            requestor.Streams.Enqueue(CreateValidatedPrefetchResponse(1, badFirst ? bad : good, badFirst ? good : bad));
            requestor.Streams.Enqueue(CreateValidatedPrefetchResponse(badFirst ? 1 : 2, bad));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes, validatePackContents: true), Is.False);
            Assert.That(indexes, Has.Count.EqualTo(badFirst ? 0 : 1));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(badFirst ? 0 : 2));
            Assert.That(requestor.Requests[1].Query, Is.EqualTo(badFirst ? "?lastPackTimestamp=0" : "?lastPackTimestamp=1"));
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(badFirst ? 0L : 1L));
            Assert.That(fileSystem.Paths.Any(path => path.Contains("tempPacks", StringComparison.Ordinal)), Is.False);
            Assert.That(fileSystem.Paths.Any(path => path.EndsWith(".incomplete", StringComparison.Ordinal)), Is.False);
        }

        [TestCase(".pack")]
        [TestCase(".idx")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ValidationReadFailuresDoNotRegenerateOrRetry(string extension)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreateValidatedPrefetchResponse(1, PackTestData.Create()));
            int reads = 0;
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                ReadFailureForPath = path => path.EndsWith(extension, StringComparison.Ordinal)
                    && Interlocked.Increment(ref reads) == 2 ? new IOException("validation device failure") : null,
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes, validatePackContents: true), Is.False);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(indexes, Is.Empty);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(reads, Is.EqualTo(2));
            string phase = extension == ".pack" ? "PackValidation" : "SuppliedIndexValidation";
            Assert.That(tracer.StartActivityTracer.RelatedWarningEvents.Any(
                value => value.Contains($"\"Phase\":\"{phase}\"", StringComparison.Ordinal)
                    && value.Contains("\"RecoveryAction\":\"AbortLocalIO\"", StringComparison.Ordinal)
                    && value.Contains("validation device failure", StringComparison.Ordinal)), Is.True);
        }

        [Test]
        [Category(CategoryConstants.ExceptionExpected)]
        public void TemporaryFileCollisionDoesNotOverwriteOrDeleteExistingBytes()
        {
            const string Path = "mock:\\existing.pack";
            using MockTracer tracer = new MockTracer();
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            byte[] existing = new byte[] { 1, 2, 3, 4 };
            fileSystem.AddFile(Path, existing);
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, new MockGVFSEnlistment()), null);
            using MemoryStream source = new MemoryStream(new byte[] { 1 });
            Assert.That(objects.TryWriteTempFile(tracer, source, Path, out long _, out Task completion), Is.False);
            Assert.Throws<FileWriteException>(() => completion.GetAwaiter().GetResult());
            using Stream unchanged = fileSystem.OpenFileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, false);
            using MemoryStream copy = new MemoryStream();
            unchanged.CopyTo(copy);
            Assert.That(copy.ToArray(), Is.EqualTo(existing));
            Assert.That(fileSystem.DeletedPaths, Is.Empty);
        }

        private static MemoryStream CreateStreamingPrefetchResponse(PackTestData pair, bool withPredecessor = false, long absentLength = -1)
        {
            using MemoryStream response = CreateValidatedPrefetchResponse(1, withPredecessor ? new[] { pair, pair } : new[] { pair });
            byte[] bytes = response.ToArray();
            int header = withPredecessor ? 32 + pair.Pack.Length + pair.Index.Length : 8;
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(header + 8), long.MaxValue);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(header + 16), absentLength);
            return new MemoryStream(bytes, 0, header + 24 + pair.Pack.Length);
        }

        private static MemoryStream CreateValidatedPrefetchResponse(long timestamp, params PackTestData[] packs)
        {
            MemoryStream response = new MemoryStream();
            using (BinaryWriter writer = new BinaryWriter(response, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(new byte[] { (byte)'G', (byte)'P', (byte)'R', (byte)'E', (byte)' ', 1 });
                writer.Write((ushort)packs.Length);
                foreach (PackTestData pair in packs)
                {
                    writer.Write(timestamp++);
                    writer.Write((long)pair.Pack.Length);
                    writer.Write((long)pair.Index.Length);
                    writer.Write(pair.Pack);
                    writer.Write(pair.Index);
                }
            }

            response.Position = 0;
            return response;
        }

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

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void LocalIndexBarrierFailureFailsIndexPackBeforePublication(bool failCleanup)
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess gitProcess = new MockGitProcess();
            gitProcess.SetExpectedCommandResult("index-pack ", () => new GitProcess.Result("", "", 0), matchPrefix: true);
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                BarrierFailure = _ => new Win32Exception(5),
                DeleteFailure = failCleanup ? new IOException("index cleanup failed") : null,
            };
            fileSystem.AddFile("mock:\\pack.idx", new byte[] { 7 });
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, new MockGVFSEnlistment()), null);

            GitProcess.Result result = objects.IndexPackFile("mock:\\pack.pack", gitProcess);

            Assert.That(result.ExitCodeIsFailure, Is.True);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(tracer.RelatedWarningEvents.Any(warning => warning.Contains("Win32Exception (5)", StringComparison.Ordinal)), Is.True);
            Assert.That(fileSystem.Writers.All(stream => !stream.CanWrite), Is.True);
            Assert.That(fileSystem.DeletedPaths, Does.Not.Contain("mock:\\pack.idx"));
            Assert.That(fileSystem.FileExists("mock:\\pack.idx"), Is.True);
            Assert.That(FileWriteException.IsLocalFailure(result.FailureException), Is.True);
            Assert.That(result.FailureException.ToString(), Does.Contain("Win32Exception (5)"));
            if (failCleanup)
            {
                Assert.That(result.FailureException.ToString(), Does.Contain("index cleanup failed"));
            }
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

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void SuppliedIndexNetworkFailureDoesNotGenerateOrAdvanceTheCurrentPair(bool trustIndex, bool prematureEof)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(1);
            requestor.Streams.Enqueue(new IndexFailureStream(response.ToArray(), prematureEof));
            requestor.Streams.Enqueue(CreatePrefetchResponse(0));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, trustIndex, out List<string> indexes), Is.True);

            Assert.That(indexes, Is.Empty);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(requestor.Requests, Has.Count.EqualTo(2));
            Assert.That(requestor.Requests[1].Query, Is.EqualTo("?lastPackTimestamp=0"));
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

            Assert.Catch<OperationCanceledException>(() => objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> _));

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
                Task quietPeriod = Task.Delay(200);
                Assert.That(await Task.WhenAny(objects.IndexStarted.Task, quietPeriod), Is.SameAs(quietPeriod));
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
            requestor.Streams.Enqueue(CreatePrefetchResponse(10, 10));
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
                    else if (path.Contains("prefetch-10-", StringComparison.Ordinal))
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
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(20));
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
        public void CommitIndexFailureRetainsItsNativeCause()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment)
            {
                ContentType = GVFSConstants.MediaTypes.PackFileMediaType,
            };
            requestor.Streams.Enqueue(new MemoryStream(new byte[] { 1 }));
            FileWriteException failure;
            try
            {
                throw new FileWriteException("index completion failed", new Win32Exception(112));
            }
            catch (FileWriteException ex)
            {
                failure = ex;
            }
            TestPrefetchGitObjects objects = new TestPrefetchGitObjects(tracer, enlistment, requestor)
            {
                IndexResult = _ => new GitProcess.Result("", "completion wrapper", 1, failure),
            };

            Assert.That(objects.TryDownloadCommit(RealSha), Is.False);

            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            Assert.That(tracer.RelatedErrorEvents.Single(), Does.Contain("Win32Exception (112)"));
            using JsonDocument error = JsonDocument.Parse(tracer.RelatedErrorEvents.Single());
            string message = error.RootElement.GetProperty(TracingConstants.MessageKey.ErrorMessage).GetString();
            Assert.That(message, Does.Contain("index completion failed").And.Contain("Win32 error 112"));
            Assert.That(message, Does.Not.Contain("   at ").And.Not.Contain(nameof(FileWriteException)));
            Assert.That(error.RootElement.GetProperty("Exception").GetString(),
                Does.Contain(nameof(this.CommitIndexFailureRetainsItsNativeCause)));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void IndexGenerationRetriesOnlyGenericGitFailures(bool localFailure, bool cleanupFailure)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                DeleteFailure = cleanupFailure ? new IOException("pack cleanup failed") : null,
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Win32Exception nativeFailure = new Win32Exception(112);
            FileWriteException localError = new FileWriteException("index completion failed", nativeFailure);
            objects.IndexResult = _ => objects.IndexCalls == 1
                ? new GitProcess.Result("", "index failed", 1, localFailure ? localError : null)
                : new GitProcess.Result("", "", 0);

            bool terminalFailure = localFailure || cleanupFailure;
            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, false, out List<string> indexes), Is.EqualTo(!terminalFailure));

            Assert.That(requestor.Requests.Count, Is.EqualTo(terminalFailure ? 1 : 2));
            Assert.That(objects.IndexCalls, Is.EqualTo(terminalFailure ? 1 : 2));
            Assert.That(indexes.Count, Is.EqualTo(terminalFailure ? 0 : 1));
            if (localFailure)
            {
                Assert.That(tracer.StartActivityTracer.RelatedErrorEvents.Single(), Does.Contain("Win32Exception (112)"));
            }
            if (cleanupFailure)
            {
                Assert.That(tracer.StartActivityTracer.RelatedErrorEvents.Single(), Does.Contain("pack cleanup failed").And.Contain("index failed"));
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void InvalidSuppliedIndexCompletionFallsBackToLocalGeneration()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(1);
            byte[] data = response.ToArray();
            data[data.Length - 1] = 0;
            requestor.Streams.Enqueue(new MemoryStream(data));
            requestor.Streams.Enqueue(CreatePrefetchResponse(0));
            CompletionFileSystem fileSystem = new CompletionFileSystem();
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.True);

            Assert.That(objects.IndexCalls, Is.EqualTo(1));
            Assert.That(indexes, Has.Count.EqualTo(1));
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(2));
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["SuppliedIndexFallbacks"], Is.EqualTo(1L));
            Assert.That(tracer.StartActivityTracer.RelatedWarningEvents.Any(
                value => value.Contains("\"Phase\":\"SuppliedIndexValidation\"", StringComparison.Ordinal)), Is.False);
        }

        [TestCase(true, 2)]
        [TestCase(false, 2)]
        [TestCase(true, 10)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void RecoveredIndexDoesNotAbortTheResponse(bool failBeforeNextPack, int packCount)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(checked((ushort)packCount), packCount));
            TaskCompletionSource<bool> invalidIndex = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TestPrefetchGitObjects objects = new TestPrefetchGitObjects(tracer, enlistment, requestor)
            {
                IndexResult = _ => new GitProcess.Result("", "", 0),
                CompletionForWrite = write =>
                {
                    if ((write == 2 && failBeforeNextPack) || (write == 3 && !failBeforeNextPack))
                    {
                        invalidIndex.TrySetException(new RetryableException("invalid supplied index"));
                    }

                    return write == 2 ? invalidIndex.Task : Task.CompletedTask;
                },
            };

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.True);

            Assert.That(indexes, Has.Count.EqualTo(packCount));
            Assert.That(objects.IndexCalls, Is.EqualTo(1));
            Assert.That(objects.Moves, Is.EqualTo(2 * packCount));
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public async Task RecoveredIndexProcessesDoNotHoldWriterCapacity()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(10, 10));
            using ManualResetEventSlim release = new ManualResetEventSlim();
            TaskCompletionSource<bool> allWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TestPrefetchGitObjects objects = new TestPrefetchGitObjects(tracer, enlistment, requestor)
            {
                IndexResult = _ =>
                {
                    Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
                    return new GitProcess.Result("", "", 0);
                },
                CompletionForWrite = write =>
                {
                    if (write == 20)
                    {
                        allWritten.TrySetResult(true);
                    }

                    return write % 2 == 0
                        ? Task.FromException(new RetryableException("invalid supplied index"))
                        : Task.CompletedTask;
                },
            };
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> _));
            try
            {
                await allWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(prefetch.IsCompleted, Is.False);
                Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            }
            finally
            {
                release.Set();
                await prefetch.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.That(await prefetch, Is.True);
            Assert.That(objects.IndexCalls, Is.EqualTo(10));
            Assert.That(objects.Moves, Is.EqualTo(20));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void SuppliedIndexReadAndCleanupFailureDoesNotGenerateOrRetry()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            using MemoryStream response = CreatePrefetchResponse(1);
            requestor.Streams.Enqueue(new IndexFailureStream(response.ToArray()));
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                DeleteFailureForPath = path => path.EndsWith(".idx", StringComparison.Ordinal)
                    ? new IOException("index cleanup failed") : null,
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);

            Assert.That(indexes, Is.Empty);
            Assert.That(objects.IndexCalls, Is.Zero);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            Assert.That(tracer.StartActivityTracer.RelatedErrorEvents.Single(),
                Does.Contain("index network read failed").And.Contain("index cleanup failed"));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void EndpointFallbackPreservesTheLocalCompletionVeto(bool localFailure)
        {
            RetryCircuitBreaker.Reset();
            try
            {
                using MockTracer tracer = new MockTracer();
                MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
                CacheServerInfo cache = new CacheServerInfo("mock://global/server", "cache")
                    .WithEndpointOverrides("mock://endpoint/server", null, null, null);
                using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment, cache);
                using MemoryStream initial = CreatePrefetchResponse(2);
                using HeaderFailureStream firstResponse = new HeaderFailureStream(initial.ToArray());
                requestor.Streams.Enqueue(firstResponse);
                requestor.Streams.Enqueue(CreatePrefetchResponse(0));
                CompletionFileSystem fileSystem = new CompletionFileSystem
                {
                    Barrier = path =>
                    {
                        if (path.EndsWith(".pack", StringComparison.Ordinal))
                        {
                            firstResponse.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                        }
                    },
                    BarrierFailure = path => localFailure && path.EndsWith(".pack", StringComparison.Ordinal)
                        ? new Win32Exception(112) : null,
                };
                CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

                Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.EqualTo(!localFailure));

                Assert.That(requestor.Requests.Count, Is.EqualTo(localFailure ? 1 : 2));
                Assert.That(indexes.Count, Is.EqualTo(localFailure ? 0 : 1));
                Assert.That(RetryCircuitBreaker.ConsecutiveFailures, Is.Zero);
                if (localFailure)
                {
                    string error = tracer.StartActivityTracer.RelatedErrorEvents.Single();
                    Assert.That(error, Does.Contain("Next prefetch header failed").And.Contain("Win32Exception (112)"));
                }
                else
                {
                    Assert.That(requestor.Requests[1].Host, Is.EqualTo("global"));
                    Assert.That(requestor.Requests[1].Query, Is.EqualTo("?lastPackTimestamp=1"));
                }
            }
            finally
            {
                RetryCircuitBreaker.Reset();
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void BothCompletionFailuresReachTheTerminalError()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            using CountdownEvent entered = new CountdownEvent(2);
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = _ =>
                {
                    entered.Signal();
                    Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                },
                BarrierFailure = path => new Win32Exception(path.EndsWith(".pack", StringComparison.Ordinal) ? 112 : 5),
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);

            Assert.That(indexes, Is.Empty);
            string error = tracer.StartActivityTracer.RelatedErrorEvents.Single();
            Assert.That(error, Does.Contain("Win32Exception (112)").And.Contain("Win32Exception (5)"));
            Assert.That(fileSystem.Writers.All(stream => !stream.CanWrite), Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void PublicationFailureDoesNotRetryOrAcceptThePack(bool failCleanup)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(1));
            CompletionFileSystem fileSystem = new CompletionFileSystem { MoveFailure = new Win32Exception(112) };
            fileSystem.DeleteFailureForPath = path => failCleanup
                && (path.Contains("tempPacks", StringComparison.Ordinal) || path.EndsWith(".incomplete", StringComparison.Ordinal))
                ? new IOException("publication cleanup failed") : null;
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);

            Assert.That(objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> indexes), Is.False);

            Assert.That(indexes, Is.Empty);
            Assert.That(requestor.Requests, Has.Count.EqualTo(1));
            Assert.That(fileSystem.DeletedPaths.Any(path => path.EndsWith(".incomplete", StringComparison.Ordinal)), Is.False);
            Assert.That(fileSystem.Paths.Any(path => path.EndsWith(".incomplete", StringComparison.Ordinal)), Is.True);
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(0L));
            if (failCleanup)
            {
                Assert.That(tracer.StartActivityTracer.RelatedErrorEvents.Single(),
                    Does.Contain("Win32Exception (112)").And.Contain("publication cleanup failed"));
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void GitFailureAndIndexCleanupFailureRetainBothCauses()
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess gitProcess = new MockGitProcess();
            gitProcess.SetExpectedCommandResult(
                "index-pack ", () => new GitProcess.Result("captured output", "pack rejected", 128, outputTruncated: true, errorsTruncated: true),
                matchPrefix: true);
            CompletionFileSystem fileSystem = new CompletionFileSystem { DeleteFailure = new IOException("index cleanup failed") };
            fileSystem.AddFile("mock:\\pack.tempidx", new byte[] { 1 });
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, new MockGVFSEnlistment()), null);

            GitProcess.Result result = objects.IndexPackFile("mock:\\pack.pack", gitProcess);

            Assert.That(result.ExitCode, Is.EqualTo(128));
            Assert.That(result.OutputTruncated && result.ErrorsTruncated, Is.True);
            Assert.That(result.Output, Is.EqualTo("captured output"));
            Assert.That(result.Errors, Is.EqualTo("pack rejected"));
            Assert.That(FileWriteException.IsLocalFailure(result.FailureException), Is.True);
            Assert.That(result.FailureException.ToString(), Does.Contain("pack rejected").And.Contain("index cleanup failed"));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void IndexAttributeRestorationFailurePreservesTheBarrierCause(bool failBarrier)
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess gitProcess = new MockGitProcess();
            gitProcess.SetExpectedCommandResult("index-pack ", () => new GitProcess.Result("", "", 0), matchPrefix: true);
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                ReadOnlyIndex = true,
                RestoreFailure = new IOException("restore failed"),
                BarrierFailure = _ => failBarrier ? new Win32Exception(5) : null,
            };
            fileSystem.AddFile("mock:\\pack.idx", new byte[] { 7 });
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, new MockGVFSEnlistment()), null);

            GitProcess.Result result = objects.IndexPackFile("mock:\\pack.pack", gitProcess);

            Assert.That(result.ExitCodeIsFailure, Is.True);
            Assert.That(fileSystem.Moves, Is.Empty);
            Assert.That(fileSystem.FileExists("mock:\\pack.idx"), Is.True);
            Assert.That(result.FailureException.ToString(), Does.Contain("restore failed"));
            if (failBarrier)
            {
                Assert.That(result.FailureException.ToString(), Does.Contain("Win32Exception (5)"));
            }
        }

        [TestCase]
        public void DisabledPackDurabilitySkipsNativeBarriersInBothPaths()
        {
            using MockTracer tracer = new MockTracer();
            CompletionFileSystem fileSystem = new CompletionFileSystem { Barrier = _ => Assert.Fail("Durability is disabled.") };
            GitObjects objects = new PolicyGitObjects(tracer, new PackPolicyEnlistment(durable: false), fileSystem);
            using MemoryStream source = new MemoryStream(new byte[] { 1 });
            objects.WriteTempPackFile(source);
            MockGitProcess gitProcess = new MockGitProcess();
            gitProcess.SetExpectedCommandResult("index-pack ", () => new GitProcess.Result("", "", 0), matchPrefix: true);

            Assert.That(objects.IndexPackFile("mock:\\pack.pack", gitProcess).ExitCodeIsSuccess, Is.True);

            Assert.That(fileSystem.Writers.Single().CanWrite, Is.False);
            Assert.That(fileSystem.Moves, Has.Count.EqualTo(1));
        }

        [TestCase]
        public async Task PendingCompletionBackpressureBoundsOpenWriters()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(10, 10));
            using CountdownEvent entered = new CountdownEvent(2);
            using ManualResetEventSlim release = new ManualResetEventSlim();
            TaskCompletionSource<bool> fourWriters = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = _ =>
                {
                    if (entered.CurrentCount > 0)
                    {
                        entered.Signal();
                    }
                    Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
                },
            };
            fileSystem.WriterOpened = _ =>
            {
                if (fileSystem.ActiveWriters == 4)
                {
                    fourWriters.TrySetResult(true);
                }
            };
            CompletingPrefetchGitObjects objects = new CompletingPrefetchGitObjects(tracer, enlistment, requestor, fileSystem);
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, true, out List<string> _));
            try
            {
                await fourWriters.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                await Task.Delay(100);
                Assert.That(fileSystem.ActiveWriters, Is.EqualTo(4));
                Assert.That(fileSystem.PeakWriters, Is.EqualTo(4));
            }
            finally
            {
                release.Set();
            }

            Assert.That(await prefetch.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(fileSystem.PeakWriters, Is.EqualTo(4));
            Assert.That(fileSystem.ActiveWriters, Is.Zero);
        }

        [TestCase]
        public async Task GeneratedIndexCompletionBoundsWritersBeforeTheyOpen()
        {
            using MockTracer tracer = new MockTracer();
            using CountdownEvent entered = new CountdownEvent(2);
            using ManualResetEventSlim release = new ManualResetEventSlim();
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = _ =>
                {
                    if (entered.CurrentCount > 0)
                    {
                        entered.Signal();
                    }
                    Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
                },
            };
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, new MockGVFSEnlistment()), null);
            Task<GitProcess.Result>[] operations = Enumerable.Range(0, 5).Select(index => Task.Run(() =>
            {
                MockGitProcess gitProcess = new MockGitProcess();
                gitProcess.SetExpectedCommandResult("index-pack ", () => new GitProcess.Result("", "", 0), matchPrefix: true);
                return objects.IndexPackFile($"mock:\\pack-{index}.pack", gitProcess);
            })).ToArray();
            try
            {
                Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                await Task.Delay(100);
                Assert.That(fileSystem.ActiveWriters, Is.EqualTo(2));
                Assert.That(fileSystem.PeakWriters, Is.EqualTo(2));
            }
            finally
            {
                release.Set();
            }

            GitProcess.Result[] results = await Task.WhenAll(operations).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(results.All(result => result.ExitCodeIsSuccess), Is.True);
            Assert.That(fileSystem.PeakWriters, Is.EqualTo(2));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public async Task AdmissionFailureDoesNotAcceptAnUnconfiguredPack()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            using StreamingPrefetchRequestor requestor = new StreamingPrefetchRequestor(tracer, enlistment);
            requestor.Streams.Enqueue(CreatePrefetchResponse(3, 3));
            TaskCompletionSource<bool>[] completions = Enumerable.Range(0, 4)
                .Select(_ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            TaskCompletionSource<bool> fourWrites = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> thirdPack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TestPrefetchGitObjects objects = new TestPrefetchGitObjects(tracer, enlistment, requestor)
            {
                CompletionForWrite = write =>
                {
                    if (write == 4)
                    {
                        fourWrites.TrySetResult(true);
                    }
                    if (write == 5)
                    {
                        completions[1].TrySetException(new FileWriteException("index failed", new Win32Exception(112)));
                        thirdPack.TrySetResult(true);
                    }

                    return write <= 4 ? completions[write - 1].Task : Task.CompletedTask;
                },
            };
            List<string> indexes = null;
            Task<bool> prefetch = Task.Run(() => objects.TryDownloadPrefetchPacks(null, 0, true, out indexes));
            try
            {
                await fourWrites.Task.WaitAsync(TimeSpan.FromSeconds(5));
                completions[0].TrySetResult(true);
                await thirdPack.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                completions[0].TrySetResult(true);
                completions[1].TrySetException(new FileWriteException("index failed", new Win32Exception(112)));
                completions[2].TrySetResult(true);
                completions[3].TrySetResult(true);
            }

            Assert.That(await prefetch.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
            Assert.That(indexes, Is.Empty);
            Assert.That(tracer.StartActivityTracer.StopMetadata.Single()["LatestPrefetchPackTimestamp"], Is.EqualTo(0L));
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

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void CancellationStillReportsLocalCloseAndCleanupFailures()
        {
            using MockTracer tracer = new MockTracer();
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                CloseFailure = new IOException("close failed"),
                DeleteFailure = new IOException("cleanup failed"),
            };
            GitObjects objects = new GVFSGitObjects(new GVFSContext(tracer, fileSystem, null, new MockGVFSEnlistment()), null);
            using Stream canceled = new CanceledReadStream();

            AggregateException failure = Assert.Throws<AggregateException>(() => objects.TryWriteTempFile(
                tracer, canceled, "mock:\\canceled.pack", out long _, out Task _, throwOnError: false));

            Assert.That(failure.ToString(), Does.Contain(nameof(OperationCanceledException)).And.Contain("close failed").And.Contain("cleanup failed"));
            Assert.That(tracer.RelatedWarningEvents.Single(), Does.Contain("close failed").And.Contain("cleanup failed"));
            Assert.That(fileSystem.Writers.Single().CanWrite, Is.False);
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

        private sealed class WaitAtOffsetStream : MemoryStream
        {
            private readonly long waitOffset;
            private readonly Task gate;
            public TaskCompletionSource<bool> Waiting { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public WaitAtOffsetStream(byte[] bytes, long waitOffset, Task gate) : base(bytes)
            {
                this.waitOffset = waitOffset;
                this.gate = gate;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (this.Position == this.waitOffset)
                {
                    this.Waiting.TrySetResult(true);
                    await this.gate.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }
                return await base.ReadAsync(buffer, cancellationToken);
            }
        }

        private sealed class IndexFailureStream : MemoryStream
        {
            private readonly bool prematureEof;

            public IndexFailureStream(byte[] data, bool prematureEof = false) : base(data)
            {
                this.prematureEof = prematureEof;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (this.Position == 33)
                {
                    if (this.prematureEof)
                    {
                        throw new HttpIOException(HttpRequestError.ResponseEnded, "index response ended");
                    }

                    throw new IOException("index network read failed");
                }

                return base.ReadAsync(buffer, cancellationToken);
            }
        }

        private class CompletionFileSystem : PrefetchFileSystem
        {
            private readonly Dictionary<string, byte[]> files = new Dictionary<string, byte[]>();
            private readonly List<string> deletedPaths = new List<string>();
            private int activeWriters;
            private int peakWriters;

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
                        Exception failure = this.ReadFailureForPath?.Invoke(path);
                        if (failure != null)
                        {
                            throw failure;
                        }

                        lock (this.files)
                        {
                            return new MemoryStream(this.files[path]);
                        }
                    }

                    CompletionWriteStream stream;
                    lock (this.files)
                    {
                        byte[] collision = mode == FileMode.CreateNew ? this.CollisionForPath?.Invoke(path) : null;
                        if (collision != null) this.files.TryAdd(path, collision);
                        if (mode == FileMode.CreateNew && this.files.ContainsKey(path))
                        {
                            throw new IOException("The temporary file already exists.");
                        }

                        stream = new CompletionWriteStream(path, this);
                        this.files[path] = Array.Empty<byte>();
                        this.Writers.Add(stream);
                        if (stream.IsCompletionWriter)
                        {
                            this.activeWriters++;
                            this.peakWriters = Math.Max(this.peakWriters, this.activeWriters);
                        }
                    }

                    this.WriterOpened?.Invoke(path);
                    return stream;
                };
                this.OnMoveFile = (source, target) =>
                {
                    lock (this.files)
                    {
                        Exception moveFailure = this.MoveFailureForPath?.Invoke(source, target) ?? this.MoveFailure;
                        if (moveFailure != null)
                        {
                            throw moveFailure;
                        }

                        this.Moves.Add(target);
                        if (this.files.Remove(source, out byte[] bytes)) this.files[target] = bytes;
                    }
                };
            }

            public Func<string, Exception> BarrierFailure { get; set; }
            public Func<string, Exception> ReadFailureForPath { get; set; }
            public Func<string, byte[]> CollisionForPath { get; set; }
            public Func<string, Exception> WriteFailure { get; set; }
            public Action<string> Barrier { get; set; }
            public Exception CloseFailure { get; set; }
            public Exception DeleteFailure { get; set; }
            public Func<string, Exception> DeleteFailureForPath { get; set; }
            public Exception MoveFailure { get; set; }
            public Func<string, string, Exception> MoveFailureForPath { get; set; }
            public Exception RestoreFailure { get; set; }
            public bool ReadOnlyIndex { get; set; }
            public bool ThrowOnMissingAttributes { get; set; }
            public Action<string> WriterOpened { get; set; }
            public Action<string> WriterClosed { get; set; }
            public Action<string> FileDeleted { get; set; }
            public string[] Paths
            {
                get { lock (this.files) return this.files.Keys.ToArray(); }
            }
            public string[] PackFiles(string directory, string prefix) => this.Paths.Where(
                path => Path.GetDirectoryName(path) == directory && Path.GetFileName(path).StartsWith(prefix, StringComparison.Ordinal)
                    && path.EndsWith(".pack", StringComparison.Ordinal)).ToArray();
            public override string[] GetFiles(string directoryPath, string mask) => Array.Empty<string>();
            public override IEnumerable<DirectoryItemInfo> ItemsInDirectory(string path) => Array.Empty<DirectoryItemInfo>();
            public int ActiveWriters => Volatile.Read(ref this.activeWriters);
            public int PeakWriters => Volatile.Read(ref this.peakWriters);
            public List<CompletionWriteStream> Writers { get; } = new List<CompletionWriteStream>();
            public CompletionWriteStream[] SnapshotWriters()
            {
                lock (this.files) return this.Writers.ToArray();
            }
            public List<string> Moves { get; } = new List<string>();
            public IReadOnlyList<string> DeletedPaths
            {
                get { lock (this.files) return this.deletedPaths.ToArray(); }
            }

            public void AddFile(string path, byte[] data)
            {
                lock (this.files)
                {
                    this.files[path] = data;
                }
            }

            public override FileAttributes GetAttributes(string path) => this.ReadOnlyIndex ? FileAttributes.ReadOnly : FileAttributes.Normal;

            public override void SetAttributes(string path, FileAttributes attributes)
            {
                lock (this.files)
                {
                    if (this.ThrowOnMissingAttributes && !this.files.ContainsKey(path)) throw new FileNotFoundException("File is absent.", path);
                }
                if ((attributes & FileAttributes.ReadOnly) != 0 && this.RestoreFailure != null)
                {
                    throw this.RestoreFailure;
                }
            }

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
                Exception failure = this.DeleteFailureForPath?.Invoke(path) ?? this.DeleteFailure;
                if (failure != null)
                {
                    throw failure;
                }

                lock (this.files)
                {
                    this.deletedPaths.Add(path);
                    this.files.Remove(path);
                }
                this.FileDeleted?.Invoke(path);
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
                public bool IsCompletionWriter => this.Path.EndsWith(".pack", StringComparison.Ordinal)
                    || this.Path.EndsWith(".idx", StringComparison.Ordinal)
                    || this.Path.EndsWith(".tempidx", StringComparison.Ordinal);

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
                            if (this.IsCompletionWriter)
                            {
                                this.fileSystem.activeWriters--;
                            }
                        }

                        base.Dispose(disposing);
                        this.fileSystem.WriterClosed?.Invoke(this.Path);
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
            public TaskCompletionSource<bool> IndexStarted { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public Func<string, GitProcess.Result> IndexResult { get; set; }
            public Func<string, string, string[]> PackFiles { get; set; }

            public override GitProcess.Result IndexPackFile(string packfilePath, GitProcess gitProcess)
            {
                Interlocked.Increment(ref this.indexCalls);
                this.IndexStarted.TrySetResult(true);
                return this.IndexResult?.Invoke(packfilePath) ?? new GitProcess.Result("", "", 0);
            }

            public override string[] ReadPackFileNames(string packFolderPath, string prefixFilter = "")
                => this.PackFiles?.Invoke(packFolderPath, prefixFilter) ?? Array.Empty<string>();
        }

        private class PackPolicyEnlistment : Enlistment
        {
            public PackPolicyEnlistment(bool durable)
                : base("mock:\\path", "mock:\\path", "mock:\\path", "mock://repoUrl", "mock:\\git", durable, authentication: null)
            {
                this.GitObjectsRoot = "mock:\\path\\.git\\objects";
                this.LocalObjectsRoot = this.GitObjectsRoot;
                this.GitPackRoot = Path.Combine(this.GitObjectsRoot, "pack");
            }

            public override string GitObjectsRoot { get; protected set; }
            public override string LocalObjectsRoot { get; protected set; }
            public override string GitPackRoot { get; protected set; }
        }

        private class PolicyGitObjects : GitObjects
        {
            public PolicyGitObjects(ITracer tracer, Enlistment enlistment, PhysicalFileSystem fileSystem)
                : base(tracer, enlistment, null, fileSystem)
            {
            }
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
            public StreamingPrefetchRequestor(MockTracer tracer, Enlistment enlistment, CacheServerInfo cacheServer = null)
                : base(tracer, enlistment, cacheServer ?? new CacheServerInfo("mock://cache/server", "cache"), new RetryConfig(1))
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
            private int indexCalls;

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
            public Func<int, Task> CompletionForWrite { get; set; }
            public Func<string, GitProcess.Result> IndexResult { get; set; }
            public int Moves => this.moves;
            public int IndexCalls => this.indexCalls;

            public override GitProcess.Result IndexPackFile(string packfilePath, GitProcess gitProcess)
            {
                if (this.IndexResult == null)
                {
                    return base.IndexPackFile(packfilePath, gitProcess);
                }

                Interlocked.Increment(ref this.indexCalls);
                return this.IndexResult(packfilePath);
            }

            protected override bool TryWriteTempFile(ITracer tracer, Stream source, string tempFilePath,
                out long fileLength, out Task flushTask, bool throwOnError, Action onFileCreated)
            {
                onFileCreated?.Invoke();
                fileLength = source.Length;
                source.CopyTo(Stream.Null);
                int write = ++this.writes;
                flushTask = this.CompletionForWrite?.Invoke(write) ?? (write == 1 ? this.FirstFlush : Task.CompletedTask);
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
