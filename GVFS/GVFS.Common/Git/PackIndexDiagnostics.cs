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
    /// Retains one negative diagnosis per context, never a positive acceptance record.
    /// Content failures require their original assurance. Other failures receive fresh envelope checks.
    /// </summary>
    public sealed class PackIndexDiagnostics
    {
        public const int MaximumDirectoryEntries = 1024;
        public const int MaximumChecks = 32;
        public const long ScanByteBudget = 256L * 1024 * 1024;
        private const int EstimatedIndexPasses = 3;
        private const int EstimatedReadOverhead = 4096;
        private readonly PhysicalFileSystem fileSystem;
        private readonly TimeProvider timeProvider;
        private readonly long byteBudget;
        private readonly object diagnosisLock = new object();
        private ExistingPackIndexDiagnosis knownFailure;
        private int legacyScanOffset;

        public PackIndexDiagnostics(PhysicalFileSystem fileSystem, TimeProvider timeProvider = null, long byteBudget = ScanByteBudget)
        {
            ArgumentNullException.ThrowIfNull(fileSystem);
            if (byteBudget <= EstimatedReadOverhead)
            {
                throw new ArgumentOutOfRangeException(nameof(byteBudget));
            }

            this.fileSystem = fileSystem;
            this.timeProvider = timeProvider ?? TimeProvider.System;
            this.byteBudget = byteBudget;
        }

        public ExistingPackIndexDiagnosis Check(
            string indexPath, PackIndexValidationLevel level, long maximumIndexLength = long.MaxValue,
            CancellationToken cancellationToken = default)
        {
            lock (this.diagnosisLock)
            {
                ExistingPackIndexDiagnosis result = ExistingPackIndexValidator.Diagnose(
                    this.fileSystem, indexPath, level, maximumIndexLength, cancellationToken);
                this.RememberFailure(result);

                return result;
            }
        }

        public ExistingPackIndexDiagnosis CheckCandidate(string indexPath, CancellationToken cancellationToken = default)
        {
            using WorkBudget budget = new WorkBudget(this.timeProvider, this.byteBudget, cancellationToken);
            try
            {
                return this.CheckWithBudget(indexPath, budget);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.Expired)
            {
                return Deferred(indexPath, "The diagnosis reached its time budget.");
            }
        }

        internal ExistingPackIndexDiagnosis ObserveLegacyRecovery(string packRoot, CancellationToken cancellationToken)
        {
            using WorkBudget budget = new WorkBudget(this.timeProvider, this.byteBudget, cancellationToken);
            try
            {
                lock (this.diagnosisLock)
                {
                    if (this.knownFailure?.Status != ExistingPackIndexStatus.InvalidPack)
                    {
                        return this.knownFailure;
                    }

                    string indexPath = this.knownFailure.IndexPath;
                    long? timestamp = PrefetchStep.GetPrefetchPackTimestamp(indexPath);
                    if (timestamp.HasValue)
                    {
                        List<string> candidates = this.ReadCandidates(packRoot, budget.Token, out bool truncated);
                        if (truncated)
                        {
                            return Deferred(packRoot, "The removed incremental suffix could not be fully checked.");
                        }

                        if (candidates.Any(path => PrefetchStep.GetPrefetchPackTimestamp(path) >= timestamp))
                        {
                            return new ExistingPackIndexDiagnosis(indexPath, ExistingPackIndexStatus.Incomplete,
                                PackIndexValidationLevel.Envelope, "The incremental suffix remains after legacy recovery.");
                        }
                    }
                    else
                    {
                        ExistingPackIndexDiagnosis probe = this.ProbeCandidate(indexPath, out bool exists);
                        if (probe != null || exists)
                        {
                            return probe ?? this.knownFailure;
                        }
                    }

                    this.knownFailure = null;
                    return null;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.Expired)
            {
                return Deferred(packRoot, "The recovery check reached its time budget.");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return DirectoryFailure(packRoot, PackIndexValidationLevel.Envelope, ex);
            }
        }

        public PrefetchCheckpointDiagnosis DiagnosePrefetchCheckpoint(string packRoot, CancellationToken cancellationToken = default)
        {
            using WorkBudget budget = new WorkBudget(this.timeProvider, this.byteBudget, cancellationToken);
            long timestamp = -1;
            try
            {
                ExistingPackIndexDiagnosis known = this.RecheckKnownFailure(budget);
                if (known != null)
                {
                    return new PrefetchCheckpointDiagnosis(timestamp, known);
                }

                List<string> candidates = this.ReadCandidates(packRoot, budget.Token, out bool truncated);
                List<(long? Timestamp, string Path)> indexes = candidates
                    .Select(path => (Timestamp: PrefetchStep.GetPrefetchPackTimestamp(path), Path: path))
                    .Where(item => item.Timestamp.HasValue)
                    .OrderBy(item => item.Timestamp.Value)
                    .ToList();
                foreach ((long? Timestamp, string Path) index in indexes)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    ExistingPackIndexDiagnosis diagnosis = this.Check(
                        index.Path, PackIndexValidationLevel.Envelope, cancellationToken: budget.Token);
                    if (!diagnosis.IsValid)
                    {
                        return new PrefetchCheckpointDiagnosis(timestamp, diagnosis);
                    }

                    timestamp = index.Timestamp.Value;
                }

                return new PrefetchCheckpointDiagnosis(timestamp, truncated
                    ? Deferred(packRoot, "The checkpoint reached its directory-entry budget.", PackIndexValidationLevel.Envelope)
                    : null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.Expired)
            {
                return new PrefetchCheckpointDiagnosis(timestamp,
                    Deferred(packRoot, "The checkpoint reached its time budget.", PackIndexValidationLevel.Envelope));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new PrefetchCheckpointDiagnosis(timestamp, DirectoryFailure(packRoot, PackIndexValidationLevel.Envelope, ex));
            }
        }

        public ExistingPackIndexDiagnosis Scan(
            string packRoot, IEnumerable<string> candidates, bool includeLegacyScan, CancellationToken cancellationToken = default)
        {
            using WorkBudget budget = new WorkBudget(this.timeProvider, this.byteBudget, cancellationToken);
            PackIndexDiagnosisSource source = PackIndexDiagnosisSource.KnownFailure;
            try
            {
                ExistingPackIndexDiagnosis known = this.RecheckKnownFailure(budget);
                if (known != null)
                {
                    return known;
                }

                source = PackIndexDiagnosisSource.GitDiagnostic;
                ExistingPackIndexDiagnosis absentCandidate = null;
                int candidateCount = 0;
                foreach (string path in candidates.Distinct(GVFSPlatform.Instance.Constants.PathComparer))
                {
                    budget.Token.ThrowIfCancellationRequested();
                    if (++candidateCount > MaximumChecks)
                    {
                        return Deferred(packRoot, "The Git diagnostics exceed the candidate-count budget.").WithSource(source);
                    }
                    ExistingPackIndexDiagnosis probe = this.ProbeCandidate(path, out bool exists);
                    if (probe != null)
                    {
                        this.RememberFailure(probe);
                        return probe.WithSource(source);
                    }

                    if (!exists)
                    {
                        absentCandidate ??= new ExistingPackIndexDiagnosis(path, ExistingPackIndexStatus.MissingIndex,
                            PackIndexValidationLevel.Checksum, "No local pack, index, or marker matches the Git diagnostic.",
                            source: source, isAdvisory: true);
                        continue;
                    }

                    if (budget.HasChecksumCheck(path))
                    {
                        continue;
                    }

                    ExistingPackIndexDiagnosis diagnosis = this.CheckWithBudget(path, budget);
                    if (!diagnosis.IsValid)
                    {
                        return diagnosis.WithSource(source);
                    }
                }

                if (includeLegacyScan)
                {
                    source = PackIndexDiagnosisSource.LegacyScan;
                    List<string> legacy = this.ReadCandidates(packRoot, budget.Token, out bool truncated);
                    int offset = legacy.Count == 0 ? 0 : (int)(unchecked((uint)Interlocked.Increment(ref this.legacyScanOffset) - 1) % (uint)legacy.Count);
                    for (int i = 0; i < legacy.Count; i++)
                    {
                        string path = legacy[(offset + i) % legacy.Count];
                        if (budget.HasChecksumCheck(path))
                        {
                            continue;
                        }

                        ExistingPackIndexDiagnosis diagnosis = this.CheckWithBudget(path, budget);
                        if (!diagnosis.IsValid)
                        {
                            return diagnosis.WithSource(source, isAdvisory: diagnosis.Status == ExistingPackIndexStatus.Deferred);
                        }
                    }

                    if (truncated)
                    {
                        return Deferred(packRoot, "The legacy scan reached its directory-entry budget.").WithSource(source, isAdvisory: true);
                    }
                }

                return absentCandidate;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.Expired)
            {
                return Deferred(packRoot, "The scan reached its time budget.")
                    .WithSource(source, isAdvisory: source == PackIndexDiagnosisSource.LegacyScan);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return DirectoryFailure(packRoot, PackIndexValidationLevel.Checksum, ex).WithSource(source);
            }
        }

        private ExistingPackIndexDiagnosis RecheckKnownFailure(WorkBudget budget)
        {
            lock (this.diagnosisLock)
            {
                if (this.knownFailure == null)
                {
                    return null;
                }

                bool contentFailure = this.knownFailure.Status == ExistingPackIndexStatus.InvalidIndex
                    || this.knownFailure.Status == ExistingPackIndexStatus.PairMismatch;
                ExistingPackIndexDiagnosis result = this.CheckWithBudget(this.knownFailure.IndexPath, budget,
                    contentFailure ? this.knownFailure.Level : PackIndexValidationLevel.Envelope);
                if (!result.IsValid)
                {
                    return result.WithSource(PackIndexDiagnosisSource.KnownFailure);
                }

                this.knownFailure = null;
                return null;
            }
        }

        private ExistingPackIndexDiagnosis CheckWithBudget(
            string path, WorkBudget budget, PackIndexValidationLevel level = PackIndexValidationLevel.Checksum)
        {
            budget.Token.ThrowIfCancellationRequested();
            if (budget.CheckedPaths.Count >= MaximumChecks && !budget.CheckedPaths.ContainsKey(path))
            {
                return Deferred(path, "The scan reached its file-count budget.");
            }

            if (budget.RemainingBytes < EstimatedReadOverhead)
            {
                return Deferred(path, "The scan reached its byte budget.", level);
            }

            ExistingPackIndexDiagnosis result = this.Check(path, level,
                level == PackIndexValidationLevel.Envelope ? long.MaxValue
                    : Math.Max(0, (budget.RemainingBytes - EstimatedReadOverhead) / EstimatedIndexPasses),
                budget.Token);
            budget.CheckedPaths[path] = level;
            if (result.IsValid)
            {
                budget.RemainingBytes -= level == PackIndexValidationLevel.Envelope ? EstimatedReadOverhead
                    : (EstimatedIndexPasses * result.IndexLength) + EstimatedReadOverhead;
            }

            return result;
        }

        private void RememberFailure(ExistingPackIndexDiagnosis diagnosis)
        {
            if (!diagnosis.IsValid && diagnosis.Status != ExistingPackIndexStatus.Deferred)
            {
                lock (this.diagnosisLock)
                {
                    this.knownFailure ??= diagnosis;
                }
            }
        }

        private ExistingPackIndexDiagnosis ProbeCandidate(string indexPath, out bool exists)
        {
            exists = false;
            foreach (string path in new[]
            {
                indexPath, Path.ChangeExtension(indexPath, ".pack"),
                Path.ChangeExtension(indexPath, GVFSConstants.InProgressPrefetchMarkerExtension),
            })
            {
                try
                {
                    this.fileSystem.GetAttributes(path);
                    exists = true;
                    return null;
                }
                catch (FileNotFoundException)
                {
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return new ExistingPackIndexDiagnosis(indexPath,
                        ExistingPackIndexValidator.Classify(ex, ExistingPackIndexStatus.MissingIndex),
                        PackIndexValidationLevel.Checksum, ex.Message, path, ex);
                }
            }

            return null;
        }

        private List<string> ReadCandidates(string packRoot, CancellationToken cancellationToken, out bool truncated)
        {
            HashSet<string> candidates = new HashSet<string>(GVFSPlatform.Instance.Constants.PathComparer);
            int count = 0;
            truncated = false;
            foreach (string path in this.fileSystem.EnumerateFiles(packRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > MaximumDirectoryEntries)
                {
                    truncated = true;
                    break;
                }

                string extension = Path.GetExtension(path);
                if (extension.Equals(".idx", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".pack", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(GVFSConstants.InProgressPrefetchMarkerExtension, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(Path.ChangeExtension(path, ".idx"));
                }
            }

            return candidates.OrderBy(path => path, GVFSPlatform.Instance.Constants.PathComparer).ToList();
        }

        private static ExistingPackIndexDiagnosis Deferred(
            string path, string reason, PackIndexValidationLevel level = PackIndexValidationLevel.Checksum)
        {
            return new ExistingPackIndexDiagnosis(path, ExistingPackIndexStatus.Deferred, level, reason);
        }

        private static ExistingPackIndexDiagnosis DirectoryFailure(string packRoot, PackIndexValidationLevel level, Exception exception)
        {
            return new ExistingPackIndexDiagnosis(null,
                ExistingPackIndexValidator.Classify(exception, ExistingPackIndexStatus.MissingDirectory),
                level, exception.Message, packRoot, exception);
        }

        private sealed class WorkBudget : IDisposable
        {
            private readonly CancellationTokenSource deadline;
            private readonly CancellationTokenSource linked;

            public WorkBudget(TimeProvider timeProvider, long bytes, CancellationToken cancellationToken)
            {
                this.RemainingBytes = bytes;
                this.CheckedPaths = new Dictionary<string, PackIndexValidationLevel>(GVFSPlatform.Instance.Constants.PathComparer);
                this.deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), timeProvider);
                this.linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.deadline.Token);
            }

            public long RemainingBytes { get; set; }
            public Dictionary<string, PackIndexValidationLevel> CheckedPaths { get; }
            public CancellationToken Token => this.linked.Token;
            public bool Expired => this.deadline.IsCancellationRequested;

            public bool HasChecksumCheck(string path)
            {
                return this.CheckedPaths.TryGetValue(path, out PackIndexValidationLevel level) && level == PackIndexValidationLevel.Checksum;
            }

            public void Dispose()
            {
                this.linked.Dispose();
                this.deadline.Dispose();
            }
        }
    }
}
