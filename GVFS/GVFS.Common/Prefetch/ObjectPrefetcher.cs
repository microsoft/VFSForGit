using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Prefetch.Git;
using GVFS.Common.Prefetch.Pipeline;
using GVFS.Common.Prefetch.Pipeline.Data;
using GVFS.Common.Tracing;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace GVFS.Common.Prefetch
{
    public class ObjectPrefetcher
    {
        private readonly ITracer tracer;
        private readonly Enlistment enlistment;
        private readonly GitObjectsHttpRequestor objectRequestor;
        private readonly GitObjects gitObjects;
        private readonly Func<string, bool> objectExists;
        private readonly int chunkSize;
        private readonly int downloadThreadCount;
        private readonly int indexThreadCount;

        public ObjectPrefetcher(
            ITracer tracer,
            Enlistment enlistment,
            GitObjectsHttpRequestor objectRequestor,
            int chunkSize,
            int downloadThreadCount,
            int indexThreadCount)
            : this(tracer, enlistment, objectRequestor, chunkSize, downloadThreadCount, indexThreadCount, null, null)
        {
        }

        public ObjectPrefetcher(
            ITracer tracer,
            Enlistment enlistment,
            GitObjectsHttpRequestor objectRequestor,
            int chunkSize,
            int downloadThreadCount,
            int indexThreadCount,
            GitObjects gitObjects,
            Func<string, bool> objectExists)
        {
            ArgumentNullException.ThrowIfNull(tracer);
            ArgumentNullException.ThrowIfNull(enlistment);
            ArgumentNullException.ThrowIfNull(objectRequestor);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(downloadThreadCount);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(indexThreadCount);

            this.tracer = tracer;
            this.enlistment = enlistment;
            this.objectRequestor = objectRequestor;
            this.chunkSize = chunkSize;
            this.downloadThreadCount = downloadThreadCount;
            this.indexThreadCount = indexThreadCount;
            this.gitObjects = gitObjects ?? new PrefetchGitObjects(tracer, enlistment, objectRequestor);
            this.objectExists = objectExists;
        }

        public string Error { get; private set; }

        public static bool TryValidateObjectIds(IEnumerable<string> objectIds, out List<string> normalizedIds, out string error)
        {
            normalizedIds = new List<string>();
            error = null;
            if (objectIds == null)
            {
                error = "Specify at least one full 40-character hexadecimal object ID.";
                return false;
            }

            HashSet<string> uniqueIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string objectId in objectIds)
            {
                string normalizedId = objectId?.Trim();
                if (normalizedId == null || normalizedId.Length != 40 || normalizedId.Any(c => !IsHexDigit(c)))
                {
                    normalizedIds.Clear();
                    error = "Invalid object ID '" + (objectId ?? "(null)") + "'. Specify a full 40-character hexadecimal SHA-1 object ID.";
                    return false;
                }

                normalizedId = normalizedId.ToLowerInvariant();
                if (uniqueIds.Add(normalizedId))
                {
                    normalizedIds.Add(normalizedId);
                }
            }

            if (normalizedIds.Count == 0)
            {
                error = "Specify at least one full 40-character hexadecimal object ID.";
                return false;
            }

            return true;
        }

        public bool Prefetch(IReadOnlyCollection<string> objectIds, int commitDepth, out int alreadyCachedCount)
        {
            alreadyCachedCount = 0;
            this.Error = null;
            if (commitDepth < 0)
            {
                this.Error = "The object prefetch depth must be zero or a positive integer.";
                return false;
            }

            if (!TryValidateObjectIds(objectIds, out List<string> normalizedIds, out string error))
            {
                this.Error = error;
                return false;
            }

            using (ITracer activity = this.tracer.StartActivity(11001, nameof(ObjectPrefetcher), EventLevel.Informational, Keywords.Telemetry, metadata: null))
            using (BlockingCollection<string> missingObjects = new BlockingCollection<string>())
            using (BlockingCollection<string> availableObjects = new BlockingCollection<string>())
            {
                if (commitDepth == 0)
                {
                    if (this.objectExists != null)
                    {
                        this.FindMissingObjects(normalizedIds, this.objectExists, missingObjects, ref alreadyCachedCount);
                    }
                    else
                    {
                        using (LibGit2Repo repo = new LibGit2Repo(activity, this.enlistment.WorkingDirectoryBackingRoot))
                        {
                            this.FindMissingObjects(normalizedIds, repo.ObjectExists, missingObjects, ref alreadyCachedCount);
                        }
                    }
                }
                else
                {
                    // A local seed commit does not prove that its trees or history exist.
                    foreach (string objectId in normalizedIds)
                    {
                        missingObjects.Add(objectId);
                    }
                }

                missingObjects.CompleteAdding();
                int requestedRootCount = missingObjects.Count;
                bool succeeded = true;
                if (requestedRootCount > 0)
                {
                    BatchObjectDownloadStage downloader = new BatchObjectDownloadStage(
                        this.downloadThreadCount,
                        this.chunkSize,
                        missingObjects,
                        availableObjects,
                        activity,
                        this.enlistment,
                        this.objectRequestor,
                        this.gitObjects,
                        commitDepth: Math.Max(1, commitDepth),
                        requireLooseObjects: commitDepth == 0,
                        requestPackfile: commitDepth > 0);

                    using (downloader.AvailablePacks)
                    {
                        FailureHandlingIndexPackStage indexer = new FailureHandlingIndexPackStage(
                            this.indexThreadCount,
                            downloader.AvailablePacks,
                            availableObjects,
                            activity,
                            this.gitObjects);

                        bool downloaderStarted = false;
                        bool indexerStarted = false;
                        try
                        {
                            indexer.Start();
                            indexerStarted = true;
                            downloader.Start();
                            downloaderStarted = true;
                        }
                        finally
                        {
                            try
                            {
                                if (downloaderStarted)
                                {
                                    downloader.WaitForCompletion();
                                }
                            }
                            finally
                            {
                                if (!downloader.AvailablePacks.IsAddingCompleted)
                                {
                                    downloader.AvailablePacks.CompleteAdding();
                                }

                                if (indexerStarted)
                                {
                                    indexer.WaitForCompletion();
                                }
                            }
                        }

                        succeeded = !downloader.HasFailures && !indexer.HasFailures;
                        if (!succeeded)
                        {
                            this.Error = downloader.Error ?? indexer.Error ?? "The object packfile index failed.";
                        }
                    }
                }

                availableObjects.CompleteAdding();
                List<string> downloadedRoots = availableObjects.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                int downloadedRootCount = downloadedRoots.Count;
                if (succeeded && downloadedRootCount != requestedRootCount)
                {
                    succeeded = false;
                    this.Error = "The object prefetch did not complete every requested root.";
                }

                if (succeeded && requestedRootCount > 0)
                {
                    if (this.objectExists != null)
                    {
                        succeeded = this.VerifyDownloadedRoots(downloadedRoots, this.objectExists, out downloadedRootCount);
                    }
                    else
                    {
                        using (LibGit2Repo repo = new LibGit2Repo(activity, this.enlistment.WorkingDirectoryBackingRoot))
                        {
                            succeeded = this.VerifyDownloadedRoots(downloadedRoots, repo.ObjectExists, out downloadedRootCount);
                        }
                    }
                }

                activity.Stop(new EventMetadata
                {
                    { "RequestedRootCount", normalizedIds.Count },
                    { "AlreadyCachedRootCount", alreadyCachedCount },
                    { "DownloadedRootCount", downloadedRootCount },
                    { "CommitDepth", commitDepth },
                    { "Success", succeeded },
                });
                return succeeded;
            }
        }

        private static bool IsHexDigit(char value)
        {
            return (value >= '0' && value <= '9') ||
                (value >= 'a' && value <= 'f') ||
                (value >= 'A' && value <= 'F');
        }

        private void FindMissingObjects(
            IEnumerable<string> objectIds,
            Func<string, bool> exists,
            BlockingCollection<string> missingObjects,
            ref int alreadyCachedCount)
        {
            foreach (string objectId in objectIds)
            {
                if (exists(objectId))
                {
                    ++alreadyCachedCount;
                }
                else
                {
                    missingObjects.Add(objectId);
                }
            }
        }

        private bool VerifyDownloadedRoots(IEnumerable<string> rootIds, Func<string, bool> exists, out int verifiedRootCount)
        {
            verifiedRootCount = 0;
            bool succeeded = true;
            foreach (string rootId in rootIds)
            {
                if (exists(rootId))
                {
                    ++verifiedRootCount;
                }
                else
                {
                    succeeded = false;
                    this.Error ??= "A requested object is missing after the download: " + rootId;
                }
            }

            return succeeded;
        }

        private class FailureHandlingIndexPackStage : IndexPackStage
        {
            private readonly ITracer tracer;

            public FailureHandlingIndexPackStage(
                int maxParallel,
                BlockingCollection<IndexPackRequest> availablePacks,
                BlockingCollection<string> availableObjects,
                ITracer tracer,
                GitObjects gitObjects)
                : base(maxParallel, availablePacks, availableObjects, tracer, gitObjects)
            {
                this.tracer = tracer;
            }

            public string Error { get; private set; }

            protected override void DoWork()
            {
                while (true)
                {
                    try
                    {
                        base.DoWork();
                        return;
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        this.HasFailures = true;
                        this.Error = e.Message;
                        this.tracer.RelatedError(11002, new EventMetadata { { "Exception", e.ToString() } }, "The object packfile index failed.");
                    }
                }
            }
        }
    }
}
