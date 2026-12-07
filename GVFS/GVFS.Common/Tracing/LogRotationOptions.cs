using GVFS.Common.Git;

namespace GVFS.Common.Tracing
{
    public sealed class LogRotationOptions
    {
        public LogRotationOptions()
            : this(GVFSConstants.GitConfig.LogRotationDefault)
        {
        }

        public LogRotationOptions(bool enabled)
        {
            this.Enabled = enabled;
        }

        public bool Enabled { get; }

        internal static GitConfigOptionsMonitor<LogRotationOptions> CreateOptionsRegistration()
        {
            return new GitConfigOptionsMonitor<LogRotationOptions>(
                new[] { GVFSConstants.GitConfig.LogRotation },
                new LogRotationOptions(),
                (GitConfigSnapshot snapshot, out LogRotationOptions options, out string error) =>
                {
                    options = null;
                    if (!snapshot.TryGetBool(GVFSConstants.GitConfig.LogRotation, out bool? enabled, out error))
                    {
                        return false;
                    }

                    options = new LogRotationOptions(enabled ?? GVFSConstants.GitConfig.LogRotationDefault);
                    return true;
                },
                (left, right) => left.Enabled == right.Enabled);
        }
    }
}
