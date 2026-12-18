#nullable enable

using GVFS.Common.Tracing;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.Common.Git
{
    public sealed class GitConfigOptionsProvider : IDisposable
    {
        private readonly ITracer _tracer;
        private readonly GitConfigOptionsRegistration[] _registrations;
        private readonly string[] _names;
        private readonly TryReadSnapshot _readSnapshot;
        private readonly TimeSpan _refreshInterval;
        private readonly TimeSpan _readTimeout;
        private readonly TimeSpan _shutdownTimeout;
        private readonly Lock _gate = new Lock();
        private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
        private readonly Dictionary<Type, string> _lastErrors = new Dictionary<Type, string>();
        private readonly Thread _worker;
        private string? _lastFailure;
        private bool _workerStarted;
        private int _resourcesReleased;
        private int _disposed;
        private int _refreshing;

        public GitConfigOptionsProvider(ITracer tracer, Enlistment enlistment)
            : this(tracer, enlistment, TimeSpan.FromSeconds(10))
        {
        }

        internal GitConfigOptionsProvider(ITracer tracer, Enlistment enlistment, TimeSpan refreshInterval)
            : this(
                  tracer,
                  CreateRegistrations(tracer),
                  reportFailure => CreateSnapshotReader(tracer, enlistment, reportFailure),
                  refreshInterval,
                  TimeSpan.FromSeconds(5),
                  TimeSpan.FromSeconds(2),
                  loadInitial: true)
        {
        }

        internal GitConfigOptionsProvider(
            ITracer tracer,
            GitConfigOptionsRegistration[] registrations,
            TryReadSnapshot readSnapshot,
            TimeSpan refreshInterval,
            TimeSpan readTimeout,
            TimeSpan shutdownTimeout,
            bool loadInitial = false)
            : this(tracer, registrations, _ => readSnapshot ?? throw new ArgumentNullException(nameof(readSnapshot)),
                  refreshInterval, readTimeout, shutdownTimeout, loadInitial)
        {
        }

        private GitConfigOptionsProvider(
            ITracer tracer,
            GitConfigOptionsRegistration[] registrations,
            Func<Action<Type, string, string>, TryReadSnapshot> createReader,
            TimeSpan refreshInterval,
            TimeSpan readTimeout,
            TimeSpan shutdownTimeout,
            bool loadInitial)
        {
            ArgumentNullException.ThrowIfNull(tracer);
            ArgumentNullException.ThrowIfNull(registrations);
            ArgumentNullException.ThrowIfNull(createReader);
            if (registrations.Length == 0 ||
                registrations.Select(registration => registration.OptionsType).Distinct().Count() != registrations.Length)
            {
                throw new ArgumentException("Register each options type exactly once.", nameof(registrations));
            }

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
            this._registrations = (GitConfigOptionsRegistration[])registrations.Clone();
            this._names = GetNames(this._registrations);
            if (this._names.Length == 0)
            {
                throw new ArgumentException("Register at least one Git configuration key.", nameof(registrations));
            }

            this._readSnapshot = createReader(this.ReportFailure);
            this._refreshInterval = refreshInterval;
            this._readTimeout = readTimeout;
            this._shutdownTimeout = shutdownTimeout;
            GitConfigSnapshot? initial = GitConfigSnapshot.Empty;
            string? error = null;
            if (loadInitial)
            {
                try
                {
                    if (!this.TryReadWithDeadline(out initial, out error, acceptCompletedRead: true))
                    {
                        this.ReportFailure(typeof(GitConfigOptionsProvider), "Read", error ?? "The Git configuration read failed.");
                        initial = null;
                    }
                }
                catch (OperationCanceledException)
                {
                    error = "The Git configuration read timed out.";
                    initial = null;
                    this.ReportFailure(typeof(GitConfigOptionsProvider), "ReadTimeout", error);
                }
                catch (Exception e)
                {
                    error = DescribeException(e);
                    initial = null;
                    this.ReportFailure(typeof(GitConfigOptionsProvider), "Read", error);
                }
            }

            foreach (GitConfigOptionsRegistration registration in this._registrations)
            {
                registration.Initialize(initial,
                    initial == null ? "The shared Git configuration read failed. See the local configuration diagnostic." : null,
                    this.ReportFailure, this.ClearFailure);
            }

            this._worker = new Thread(this.Run)
            {
                IsBackground = true,
                Name = nameof(GitConfigOptionsProvider),
            };
            try
            {
                this._worker.Start();
                this._workerStarted = true;
            }
            catch (Exception e)
            {
                this.ReportFailure(typeof(GitConfigOptionsProvider), "WorkerStart", DescribeException(e));
                this.ReleaseResources();
            }
        }

        internal delegate bool TryReadSnapshot(
            string[] names,
            CancellationToken cancellation,
            out GitConfigSnapshot snapshot,
            out string? error);

        internal string? LastFailure => Volatile.Read(ref this._lastFailure);

        public IOptionsMonitor<RetryConfig> GetRetryOptions() => this.GetOptions<RetryConfig>();

        public IOptionsMonitor<BlockedProcessConfig> GetBlockedProcessOptions() => this.GetOptions<BlockedProcessConfig>();

        public IOptionsMonitor<GitStatusCacheConfig> GetStatusCacheOptions() => this.GetOptions<GitStatusCacheConfig>();

        public IOptionsMonitor<ActiveEnumerationConfig> GetActiveEnumerationOptions() => this.GetOptions<ActiveEnumerationConfig>();

        public IOptionsMonitor<LogRotationOptions> GetLogRotationOptions() => this.GetOptions<LogRotationOptions>();

        public IOptionsMonitor<LogRetentionOptions> GetLogRetentionOptions() => this.GetOptions<LogRetentionOptions>();

        public IOptionsMonitor<HydrationStatusConfig> GetHydrationStatusOptions() => this.GetOptions<HydrationStatusConfig>();

        public IOptionsMonitor<TrustPackIndexesConfig> GetTrustPackIndexesOptions() => this.GetOptions<TrustPackIndexesConfig>();

        public IOptionsMonitor<PackfileRecoveryConfig> GetPackfileRecoveryOptions() => this.GetOptions<PackfileRecoveryConfig>();

        internal static GitConfigOptionsRegistration[] CreateRegistrations(ITracer tracer) =>
            new GitConfigOptionsRegistration[]
            {
                RetryConfig.CreateOptionsRegistration(tracer),
                GitStatusCacheConfig.CreateOptionsRegistration(tracer),
                ActiveEnumerationConfig.CreateOptionsRegistration(),
                BlockedProcessConfig.CreateOptionsRegistration(tracer),
                LogRotationOptions.CreateOptionsRegistration(),
                LogRetentionOptions.CreateOptionsRegistration(),
                HydrationStatusConfig.CreateOptionsRegistration(),
                TrustPackIndexesConfig.CreateOptionsRegistration(),
                PackfileRecoveryConfig.CreateOptionsRegistration(),
            };

        internal IOptionsMonitor<TOptions> GetOptions<
            [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
                System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>()
            where TOptions : class
        {
            foreach (GitConfigOptionsRegistration registration in this._registrations)
            {
                if (registration is GitConfigOptionsMonitor<TOptions> monitor)
                {
                    return monitor;
                }
            }

            throw new InvalidOperationException("The options type is not registered.");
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
                    this.ReportFailure(typeof(GitConfigOptionsProvider), "Shutdown", DescribeException(e));
                }
            }
        }

        public void Dispose()
        {
            this.RequestStop();
            if (this._workerStarted && Thread.CurrentThread != this._worker &&
                !this._worker.Join(this._shutdownTimeout))
            {
                this.ReportFailure(typeof(GitConfigOptionsProvider), "Shutdown",
                    "The configuration reader did not stop within the shutdown deadline.");
            }
        }

        internal void Refresh()
        {
            if (Interlocked.CompareExchange(ref this._refreshing, 1, 0) != 0)
            {
                return;
            }

            try
            {
                if (Volatile.Read(ref this._disposed) != 0)
                {
                    return;
                }

                GitConfigSnapshot snapshot;
                string? error;
                try
                {
                    if (!this.TryReadWithDeadline(out snapshot, out error))
                    {
                        error = error ?? "The Git configuration read failed.";
                        this.ReportFailure(typeof(GitConfigOptionsProvider), "Read", error);
                        this.PublishReadFailure(error);
                        return;
                    }
                }
                catch (OperationCanceledException) when (Volatile.Read(ref this._disposed) == 0)
                {
                    const string TimeoutError = "The Git configuration read timed out.";
                    this.ReportFailure(typeof(GitConfigOptionsProvider), "ReadTimeout", TimeoutError);
                    this.PublishReadFailure(TimeoutError);
                    return;
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    string detail = DescribeException(e);
                    this.ReportFailure(typeof(GitConfigOptionsProvider), "Refresh", detail);
                    this.PublishReadFailure(detail);
                    return;
                }

                this.ClearFailure(typeof(GitConfigOptionsProvider));
                foreach (GitConfigOptionsRegistration registration in this._registrations)
                {
                    registration.Prepare(snapshot);
                }

                this.PublishPrepared();
            }
            catch (OperationCanceledException) when (Volatile.Read(ref this._disposed) != 0)
            {
            }
            catch (Exception e)
            {
                this.ReportFailure(typeof(GitConfigOptionsProvider), "Refresh", DescribeException(e));
            }
            finally
            {
                Volatile.Write(ref this._refreshing, 0);
            }
        }

        /// <summary>
        /// Publishes the failure value of each registration that defines one, such as the safe
        /// value of a <see cref="GitConfigFlag"/>. Other registrations keep their last value.
        /// </summary>
        private void PublishReadFailure(string error)
        {
            try
            {
                foreach (GitConfigOptionsRegistration registration in this._registrations)
                {
                    registration.PrepareReadFailure(error);
                }

                this.PublishPrepared();
            }
            catch (Exception e)
            {
                this.ReportFailure(typeof(GitConfigOptionsProvider), "Refresh", DescribeException(e));
            }
        }

        private void PublishPrepared()
        {
            List<GitConfigOptionsRegistration> changed = new List<GitConfigOptionsRegistration>();
            foreach (GitConfigOptionsRegistration registration in this._registrations)
            {
                if (Volatile.Read(ref this._disposed) != 0)
                {
                    return;
                }

                if (registration.Commit())
                {
                    changed.Add(registration);
                }
            }

            foreach (GitConfigOptionsRegistration registration in changed)
            {
                registration.NotifyChanges();
                try
                {
                    this._tracer.RelatedEvent(11300,
                        EventLevel.Informational,
                        "GitConfigOptionsReloaded",
                        new EventMetadata { { "OptionsType", registration.OptionsType.Name } });
                }
                catch (Exception e)
                {
                    this.ReportFailure(registration.OptionsType, "Diagnostics", DescribeException(e));
                }
            }
        }

        private static string[] GetNames(IEnumerable<GitConfigOptionsRegistration> registrations)
        {
            return registrations.SelectMany(registration => registration.Names)
                .Select(GitConfigSnapshot.NormalizeName)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }

        internal static string DescribeException(Exception error)
        {
            try
            {
                return error.ToString();
            }
            catch (Exception formattingError)
            {
                return error.GetType().Name + " (exception formatting failed: " + formattingError.GetType().Name + ")";
            }
        }

        private static TryReadSnapshot CreateSnapshotReader(
            ITracer tracer, Enlistment enlistment, Action<Type, string, string> reportFailure)
        {
            ArgumentNullException.ThrowIfNull(enlistment);

            // The backends trace nothing: a repository that libgit2 cannot open would otherwise
            // warn on every refresh. The reader traces each distinct fallback once.
            GitConfigReader reader = new GitConfigReader(
                tracer,
                enlistment,
                NullTracer.Instance,
                reportDiagnosticFailure: e => reportFailure(typeof(GitConfigOptionsProvider), "FallbackDiagnostics", DescribeException(e)));
            return (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
            {
                if (!Directory.Exists(enlistment.WorkingDirectoryBackingRoot))
                {
                    snapshot = null!;
                    error = "The Git configuration backing directory is unavailable.";
                    return false;
                }

                return reader.TryRead(names, cancellation, out snapshot, out error);
            };
        }

        private bool TryReadWithDeadline(
            out GitConfigSnapshot snapshot, out string? error, bool acceptCompletedRead = false)
        {
            CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(this._stopping.Token);
            Timer? timeout = null;
            try
            {
                timeout = new Timer(this.CancelDeadline, deadline, this._readTimeout, Timeout.InfiniteTimeSpan);
                bool loaded = this._readSnapshot(this._names, deadline.Token, out snapshot, out error);
                if (acceptCompletedRead && loaded)
                {
                    this._stopping.Token.ThrowIfCancellationRequested();
                }
                else
                {
                    deadline.Token.ThrowIfCancellationRequested();
                }
                return loaded;
            }
            finally
            {
                try
                {
                    // Finish cancellation callbacks before disposing their source.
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
                this.ReportFailure(typeof(GitConfigOptionsProvider), "DeadlineCancellation", DescribeException(e));
            }
        }

        private void ClearFailure(Type optionsType)
        {
            lock (this._gate)
            {
                this._lastErrors.Remove(optionsType);
            }
        }

        private void ReportFailure(Type optionsType, string category, string error)
        {
            try
            {
                const int MaxErrorLength = 2048;
                string detail = error.Length > MaxErrorLength ? error.Substring(0, MaxErrorLength) : error;
                string identity = category + ": " + detail;
                lock (this._gate)
                {
                    Volatile.Write(ref this._lastFailure, identity);
                    if (this._lastErrors.TryGetValue(optionsType, out string? previous) && previous == identity)
                    {
                        return;
                    }

                    this._lastErrors[optionsType] = identity;
                }

                this._tracer.RelatedEvent(11302,
                    EventLevel.Warning,
                    "GitConfigOptionsFailure",
                    new EventMetadata { { "OptionsType", optionsType.Name }, { "FailureCategory", category } },
                    Keywords.Telemetry);
                this._tracer.RelatedWarning(11301,
                    new EventMetadata { { "OptionsType", optionsType.Name }, { "FailureCategory", category }, { "Error", detail } },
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
                this.ReportFailure(typeof(GitConfigOptionsProvider), "Worker", DescribeException(e));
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
                foreach (IDisposable resource in this._registrations)
                {
                    this.ReleaseResource(resource);
                }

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
                this.ReportFailure(typeof(GitConfigOptionsProvider), "Shutdown", DescribeException(e));
            }
        }
    }
}
