using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Prefetch;
using GVFS.Common.Tracing;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace GVFS.UnitTests.Prefetch
{
    [TestFixture]
    public class ObjectPrefetcherTests
    {
        private static readonly string FirstId = new string('a', 40);
        private static readonly string SecondId = new string('b', 40);

        [TestCase]
        public void ObjectIdsAreTrimmedNormalizedAndDeduplicatedInInputOrder()
        {
            bool valid = ObjectPrefetcher.TryValidateObjectIds(
                new[] { " \t" + FirstId.ToUpperInvariant() + "\r\n", SecondId, FirstId },
                out List<string> normalizedIds,
                out string error);

            Assert.That(valid, Is.True);
            Assert.That(normalizedIds, Is.EqualTo(new[] { FirstId, SecondId }));
            Assert.That(error, Is.Null);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" \t")]
        [TestCase("HEAD")]
        [TestCase("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
        [TestCase("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
        [TestCase("gaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
        [TestCase("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaéa")]
        public void InvalidObjectIdsFailWithoutPartialNormalizedResults(string invalidId)
        {
            Assert.That(ObjectPrefetcher.TryValidateObjectIds(new[] { FirstId, invalidId }, out List<string> normalizedIds, out string error), Is.False);
            Assert.That(normalizedIds, Is.Empty);
            Assert.That(error, Does.Contain("Invalid object ID").And.Contain("40-character").And.Contain("SHA-1"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NullAndEmptyCollectionsRequireAtLeastOneObject(bool useNull)
        {
            Assert.That(ObjectPrefetcher.TryValidateObjectIds(useNull ? null : Array.Empty<string>(), out List<string> normalizedIds, out string error), Is.False);
            Assert.That(normalizedIds, Is.Empty);
            Assert.That(error, Does.Contain("at least one"));
        }

        [TestCase]
        public void ZeroDepthSkipsExistingObjectsAndDownloadsOnlyDistinctMissingIds()
        {
            List<string> existenceChecks = new List<string>();
            using (TestContext context = new TestContext(id =>
            {
                existenceChecks.Add(id);
                return id == FirstId;
            }))
            {
                bool succeeded = context.Prefetcher.Prefetch(new[] { FirstId, SecondId.ToUpperInvariant(), SecondId }, 0, out int alreadyCachedCount);

                Assert.That(succeeded, Is.True, context.Prefetcher.Error);
                Assert.That(alreadyCachedCount, Is.EqualTo(1));
                Assert.That(existenceChecks, Is.EqualTo(new[] { FirstId, SecondId, SecondId }));
                Assert.That(context.Requestor.Requests.Single(), Is.EqualTo(new[] { SecondId }));
                Assert.That(context.Requestor.CommitDepth, Is.EqualTo(1));
                Assert.That(context.Requestor.PreferBatchedLooseObjects, Is.True);
                Assert.That(context.Requestor.RequestPackfile, Is.False);
                Assert.That(context.GitObjects.WrittenObjectIds, Is.EqualTo(new[] { SecondId }));
                Assert.That(context.GitObjects.IndexCalls, Is.Zero);
            }
        }

        [TestCase]
        public void ZeroDepthWithAllObjectsCachedDoesNotDownload()
        {
            using (TestContext context = new TestContext(id => true))
            {
                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId, FirstId.ToUpperInvariant() }, 0, out int alreadyCachedCount), Is.True);
                Assert.That(alreadyCachedCount, Is.EqualTo(1));
                Assert.That(context.Requestor.Requests, Is.Empty);
            }
        }

        [TestCase(1)]
        [TestCase(5)]
        public void PositiveDepthSubmitsExistingRootsWithoutAnExistenceWalkAndIndexesPack(int commitDepth)
        {
            TestContext context = null;
            List<string> verifiedRoots = new List<string>();
            using (context = new TestContext(id =>
            {
                Assert.That(context.Requestor.Requests, Has.Count.EqualTo(1), "Root checks must follow the download.");
                Assert.That(context.GitObjects.IndexCalls, Is.EqualTo(1), "Root checks must follow the pack index.");
                verifiedRoots.Add(id);
                return true;
            }))
            {
                context.Requestor.ContentType = GVFSConstants.MediaTypes.PackFileMediaType;
                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId }, commitDepth, out int alreadyCachedCount), Is.True, context.Prefetcher.Error);
                Assert.That(alreadyCachedCount, Is.Zero);
                Assert.That(context.Requestor.Requests.Single(), Is.EqualTo(new[] { FirstId }));
                Assert.That(context.Requestor.CommitDepth, Is.EqualTo(commitDepth));
                Assert.That(context.Requestor.PreferBatchedLooseObjects, Is.False);
                Assert.That(context.Requestor.RequestPackfile, Is.True);
                Assert.That(context.GitObjects.IndexCalls, Is.EqualTo(1));
                Assert.That(context.GitObjects.WrittenObjectIds, Is.Empty);
                Assert.That(verifiedRoots, Is.EqualTo(new[] { FirstId }));
            }
        }

        [TestCase]
        public void ValidPackWithoutRequestedRootFailsAfterSuccessfulIndex()
        {
            using (TestContext context = new TestContext(id => false))
            {
                byte[] emptyPackHeader = { (byte)'P', (byte)'A', (byte)'C', (byte)'K', 0, 0, 0, 2, 0, 0, 0, 0 };
                context.Requestor.ContentType = GVFSConstants.MediaTypes.PackFileMediaType;
                context.Requestor.PackBytes = emptyPackHeader.Concat(SHA1.HashData(emptyPackHeader)).ToArray();

                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId }, 2, out int alreadyCachedCount), Is.False);
                Assert.That(alreadyCachedCount, Is.Zero);
                Assert.That(context.Requestor.Requests.Single(), Is.EqualTo(new[] { FirstId }));
                Assert.That(context.GitObjects.IndexCalls, Is.EqualTo(1));
                Assert.That(context.Prefetcher.Error, Does.Contain("missing after the download").And.Contain(FirstId));
            }
        }

        [TestCase(0, GVFSConstants.MediaTypes.PackFileMediaType, "packfile")]
        [TestCase(0, "application/json", "unexpected")]
        [TestCase(3, GVFSConstants.MediaTypes.CustomLooseObjectsMediaType, "packfile")]
        public void UnexpectedContentTypesFailExplicitly(int commitDepth, string contentType, string expectedError)
        {
            using (TestContext context = new TestContext(id => false))
            {
                context.Requestor.ContentType = contentType;
                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId }, commitDepth, out _), Is.False);
                Assert.That(context.Prefetcher.Error, Does.Contain(expectedError));
                Assert.That(context.GitObjects.IndexCalls, Is.Zero);
                Assert.That(context.GitObjects.WrittenObjectIds, Is.Empty);
            }
        }

        [TestCase]
        public void MissingObjectsInLooseResponseFailInsteadOfReportingPartialSuccess()
        {
            using (TestContext context = new TestContext(id => false))
            {
                context.Requestor.OmitLastObject = true;
                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId, SecondId }, 0, out _), Is.False);
                Assert.That(context.Prefetcher.Error, Does.Contain("every requested object"));
                Assert.That(context.GitObjects.WrittenObjectIds, Is.EqualTo(new[] { FirstId }));
            }
        }

        [TestCase]
        public void SuccessfulInvocationWithUnsuccessfulTaskStillFails()
        {
            using (TestContext context = new TestContext(id => false))
            {
                context.Requestor.ReturnUnsuccessfulTask = true;
                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId }, 0, out _), Is.False);
                Assert.That(context.Prefetcher.Error, Is.Not.Null.And.Not.Empty);
            }
        }

        [TestCase]
        public void PackIndexFailureFailsPrefetch()
        {
            using (TestContext context = new TestContext(id => false))
            {
                context.Requestor.ContentType = GVFSConstants.MediaTypes.PackFileMediaType;
                context.GitObjects.FailIndex = true;
                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId }, 2, out _), Is.False);
                Assert.That(context.Prefetcher.Error, Does.Contain("index"));
            }
        }

        [TestCase]
        public void DownloadWorkerExceptionDrainsRemainingBatchesAndFails()
        {
            using (TestContext context = new TestContext(id => false, chunkSize: 1))
            {
                context.Requestor.ThrowOnFirstRequest = true;
                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId, SecondId }, 0, out _), Is.False);
                Assert.That(context.Requestor.Requests, Has.Count.EqualTo(2));
                Assert.That(context.GitObjects.WrittenObjectIds, Is.EqualTo(new[] { SecondId }));
            }
        }

        [TestCase]
        public void IndexWorkerExceptionDrainsRemainingPacksAndFails()
        {
            using (TestContext context = new TestContext(id => false, chunkSize: 1))
            {
                context.Requestor.ContentType = GVFSConstants.MediaTypes.PackFileMediaType;
                context.GitObjects.ThrowOnFirstIndex = true;
                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId, SecondId }, 2, out _), Is.False);
                Assert.That(context.GitObjects.IndexCalls, Is.EqualTo(2));
                Assert.That(context.Prefetcher.Error, Does.Contain("Test index worker failure"));
            }
        }

        [TestCase]
        public void NegativeDepthAndInvalidIdsFailBeforeLocalOrRemoteRequests()
        {
            using (TestContext context = new TestContext(id => throw new InvalidOperationException("Invalid input must not inspect local objects.")))
            {
                Assert.That(context.Prefetcher.Prefetch(new[] { FirstId }, -1, out int alreadyCachedCount), Is.False);
                Assert.That(alreadyCachedCount, Is.Zero);
                Assert.That(context.Prefetcher.Error, Does.Contain("depth"));
                Assert.That(context.Prefetcher.Prefetch(new[] { "HEAD" }, 0, out _), Is.False);
                Assert.That(context.Requestor.Requests, Is.Empty);
            }
        }

        private class TestContext : IDisposable
        {
            public TestContext(Func<string, bool> objectExists, int chunkSize = 10)
            {
                MockTracer tracer = new MockTracer();
                MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
                this.Requestor = new RecordingRequestor(tracer, enlistment);
                this.GitObjects = new RecordingGitObjects(tracer, enlistment, this.Requestor);
                this.Prefetcher = new ObjectPrefetcher(
                    tracer, enlistment, this.Requestor, chunkSize, 1, 1, this.GitObjects,
                    id => objectExists(id) || this.GitObjects.WrittenObjectIds.Contains(id));
            }

            public RecordingRequestor Requestor { get; }
            public RecordingGitObjects GitObjects { get; }
            public ObjectPrefetcher Prefetcher { get; }

            public void Dispose()
            {
                this.Requestor.Dispose();
                this.GitObjects.Dispose();
            }
        }

        private class RecordingRequestor : GitObjectsHttpRequestor
        {
            public RecordingRequestor(ITracer tracer, Enlistment enlistment)
                : base(tracer, enlistment, new MockCacheServerInfo(), new RetryConfig(maxRetries: 0))
            {
            }

            public List<List<string>> Requests { get; } = new List<List<string>>();
            public string ContentType { get; set; } = GVFSConstants.MediaTypes.CustomLooseObjectsMediaType;
            public int CommitDepth { get; private set; }
            public bool PreferBatchedLooseObjects { get; private set; }
            public bool RequestPackfile { get; private set; }
            public bool ReturnUnsuccessfulTask { get; set; }
            public bool OmitLastObject { get; set; }
            public bool ThrowOnFirstRequest { get; set; }
            public byte[] PackBytes { get; set; }

            public override RetryWrapper<GitObjectTaskResult>.InvocationResult TryDownloadObjects(
                Func<IEnumerable<string>> objectIdGenerator,
                Func<int, GitEndPointResponseData, RetryWrapper<GitObjectTaskResult>.CallbackResult> onSuccess,
                Action<RetryWrapper<GitObjectTaskResult>.ErrorEventArgs> onFailure,
                bool preferBatchedLooseObjects,
                int commitDepth = 1,
                bool requestPackfile = false)
            {
                List<string> objectIds = objectIdGenerator().ToList();
                this.Requests.Add(objectIds);
                this.CommitDepth = commitDepth;
                this.PreferBatchedLooseObjects = preferBatchedLooseObjects;
                this.RequestPackfile = requestPackfile;
                if (this.ThrowOnFirstRequest && this.Requests.Count == 1)
                {
                    throw new InvalidOperationException("Test download worker failure");
                }

                if (this.ReturnUnsuccessfulTask)
                {
                    return new RetryWrapper<GitObjectTaskResult>.InvocationResult(1, true, new GitObjectTaskResult(false));
                }

                using (MemoryStream stream = new MemoryStream())
                {
                    using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                    {
                        if (this.PackBytes != null)
                        {
                            writer.Write(this.PackBytes);
                        }
                        else
                        {
                            writer.Write(new byte[] { (byte)'G', (byte)'V', (byte)'F', (byte)'S', (byte)' ', 1 });
                            foreach (string objectId in objectIds.Take(objectIds.Count - (this.OmitLastObject ? 1 : 0)))
                            {
                                writer.Write(Convert.FromHexString(objectId));
                                writer.Write(1L);
                                writer.Write((byte)'x');
                            }

                            writer.Write(new byte[20]);
                        }
                    }

                    stream.Position = 0;
                    using (GitEndPointResponseData response = new GitEndPointResponseData(HttpStatusCode.OK, this.ContentType, stream, null, null))
                    {
                        RetryWrapper<GitObjectTaskResult>.CallbackResult callback = onSuccess(1, response);
                        return callback.HasErrors
                            ? new RetryWrapper<GitObjectTaskResult>.InvocationResult(1, callback.Error, callback.Result)
                            : new RetryWrapper<GitObjectTaskResult>.InvocationResult(1, true, callback.Result);
                    }
                }
            }
        }

        private class RecordingGitObjects : GitObjects, IDisposable
        {
            private readonly List<string> packFiles = new List<string>();

            public RecordingGitObjects(ITracer tracer, Enlistment enlistment, GitObjectsHttpRequestor requestor)
                : base(tracer, enlistment, requestor)
            {
            }

            public List<string> WrittenObjectIds { get; } = new List<string>();
            public int IndexCalls { get; private set; }
            public bool FailIndex { get; set; }
            public bool ThrowOnFirstIndex { get; set; }

            public override string WriteLooseObject(Stream responseStream, string sha, bool overwriteExistingObject, byte[] bufToCopyWith)
            {
                responseStream.CopyTo(Stream.Null);
                this.WrittenObjectIds.Add(sha);
                return null;
            }

            public override string WriteTempPackFile(Stream stream)
            {
                string path = Path.Combine(Environment.CurrentDirectory, "ObjectPrefetcherTests-" + Guid.NewGuid().ToString("N") + ".pack");
                using (FileStream packFile = File.Create(path))
                {
                    stream.CopyTo(packFile);
                }
                this.packFiles.Add(path);
                return path;
            }

            public override GitProcess.Result IndexTempPackFile(string tempPackPath, GitProcess gitProcess = null)
            {
                ++this.IndexCalls;
                File.Delete(tempPackPath);
                if (this.ThrowOnFirstIndex && this.IndexCalls == 1)
                {
                    throw new InvalidOperationException("Test index worker failure");
                }

                return new GitProcess.Result(string.Empty, this.FailIndex ? "Test index failure" : string.Empty, this.FailIndex ? 1 : 0);
            }

            public void Dispose()
            {
                foreach (string path in this.packFiles)
                {
                    File.Delete(path);
                }
            }
        }
    }
}
