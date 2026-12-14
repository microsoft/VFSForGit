using System;
using System.ComponentModel;
using System.IO;
using System.Threading;

namespace GVFS.Common.Tracing
{
    public sealed class LogRetentionMaintenance : IDisposable
    {
        private readonly ManualResetEvent stop = new ManualResetEvent(false);
        private readonly AutoResetEvent changed = new AutoResetEvent(false);
        private readonly object gate = new object();
        private readonly Func<LogRetentionDirectory> openDirectory;
        private readonly TimeSpan interval;
        private readonly Thread thread;
        private readonly ITracer tracer;
        private long maximumBytes;
        private CancellationTokenSource passCancellation;
        private bool disposed;

        private LogRetentionMaintenance(Func<LogRetentionDirectory> openDirectory, long maximumBytes, TimeSpan interval, ITracer tracer)
        {
            this.openDirectory = openDirectory;
            this.maximumBytes = maximumBytes;
            this.interval = interval;
            this.tracer = tracer;
            this.thread = new Thread(this.Run) { IsBackground = true, Name = nameof(LogRetentionMaintenance) };
        }

        public static LogRetentionMaintenance Start(
            string directory,
            ITracer tracer,
            long maximumBytes,
            Func<LogRetentionDirectory> openDirectory = null,
            TimeSpan? interval = null)
        {
            if (maximumBytes <= 0)
            {
                return null;
            }

            TimeSpan period = interval ?? TimeSpan.FromHours(1);
            if (period <= TimeSpan.Zero || period > TimeSpan.FromHours(1))
            {
                throw new ArgumentOutOfRangeException(nameof(interval));
            }

            string key = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
            LogRetentionMaintenance worker = new LogRetentionMaintenance(
                openDirectory ?? (() => GVFSPlatform.Instance.FileSystem.OpenLogRetentionDirectory(key)),
                maximumBytes,
                period,
                tracer);
            try
            {
                worker.thread.Start();
                return worker;
            }
            catch
            {
                worker.stop.Dispose();
                worker.changed.Dispose();
                throw;
            }
        }

        public void UpdateQuota(long maximumBytes)
        {
            lock (this.gate)
            {
                ObjectDisposedException.ThrowIf(this.disposed, this);
                this.maximumBytes = Math.Max(0, maximumBytes);
                this.passCancellation?.Cancel();
                this.changed.Set();
            }
        }

        public void Dispose()
        {
            lock (this.gate)
            {
                if (this.disposed)
                {
                    return;
                }

                this.disposed = true;
                this.passCancellation?.Cancel();
                this.stop.Set();
            }

            this.thread.Join();
            this.stop.Dispose();
            this.changed.Dispose();
        }

        internal static void ReportUnexpectedFailure(ITracer tracer, Exception error)
        {
            tracer.RelatedEvent(
                11412,
                EventLevel.Error,
                "LogRetentionWorkerFailure",
                new EventMetadata { { "Exception", error.ToString() } },
                Keywords.None);
        }

        private void Run()
        {
            try
            {
                WaitHandle[] signals = { this.stop, this.changed };
                while (!this.stop.WaitOne(0))
                {
                    long quota;
                    CancellationTokenSource pass = null;
                    lock (this.gate)
                    {
                        if (this.disposed)
                        {
                            return;
                        }

                        quota = this.maximumBytes;
                        if (quota > 0)
                        {
                            this.passCancellation = pass = new CancellationTokenSource();
                        }
                    }

                    if (pass != null)
                    {
                        try
                        {
                            this.Clean(quota, pass.Token);
                        }
                        catch (OperationCanceledException) when (pass.IsCancellationRequested)
                        {
                        }
                        finally
                        {
                            lock (this.gate)
                            {
                                this.passCancellation = null;
                                pass.Dispose();
                            }
                        }
                    }

                    WaitHandle.WaitAny(signals, quota > 0 ? this.interval : Timeout.InfiniteTimeSpan);
                }
            }
            catch (Exception e)
            {
                try
                {
                    ReportUnexpectedFailure(this.tracer, e);
                }
                finally
                {
                    Environment.Exit(1);
                }
            }
        }

        private void Clean(long maximumBytes, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                using (LogRetentionDirectory directory = this.openDirectory())
                {
                    EventMetadata summary = new LogRetentionPolicy(maximumBytes).Clean(directory, cancellation);
                    if (directory.FirstFailure != null)
                    {
                        this.ReportFailure(directory.FirstFailure);
                    }

                    this.tracer.RelatedEvent(11413, EventLevel.Informational, "LogRetentionSummary", summary, Keywords.Telemetry);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is Win32Exception)
            {
                this.ReportFailure(e);
            }
        }

        private void ReportFailure(Exception error)
        {
            this.tracer.RelatedWarning(
                11414,
                new EventMetadata { { "Exception", error.ToString() } },
                "Log retention could not inspect all log files. The next pass will retry.");
        }
    }
}
