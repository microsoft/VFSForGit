using GVFS.Common.Tracing;
using System;

namespace GVFS.Common.Sparse
{
    /// <summary>
    /// Checks, while the mount runs, that the Git config still agrees with the sparse-index state
    /// file (see <see cref="SparseIndexState"/>). The mount calls <see cref="Check"/> before it
    /// answers a GVFS lock request, so the mismatch file exists before the pre-command hook of
    /// that command looks for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Check"/> compares a stamp of the config file (for example its last write time
    /// and length) with the stamp of the last check. Only when the stamp changed does it read the
    /// settings again. A lock request thus costs one file status read.
    /// </para>
    /// <para>
    /// When a setting cannot be read, or the mismatch file cannot be written or deleted, the
    /// monitor does not keep the stamp, so the next lock request checks again.
    /// </para>
    /// <para>
    /// The mount refuses to start on a mismatch, and it deletes an old mismatch file before it
    /// creates the monitor. Thus the monitor starts with no mismatch.
    /// </para>
    /// </remarks>
    public sealed class SparseIndexStateMonitor
    {
        private readonly object checkLock = new object();
        private readonly ITracer tracer;
        private readonly SparseIndexMode record;
        private readonly string recordPath;
        private readonly Func<string> readConfigStamp;
        private readonly Func<SparseIndexRequest> readRequest;
        private readonly Action<string[]> writeMismatch;
        private readonly Action deleteMismatch;

        private bool hasStamp;
        private string lastStamp;
        private string[] currentMismatch;

        /// <param name="tracer">The tracer.</param>
        /// <param name="record">The mode that the state file recorded when the mount started.</param>
        /// <param name="recordPath">The path of the state file, for the message.</param>
        /// <param name="readConfigStamp">
        /// Returns a value that changes when the config file changes, or null when the file does
        /// not exist. Can throw.
        /// </param>
        /// <param name="readRequest">Reads the sparse-index settings from the Git config.</param>
        /// <param name="writeMismatch">Writes the mismatch file with the given lines. Can throw.</param>
        /// <param name="deleteMismatch">Deletes the mismatch file. Can throw.</param>
        public SparseIndexStateMonitor(
            ITracer tracer,
            SparseIndexMode record,
            string recordPath,
            Func<string> readConfigStamp,
            Func<SparseIndexRequest> readRequest,
            Action<string[]> writeMismatch,
            Action deleteMismatch)
        {
            this.tracer = tracer ?? throw new ArgumentNullException(nameof(tracer));
            this.record = record;
            this.recordPath = recordPath;
            this.readConfigStamp = readConfigStamp ?? throw new ArgumentNullException(nameof(readConfigStamp));
            this.readRequest = readRequest ?? throw new ArgumentNullException(nameof(readRequest));
            this.writeMismatch = writeMismatch ?? throw new ArgumentNullException(nameof(writeMismatch));
            this.deleteMismatch = deleteMismatch ?? throw new ArgumentNullException(nameof(deleteMismatch));
        }

        /// <summary>The lines of the current mismatch, or null.</summary>
        public string[] CurrentMismatch
        {
            get
            {
                lock (this.checkLock)
                {
                    return this.currentMismatch;
                }
            }
        }

        /// <summary>
        /// If the config file changed since the last check, read the settings again, and write or
        /// delete the mismatch file. Never throws.
        /// </summary>
        public void Check()
        {
            lock (this.checkLock)
            {
                string stamp;
                try
                {
                    stamp = this.readConfigStamp();
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    this.TraceWarning("Cannot read the status of the config file", e);
                    this.hasStamp = false;
                    return;
                }

                if (this.hasStamp && string.Equals(stamp, this.lastStamp, StringComparison.Ordinal))
                {
                    return;
                }

                SparseIndexRequest request = this.readRequest();
                string[] mismatch = SparseIndexState.GetMismatch(this.record, request, this.recordPath);
                if (!this.TryPublish(mismatch))
                {
                    this.hasStamp = false;
                    return;
                }

                // A setting that cannot be read can be a write that is not complete, so read again
                // at the next request.
                this.hasStamp = !request.HasUnreadableSetting;
                this.lastStamp = stamp;
            }
        }

        private bool TryPublish(string[] mismatch)
        {
            try
            {
                if (mismatch != null)
                {
                    if (this.currentMismatch == null || !string.Join("\n", this.currentMismatch).Equals(string.Join("\n", mismatch), StringComparison.Ordinal))
                    {
                        this.writeMismatch(mismatch);
                        EventMetadata metadata = new EventMetadata();
                        metadata.Add("Area", nameof(SparseIndexStateMonitor));
                        metadata.Add("Record", this.record.ToString());
                        metadata.Add(TracingConstants.MessageKey.WarningMessage, string.Join(" ", mismatch));
                        this.tracer.RelatedEvent(EventLevel.Warning, "SparseIndexSettingsMismatch", metadata, Keywords.Telemetry);
                    }
                }
                else if (this.currentMismatch != null)
                {
                    this.deleteMismatch();
                    this.tracer.RelatedInfo($"{nameof(SparseIndexStateMonitor)}: the sparse-index settings agree with the state file again");
                }

                this.currentMismatch = mismatch;
                return true;
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                this.TraceWarning(mismatch != null ? "Cannot write the mismatch file" : "Cannot delete the mismatch file", e);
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
