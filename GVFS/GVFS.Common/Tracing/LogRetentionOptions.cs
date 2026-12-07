using GVFS.Common.Git;

namespace GVFS.Common.Tracing
{
    public sealed class LogRetentionOptions
    {
        public LogRetentionOptions()
            : this(GVFSConstants.GitConfig.LogRetentionDefault)
        {
        }

        public LogRetentionOptions(bool enabled)
        {
            this.Enabled = enabled;
        }

        public bool Enabled { get; }

        internal static GitConfigOptionsMonitor<LogRetentionOptions> CreateOptionsRegistration()
        {
            return new GitConfigOptionsMonitor<LogRetentionOptions>(
                new[] { GVFSConstants.GitConfig.LogRetention },
                new LogRetentionOptions(),
                (GitConfigSnapshot snapshot, out LogRetentionOptions options, out string error) =>
                {
                    options = null;
                    if (!snapshot.TryGetBool(GVFSConstants.GitConfig.LogRetention, out bool? enabled, out error))
                    {
                        return false;
                    }

                    options = new LogRetentionOptions(enabled ?? GVFSConstants.GitConfig.LogRetentionDefault);
                    return true;
                },
                (left, right) => left.Enabled == right.Enabled);
        }
    }
}
