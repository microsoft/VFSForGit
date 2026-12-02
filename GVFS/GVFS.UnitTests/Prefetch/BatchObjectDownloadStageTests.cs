using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Prefetch.Pipeline;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;

namespace GVFS.UnitTests.Prefetch
{
    [TestFixture]
    public class BatchObjectDownloadStageTests
    {
        private const int MaxParallel = 1;
        private const int ChunkSize = 2;

        [TestCase(false, GVFSConstants.MediaTypes.PackFileMediaType, false)]
        [TestCase(true, GVFSConstants.MediaTypes.PackFileMediaType, true)]
        [TestCase(false, "application/json", true)]
        public void LegacyPackResponsesRemainAllowedButStrictAndUnknownResponsesFail(bool requireLooseObjects, string contentType, bool expectFailure)
        {
            using (BlockingCollection<string> input = new BlockingCollection<string>())
            using (BlockingCollection<string> output = new BlockingCollection<string>())
            {
                input.Add(new string('a', 40));
                input.CompleteAdding();
                MockTracer tracer = new MockTracer();
                MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
                using (ResponseRequestor requestor = new ResponseRequestor(tracer, enlistment, contentType))
                {
                    BatchObjectDownloadStage stage = new BatchObjectDownloadStage(
                        1, 1, input, output, tracer, enlistment, requestor, new ExistingPackGitObjects(tracer, enlistment, requestor),
                        requireLooseObjects: requireLooseObjects);
                    using (stage.AvailablePacks)
                    {
                        stage.Start();
                        stage.WaitForCompletion();
                        Assert.That(stage.HasFailures, Is.EqualTo(expectFailure));
                        Assert.That(stage.AvailablePacks.Count, Is.EqualTo(expectFailure ? 0 : 1));
                        Assert.That(stage.AvailablePacks.IsAddingCompleted, Is.True);
                        if (expectFailure)
                        {
                            Assert.That(stage.Error, Is.Not.Null.And.Not.Empty);
                        }
                    }
                }
            }
        }

        [TestCase]
        public void SuccessfulInvocationDoesNotHideAnUnsuccessfulTask()
        {
            using (BlockingCollection<string> input = new BlockingCollection<string>())
            using (BlockingCollection<string> output = new BlockingCollection<string>())
            {
                input.Add(new string('a', 40));
                input.CompleteAdding();
                MockTracer tracer = new MockTracer();
                MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
                using (ResponseRequestor requestor = new ResponseRequestor(tracer, enlistment, null))
                {
                    BatchObjectDownloadStage stage = new BatchObjectDownloadStage(
                        1, 1, input, output, tracer, enlistment, requestor, new ExistingPackGitObjects(tracer, enlistment, requestor));
                    using (stage.AvailablePacks)
                    {
                        stage.Start();
                        stage.WaitForCompletion();
                        Assert.That(stage.HasFailures, Is.True);
                        Assert.That(stage.Error, Does.Contain("did not complete"));
                    }
                }
            }
        }

        // This test confirms that if two objects are downloaded at the same time and the second
        // object's download fails, the first object should not be downloaded again
        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void OnlyRequestsObjectsNotDownloaded()
        {
            string obj1Sha = new string('1', 40);
            string obj2Sha = new string('2', 40);

            BlockingCollection<string> input = new BlockingCollection<string>();
            input.Add(obj1Sha);
            input.Add(obj2Sha);
            input.CompleteAdding();

            int obj1Count = 0;
            int obj2Count = 0;

            Func<string, string> objectResolver = (oid) =>
            {
                if (oid.Equals(obj1Sha))
                {
                    obj1Count++;
                    return "Object1Contents";
                }

                if (oid.Equals(obj2Sha) && obj2Count++ == 1)
                {
                    return "Object2Contents";
                }

                return null;
            };

            BlockingCollection<string> output = new BlockingCollection<string>();
            MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            MockBatchHttpGitObjects httpObjects = new MockBatchHttpGitObjects(tracer, enlistment, objectResolver);

            BatchObjectDownloadStage dut = new BatchObjectDownloadStage(
                MaxParallel,
                ChunkSize,
                input,
                output,
                tracer,
                enlistment,
                httpObjects,
                new MockPhysicalGitObjects(tracer, null, enlistment, httpObjects));

            dut.Start();
            dut.WaitForCompletion();

            input.Count.ShouldEqual(0);
            output.Count.ShouldEqual(2);
            output.Take().ShouldEqual(obj1Sha);
            output.Take().ShouldEqual(obj2Sha);
            obj1Count.ShouldEqual(1);
            obj2Count.ShouldEqual(2);
        }

