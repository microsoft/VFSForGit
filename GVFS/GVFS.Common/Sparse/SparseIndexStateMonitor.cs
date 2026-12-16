using GVFS.Common.Tracing;
using System;
using System.Threading;

namespace GVFS.Common.Sparse
{
    /// <summary>
    /// Checks, while the mount runs, that the Git config and the sparse-index state file still
    /// agree with the mode of the mount (see <see cref="SparseIndexState"/>). The mount calls
    /// <see cref="Check"/> before it answers a GVFS lock request, so the mismatch file exists
    /// before the pre-command hook of that command looks for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Check"/> compares a stamp of the config files and the state file (for example
    /// their last write times and lengths) with the stamp of the last check. Only when the stamp
    /// changed does it read the settings and the state file again. A lock request thus costs a
    /// few file status reads.
    /// </para>
    /// <para>
    /// When a setting cannot be read, or the mismatch file cannot be written or deleted, the
    /// monitor does not keep the stamp, so the next lock request checks again. When a mismatch
    /// exists but the mismatch file cannot be written, <see cref="Check"/> returns false, and the
    /// mount must not give the lock: the hook would not see the mismatch.
    /// </para>
    /// <para>
    /// A mismatch file of an earlier monitor can exist (for example after the mount restarted its
    /// callbacks), so the monitor deletes it at the first check that finds no mismatch.
    /// </para>
    /// </remarks>
    public sealed class SparseIndexStateMonitor
    {
        private readonly Lock checkLock = new Lock();
        private readonly ITracer tracer;
        private readonly SparseIndexMode record;
        private readonly string recordPath;
        private readonly Func<string> readStamp;
        private readonly Func<SparseIndexRequest> readRequest;
        private readonly Func<SparseIndexMode> readRecord;
        private readonly Action<string[]> writeMismatch;
        private readonly Action deleteMismatch;
        private readonly bool linkedWorktree;

        private bool hasStamp;
        private string lastStamp;

        // The lines in the mismatch file, an empty array when a file of an earlier monitor can
        // exist, or null when there is no file.
        private string[] publishedMismatch = Array.Empty<string>();

        // The mismatch that the monitor could not write, or null.
        private string[] unpublishedMismatch;

        /// <param name="tracer">The tracer.</param>
        /// <param name="record">The mode that the state file recorded when the mount started.</param>
        /// <param name="recordPath">The path of the state file, for the message.</param>
        /// <param name="readStamp">
        /// Returns a value that changes when the config files or the state file change. Can throw.
        /// </param>
        /// <param name="readRequest">Reads the sparse-index settings from the Git config.</param>
        /// <param name="readRecord">Reads the state file.</param>
        /// <param name="writeMismatch">Writes the mismatch file with the given lines. Can throw.</param>
        /// <param name="deleteMismatch">Deletes the mismatch file. Can throw.</param>
        /// <param name="linkedWorktree">True for the mount of a linked worktree (see <see cref="SparseIndexState.GetLinkedWorktreeMismatch"/>).</param>
        public SparseIndexStateMonitor(
            ITracer tracer,
            SparseIndexMode record,
            string recordPath,
            Func<string> readStamp,
            Func<SparseIndexRequest> readRequest,
            Func<SparseIndexMode> readRecord,
            Action<string[]> writeMismatch,
            Action deleteMismatch,
            bool linkedWorktree = false)
        {
            this.tracer = tracer ?? throw new ArgumentNullException(nameof(tracer));
            this.record = record;
            this.recordPath = recordPath;
            this.readStamp = readStamp ?? throw new ArgumentNullException(nameof(readStamp));
            this.readRequest = readRequest ?? throw new ArgumentNullException(nameof(readRequest));
            this.readRecord = readRecord ?? throw new ArgumentNullException(nameof(readRecord));
            this.writeMismatch = writeMismatch ?? throw new ArgumentNullException(nameof(writeMismatch));
            this.deleteMismatch = deleteMismatch ?? throw new ArgumentNullException(nameof(deleteMismatch));
            this.linkedWorktree = linkedWorktree;
        }

