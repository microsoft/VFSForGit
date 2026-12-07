using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;

namespace GVFS.Common.Tracing
{
    public sealed class LogRetentionMaintenance : IDisposable
    {
        private static readonly object RegistryLock = new object();
        private static readonly Dictionary<string, LogRetentionMaintenance> Workers =
            new Dictionary<string, LogRetentionMaintenance>(StringComparer.OrdinalIgnoreCase);

        private readonly object passLock = new object();
        private readonly List<ITracer> owners = new List<ITracer>();
        private readonly ManualResetEvent stop = new ManualResetEvent(false);
        private readonly Func<LogRetentionDirectory> openDirectory;
        private readonly LogRetentionPolicy policy;
        private readonly TimeSpan interval;
        private readonly Thread thread;
        private readonly ITracer failureTracer;

        private LogRetentionMaintenance(Func<LogRetentionDirectory> openDirectory, LogRetentionPolicy policy, TimeSpan interval, ITracer tracer)
        {
            this.openDirectory = openDirectory;
            this.policy = policy;
            this.interval = interval;
            this.failureTracer = tracer;
            this.thread = new Thread(this.Run) { IsBackground = true, Name = nameof(LogRetentionMaintenance) };
        }

        public static IDisposable Start(
            string directory,
            ITracer tracer,
            bool enabled,
            Func<LogRetentionDirectory> openDirectory = null,
            LogRetentionPolicy policy = null,
            TimeSpan? interval = null)
        {
            if (!enabled)
            {
                return null;
            }

            TimeSpan period = interval ?? TimeSpan.FromHours(1);
            if (period <= TimeSpan.Zero || period > TimeSpan.FromHours(1))
            {
                throw new ArgumentOutOfRangeException(nameof(interval));
            }

            string key = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
            lock (RegistryLock)
            {
                bool created = !Workers.TryGetValue(key, out LogRetentionMaintenance worker);
                if (created)
                {
                    worker = new LogRetentionMaintenance(
                        openDirectory ?? (() => GVFSPlatform.Instance.FileSystem.OpenLogRetentionDirectory(key)),
                        policy ?? new LogRetentionPolicy(),
                        period,
                        tracer);
                    Workers.Add(key, worker);
                }

                lock (worker.passLock)
                {
                    worker.owners.Add(tracer);
                    worker.Clean(tracer);
                }

                if (created)
                {
                    worker.thread.Start();
                }

                return new Registration(key, worker, tracer);
            }
        }

        public void Dispose()
        {
            this.stop.Set();
            this.thread.Join();
            this.stop.Dispose();
        }

        private void Run()
        {
            ITracer tracer = this.failureTracer;
            try
            {
                while (!this.stop.WaitOne(this.interval))
                {
                    lock (this.passLock)
                    {
                        if (this.owners.Count > 0)
                        {
                            tracer = this.owners[0];
                            this.Clean(tracer);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                tracer.RelatedError(11412, new EventMetadata { { "Exception", e.ToString() } }, "Log retention worker failed.");
                Environment.Exit(1);
            }
        }

        private void Clean(ITracer tracer)
        {
            try
            {
                using (LogRetentionDirectory directory = this.openDirectory())
                {
                    EventMetadata summary = this.policy.Clean(directory, DateTime.UtcNow);
                    tracer.RelatedEvent(11413, EventLevel.Informational, "LogRetentionSummary", summary, Keywords.Telemetry);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is Win32Exception)
            {
                // One warning per pass; paths and exception text stay out of aggregate telemetry.
                tracer.RelatedWarning(
                    11414,
                    new EventMetadata { { "Exception", e.ToString() } },
                    "Log retention could not inspect the log directory. The next pass will retry.");
            }
        }

        private sealed class Registration : IDisposable
        {
            private readonly string key;
            private readonly LogRetentionMaintenance worker;
            private readonly ITracer tracer;
            private bool disposed;

            public Registration(string key, LogRetentionMaintenance worker, ITracer tracer)
            {
                this.key = key;
                this.worker = worker;
                this.tracer = tracer;
            }

            public void Dispose()
            {
                lock (RegistryLock)
                {
                    if (this.disposed)
                    {
                        return;
                    }

                    this.disposed = true;
                    bool last;
                    lock (this.worker.passLock)
                    {
                        this.worker.owners.Remove(this.tracer);
                        last = this.worker.owners.Count == 0;
                    }

                    if (last)
                    {
                        this.worker.Dispose();
                        Workers.Remove(this.key);
                    }
                }
            }
        }
    }
}
