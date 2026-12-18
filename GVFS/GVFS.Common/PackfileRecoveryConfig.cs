#nullable enable

using GVFS.Common.Git;

namespace GVFS.Common
{
    /// <summary>
    /// The <c>gvfs.enable-packfile-recovery</c> kill switch, which lets packfile maintenance delete corrupt packs.
    /// </summary>
    public sealed class PackfileRecoveryConfig : GitConfigFlag
    {
        public PackfileRecoveryConfig()
            : this(GVFSConstants.GitConfig.EnablePackfileRecoveryDefault, error: null)
        {
        }

        internal PackfileRecoveryConfig(bool value, string? error)
            : base(value, error)
        {
        }

        internal static GitConfigOptionsMonitor<PackfileRecoveryConfig> CreateOptionsRegistration()
        {
            return CreateFlagRegistration(
                GVFSConstants.GitConfig.EnablePackfileRecovery,
                GVFSConstants.GitConfig.EnablePackfileRecoveryDefault,
                safeValue: false,
                (value, error) => new PackfileRecoveryConfig(value, error));
        }
    }
}
