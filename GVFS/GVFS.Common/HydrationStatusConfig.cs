#nullable enable

using GVFS.Common.Git;

namespace GVFS.Common
{
    /// <summary>
    /// The <c>gvfs.show-hydration-status</c> setting, which enables the hydration summary of the status cache.
    /// </summary>
    public sealed class HydrationStatusConfig : GitConfigFlag
    {
        public HydrationStatusConfig()
            : this(GVFSConstants.GitConfig.ShowHydrationStatusDefault, error: null)
        {
        }

        internal HydrationStatusConfig(bool value, string? error)
            : base(value, error)
        {
        }

        internal static GitConfigOptionsMonitor<HydrationStatusConfig> CreateOptionsRegistration()
        {
            return CreateFlagRegistration(
                GVFSConstants.GitConfig.ShowHydrationStatus,
                GVFSConstants.GitConfig.ShowHydrationStatusDefault,
                safeValue: false,
                (value, error) => new HydrationStatusConfig(value, error));
        }
    }
}
