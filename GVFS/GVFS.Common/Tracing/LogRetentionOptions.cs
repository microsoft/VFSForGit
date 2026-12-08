using GVFS.Common.Git;

namespace GVFS.Common.Tracing
{
    public sealed class LogRetentionOptions
    {
        public LogRetentionOptions()
            : this(GVFSConstants.GitConfig.EnableLogRetentionDefault)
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
                new[] { GVFSConstants.GitConfig.EnableLogRetention },
                new LogRetentionOptions(),
                (GitConfigSnapshot snapshot, out LogRetentionOptions options, out string error) =>
                {
                    options = null;
                    if (!snapshot.TryGetBool(GVFSConstants.GitConfig.EnableLogRetention, out bool? enabled, out error))
                    {
                        return false;
                    }

                    options = new LogRetentionOptions(enabled ?? GVFSConstants.GitConfig.EnableLogRetentionDefault);
                    return true;
                },
                (left, right) => left.Enabled == right.Enabled);
        }
    }
}
