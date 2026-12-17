using GVFS.Common.FileSystem;
using GVFS.Common.Maintenance;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.Common.Git
{
    public enum PrefetchCheckpointStatus
    {
        Empty,
        EnvelopeChecked,
        Blocked,
    }

    public sealed class PrefetchCheckpointDiagnosis
    {
        internal PrefetchCheckpointDiagnosis(long timestamp, ExistingPackIndexDiagnosis failure)
        {
            this.Timestamp = timestamp;
            this.Failure = failure;
            this.Status = failure != null ? PrefetchCheckpointStatus.Blocked
                : timestamp < 0 ? PrefetchCheckpointStatus.Empty : PrefetchCheckpointStatus.EnvelopeChecked;
        }

        public long Timestamp { get; }
        public ExistingPackIndexDiagnosis Failure { get; }
        public PrefetchCheckpointStatus Status { get; }
    }

    /// <summary>
    /// Retains one negative diagnosis in its GVFS context, never a positive acceptance record.
    /// Operations stop at the first failure. Fresh checksum checks permit recovery or replacement.
    /// </summary>
    public sealed class PackIndexDiagnostics
    {
        public const int MaximumDirectoryEntries = 1024;
        public const int MaximumChecks = 32;
        public const long ScanByteBudget = 256L * 1024 * 1024;
        private readonly PhysicalFileSystem fileSystem;
        private readonly object diagnosisLock = new object();
        private string knownFailure;

        public PackIndexDiagnostics(PhysicalFileSystem fileSystem)
        {
            this.fileSystem = fileSystem;
        }

        public ExistingPackIndexDiagnosis Check(
            string indexPath, PackIndexValidationLevel level, long maximumIndexLength = long.MaxValue,
            CancellationToken cancellationToken = default)
        {
            lock (this.diagnosisLock)
            {
                ExistingPackIndexDiagnosis result = ExistingPackIndexValidator.Diagnose(
                    this.fileSystem, indexPath, level, maximumIndexLength, cancellationToken);
                if (!result.IsValid && result.Status != ExistingPackIndexStatus.Deferred)
                {
                    this.knownFailure ??= indexPath;
                }

                return result;
            }
        }

        public ExistingPackIndexDiagnosis RecheckKnownFailure(CancellationToken cancellationToken = default)
        {
            lock (this.diagnosisLock)
            {
                if (this.knownFailure == null)
                {
                    return null;
                }

                ExistingPackIndexDiagnosis result = ExistingPackIndexValidator.Diagnose(
                    this.fileSystem, this.knownFailure, PackIndexValidationLevel.Checksum, ScanByteBudget / 3, cancellationToken);
                if (!result.IsValid)
                {
                    return result;
                }

                this.knownFailure = null;
                return null;
            }
        }

        public PrefetchCheckpointDiagnosis DiagnosePrefetchCheckpoint(string packRoot, CancellationToken cancellationToken = default)
        {
            long timestamp = -1;
            ExistingPackIndexDiagnosis diagnosis = this.RecheckKnownFailure(cancellationToken);
            try
            {
                if (diagnosis == null)
                {
                    List<string> indexes = this.EnumerateIndexCandidates(packRoot)
                        .Where(path => PrefetchStep.GetPrefetchPackTimestamp(path).HasValue)
                        .Distinct(GVFSPlatform.Instance.Constants.PathComparer)
                        .OrderBy(path => PrefetchStep.GetPrefetchPackTimestamp(path).Value)
                        .ToList();
                    foreach (string index in indexes)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        diagnosis = this.Check(index, PackIndexValidationLevel.Envelope, cancellationToken: cancellationToken);
                        if (!diagnosis.IsValid)
                        {
                            return new PrefetchCheckpointDiagnosis(timestamp, diagnosis);
                        }

                        timestamp = PrefetchStep.GetPrefetchPackTimestamp(index).Value;
                    }

                    diagnosis = null;
                }
            }
            catch (ScanLimitException ex)
            {
                diagnosis = Deferred(ex.Message, PackIndexValidationLevel.Envelope);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                diagnosis = new ExistingPackIndexDiagnosis(null,
                    ExistingPackIndexValidator.Classify(ex, ExistingPackIndexStatus.MissingPack),
                    PackIndexValidationLevel.Envelope, ex.Message, packRoot, ex);
            }

            return new PrefetchCheckpointDiagnosis(timestamp, diagnosis);
        }

        public ExistingPackIndexDiagnosis Scan(string packRoot, IEnumerable<string> candidates, bool includeLegacyScan)
        {
            using CancellationTokenSource budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                ExistingPackIndexDiagnosis known = this.RecheckKnownFailure(budget.Token);
                if (known != null)
                {
                    return known;
                }

                HashSet<string> checkedPaths = new HashSet<string>(GVFSPlatform.Instance.Constants.PathComparer);
                long remainingBytes = ScanByteBudget;
                IEnumerable<string> paths = includeLegacyScan
                    ? candidates.Concat(this.EnumerateIndexCandidates(packRoot))
                    : candidates;
                foreach (string path in paths)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    if (!checkedPaths.Add(path))
                    {
                        continue;
                    }

                    if (checkedPaths.Count > MaximumChecks)
                    {
                        return Deferred("The scan reached its file-count budget.");
                    }

                    ExistingPackIndexDiagnosis result = this.Check(
                        path, PackIndexValidationLevel.Checksum, Math.Max(0, (remainingBytes - 4096) / 3), budget.Token);
                    if (!result.IsValid)
                    {
                        return result;
                    }

                    // Bound structural, checksum, and association reads with an upper estimate.
                    remainingBytes -= Math.Min(remainingBytes, (3 * result.IndexLength) + 4096);
                }

                return null;
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                return Deferred("The scan reached its time budget.");
            }
            catch (ScanLimitException ex)
            {
                return Deferred(ex.Message);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new ExistingPackIndexDiagnosis(null,
                    ExistingPackIndexValidator.Classify(ex, ExistingPackIndexStatus.MissingPack),
                    PackIndexValidationLevel.Checksum, ex.Message, packRoot, ex);
            }
        }

        public IEnumerable<string> EnumerateIndexCandidates(string packRoot)
        {
            int count = 0;
            foreach (string path in this.fileSystem.EnumerateFiles(packRoot))
            {
                if (++count > MaximumDirectoryEntries)
                {
                    throw new ScanLimitException();
                }

                string extension = Path.GetExtension(path);
                if (extension.Equals(".idx", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".pack", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(GVFSConstants.InProgressPrefetchMarkerExtension, StringComparison.OrdinalIgnoreCase))
                {
                    yield return Path.ChangeExtension(path, ".idx");
                }
            }
        }

        internal static ExistingPackIndexDiagnosis Deferred(string reason, PackIndexValidationLevel level = PackIndexValidationLevel.Checksum)
        {
            return new ExistingPackIndexDiagnosis(null, ExistingPackIndexStatus.Deferred, level, reason);
        }

        internal sealed class ScanLimitException : IOException
        {
            public ScanLimitException() : base("The scan reached its directory-entry budget.") { }
        }
    }
}
