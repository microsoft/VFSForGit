using System;
using System.ComponentModel;
using System.IO;
using System.Threading;

namespace GVFS.Common.Tracing
{
    public sealed class LogRetentionMaintenance : IDisposable
    {
        private readonly ManualResetEvent stop = new ManualResetEvent(false);
        private readonly Func<LogRetentionDirectory> openDirectory;
        private readonly LogRetentionPolicy policy;
        private readonly TimeSpan interval;
        private readonly Thread thread;
        private readonly ITracer tracer;
        private int disposed;

        private LogRetentionMaintenance(Func<LogRetentionDirectory> openDirectory, long maximumBytes, TimeSpan interval, ITracer tracer)
        {
            this.openDirectory = openDirectory;
            this.policy = new LogRetentionPolicy(maximumBytes);
            this.interval = interval;
            this.tracer = tracer;
            this.thread = new Thread(this.Run) { IsBackground = true, Name = nameof(LogRetentionMaintenance) };
        }

        public static IDisposable Start(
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
                worker.Clean();
                worker.thread.Start();
                return worker;
            }
            catch
            {
                worker.stop.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) != 0)
            {
                return;
            }

            this.stop.Set();
            this.thread.Join();
            this.stop.Dispose();
        }

        private void Run()
        {
            try
            {
                while (!this.stop.WaitOne(this.interval))
                {
                    this.Clean();
                }
            }
            catch (Exception e)
            {
                this.tracer.RelatedError(11412, new EventMetadata { { "Exception", e.ToString() } }, "Log retention worker failed.");
                Environment.Exit(1);
            }
        }

        private void Clean()
        {
            try
            {
                using (LogRetentionDirectory directory = this.openDirectory())
                {
                    EventMetadata summary = this.policy.Clean(directory);
                    this.tracer.RelatedEvent(11413, EventLevel.Informational, "LogRetentionSummary", summary, Keywords.Telemetry);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is Win32Exception)
            {
                // One warning per pass; paths and exception text stay out of aggregate telemetry.
                this.tracer.RelatedWarning(
                    11414,
                    new EventMetadata { { "Exception", e.ToString() } },
                    "Log retention could not inspect the log directory. The next pass will retry.");
            }
        }
    }
}
