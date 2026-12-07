using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;

namespace GVFS.Common
{
    /// <summary>
    /// The accepted backoff policy for the Git status cache.
    /// </summary>
    public class GitStatusCacheConfig
    {
        private const string EtwArea = nameof(GitStatusCacheConfig);

        private static readonly TimeSpan DefaultBackoffTime = TimeSpan.FromSeconds(2);

        public GitStatusCacheConfig(TimeSpan backOffTime)
        {
            this.BackoffTime = backOffTime;
        }

        public static GitStatusCacheConfig DefaultConfig { get; } = new GitStatusCacheConfig(DefaultBackoffTime);

        public TimeSpan BackoffTime { get; private set; }

        internal static GitConfigOptionsMonitor<GitStatusCacheConfig> CreateOptionsRegistration(ITracer tracer)
        {
            return new GitConfigOptionsMonitor<GitStatusCacheConfig>(
                new[] { GVFSConstants.GitConfig.GitStatusCacheBackoffConfig },
                DefaultConfig,
                (GitConfigSnapshot snapshot, out GitStatusCacheConfig options, out string error) =>
                {
                    snapshot.TryGetValue(GVFSConstants.GitConfig.GitStatusCacheBackoffConfig, out string rawValue);
                    options = null;
                    if (!GitConfigHelper.TryParseIntSetting(
                        GVFSConstants.GitConfig.GitStatusCacheBackoffConfig, rawValue,
                        (int)DefaultBackoffTime.TotalSeconds, 0, out int seconds, out error))
                    {
                        return false;
                    }

                    options = new GitStatusCacheConfig(TimeSpan.FromSeconds(seconds));
                    return true;
                },
                (left, right) => left.BackoffTime == right.BackoffTime,
                value => TraceLoaded(tracer, value));
        }

        private static void TraceLoaded(ITracer tracer, GitStatusCacheConfig options)
        {
            if (tracer != null)
            {
                tracer.RelatedEvent(10166,
                    EventLevel.Informational,
                    "GitStatusCacheConfig_Loaded",
                    new EventMetadata
                    {
                        { "Area", EtwArea },
                        { "BackOffTime", options.BackoffTime },
                        { TracingConstants.MessageKey.InfoMessage, "GitStatusCacheConfigLoaded" }
                    });
            }
        }
    }
}
