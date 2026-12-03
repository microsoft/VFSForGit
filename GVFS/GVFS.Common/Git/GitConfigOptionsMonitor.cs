#nullable enable

using GVFS.Common.Tracing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace GVFS.Common.Git
{
    public sealed class GitConfigOptionsMonitor<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions> :
        IOptionsMonitor<TOptions>,
        IOptionsFactory<TOptions>,
        IOptionsChangeTokenSource<TOptions>,
        IDisposable
        where TOptions : class
    {
        private readonly ITracer _tracer;
        private readonly TryReadOptions _readOptions;
        private readonly Func<TOptions, TOptions, bool> _valuesEqual;
        private readonly TimeSpan _refreshInterval;
        private readonly Lock _gate = new Lock();
        private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
        private readonly OptionsMonitor<TOptions> _monitor;
        private readonly Thread _worker;
        private readonly TimeSpan _readTimeout;
        private readonly TimeSpan _shutdownTimeout;
        private readonly Action<TOptions>? _onReload;

        private CancellationTokenSource _changed = new CancellationTokenSource();
        private TOptions _accepted;
        private string? _lastError;
        private string? _lastFailure;
        private bool _workerStarted;
        private int _resourcesReleased;
        private int _disposed;

        public GitConfigOptionsMonitor(
            ITracer tracer,
            TOptions initialValue,
            TryReadOptions readOptions,
            Func<TOptions, TOptions, bool> valuesEqual,
            TimeSpan refreshInterval)
            : this(tracer, initialValue, readOptions, valuesEqual, refreshInterval,
                  TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2))
        {
        }

        internal GitConfigOptionsMonitor(
            ITracer tracer,
            TOptions initialValue,
            TryReadOptions readOptions,
            Func<TOptions, TOptions, bool> valuesEqual,
            TimeSpan refreshInterval,
            TimeSpan readTimeout,
            TimeSpan shutdownTimeout,
            Action<TOptions>? onReload = null)
        {
            ArgumentNullException.ThrowIfNull(tracer);
            ArgumentNullException.ThrowIfNull(initialValue);
            ArgumentNullException.ThrowIfNull(readOptions);
            ArgumentNullException.ThrowIfNull(valuesEqual);
            if (refreshInterval != Timeout.InfiniteTimeSpan &&
                (refreshInterval <= TimeSpan.Zero || refreshInterval.TotalMilliseconds > int.MaxValue))
            {
                throw new ArgumentOutOfRangeException(nameof(refreshInterval));
            }

            if (readTimeout <= TimeSpan.Zero || readTimeout.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(readTimeout));
            }

            if (shutdownTimeout <= TimeSpan.Zero || shutdownTimeout.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(shutdownTimeout));
            }

            this._tracer = tracer;
            this._accepted = initialValue;
            this._readOptions = readOptions;
            this._valuesEqual = valuesEqual;
            this._refreshInterval = refreshInterval;
            this._readTimeout = readTimeout;
            this._shutdownTimeout = shutdownTimeout;
            this._onReload = onReload;
            this._monitor = new OptionsMonitor<TOptions>(
                this,
                new IOptionsChangeTokenSource<TOptions>[] { this },
                new OptionsCache<TOptions>());
            this._worker = new Thread(this.Run)
            {
                IsBackground = true,
                Name = nameof(GitConfigOptionsMonitor<TOptions>),
            };
            try
            {
                this._worker.Start();
                this._workerStarted = true;
            }
            catch (Exception e)
            {
                this.ReportFailure("WorkerStart", DescribeException(e));
                this.ReleaseResources();
            }
        }

        public delegate bool TryReadOptions(CancellationToken cancellation, out TOptions options, out string? error);

        public TOptions CurrentValue => this._monitor.CurrentValue;

        public string? LastFailure => Volatile.Read(ref this._lastFailure);

        string IOptionsChangeTokenSource<TOptions>.Name => Options.DefaultName;

        public TOptions Get(string? name)
        {
            if (!string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("Git configuration options do not support named values.", nameof(name));
            }

            return this._monitor.Get(name);
        }

        public IDisposable? OnChange(Action<TOptions, string?> listener)
        {
            ArgumentNullException.ThrowIfNull(listener);
            return this._monitor.OnChange((value, name) =>
                this.Notify(() => listener(value, name)));
        }

        public void RequestStop()
        {
            if (Interlocked.Exchange(ref this._disposed, 1) == 0)
            {
                try
                {
                    lock (this._gate)
                    {
                        this._stopping.Cancel();
                    }
                }
                catch (Exception e)
                {
                    this.ReportFailure("Shutdown", DescribeException(e));
                }
            }

        }

        public void Dispose()
        {
            this.RequestStop();
            if (this._workerStarted && Thread.CurrentThread != this._worker &&
                !this._worker.Join(this._shutdownTimeout))
            {
                this.ReportFailure("Shutdown", "The configuration reader did not stop within the shutdown deadline.");
            }
        }

        TOptions IOptionsFactory<TOptions>.Create(string name)
        {
            return Volatile.Read(ref this._accepted);
        }

        IChangeToken IOptionsChangeTokenSource<TOptions>.GetChangeToken()
        {
            lock (this._gate)
            {
                return new CancellationChangeToken(this._changed.Token);
            }
        }

        internal void Refresh()
        {
            try
            {
                if (Volatile.Read(ref this._disposed) != 0)
                {
                    return;
                }

                bool loaded = this.TryReadWithDeadline(out TOptions candidate, out string? error);
                if (!loaded)
                {
                    this.ReportFailure("Read", error ?? "The Git configuration read failed.");
                    return;
                }

                CancellationTokenSource previous;
                lock (this._gate)
                {
                    if (Volatile.Read(ref this._disposed) != 0)
                    {
                        return;
                    }

                    this._lastError = null;
                    if (this._valuesEqual(this._accepted, candidate))
                    {
                        return;
                    }

                    CancellationTokenSource next = new CancellationTokenSource();
                    previous = this._changed;
                    this._changed = next;
                    Volatile.Write(ref this._accepted, candidate);
                }

                using (previous)
                {
                    previous.Cancel();
                }

                if (this._onReload != null)
                {
                    this.Notify(() => this._onReload(candidate));
                }

                this._tracer.RelatedEvent(11300,
                    EventLevel.Informational,
                    "GitConfigOptionsReloaded",
                    new EventMetadata { { "OptionsType", typeof(TOptions).Name } });
            }
            catch (OperationCanceledException) when (Volatile.Read(ref this._disposed) != 0)
            {
            }
            catch (OperationCanceledException)
            {
                this.ReportFailure("ReadTimeout", "The Git configuration read timed out.");
            }
            catch (Exception e)
            {
                this.ReportFailure("Refresh", DescribeException(e));
            }
        }

        private bool TryReadWithDeadline(out TOptions candidate, out string? error)
        {
            CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(this._stopping.Token);
            Timer? timeout = null;
            try
            {
                timeout = new Timer(this.CancelDeadline, deadline, this._readTimeout, Timeout.InfiniteTimeSpan);
                bool loaded = this._readOptions(deadline.Token, out candidate, out error);
                deadline.Token.ThrowIfCancellationRequested();
                return loaded;
            }
            finally
            {
                try
                {
                    timeout?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                finally
                {
                    lock (this._gate)
                    {
                        deadline.Dispose();
                    }
                }
            }
        }

        private void CancelDeadline(object? state)
        {
            try
            {
                ((CancellationTokenSource)state!).Cancel();
            }
            catch (Exception e)
            {
                this.ReportFailure("DeadlineCancellation", DescribeException(e));
            }
        }

        private static string DescribeException(Exception error)
        {
            try
            {
                return error.ToString();
            }
            catch
            {
                return error.GetType().Name;
            }
        }

        private void Notify(Action listener)
        {
            try
            {
                listener();
            }
            catch (Exception e)
            {
                this.ReportFailure("Observer", DescribeException(e));
            }
        }

        private void ReportFailure(string category, string error)
        {
            try
            {
                const int MaxErrorLength = 2048;
                string detail = error.Length > MaxErrorLength ? error.Substring(0, MaxErrorLength) : error;
                string identity = category + ": " + detail;
                lock (this._gate)
                {
                    Volatile.Write(ref this._lastFailure, identity);
                    if (string.Equals(this._lastError, identity, StringComparison.Ordinal))
                    {
                        return;
                    }

                    this._lastError = identity;
                }

                this._tracer.RelatedEvent(11302,
                    EventLevel.Warning,
                    "GitConfigOptionsFailure",
                    new EventMetadata
                    {
                        { "OptionsType", typeof(TOptions).Name },
                        { "FailureCategory", category },
                    },
                    Keywords.Telemetry);
                this._tracer.RelatedWarning(11301,
                    new EventMetadata
                    {
                        { "OptionsType", typeof(TOptions).Name },
                        { "FailureCategory", category },
                        { "Error", detail },
                    },
                    "Git configuration refresh failed. The last accepted options remain available.",
                    Keywords.None);
            }
            catch (Exception)
            {
                Volatile.Write(ref this._lastFailure, "Diagnostics: The configuration diagnostic could not be written.");
                try
                {
                    Console.Error.WriteLine("GVFS could not write the configuration refresh diagnostic.");
                }
                catch (Exception)
                {
                    Volatile.Write(ref this._lastFailure, "Diagnostics: Configuration diagnostic sinks are unavailable.");
                }
            }
        }

        private void Run()
        {
            try
            {
                while (!this._stopping.Token.WaitHandle.WaitOne(this._refreshInterval))
                {
                    this.Refresh();
                }
            }
            catch (Exception e)
            {
                // Configuration refresh is optional. Its failures must not terminate the mount.
                this.ReportFailure("Worker", DescribeException(e));
            }
            finally
            {
                this.ReleaseResources();
            }
        }

        private void ReleaseResources()
        {
            if (Interlocked.Exchange(ref this._resourcesReleased, 1) != 0)
            {
                return;
            }

            lock (this._gate)
            {
                this.ReleaseResource(this._monitor);
                this.ReleaseResource(this._changed);
                this.ReleaseResource(this._stopping);
            }
        }

        private void ReleaseResource(IDisposable resource)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception e)
            {
                this.ReportFailure("Shutdown", DescribeException(e));
            }
        }
    }
}
