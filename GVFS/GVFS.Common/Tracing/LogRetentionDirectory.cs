using System;
using System.Collections.Generic;
using System.Threading;

namespace GVFS.Common.Tracing
{
    public abstract class LogRetentionDirectory : IDisposable
    {
        public Exception FirstFailure { get; protected set; }

        public abstract List<LogRetentionFile> ReadFiles(out int inaccessibleFiles, CancellationToken cancellation = default);

        // Implementations must recheck file identity and inactivity under an exclusive handle,
        // then delete that same handle without following a reparse point.
        public abstract bool TryDelete(LogRetentionFile file, out int errorCode);

        public abstract void Dispose();
    }
}
