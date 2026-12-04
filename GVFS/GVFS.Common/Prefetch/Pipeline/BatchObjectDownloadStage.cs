using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.NetworkStreams;
using GVFS.Common.Prefetch.Pipeline.Data;
using GVFS.Common.Tracing;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.Common.Prefetch.Pipeline
{
    /// <summary>
    /// Takes in blocks of object shas, downloads object shas as a pack or loose object, outputs pack locations (if applicable).
    /// </summary>
    public class BatchObjectDownloadStage : PrefetchPipelineStage
    {
        private const string AreaPath = nameof(BatchObjectDownloadStage);
        private const string DownloadAreaPath = "Download";

        private static readonly TimeSpan HeartBeatPeriod = TimeSpan.FromSeconds(20);

        private readonly DownloadRequestAggregator downloadRequests;
        private readonly int commitDepth;
        private readonly bool requireLooseObjects;
        private readonly bool requestPackfile;

        private int activeDownloadCount;

        private ITracer tracer;
        private Enlistment enlistment;
        private GitObjectsHttpRequestor objectRequestor;
        private GitObjects gitObjects;
        private Timer heartbeat;

        private long bytesDownloaded = 0;

        public BatchObjectDownloadStage(
            int maxParallel,
            int chunkSize,
            BlockingCollection<string> missingBlobs,
            BlockingCollection<string> availableBlobs,
            ITracer tracer,
            Enlistment enlistment,
            GitObjectsHttpRequestor objectRequestor,
            GitObjects gitObjects,
            int commitDepth = 1,
            bool requireLooseObjects = false,
            bool requestPackfile = false)
            : base(maxParallel)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxParallel);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commitDepth);
            if (requireLooseObjects && requestPackfile)
            {
                throw new ArgumentException("Loose-object mode cannot request a packfile.", nameof(requestPackfile));
            }

            this.tracer = tracer.StartActivity(10311, AreaPath, EventLevel.Informational, Keywords.Telemetry, metadata: null);

            this.downloadRequests = new DownloadRequestAggregator(missingBlobs, chunkSize);
            this.commitDepth = commitDepth;
            this.requireLooseObjects = requireLooseObjects;
            this.requestPackfile = requestPackfile;

            this.enlistment = enlistment;
            this.objectRequestor = objectRequestor;

            this.gitObjects = gitObjects;

            this.AvailablePacks = new BlockingCollection<IndexPackRequest>();
            this.AvailableObjects = availableBlobs;
        }

        public BlockingCollection<IndexPackRequest> AvailablePacks { get; }

        public BlockingCollection<string> AvailableObjects { get; }

        public string Error { get; private set; }

        protected override void DoBeforeWork()
        {
            this.heartbeat = new Timer(this.EmitHeartbeat, null, TimeSpan.Zero, HeartBeatPeriod);
            base.DoBeforeWork();
        }

        protected override void DoWork()
        {
            BlobDownloadRequest request;
            while (this.downloadRequests.TryTake(out request))
            {
                Interlocked.Increment(ref this.activeDownloadCount);

                EventMetadata metadata = new EventMetadata();
                metadata.Add("RequestId", request.RequestId);
                metadata.Add("ActiveDownloads", this.activeDownloadCount);
                metadata.Add("NumberOfObjects", request.ObjectIds.Count);

                using (ITracer activity = this.tracer.StartActivity(10312, DownloadAreaPath, EventLevel.Informational, Keywords.Telemetry, metadata))
                {
                    try
                    {
                        HashSet<string> successfulDownloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.InvocationResult result = this.objectRequestor.TryDownloadObjects(
                                () => request.ObjectIds.Except(successfulDownloads),
                                onSuccess: (tryCount, response) => this.WriteObjectOrPack(request, tryCount, response, successfulDownloads),
                                onFailure: RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.StandardErrorHandler(activity, request.RequestId, DownloadAreaPath),
                                preferBatchedLooseObjects: !this.requestPackfile,
                                commitDepth: this.commitDepth,
                                requestPackfile: this.requestPackfile);

                        bool succeeded = result.Succeeded && result.Result != null && result.Result.Success;
                        if (!succeeded)
                        {
                            this.HasFailures = true;
                            this.Error = result.Error?.Message ?? this.Error ?? "The object download did not complete successfully.";
                        }

                        metadata.Add("Success", succeeded);
                        metadata.Add("AttemptNumber", result.Attempts);
                        metadata["ActiveDownloads"] = this.activeDownloadCount - 1;
                        activity.Stop(metadata);
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        this.HasFailures = true;
                        this.Error = e.Message;
                        activity.RelatedError(11000, new EventMetadata { { "Exception", e.ToString() } }, "The object download failed.");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref this.activeDownloadCount);
                    }
                }
            }
        }

        protected override void DoAfterWork()
        {
            this.heartbeat.Dispose();
            this.heartbeat = null;

            this.AvailablePacks.CompleteAdding();
            EventMetadata metadata = new EventMetadata();
            metadata.Add("RequestCount", BlobDownloadRequest.TotalRequests);
            metadata.Add("BytesDownloaded", this.bytesDownloaded);
            this.tracer.Stop(metadata);
        }

        private RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult WriteObjectOrPack(
            BlobDownloadRequest request,
            int tryCount,
            GitEndPointResponseData response,
            HashSet<string> successfulDownloads = null)
        {
            // To reduce allocations, reuse the same buffer when writing objects in this batch
            byte[] bufToCopyWith = new byte[StreamUtil.DefaultCopyBufferSize];

            if (this.requireLooseObjects && response.ContentType == GitObjectContentType.PackFile)
            {
                return this.DownloadFailure("The server returned a packfile for an exact object request. A loose-object response is required.");
            }

            if (this.requestPackfile && response.ContentType != GitObjectContentType.PackFile)
            {
                return this.DownloadFailure("The server did not return the packfile required for a positive-depth object request.");
            }

            switch (response.ContentType)
            {
                case GitObjectContentType.LooseObject:
                    List<string> pendingObjects = request.ObjectIds.Except(successfulDownloads ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase).ToList();
                    if (pendingObjects.Count != 1)
                    {
                        return this.DownloadFailure("The server returned one loose object for a request with multiple object IDs.");
                    }

                    string sha = pendingObjects[0];
                    string looseObjectFileName = this.gitObjects.WriteLooseObject(
                        response.Stream,
                        sha,
                        overwriteExistingObject: false,
                        bufToCopyWith: bufToCopyWith);
                    if (!this.RecordDownloadedFile(looseObjectFileName))
                    {
                        return this.DownloadFailure("The downloaded loose-object file does not exist.");
                    }

                    this.AvailableObjects.Add(sha);
                    successfulDownloads?.Add(sha);
                    break;
                case GitObjectContentType.PackFile:
                    string packFileName = this.gitObjects.WriteTempPackFile(response.Stream);
                    if (!this.RecordDownloadedFile(packFileName))
                    {
                        return this.DownloadFailure("The downloaded packfile does not exist.");
                    }

                    this.AvailablePacks.Add(new IndexPackRequest(packFileName, request));
                    break;
                case GitObjectContentType.BatchedLooseObjects:
                    BatchedLooseObjectDeserializer.OnLooseObject onLooseObject = (objectStream, sha1) =>
                    {
                        if (this.requireLooseObjects && !request.ObjectIds.Contains(sha1, StringComparer.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException("The server returned an unrequested object: " + sha1);
                        }

                        this.gitObjects.WriteLooseObject(
                            objectStream,
                            sha1,
                            overwriteExistingObject: false,
                            bufToCopyWith: bufToCopyWith);
                        this.AvailableObjects.Add(sha1);

                        if (successfulDownloads != null)
                        {
                            successfulDownloads.Add(sha1);
                        }

                        // This isn't strictly correct because we don't add object header bytes,
                        // just the actual compressed content length, but we expect the amount of
                        // header data to be negligible compared to the objects themselves.
                        Interlocked.Add(ref this.bytesDownloaded, objectStream.Length);
                    };

                    new BatchedLooseObjectDeserializer(response.Stream, onLooseObject).ProcessObjects();
                    break;
                default:
                    return this.DownloadFailure("The server returned an unexpected object content type: " + response.ContentType);
            }

            if (this.requireLooseObjects && request.ObjectIds.Except(successfulDownloads, StringComparer.OrdinalIgnoreCase).Any())
            {
                return this.DownloadFailure("The loose-object response did not contain every requested object.", shouldRetry: true);
            }

            return new RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult(
                new GitObjectsHttpRequestor.GitObjectTaskResult(true));
        }

        private bool RecordDownloadedFile(string fileName)
        {
            if (fileName == null)
            {
                return false;
            }

            FileInfo info = new FileInfo(fileName);
            if (!info.Exists)
            {
                return false;
            }

            Interlocked.Add(ref this.bytesDownloaded, info.Length);
            return true;
        }

        private RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult DownloadFailure(string error, bool shouldRetry = false)
        {
            this.Error = error;
            return new RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult(
                new InvalidDataException(error),
                shouldRetry,
                new GitObjectsHttpRequestor.GitObjectTaskResult(false));
        }

        private void EmitHeartbeat(object state)
        {
            EventMetadata metadata = new EventMetadata();
            metadata["ActiveDownloads"] = this.activeDownloadCount;
            this.tracer.RelatedEvent(10313, EventLevel.Verbose, "DownloadHeartbeat", metadata);
        }

        private class DownloadRequestAggregator
        {
            private BlockingCollection<string> missingBlobs;
            private int chunkSize;

            public DownloadRequestAggregator(BlockingCollection<string> missingBlobs, int chunkSize)
            {
                this.missingBlobs = missingBlobs;
                this.chunkSize = chunkSize;
            }

            public bool TryTake(out BlobDownloadRequest request)
            {
                List<string> blobsInChunk = new List<string>();

                for (int i = 0; i < this.chunkSize;)
                {
                    // Only wait a short while for new work to show up, otherwise go ahead and download what we have accumulated so far
                    const int TimeoutMs = 100;

                    string blobId;
                    if (this.missingBlobs.TryTake(out blobId, TimeoutMs))
                    {
                        blobsInChunk.Add(blobId);

                        // Only increment if a blob was added. Otherwise, if no blobs are added during TimeoutMs * chunkSize,
                        // this will exit early and blobs added later will not be downloaded.
                        ++i;
                    }
                    else if (blobsInChunk.Count > 0 ||
                        this.missingBlobs.IsAddingCompleted)
                    {
                        break;
                    }
                }

                if (blobsInChunk.Count > 0)
                {
                    request = new BlobDownloadRequest(blobsInChunk);
                    return true;
                }

                request = null;
                return false;
            }
        }
    }
}