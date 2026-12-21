using System;

namespace GVFS.Service.Updates
{
    public sealed class PackageIdentity
    {
        public PackageIdentity(string productName, Version version)
        {
            ArgumentNullException.ThrowIfNull(version);
            this.ProductName = productName;
            this.Version = version;
        }

        public string ProductName { get; }
        public Version Version { get; }
    }

    public sealed class PackageAuthorizationPolicy
    {
        public const string ExpectedProductName = "VFS for Git";

        // This is a security revocation floor, not the current release version.
        public static Version CompiledSecurityFloor => new Version(0, 0, 0, 0);

        public static bool IsPackageVersion(Version version)
        {
            return version != null &&
                version.Major <= ushort.MaxValue &&
                version.Minor <= ushort.MaxValue &&
                version.Build >= 0 && version.Build <= ushort.MaxValue &&
                version.Revision >= 0 && version.Revision <= ushort.MaxValue;
        }

        public bool TryAuthorize(
            PackageIdentity identity,
            Version expectedVersion,
            Version securityFloor,
            out string error)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (!IsPackageVersion(expectedVersion) || !IsPackageVersion(identity.Version) || !IsPackageVersion(securityFloor))
            {
                error = "Package, expected, and security-floor versions must be four-part PE versions.";
            }
            // Inno Setup leaves ASCII spaces in its fixed-width ProductName resource.
            else if (!string.Equals(identity.ProductName?.TrimEnd(' '), ExpectedProductName, StringComparison.Ordinal))
            {
                error = $"The signed package product '{identity.ProductName}' is not '{ExpectedProductName}'.";
            }
            else if (identity.Version != expectedVersion)
            {
                error = $"The signed package version '{identity.Version}' does not match the requested version '{expectedVersion}'.";
            }
            else if (identity.Version < securityFloor)
            {
                error = $"The package version '{identity.Version}' is below the machine security floor '{securityFloor}'.";
            }
            else
            {
                error = null;
                return true;
            }

            return false;
        }
    }
}
