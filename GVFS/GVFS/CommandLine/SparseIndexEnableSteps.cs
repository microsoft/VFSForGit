using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Sparse;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.CommandLine
{
    /// <summary>
    /// The steps that turn the sparse index on: the settings, the cone file, and the state file.
    /// <c>gvfs sparse-index --enable</c> and <c>gvfs clone --sparse-index</c> both use them, so
    /// that a cloned enlistment has exactly what enable writes. The caller runs the steps in this
    /// order, holds the mount lock, and writes the state file last (see <see cref="SparseIndexOptIn"/>).
    /// Each step logs its failure and returns null, or the cause of the failure.
    /// </summary>
    internal static class SparseIndexEnableSteps
    {
        /// <summary>
        /// Set <see cref="SparseIndexOptIn.EnableSettings"/> in the local Git config, in order.
        /// Stop at the first setting that fails.
        /// </summary>
        public static string SetSettings(ITracer tracer, GitProcess git)
        {
            foreach (KeyValuePair<string, string> setting in SparseIndexOptIn.EnableSettings)
            {
                GitProcess.Result result = git.SetInLocalConfig(setting.Key, setting.Value);
                if (result.ExitCodeIsFailure)
                {
                    EventMetadata metadata = new EventMetadata();
                    metadata.Add("Setting", setting.Key);
                    metadata.Add("Errors", result.Errors);
                    tracer.RelatedError(metadata, "Cannot set a sparse-index setting");
                    return $"Cannot set {setting.Key}: {result.Errors}";
                }
            }

            return null;
        }

        /// <summary>Write <paramref name="cone"/> to the sparse-checkout file in the format of the mount.</summary>
        public static string WriteConeFile(ITracer tracer, GVFSEnlistment enlistment, ConePatternSet cone)
        {
            PhysicalFileSystem fileSystem = new PhysicalFileSystem();
            string sparseCheckoutPath = SparseCheckoutPathResolver.GetSparseCheckoutFilePath(enlistment);
            ConeFileWriteResult writeResult;
            string backupPath;
            Exception writeError;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(sparseCheckoutPath));
                writeResult = new ConeFileWriter(fileSystem).Write(sparseCheckoutPath, cone, out backupPath, out writeError);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                writeResult = ConeFileWriteResult.Failed;
                backupPath = null;
                writeError = e;
            }

            if (writeResult == ConeFileWriteResult.Failed)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Path", sparseCheckoutPath);
                metadata.Add("Exception", writeError?.ToString());
                tracer.RelatedError(metadata, "Cannot write the cone file");
                return $"Cannot write '{sparseCheckoutPath}': {writeError?.Message}";
            }

            if (backupPath != null)
            {
                fileSystem.TryDeleteFile(backupPath);
            }

            return null;
        }

        /// <summary>Write the state file of <see cref="SparseIndexState"/> with "on".</summary>
        public static string WriteRecord(ITracer tracer, GVFSEnlistment enlistment)
        {
            string recordPath = SparseIndexState.GetRecordPath(enlistment.PrimaryDotGVFSRoot);
            if (!new PhysicalFileSystem().TryWriteTempFileAndRename(recordPath, SparseIndexState.OnContent + Environment.NewLine, out Exception error))
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Path", recordPath);
                metadata.Add("Exception", error?.ToString());
                tracer.RelatedError(metadata, "Cannot write the sparse-index state file");
                return $"Cannot write '{recordPath}': {error?.Message}";
            }

            return null;
        }
    }
}
