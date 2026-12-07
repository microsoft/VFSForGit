using Microsoft.Extensions.Options;
using System;

namespace GVFS.Common.Tracing
{
    public sealed class LogRetentionController : IDisposable
    {
        private readonly object gate = new object();
        private readonly string directory;
        private readonly ITracer tracer;
        private readonly IOptionsMonitor<LogRetentionOptions> options;
        private readonly Func<LogRetentionDirectory> openDirectory;
        private readonly LogRetentionPolicy policy;
        private readonly TimeSpan? interval;

        private IDisposable subscription;
        private IDisposable maintenance;
        private bool disposed;

        public LogRetentionController(
            string directory,
            ITracer tracer,
            IOptionsMonitor<LogRetentionOptions> options,
            Func<LogRetentionDirectory> openDirectory = null,
            LogRetentionPolicy policy = null,
            TimeSpan? interval = null)
        {
            ArgumentNullException.ThrowIfNull(tracer);
            ArgumentNullException.ThrowIfNull(options);
            this.directory = directory;
            this.tracer = tracer;
            this.options = options;
            this.openDirectory = openDirectory;
            this.policy = policy;
            this.interval = interval;

            try
            {
                lock (this.gate)
                {
                    this.subscription = options.OnChange((_, _) => this.ApplyCurrentOptions());
                    this.ApplyCurrentOptions();
                }
            }
            catch
            {
                this.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            IDisposable subscription;
            IDisposable maintenance;
            lock (this.gate)
            {
                if (this.disposed)
                {
                    return;
                }

                this.disposed = true;
                subscription = this.subscription;
                maintenance = this.maintenance;
                this.subscription = null;
                this.maintenance = null;
            }

            try
            {
                subscription?.Dispose();
            }
            finally
            {
                maintenance?.Dispose();
            }
        }

        private void ApplyCurrentOptions()
        {
            lock (this.gate)
            {
                if (this.disposed)
                {
                    return;
                }

                // Read the latest value under the same lock as startup and disposal.
                // A delayed notification must not restore an older configuration.
                if (this.options.CurrentValue.Enabled)
                {
                    if (this.maintenance == null)
                    {
                        this.maintenance = LogRetentionMaintenance.Start(
                            this.directory,
                            this.tracer,
                            enabled: true,
                            this.openDirectory,
                            this.policy,
                            this.interval);
                    }
                }
                else
                {
                    this.maintenance?.Dispose();
                    this.maintenance = null;
                }
            }
        }
    }
}
