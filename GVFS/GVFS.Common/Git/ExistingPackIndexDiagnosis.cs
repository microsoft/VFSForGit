using GVFS.Common.FileSystem;
using GVFS.Common.Tracing;
using System;
using System.IO;
using System.Threading;

namespace GVFS.Common.Git
{
    public enum ExistingPackIndexStatus
    {
        Valid,
        InvalidIndex,
        PairMismatch,
        UnsupportedIndex,
        InvalidPack,
        UnsupportedPack,
        MissingIndex,
        MissingPack,
        MissingDirectory,
        Incomplete,
        AccessDenied,
        SharingViolation,
        DeviceUnavailable,
        IoFailure,
        UnverifiedPackFailure,
        Deferred,
    }

    public enum PackIndexDiagnosisSource
    {
        Unknown,
        GitDiagnostic,
        LegacyScan,
        KnownFailure,
        PrefetchCheckpoint,
        RecoveryVerification,
    }

    public sealed class ExistingPackIndexDiagnosis
    {
        internal ExistingPackIndexDiagnosis(
            string indexPath, ExistingPackIndexStatus status, PackIndexValidationLevel level, string error = null,
            string failedPath = null, Exception exception = null, long indexLength = 0,
            PackIndexDiagnosisSource source = PackIndexDiagnosisSource.Unknown, bool isAdvisory = false)
        {
            this.IndexPath = indexPath;
            this.Status = status;
            this.Level = level;
            this.Error = error;
            this.FailedPath = failedPath ?? indexPath;
            this.Exception = exception;
            this.IndexLength = indexLength;
            this.Source = source;
            this.IsAdvisory = isAdvisory;
        }

        public string IndexPath { get; }
        public ExistingPackIndexStatus Status { get; }
        public PackIndexValidationLevel Level { get; }
        public string Error { get; }
        public string FailedPath { get; }
        public Exception Exception { get; }
        public long IndexLength { get; }
        public PackIndexDiagnosisSource Source { get; }
        public bool IsAdvisory { get; }
        public bool IsValid => this.Status == ExistingPackIndexStatus.Valid;

        public string Description => $"Pack index diagnosis for '{this.FailedPath}': {this.Status}. {this.Error} Check the logs. " +
            (this.Status is ExistingPackIndexStatus.AccessDenied or ExistingPackIndexStatus.SharingViolation
                or ExistingPackIndexStatus.DeviceUnavailable or ExistingPackIndexStatus.IoFailure
                ? "Retry after the file or device becomes available."
                : $"To restore legacy behavior, run 'git config --local {GVFSConstants.GitConfig.DetectInvalidPackIndexes} false'. " +
                  "Legacy recovery can delete packs. Protect local-only objects before recovery. " +
                  "The flag change does not repair files or prove cache health.");

        public void Report(
            ITracer tracer, PackIndexDiagnosisSource operationSource, int? gitExitCode = null,
            bool? recoveryEnabled = null, bool operationStopped = true, bool gitErrorsTruncated = false)
        {
            EventMetadata metadata = new EventMetadata
            {
                { "Operation", "ExistingPackIndexDiagnosis" },
                { "Index", Path.GetFileName(this.IndexPath) },
                { "FailureCategory", this.Status.ToString() },
                { "ValidationLevel", this.Level.ToString() },
                { "Source", (this.Source == PackIndexDiagnosisSource.Unknown ? operationSource : this.Source).ToString() },
                { "OperationSource", operationSource.ToString() },
                { "GitExitCode", gitExitCode },
                { "GitErrorsTruncated", gitErrorsTruncated },
                { "DetectionEnabled", true },
                { "AutomaticIndexRepairEnabled", false },
                { "PackfileRecoveryEnabled", recoveryEnabled },
                { "OperationStopped", operationStopped },
                { "CoverageOnly", this.IsAdvisory && this.Status == ExistingPackIndexStatus.Deferred },
                { "PackChecksumVerified", false },
                { "Reason", this.Error },
            };
            if (this.Exception != null)
            {
                metadata.Add("Exception", this.Exception.ToString());
                metadata.Add("HResult", this.Exception.HResult);
                int? nativeError = HydrationFailureDiagnostics.TryGetWin32ErrorCode(this.Exception.HResult);
                if (nativeError.HasValue)
                {
                    metadata.Add("NativeError", nativeError.Value);
                }
            }

            tracer.RelatedWarning(11501, metadata, "Existing pack index diagnosis. No automatic index repair occurred.", Keywords.Telemetry);
        }

        internal ExistingPackIndexDiagnosis WithSource(PackIndexDiagnosisSource source, bool isAdvisory = false)
        {
            return new ExistingPackIndexDiagnosis(this.IndexPath, this.Status, this.Level, this.Error,
                this.FailedPath, this.Exception, this.IndexLength, source, isAdvisory);
        }
    }

