using GVFS.Common.Git;

namespace GVFS.Common
{
    public sealed class ActiveEnumerationConfig
    {
        public ActiveEnumerationConfig()
            : this(0)
        {
        }

        public ActiveEnumerationConfig(int maxActiveEnumerations)
        {
            this.MaxActiveEnumerations = maxActiveEnumerations;
        }

        public int MaxActiveEnumerations { get; }

        internal static GitConfigOptionsMonitor<ActiveEnumerationConfig> CreateOptionsRegistration()
        {
            return new GitConfigOptionsMonitor<ActiveEnumerationConfig>(
                new[] { GVFSConstants.GitConfig.MaxActiveEnumerationsConfig },
                new ActiveEnumerationConfig(),
                (GitConfigSnapshot snapshot, out ActiveEnumerationConfig options, out string error) =>
                {
                    snapshot.TryGetValue(GVFSConstants.GitConfig.MaxActiveEnumerationsConfig, out string rawValue);
                    options = null;
                    if (!GitConfigHelper.TryParseIntSetting(
                        GVFSConstants.GitConfig.MaxActiveEnumerationsConfig, rawValue,
                        0, 0, out int maximum, out error))
                    {
                        return false;
                    }

                    options = new ActiveEnumerationConfig(maximum);
                    return true;
                },
                (left, right) => left.MaxActiveEnumerations == right.MaxActiveEnumerations);
        }
    }
}
