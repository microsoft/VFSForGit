using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.Threading;

namespace GVFS.UnitTests.Mock.Common
{
    internal sealed class MockRuntimePolicyOptions : IDisposable
    {
        private readonly Dictionary<string, string> values = new Dictionary<string, string>();

        internal MockRuntimePolicyOptions(ITracer tracer, string backoffSeconds = null, string maxActiveEnumerations = null)
        {
            this.SetValues(backoffSeconds, maxActiveEnumerations);
            this.Provider = new GitConfigOptionsProvider(
                tracer,
                GitConfigOptionsProvider.CreateRegistrations(tracer),
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string error) =>
                {
                    this.ReadCount++;
                    this.RequestedNames = names;
                    snapshot = new GitConfigSnapshot(this.values);
                    error = this.ReadSucceeds ? null : "The shared test snapshot is unavailable.";
                    return this.ReadSucceeds;
                },
                Timeout.InfiniteTimeSpan,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(2),
                loadInitial: true);
        }

        internal GitConfigOptionsProvider Provider { get; }
        internal int ReadCount { get; private set; }
        internal string[] RequestedNames { get; private set; }
        internal bool ReadSucceeds { get; set; } = true;

        internal void Refresh(string backoffSeconds, string maxActiveEnumerations)
        {
            this.SetValues(backoffSeconds, maxActiveEnumerations);
            this.Provider.Refresh();
        }

        public void Dispose() => this.Provider.Dispose();

        private void SetValues(string backoffSeconds, string maxActiveEnumerations)
        {
            this.values.Clear();
            if (backoffSeconds != null)
            {
                this.values.Add(GVFS.Common.GVFSConstants.GitConfig.GitStatusCacheBackoffConfig, backoffSeconds);
            }

            if (maxActiveEnumerations != null)
            {
                this.values.Add(GVFS.Common.GVFSConstants.GitConfig.MaxActiveEnumerationsConfig, maxActiveEnumerations);
            }
        }
    }
}
