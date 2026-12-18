#nullable enable

using GVFS.Common.Git;

namespace GVFS.Common
{
    /// <summary>
    /// The <c>gvfs.trust-pack-indexes</c> setting, which lets prefetch use the pack indexes that the server sends.
    /// </summary>
    public sealed class TrustPackIndexesConfig : GitConfigFlag
    {
        public TrustPackIndexesConfig()
            : this(GVFSConstants.GitConfig.TrustPackIndexesDefault, error: null)
        {
        }

        internal TrustPackIndexesConfig(bool value, string? error)
            : base(value, error)
        {
        }

        internal static GitConfigOptionsMonitor<TrustPackIndexesConfig> CreateOptionsRegistration()
        {
            return CreateFlagRegistration(
                GVFSConstants.GitConfig.TrustPackIndexes,
                GVFSConstants.GitConfig.TrustPackIndexesDefault,
                safeValue: false,
                (value, error) => new TrustPackIndexesConfig(value, error));
        }
    }
}
