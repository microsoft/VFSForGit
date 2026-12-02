using GVFS.Common.Git;
using GVFS.Common.Prefetch.Git;
using GVFS.Common.Tracing;
using System;
using System.Collections.Concurrent;
using System.Threading;

namespace GVFS.Common.Prefetch.Pipeline
{
    /// <summary>
    /// Takes in search requests, searches each tree as requested, outputs blocks of missing blob shas.
    /// </summary>
    public class FindBlobsStage : PrefetchPipelineStage
    {
        private const string AreaPath = nameof(FindBlobsStage);

        private ITracer tracer;
        private Enlistment enlistment;
        private int missingBlobCount;
        private int availableBlobCount;

        private BlockingCollection<string> requiredBlobs;

        private ConcurrentHashSet<string> alreadyFoundBlobIds;

        private Func<IObjectExistenceChecker> checkerFactory;

        public FindBlobsStage(
            int maxParallel,
            BlockingCollection<string> requiredBlobs,
            BlockingCollection<string> availableBlobs,
            ITracer tracer,
            Enlistment enlistment,
            Func<IObjectExistenceChecker> checkerFactory = null)
            : base(maxParallel)
        {
            this.tracer = tracer.StartActivity(10314, AreaPath, EventLevel.Informational, Keywords.Telemetry, metadata: null);
            this.requiredBlobs = requiredBlobs;
            this.enlistment = enlistment;
            this.alreadyFoundBlobIds = new ConcurrentHashSet<string>();
            this.checkerFactory = checkerFactory;

            this.MissingBlobs = new BlockingCollection<string>();
            this.AvailableBlobs = availableBlobs;
        }

        public BlockingCollection<string> MissingBlobs { get; }
        public BlockingCollection<string> AvailableBlobs { get; }

        public int MissingBlobCount
        {
            get { return this.missingBlobCount; }
        }

        public int AvailableBlobCount
        {
            get { return this.availableBlobCount; }
        }

        protected override void DoWork()
        {
            string blobId;
            using (IObjectExistenceChecker checker = this.checkerFactory != null
                ? this.checkerFactory()
                : new LibGit2ObjectExistenceChecker(this.tracer, this.enlistment.WorkingDirectoryBackingRoot))
            {
                while (this.requiredBlobs.TryTake(out blobId, Timeout.Infinite))
                {
                    if (this.alreadyFoundBlobIds.Add(blobId))
                    {
                        if (!checker.ObjectExists(blobId))
                        {
                            Interlocked.Increment(ref this.missingBlobCount);
                            this.MissingBlobs.Add(blobId);
                        }
                        else
                        {
                            Interlocked.Increment(ref this.availableBlobCount);
                            this.AvailableBlobs.Add(blobId);
                        }
                    }
                }
            }
        }

        protected override void DoAfterWork()
        {
            this.MissingBlobs.CompleteAdding();

            EventMetadata metadata = new EventMetadata();
            metadata.Add("TotalMissingObjects", this.missingBlobCount);
            metadata.Add("AvailableObjects", this.availableBlobCount);
            this.tracer.Stop(metadata);
        }
    }
}
