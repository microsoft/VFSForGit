using GVFS.Common.Git;
using System;

namespace GVFS.Common.Tracing
{
    public sealed class LogRetentionOptions
    {
        public LogRetentionOptions()
            : this(GVFSConstants.GitConfig.LogMaxBytesDefault)
        {
        }

        public LogRetentionOptions(long maximumBytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
            this.MaximumBytes = maximumBytes;
        }

        public long MaximumBytes { get; }

        internal static bool TryParse(GitConfigSnapshot snapshot, out LogRetentionOptions options, out string error)
        {
            options = null;
            error = null;
            if (!snapshot.TryGetValue(GVFSConstants.GitConfig.LogMaxBytes, out string raw))
            {
                options = new LogRetentionOptions();
                return true;
            }

            if (!GitConfigHelper.TryParseInt64(raw, out long bytes) || bytes < 0)
            {
                error = $"Invalid {GVFSConstants.GitConfig.LogMaxBytes}. Use a nonnegative byte count, optionally with k, m, or g.";
                return false;
            }

            options = new LogRetentionOptions(bytes);
            return true;
        }

        internal static GitConfigOptionsMonitor<LogRetentionOptions> CreateOptionsRegistration()
        {
            return new GitConfigOptionsMonitor<LogRetentionOptions>(
                new[] { GVFSConstants.GitConfig.LogMaxBytes },
                new LogRetentionOptions(),
                TryParse,
                (left, right) => left.MaximumBytes == right.MaximumBytes);
        }
    }
}
