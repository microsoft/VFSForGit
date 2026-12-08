using System;
using System.Collections.Generic;
using System.Linq;

namespace GVFS.Common.Tracing
{
    public class LogRetentionPolicy
    {
        private readonly long maximumBytes;

        public LogRetentionPolicy(long maximumBytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);

            this.maximumBytes = maximumBytes;
        }

        public EventMetadata Clean(LogRetentionDirectory directory)
        {
            if (!directory.TryAcquireCleanupLock())
            {
                return new EventMetadata { { "MaximumBytes", this.maximumBytes }, { "SkippedConcurrentCleanup", true } };
            }

            List<LogRetentionFile> files = directory.ReadFiles(out int inaccessibleBefore);
            long bytes = files.Sum(file => file.Length);
            HashSet<string> protectedNames = GetProtectedNames(files);
            HashSet<string> currentMounts = new HashSet<string>(
                files.Where(file => file.LogType == GVFSConstants.LogFileTypes.MountProcess && file.IsInUse)
                    .Select(file => file.Invocation),
                StringComparer.Ordinal);

            long remainingBytes = bytes;
            long deletedBytes = 0;
            int deletedFiles = 0;
            int failures = 0;
            int lastError = 0;
            HashSet<string> deniedDeletes = new HashSet<string>(StringComparer.Ordinal);
            List<LogRetentionFile> eligible = files
                .Where(file => !file.IsUnsafe && !file.IsInUse && !protectedNames.Contains(file.Name))
                .OrderBy(file => currentMounts.Contains(file.Invocation) ? 1 : 0)
                .ThenBy(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.StartTime)
                .ThenBy(file => file.Invocation, StringComparer.Ordinal)
                .ThenBy(file => file.Part)
                .ToList();

            foreach (LogRetentionFile file in eligible)
            {
                if (remainingBytes <= this.maximumBytes)
                {
                    break;
                }

                if (directory.TryDelete(file, out int errorCode))
                {
                    remainingBytes -= file.Length;
                    deletedFiles++;
                    deletedBytes += file.Length;
                }
                else
                {
                    failures++;
                    lastError = errorCode;
                    if (errorCode == 5)
                    {
                        deniedDeletes.Add(file.Name);
                    }
                }
            }

            // Writers and other processes can change the directory during cleanup.
            List<LogRetentionFile> retained = directory.ReadFiles(out int inaccessibleAfter);
            HashSet<string> retainedProtected = GetProtectedNames(retained);
            long retainedBytes = retained.Sum(file => file.Length);
            return new EventMetadata
            {
                { "MaximumBytes", this.maximumBytes },
                { "PreCleanupFileCount", files.Count + inaccessibleBefore },
                { "PreCleanupBytes", bytes },
                { "PreCleanupSizeSummaryComplete", inaccessibleBefore == 0 },
                { "LargestFileBytes", files.Count == 0 ? 0 : files.Max(file => file.Length) },
                { "DeletedFileCount", deletedFiles },
                { "DeletedBytes", deletedBytes },
                { "RetainedFileCount", retained.Count + inaccessibleAfter },
                { "RetainedBytes", retainedBytes },
                { "ProtectedBytes", retained.Where(file => retainedProtected.Contains(file.Name)).Sum(file => file.Length) },
                { "ActiveOrLockedBytes", retained.Where(file => file.IsInUse).Sum(file => file.Length) },
                { "UnsafeBytes", retained.Where(file => file.IsUnsafe).Sum(file => file.Length) },
                { "IncompleteSegmentCount", retained.Count(file => !file.IsCompleteSegment) },
                { "InaccessibleFileCount", inaccessibleAfter + retained.Count(file => file.IsInaccessible || deniedDeletes.Contains(file.Name)) },
                { "InaccessibleBytes", retained.Where(file => file.IsInaccessible || deniedDeletes.Contains(file.Name)).Sum(file => file.Length) },
                { "RetainedSizeSummaryComplete", inaccessibleAfter == 0 },
                { "DeletionFailureCount", failures },
                { "LastDeletionErrorCode", lastError },
                { "ExcessBytes", Math.Max(0, retainedBytes - this.maximumBytes) },
            };
        }

        private static HashSet<string> GetProtectedNames(List<LogRetentionFile> files)
        {
            return new HashSet<string>(
                files.Where(file => file.IsCompleteSegment && !file.IsReparsePoint && !file.IsDirectory).GroupBy(file => file.LogType)
                    .Select(group => group.GroupBy(file => file.Invocation)
                        .OrderByDescending(invocation => invocation.First().StartTime)
                        .ThenByDescending(invocation => invocation.Max(file => file.CreationTimeUtc))
                        .ThenByDescending(invocation => invocation.Key, StringComparer.Ordinal)
                        .First()
                        .OrderByDescending(file => file.Part).First().Name),
                StringComparer.Ordinal);
        }
    }
}
