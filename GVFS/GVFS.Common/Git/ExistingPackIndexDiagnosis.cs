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
        UnsupportedIndex,
        InvalidPack,
        UnsupportedPack,
        MissingIndex,
        MissingPack,
        Incomplete,
        AccessDenied,
        SharingViolation,
        DeviceUnavailable,
        IoFailure,
        Deferred,
    }

    public sealed class ExistingPackIndexDiagnosis
    {
        internal ExistingPackIndexDiagnosis(
            string indexPath, ExistingPackIndexStatus status, PackIndexValidationLevel level, string error = null,
            string failedPath = null, Exception exception = null, long indexLength = 0)
        {
            this.IndexPath = indexPath;
            this.Status = status;
            this.Level = level;
            this.Error = error;
            this.FailedPath = failedPath ?? indexPath;
            this.Exception = exception;
            this.IndexLength = indexLength;
        }

        public string IndexPath { get; }
        public ExistingPackIndexStatus Status { get; }
        public PackIndexValidationLevel Level { get; }
        public string Error { get; }
        public string FailedPath { get; }
        public Exception Exception { get; }
        public long IndexLength { get; }
        public bool IsValid => this.Status == ExistingPackIndexStatus.Valid;

        public string Description => $"Pack index diagnosis for '{this.FailedPath}': {this.Status}. {this.Error}";

        public void Report(ITracer tracer, string source, int? gitExitCode = null)
        {
            EventMetadata metadata = new EventMetadata
            {
                { "Operation", "ExistingPackIndexDiagnosis" },
                { "Index", Path.GetFileName(this.IndexPath) },
                { "FailureCategory", this.Status.ToString() },
                { "ValidationLevel", this.Level.ToString() },
                { "Source", source },
                { "GitExitCode", gitExitCode },
                { "DetectionEnabled", true },
                { "AutomaticIndexRepairEnabled", false },
                { "PackChecksumVerified", false },
                { "Reason", this.Error },
            };
            if (this.Exception != null)
            {
                metadata.Add("Exception", this.Exception.ToString());
                metadata.Add("HResult", this.Exception.HResult);
                if ((this.Exception.HResult & unchecked((int)0xffff0000)) == unchecked((int)0x80070000))
                {
                    metadata.Add("NativeError", this.Exception.HResult & 0xffff);
                }
            }

            tracer.RelatedWarning(11501, metadata, "Existing pack index checks stopped the operation. No automatic index repair occurred.", Keywords.Telemetry);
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
                if (index.Length > maximumIndexLength)
                {
                    return new ExistingPackIndexDiagnosis(indexPath, ExistingPackIndexStatus.Deferred, level,
                        "The index exceeds the remaining scan byte budget.");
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
                    return new ExistingPackIndexDiagnosis(indexPath, ExistingPackIndexStatus.InvalidIndex, level, association.Error);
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
            if (exception is FileNotFoundException || exception is DirectoryNotFoundException)
            {
                return missingStatus;
            }

            if (exception is UnauthorizedAccessException)
            {
                return ExistingPackIndexStatus.AccessDenied;
            }

            if ((exception.HResult & unchecked((int)0xffff0000)) == unchecked((int)0x80070000))
            {
                return (exception.HResult & 0xffff) switch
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
