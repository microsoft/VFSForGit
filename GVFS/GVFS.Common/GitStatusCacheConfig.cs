using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.Linq;

namespace GVFS.Common
{
    /// <summary>
    /// Manage the reading of GitStatusCache configuration data from git config.
    /// </summary>
    public class GitStatusCacheConfig
    {
        private const string EtwArea = nameof(GitStatusCacheConfig);

        private static readonly TimeSpan DefaultBackoffTime = TimeSpan.FromSeconds(2);

        public GitStatusCacheConfig()
            : this(DefaultBackoffTime)
        {
        }

        public GitStatusCacheConfig(TimeSpan backOffTime)
        {
            this.BackoffTime = backOffTime;
        }

        public static GitStatusCacheConfig DefaultConfig { get; } = new GitStatusCacheConfig(DefaultBackoffTime);

        public TimeSpan BackoffTime { get; private set; }

        internal static GitConfigOptionsMonitor<GitStatusCacheConfig> CreateOptionsRegistration()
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
                (left, right) => left.BackoffTime == right.BackoffTime);
        }

        public static bool TryLoadFromGitConfig(ITracer tracer, Enlistment enlistment, out GitStatusCacheConfig gitStatusCacheConfig, out string error)
        {
            return TryLoadFromGitConfig(tracer, enlistment.CreateGitProcess(tracer), out gitStatusCacheConfig, out error);
        }

        public static bool TryLoadFromGitConfig(ITracer tracer, GitProcess git, out GitStatusCacheConfig gitStatusCacheConfig, out string error)
        {
            gitStatusCacheConfig = DefaultConfig;

            int backOffTimeSeconds = (int)DefaultBackoffTime.TotalSeconds;
            if (!TryLoadBackOffTime(git, out backOffTimeSeconds, out error))
            {
                if (tracer != null)
                {
                    tracer.RelatedError(10165,
                        new EventMetadata
                        {
                            { "Area", EtwArea },
                            { "error", error }
                        },
                        $"{nameof(GitStatusCacheConfig.TryLoadFromGitConfig)}: TryLoadBackOffTime failed");
                }

                return false;
            }

            gitStatusCacheConfig = new GitStatusCacheConfig(TimeSpan.FromSeconds(backOffTimeSeconds));

            if (tracer != null)
            {
                tracer.RelatedEvent(10166,
                    EventLevel.Informational,
                    "GitStatusCacheConfig_Loaded",
                    new EventMetadata
                    {
                        { "Area", EtwArea },
                        { "BackOffTime", gitStatusCacheConfig.BackoffTime },
                        { TracingConstants.MessageKey.InfoMessage, "GitStatusCacheConfigLoaded" }
                    });
            }

            return true;
        }

        private static bool TryLoadBackOffTime(GitProcess git, out int backoffTimeSeconds, out string error)
        {
            bool returnVal = TryGetFromGitConfig(
                git: git,
                configName: GVFSConstants.GitConfig.GitStatusCacheBackoffConfig,
                defaultValue: (int)DefaultBackoffTime.TotalSeconds,
                minValue: 0,
                value: out backoffTimeSeconds,
                error: out error);

            return returnVal;
        }

        private static bool TryGetFromGitConfig(GitProcess git, string configName, int defaultValue, int minValue, out int value, out string error)
        {
            GitProcess.ConfigResult result = git.GetFromConfig(configName);
            return result.TryParseAsInt(defaultValue, minValue, out value, out error);
        }
    }
}
