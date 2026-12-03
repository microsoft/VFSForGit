using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using Microsoft.Extensions.Options;
using System;
using System.Threading;

namespace GVFS.UnitTests.Mock.Common
{
    public sealed class MockGitConfigOptionsMonitor : IOptionsMonitor<RetryConfig>, IDisposable
    {
        private readonly GitConfigOptionsProvider _provider;
        private readonly IOptionsMonitor<RetryConfig> _monitor;

        public MockGitConfigOptionsMonitor(
            ITracer tracer,
            RetryConfig initial,
            TryReadOptions read,
            Func<RetryConfig, RetryConfig, bool> equal,
            TimeSpan refreshInterval)
            : this(tracer, initial, read, equal, refreshInterval, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2))
        {
        }

        public MockGitConfigOptionsMonitor(
            ITracer tracer,
            RetryConfig initial,
            TryReadOptions read,
            Func<RetryConfig, RetryConfig, bool> equal,
            TimeSpan refreshInterval,
            TimeSpan readTimeout,
            TimeSpan shutdownTimeout)
        {
            RetryConfig candidate = initial;
            GitConfigOptionsMonitor<RetryConfig> registration = new GitConfigOptionsMonitor<RetryConfig>(
                new[] { "gvfs.max-retries", "gvfs.timeout-seconds", "gvfs.read-timeout-seconds" },
                initial,
                (snapshot, error) => initial,
                (GitConfigSnapshot snapshot, out RetryConfig value, out string error) =>
                {
                    value = candidate;
                    error = null;
                    return true;
                },
                equal);
            this._provider = new GitConfigOptionsProvider(
                tracer,
                new GitConfigOptionsRegistration[] { registration },
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string error) =>
                {
                    bool loaded = read(cancellation, out candidate, out error);
                    snapshot = GitConfigSnapshot.Empty;
                    return loaded;
                },
                refreshInterval,
                readTimeout,
                shutdownTimeout);
            this._monitor = this._provider.GetRetryOptions();
        }

        public delegate bool TryReadOptions(CancellationToken cancellation, out RetryConfig value, out string error);

        public RetryConfig CurrentValue => this._monitor.CurrentValue;
        public string LastFailure => this._provider.LastFailure;
        public RetryConfig Get(string name) => this._monitor.Get(name);
        public IDisposable OnChange(Action<RetryConfig, string> listener) => this._monitor.OnChange(listener);
        public void Refresh() => this._provider.Refresh();
        public void RequestStop() => this._provider.RequestStop();
        public void Dispose() => this._provider.Dispose();
    }
}