        /// <summary>The lines of the current mismatch, or null.</summary>
        public string[] CurrentMismatch
        {
            get
            {
                lock (this.checkLock)
                {
                    return this.unpublishedMismatch ?? (this.publishedMismatch?.Length > 0 ? this.publishedMismatch : null);
                }
            }
        }

        /// <summary>
        /// If a config file or the state file changed since the last check, read them again, and
        /// write or delete the mismatch file. Never throws.
        /// </summary>
        /// <returns>
        /// False when a mismatch exists that the mismatch file does not show. The caller must not
        /// give the GVFS lock then.
        /// </returns>
        public bool Check()
        {
            lock (this.checkLock)
            {
                string stamp;
                try
                {
                    stamp = this.readStamp();
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    this.TraceWarning("Cannot read the status of the config files", e);
                    this.hasStamp = false;
                    return this.unpublishedMismatch == null;
                }

                if (this.hasStamp && string.Equals(stamp, this.lastStamp, StringComparison.Ordinal))
                {
                    return this.unpublishedMismatch == null;
                }

                string[] mismatch;
                bool readFailed;
                try
                {
                    SparseIndexMode currentRecord = this.readRecord();
                    SparseIndexRequest request = this.readRequest();
                    mismatch = currentRecord != this.record
                        ? SparseIndexState.GetRecordChangedLines(this.record, currentRecord, this.recordPath)
                        : this.GetMismatch(request);
                    readFailed = request.HasUnreadableSetting || currentRecord == SparseIndexMode.Unreadable;
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    this.TraceWarning("Cannot read the sparse-index settings", e);
                    mismatch = this.GetMismatch(SparseIndexRequest.Unreadable(e.Message));
                    readFailed = true;
                }

                if (!this.TryPublish(mismatch))
                {
                    this.hasStamp = false;
                    return mismatch == null;
                }

                // A setting that cannot be read can be a write that is not complete, so read again
                // at the next request.
                this.hasStamp = !readFailed;
                this.lastStamp = stamp;
                return true;
            }
        }

        private static bool SameLines(string[] first, string[] second)
        {
            return first != null && second != null &&
                string.Join("\n", first).Equals(string.Join("\n", second), StringComparison.Ordinal);
        }

        private string[] GetMismatch(SparseIndexRequest request)
        {
            return this.linkedWorktree
                ? SparseIndexState.GetLinkedWorktreeMismatch(request)
                : SparseIndexState.GetMismatch(this.record, request, this.recordPath);
        }

        private bool TryPublish(string[] mismatch)
        {
            if (mismatch != null && !SameLines(this.publishedMismatch, mismatch) && !SameLines(this.unpublishedMismatch, mismatch))
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Area", nameof(SparseIndexStateMonitor));
                metadata.Add("Record", this.record.ToString());
                metadata.Add(TracingConstants.MessageKey.WarningMessage, string.Join(" ", mismatch));
                this.tracer.RelatedEvent(EventLevel.Warning, "SparseIndexSettingsMismatch", metadata, Keywords.Telemetry);
            }

            try
            {
                if (mismatch != null)
                {
                    if (!SameLines(this.publishedMismatch, mismatch))
                    {
                        this.writeMismatch(mismatch);
                    }
                }
                else if (this.publishedMismatch != null)
                {
                    this.deleteMismatch();
                    if (this.publishedMismatch.Length > 0)
                    {
                        this.tracer.RelatedInfo($"{nameof(SparseIndexStateMonitor)}: the sparse-index settings agree with the state file again");
                    }
                }

                this.publishedMismatch = mismatch;
                this.unpublishedMismatch = null;
                return true;
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                this.TraceWarning(mismatch != null ? "Cannot write the mismatch file" : "Cannot delete the mismatch file", e);
                this.unpublishedMismatch = mismatch;
                return false;
            }
        }

        private void TraceWarning(string message, Exception e)
        {
            EventMetadata metadata = new EventMetadata();
            metadata.Add("Area", nameof(SparseIndexStateMonitor));
            metadata.Add("Exception", e.ToString());
            this.tracer.RelatedWarning(metadata, message);
        }
    }
}
