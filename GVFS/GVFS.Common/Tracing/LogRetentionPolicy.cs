using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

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

        public EventMetadata Clean(LogRetentionDirectory directory, CancellationToken cancellation = default)
        {
            List<LogRetentionFile> files = directory.ReadFiles(out int inaccessibleBefore, cancellation);
            BigInteger bytes = SumBytes(files);
            HashSet<string> protectedNames = GetProtectedNames(files);
            HashSet<string> currentMounts = new HashSet<string>(
                files.Where(file => file.LogType == GVFSConstants.LogFileTypes.MountProcess && file.IsInUse)
                    .Select(file => file.Invocation),
                StringComparer.Ordinal);

            BigInteger remainingBytes = bytes;
            BigInteger deletedBytes = 0;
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
                if (cancellation.IsCancellationRequested)
                {
                    return this.CanceledSummary(files.Count + inaccessibleBefore, bytes, deletedFiles, deletedBytes);
                }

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
            List<LogRetentionFile> retained;
            int inaccessibleAfter;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                retained = directory.ReadFiles(out inaccessibleAfter, cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return this.CanceledSummary(files.Count + inaccessibleBefore, bytes, deletedFiles, deletedBytes);
            }

            HashSet<string> retainedProtected = GetProtectedNames(retained);
            BigInteger retainedBytes = SumBytes(retained);
            return new EventMetadata
            {
                { "MaximumBytes", this.maximumBytes },
                { "PreCleanupFileCount", files.Count + inaccessibleBefore },
                { "PreCleanupBytes", ReportBytes(bytes) },
                { "PreCleanupSizeSummaryComplete", inaccessibleBefore == 0 && bytes <= long.MaxValue },
                { "LargestFileBytes", files.Count == 0 ? 0 : files.Max(file => file.Length) },
                { "DeletedFileCount", deletedFiles },
                { "DeletedBytes", ReportBytes(deletedBytes) },
                { "RetainedFileCount", retained.Count + inaccessibleAfter },
                { "RetainedBytes", ReportBytes(retainedBytes) },
                { "ProtectedBytes", ReportBytes(SumBytes(retained.Where(file => retainedProtected.Contains(file.Name)))) },
                { "ActiveOrLockedBytes", ReportBytes(SumBytes(retained.Where(file => file.IsInUse))) },
                { "UnsafeBytes", ReportBytes(SumBytes(retained.Where(file => file.IsUnsafe))) },
                { "IncompleteSegmentCount", retained.Count(file => !file.IsCompleteSegment) },
                { "InaccessibleFileCount", inaccessibleAfter + retained.Count(file => file.IsInaccessible || deniedDeletes.Contains(file.Name)) },
                { "InaccessibleBytes", ReportBytes(SumBytes(retained.Where(file => file.IsInaccessible || deniedDeletes.Contains(file.Name)))) },
                { "RetainedSizeSummaryComplete", inaccessibleAfter == 0 && retainedBytes <= long.MaxValue },
                { "ByteCountOverflow", bytes > long.MaxValue || retainedBytes > long.MaxValue || deletedBytes > long.MaxValue },
                { "DeletionFailureCount", failures },
                { "LastDeletionErrorCode", lastError },
                { "ExcessBytes", ReportBytes(BigInteger.Max(0, retainedBytes - this.maximumBytes)) },
            };
        }

        private static BigInteger SumBytes(IEnumerable<LogRetentionFile> files)
        {
            BigInteger total = 0;
            foreach (LogRetentionFile file in files)
            {
                total += file.Length;
            }

            return total;
        }

        private static long ReportBytes(BigInteger bytes) => (long)BigInteger.Min(bytes, long.MaxValue);

        private EventMetadata CanceledSummary(int beforeCount, BigInteger beforeBytes, int deletedFiles, BigInteger deletedBytes)
        {
            return new EventMetadata
            {
                { "MaximumBytes", this.maximumBytes },
                { "Canceled", true },
                { "PreCleanupFileCount", beforeCount },
                { "PreCleanupBytes", ReportBytes(beforeBytes) },
                { "DeletedFileCount", deletedFiles },
                { "DeletedBytes", ReportBytes(deletedBytes) },
                { "ByteCountOverflow", beforeBytes > long.MaxValue || deletedBytes > long.MaxValue },
                { "RetainedSizeSummaryComplete", false },
            };
        }

        private static HashSet<string> GetProtectedNames(List<LogRetentionFile> files)
        {
            return new HashSet<string>(
                files.Where(file => file.IsCompleteSegment && !file.IsReparsePoint && !file.IsDirectory).GroupBy(file => file.LogType)
                    .Select(group => group.GroupBy(file => file.Invocation)
                        .OrderByDescending(invocation => invocation.Max(file => file.CreationTimeUtc))
                        .ThenByDescending(invocation => invocation.First().StartTime)
                        .ThenByDescending(invocation => invocation.Key, StringComparer.Ordinal)
                        .First()
                        .OrderByDescending(file => file.Part).First().Name),
                StringComparer.Ordinal);
        }
    }
}