        [TestCase]
        public void DoesNotExitEarlyIfInputTakesLongerThanChunkSizeToGetFirstBlob()
        {
            BlockingCollection<string> input = new BlockingCollection<string>();
            string objSha = new string('1', 40);

            int objCount = 0;

            Func<string, string> objectResolver = (oid) =>
            {
                if (oid.Equals(objSha))
                {
                    objCount++;
                    return "Object1Contents";
                }

                return null;
            };

            BlockingCollection<string> output = new BlockingCollection<string>();
            MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            MockBatchHttpGitObjects httpObjects = new MockBatchHttpGitObjects(tracer, enlistment, objectResolver);

            BatchObjectDownloadStage dut = new BatchObjectDownloadStage(
                MaxParallel,
                1,
                input,
                output,
                tracer,
                enlistment,
                httpObjects,
                new MockPhysicalGitObjects(tracer, null, enlistment, httpObjects));

            dut.Start();
            Thread.Sleep(TimeSpan.FromMilliseconds(110));
            input.Add(objSha);
            input.CompleteAdding();
            dut.WaitForCompletion();
            objCount.ShouldEqual(1);
        }

        private class ResponseRequestor : GitObjectsHttpRequestor
        {
            private readonly string contentType;

            public ResponseRequestor(ITracer tracer, Enlistment enlistment, string contentType)
                : base(tracer, enlistment, new MockCacheServerInfo(), new RetryConfig(maxRetries: 0))
            {
                this.contentType = contentType;
            }

            public override RetryWrapper<GitObjectTaskResult>.InvocationResult TryDownloadObjects(
                Func<IEnumerable<string>> objectIdGenerator,
                Func<int, GitEndPointResponseData, RetryWrapper<GitObjectTaskResult>.CallbackResult> onSuccess,
                Action<RetryWrapper<GitObjectTaskResult>.ErrorEventArgs> onFailure,
                bool preferBatchedLooseObjects,
                int commitDepth = 1,
                bool requestPackfile = false)
            {
                if (this.contentType == null)
                {
                    return new RetryWrapper<GitObjectTaskResult>.InvocationResult(1, true, new GitObjectTaskResult(false));
                }

                using (GitEndPointResponseData response = new GitEndPointResponseData(HttpStatusCode.OK, this.contentType, new MemoryStream(), null, null))
                {
                    RetryWrapper<GitObjectTaskResult>.CallbackResult callback = onSuccess(1, response);
                    return callback.HasErrors
                        ? new RetryWrapper<GitObjectTaskResult>.InvocationResult(1, callback.Error, callback.Result)
                        : new RetryWrapper<GitObjectTaskResult>.InvocationResult(1, true, callback.Result);
                }
            }
        }

        private class ExistingPackGitObjects : MockPhysicalGitObjects
        {
            public ExistingPackGitObjects(ITracer tracer, Enlistment enlistment, GitObjectsHttpRequestor requestor)
                : base(tracer, null, enlistment, requestor)
            {
            }

            public override string WriteTempPackFile(Stream stream)
            {
                // The download stage only reads file metadata; this test does not run an indexer.
                return typeof(BatchObjectDownloadStageTests).Assembly.Location;
            }
        }
    }
}