using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.Common.Tracing
{
    public sealed class LogRetentionMaintenance : IDisposable
    {
        private static readonly object RegistryLock = new object();
        private static readonly Dictionary<string, LogRetentionMaintenance> Workers =
            new Dictionary<string, LogRetentionMaintenance>(StringComparer.OrdinalIgnoreCase);

        private readonly object passLock = new object();
        private readonly List<Registration> owners = new List<Registration>();
        private readonly ManualResetEvent stop = new ManualResetEvent(false);
        private readonly Func<LogRetentionDirectory> openDirectory;
        private readonly TimeSpan interval;
        private readonly Thread thread;
        private readonly ITracer failureTracer;

        private LogRetentionMaintenance(Func<LogRetentionDirectory> openDirectory, TimeSpan interval, ITracer tracer)
        {
            this.openDirectory = openDirectory;
            this.interval = interval;
            this.failureTracer = tracer;
            this.thread = new Thread(this.Run) { IsBackground = true, Name = nameof(LogRetentionMaintenance) };
        }

        public static IDisposable Start(
            string directory,
            ITracer tracer,
            long maximumBytes,
            Func<LogRetentionDirectory> openDirectory = null,
            TimeSpan? interval = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
            if (maximumBytes == 0)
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
                        period,
                        tracer);
                    Workers.Add(key, worker);
                }

                Registration registration = new Registration(key, worker, tracer, maximumBytes);
                lock (worker.passLock)
                {
                    worker.owners.Add(registration);
                    worker.Clean(tracer);
                }

                if (created)
                {
                    worker.thread.Start();
                }

                return registration;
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
                            tracer = this.owners[0].Tracer;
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
                    long maximumBytes = this.owners.Min(owner => owner.MaximumBytes);
                    EventMetadata summary = new LogRetentionPolicy(maximumBytes).Clean(directory);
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
            private bool disposed;

            public Registration(string key, LogRetentionMaintenance worker, ITracer tracer, long maximumBytes)
            {
                this.key = key;
                this.worker = worker;
                this.Tracer = tracer;
                this.MaximumBytes = maximumBytes;
            }

            public ITracer Tracer { get; }
            public long MaximumBytes { get; }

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
                        this.worker.owners.Remove(this);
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
