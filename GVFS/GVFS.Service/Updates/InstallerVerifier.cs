using GVFS.Common.Tracing;
using GVFS.Platform.Windows;
using System;
using System.Diagnostics;
using System.IO;

namespace GVFS.Service.Updates
{
    public sealed class InstallerVerifier
    {
        private readonly SecurePackageStaging staging;
        private readonly SecurityFloorStore floors;
        private readonly PackageAuthorizationPolicy policy;
        private readonly Func<StagedPackage, PackageIdentity> verifyIdentity;

        public InstallerVerifier()
            : this(SecurePackageStaging.GetCurrentInstallRoot())
        {
        }

        public InstallerVerifier(string installRoot, ITracer tracer = null)
            : this(
                new SecurePackageStaging(installRoot),
                new SecurityFloorStore(installRoot),
                new PackageAuthorizationPolicy(),
                package => VerifyIdentity(package, tracer))
        {
        }

        internal InstallerVerifier(
            SecurePackageStaging staging,
            SecurityFloorStore floors,
            PackageAuthorizationPolicy policy,
            Func<StagedPackage, PackageIdentity> verifyIdentity)
        {
            ArgumentNullException.ThrowIfNull(staging);
            ArgumentNullException.ThrowIfNull(floors);
            ArgumentNullException.ThrowIfNull(policy);
            ArgumentNullException.ThrowIfNull(verifyIdentity);
            this.staging = staging;
            this.floors = floors;
            this.policy = policy;
            this.verifyIdentity = verifyIdentity;
        }

        public AuthorizedPackage VerifyAndStage(FileStream source, Version expectedVersion)
        {
            return this.VerifyAndStage(source, expectedVersion, Guid.NewGuid());
        }

        public AuthorizedPackage VerifyAndStage(FileStream source, Version expectedVersion, Guid packageId)
        {
            return this.Verify(() => this.staging.Copy(source, packageId), expectedVersion);
        }

        public AuthorizedPackage VerifyStaged(Guid id, Version expectedVersion)
        {
            return this.Verify(() => this.staging.Open(id), expectedVersion);
        }

        public Version InitializeSecurityFloor()
        {
            return this.floors.Ratchet(PackageAuthorizationPolicy.CompiledSecurityFloor);
        }

        private AuthorizedPackage Verify(Func<StagedPackage> openPackage, Version expectedVersion)
        {
            if (!PackageAuthorizationPolicy.IsPackageVersion(expectedVersion))
            {
                throw new ArgumentException("The expected version must be a four-part PE version.", nameof(expectedVersion));
            }

            // Fail on unsafe state before the copy or online trust work.
            this.InitializeSecurityFloor();
            StagedPackage package = openPackage();
            try
            {
                PackageIdentity identity = this.verifyIdentity(package);
                return this.floors.WithFloor(PackageAuthorizationPolicy.CompiledSecurityFloor, floor =>
                {
                    if (!this.policy.TryAuthorize(
                        identity, expectedVersion, floor, out string error))
                    {
                        throw new InvalidOperationException(error);
                    }

                    return new AuthorizedPackage(package, identity);
                });
            }
            catch (Exception failure)
            {
                try
                {
                    package.Dispose();
                }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException("Package verification and cleanup both failed.", failure, cleanupFailure);
                }

                throw;
            }
        }

        internal static PackageIdentity VerifyIdentity(StagedPackage package)
        {
            return VerifyIdentity(package, null);
        }

        internal static PackageIdentity VerifyIdentity(StagedPackage package, ITracer tracer)
        {
            UpdateSignatureVerifier.Verify(package.Path, package.File, tracer);
            return ReadIdentity(package);
        }

        internal static PackageIdentity ReadIdentity(StagedPackage package)
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(package.Path);
            Version version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            return new PackageIdentity(info.ProductName, version);
        }
    }

    public sealed class AuthorizedPackage : IDisposable
    {
        private readonly StagedPackage package;

        internal AuthorizedPackage(StagedPackage package, PackageIdentity identity)
        {
            this.package = package;
            this.Identity = identity;
        }

        public string Path => this.package.Path;
        public string WorkingDirectory => this.package.WorkingDirectory;
        public Guid Id => this.package.Id;
        public PackageIdentity Identity { get; }

        public void Retain()
        {
            this.package.Retain();
        }

        public void DeleteOnDispose()
        {
            this.package.DeleteOnDispose();
        }

        public void Dispose()
        {
            this.package.Dispose();
        }
    }
}
