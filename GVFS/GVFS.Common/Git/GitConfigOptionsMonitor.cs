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
        private readonly object _gate = new object();
        private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
        private readonly OptionsMonitor<TOptions> _monitor;
        private readonly Thread _worker;

        private CancellationTokenSource _changed = new CancellationTokenSource();
        private TOptions _accepted;
        private string? _lastError;
        private int _disposed;

        public GitConfigOptionsMonitor(
            ITracer tracer,
            TOptions initialValue,
            TryReadOptions readOptions,
            Func<TOptions, TOptions, bool> valuesEqual,
            TimeSpan refreshInterval)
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

            this._tracer = tracer;
            this._accepted = initialValue;
            this._readOptions = readOptions;
            this._valuesEqual = valuesEqual;
            this._refreshInterval = refreshInterval;
            this._monitor = new OptionsMonitor<TOptions>(
                this,
                new IOptionsChangeTokenSource<TOptions>[] { this },
                new OptionsCache<TOptions>());
            this._worker = new Thread(this.Run)
            {
                IsBackground = true,
                Name = nameof(GitConfigOptionsMonitor<TOptions>),
            };
            this._worker.Start();
        }

        public delegate bool TryReadOptions(CancellationToken cancellation, out TOptions options, out string? error);

        public TOptions CurrentValue => this._monitor.CurrentValue;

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
            return this._monitor.OnChange(listener);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this._disposed, 1) == 0)
            {
                this._stopping.Cancel();
            }

            if (Thread.CurrentThread != this._worker)
            {
                this._worker.Join();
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
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(this._stopping.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));

            TOptions candidate;
            string? error;
            try
            {
                bool loaded = this._readOptions(deadline.Token, out candidate, out error);
                deadline.Token.ThrowIfCancellationRequested();
                if (!loaded)
                {
                    this.ReportReadFailure(error);
                    return;
                }
            }
            catch (OperationCanceledException) when (!this._stopping.IsCancellationRequested)
            {
                this.ReportReadFailure("The Git configuration read timed out.");
                return;
            }

            CancellationTokenSource previous;
            lock (this._gate)
            {
                this._lastError = null;
                if (this._valuesEqual(this._accepted, candidate))
                {
                    return;
                }

                Volatile.Write(ref this._accepted, candidate);
                previous = this._changed;
                this._changed = new CancellationTokenSource();
            }

            using (previous)
            {
                previous.Cancel();
            }

            this._tracer.RelatedEvent(11300,
                EventLevel.Informational,
                "GitConfigOptionsReloaded",
                new EventMetadata { { "OptionsType", typeof(TOptions).Name } });
        }

        private void ReportReadFailure(string? error)
        {
            error ??= "The Git configuration read failed.";
            if (string.Equals(this._lastError, error, StringComparison.Ordinal))
            {
                return;
            }

            this._lastError = error;
            this._tracer.RelatedWarning(11301,
                new EventMetadata
                {
                    { "OptionsType", typeof(TOptions).Name },
                    { "Error", error },
                },
                "Git configuration reload failed. The active options retain their last valid values.",
                Keywords.Telemetry);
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
            catch (OperationCanceledException) when (this._stopping.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                this._tracer.RelatedError(11302,
                    new EventMetadata { { "Exception", e.ToString() } },
                    "The Git configuration refresh thread failed.");
                Environment.Exit(1);
            }
            finally
            {
                this._monitor.Dispose();
                this._changed.Dispose();
                this._stopping.Dispose();
            }
        }
    }
}
