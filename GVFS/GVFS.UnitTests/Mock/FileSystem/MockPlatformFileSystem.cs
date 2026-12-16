using GVFS.Common.FileSystem;
using GVFS.Common.Tracing;
using Microsoft.Win32.SafeHandles;
using System;

namespace GVFS.UnitTests.Mock.FileSystem
{
    public class MockPlatformFileSystem : IPlatformFileSystem
    {
        public bool SupportsFileMode { get; set; } = true;
        public Action<SafeFileHandle> OnFlushFileBuffers { get; set; }

        public LogRetentionDirectory OpenLogRetentionDirectory(string path)
        {
            throw new NotSupportedException();
        }

        public void FlushFileBuffers(string path)
        {
            throw new NotSupportedException();
        }

        public void FlushFileBuffers(SafeFileHandle fileHandle)
        {
            if (this.OnFlushFileBuffers == null)
            {
                throw new NotSupportedException();
            }

            this.OnFlushFileBuffers(fileHandle);
        }

        public void MoveAndOverwriteFile(string sourceFileName, string destinationFilename)
        {
            throw new NotSupportedException();
        }

        public void ChangeMode(string path, ushort mode)
        {
            throw new NotSupportedException();
        }

        public bool TryGetNormalizedPath(string path, out string normalizedPath, out string errorMessage)
        {
            errorMessage = null;
            normalizedPath = path;
            return true;
        }

        public void SetDirectoryLastWriteTime(string path, DateTime lastWriteTime, out bool directoryExists)
        {
            throw new NotSupportedException();
        }

        /// <summary>
        /// Optional override for HydrateFile, letting tests script hydration results (success/failure
        /// per call) without needing a real platform file system. Defaults to null, preserving the
        /// original unconditional-throw behavior for tests that don't exercise hydration.
        /// </summary>
        public Func<string, byte[], (bool Succeeded, Exception Failure)> HydrateFileImplementation { get; set; }

        public bool HydrateFile(string fileName, byte[] buffer, out Exception failure)
        {
            if (this.HydrateFileImplementation != null)
            {
                (bool succeeded, failure) = this.HydrateFileImplementation(fileName, buffer);
                return succeeded;
            }

            throw new NotSupportedException();
        }

        public bool IsExecutable(string fileName)
        {
            throw new NotSupportedException();
        }

        public bool IsSocket(string fileName)
        {
            throw new NotSupportedException();
        }

        public bool TryCreateDirectoryAccessibleByAuthUsers(string directoryPath, out string error, ITracer tracer = null)
        {
            throw new NotSupportedException();
        }

        public bool TryCreateDirectoryWithAdminAndUserModifyPermissions(string directoryPath, out string error)
        {
            throw new NotSupportedException();
        }

        public bool TryCreateOrUpdateDirectoryToAdminModifyPermissions(ITracer tracer, string directoryPath, out string error)
        {
            throw new NotSupportedException();
        }

        public bool IsFileSystemSupported(string path, out string error)
        {
            error = null;
            return true;
        }

        public void EnsureDirectoryIsOwnedByCurrentUser(string workingDirectoryRoot)
        {
            throw new NotSupportedException();
        }
    }
}