    /// <summary>
    /// Reads existing pairs without mutation. Validity describes the requested index checks and pack envelope, not pack contents.
    /// The caller owns scan limits. I/O failures remain distinct from invalid bytes.
    /// </summary>
    public static class ExistingPackIndexValidator
    {
        public static ExistingPackIndexDiagnosis Diagnose(
            PhysicalFileSystem fileSystem, string indexPath, PackIndexValidationLevel level,
            long maximumIndexLength = long.MaxValue, CancellationToken cancellationToken = default)
        {
            string path = Path.ChangeExtension(indexPath, GVFSConstants.InProgressPrefetchMarkerExtension);
            ExistingPackIndexStatus missingStatus = ExistingPackIndexStatus.MissingIndex;
            try
            {
                try
                {
                    fileSystem.GetAttributes(path);
                    return new ExistingPackIndexDiagnosis(indexPath, ExistingPackIndexStatus.Incomplete, level,
                        "A publication marker exists. File existence does not establish acceptance.", path);
                }
                catch (FileNotFoundException)
                {
                }

                path = indexPath;
                using Stream index = fileSystem.OpenFileStream(
                    indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, callFlushFileBuffers: false);
                if (!index.CanRead || !index.CanSeek)
                {
                    return new ExistingPackIndexDiagnosis(indexPath, ExistingPackIndexStatus.UnsupportedIndex, level,
                        "The path does not identify a readable, seekable index file.");
                }
                if (index.Length > maximumIndexLength)
                {
                    return new ExistingPackIndexDiagnosis(indexPath, ExistingPackIndexStatus.Deferred, level,
                        "The index exceeds the remaining scan byte budget.", indexLength: index.Length);
                }

                PackIndexValidationResult indexResult = PackIndexValidator.Validate(index, level, cancellationToken: cancellationToken);
                if (indexResult.Status != PackValidationStatus.Valid)
                {
                    return new ExistingPackIndexDiagnosis(indexPath,
                        indexResult.Status == PackValidationStatus.Unsupported ? ExistingPackIndexStatus.UnsupportedIndex : ExistingPackIndexStatus.InvalidIndex,
                        level, indexResult.Error);
                }

                path = Path.ChangeExtension(indexPath, ".pack");
                missingStatus = ExistingPackIndexStatus.MissingPack;
                using Stream pack = fileSystem.OpenFileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.Read, callFlushFileBuffers: false);
                if (!pack.CanRead || !pack.CanSeek)
                {
                    return new ExistingPackIndexDiagnosis(indexPath, ExistingPackIndexStatus.UnsupportedPack, level,
                        "The path does not identify a readable, seekable pack file.", path);
                }
                PackFileValidationResult packResult = PackFileValidator.ReadMetadata(pack, cancellationToken);
                if (packResult.Status != PackValidationStatus.Valid)
                {
                    return new ExistingPackIndexDiagnosis(indexPath,
                        packResult.Status == PackValidationStatus.Unsupported ? ExistingPackIndexStatus.UnsupportedPack : ExistingPackIndexStatus.InvalidPack,
                        level, packResult.Error, path);
                }

                PackIndexValidationResult association = PackIndexValidator.Validate(
                    index, level == PackIndexValidationLevel.Envelope ? level : PackIndexValidationLevel.Structural,
                    packResult.Metadata, cancellationToken);
                if (association.Status != PackValidationStatus.Valid)
                {
                    return new ExistingPackIndexDiagnosis(indexPath, ExistingPackIndexStatus.PairMismatch, level, association.Error);
                }

                return new ExistingPackIndexDiagnosis(indexPath, ExistingPackIndexStatus.Valid, level, indexLength: index.Length);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new ExistingPackIndexDiagnosis(indexPath, Classify(ex, missingStatus), level, ex.Message, path, ex);
            }
        }

        internal static ExistingPackIndexStatus Classify(Exception exception, ExistingPackIndexStatus missingStatus)
        {
            if (exception is DirectoryNotFoundException)
            {
                return ExistingPackIndexStatus.MissingDirectory;
            }

            if (exception is FileNotFoundException)
            {
                return missingStatus;
            }

            if (exception is UnauthorizedAccessException)
            {
                return ExistingPackIndexStatus.AccessDenied;
            }

            int? nativeError = HydrationFailureDiagnostics.TryGetWin32ErrorCode(exception.HResult);
            if (nativeError.HasValue)
            {
                return nativeError.Value switch
                {
                    5 => ExistingPackIndexStatus.AccessDenied,
                    32 or 33 => ExistingPackIndexStatus.SharingViolation,
                    15 or 21 or 55 or 1167 => ExistingPackIndexStatus.DeviceUnavailable,
                    _ => ExistingPackIndexStatus.IoFailure,
                };
            }

            return ExistingPackIndexStatus.IoFailure;
        }
    }
}
