using System;
using System.Collections.Generic;

namespace GVFS.Common.Tracing
{
    public abstract class LogRetentionDirectory : IDisposable
    {
        public const string CleanupLockFileName = ".gvfs-log-retention.lock";

        public abstract bool TryAcquireCleanupLock();

        public abstract List<LogRetentionFile> ReadFiles(out int inaccessibleFiles);

        // Implementations must recheck file identity and inactivity under an exclusive handle,
        // then delete that same handle without following a reparse point.
        public abstract bool TryDelete(LogRetentionFile file, out int errorCode);

        public abstract void Dispose();
    }
}
