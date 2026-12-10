using GVFS.Platform.Windows;
using System;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace GVFS.Service.Updates
{
    /// <summary>
    /// The cross-broker format is a canonical four-part ASCII version without a
    /// newline. Preserve this format and the highest floor during repair.
    /// </summary>
    public sealed class SecurityFloorStore
    {
        internal const string FloorFileName = "security-floor";
        internal const string LockFileName = "security-floor.lock";
        private const int MaximumFloorBytes = 64;
        private readonly string rootPath;
        private readonly SecurityIdentifier additionalTrustedOwner;
        private readonly string installRoot;

        public SecurityFloorStore()
            : this(SecurePackageStaging.MachineRootPath, null, SecurePackageStaging.GetCurrentInstallRoot())
        {
        }

        public SecurityFloorStore(string installRoot)
            : this(SecurePackageStaging.MachineRootPath, null, installRoot)
        {
        }

        internal SecurityFloorStore(string rootPath, SecurityIdentifier additionalTrustedOwner, string installRoot)
        {
            ArgumentNullException.ThrowIfNull(rootPath);
            ArgumentNullException.ThrowIfNull(installRoot);
            this.rootPath = rootPath;
            this.additionalTrustedOwner = additionalTrustedOwner;
            this.installRoot = installRoot;
        }

        /// <summary>
        /// Call at broker startup. State failures deny the update, not fall back
        /// to a compiled floor. ProtectedStateBusyException means retry later.
        /// </summary>
        public Version Ratchet(Version compiledFloor)
        {
            return this.WithFloor(compiledFloor, floor => floor);
        }

        /// <summary>
        /// Makes the final authorization decision under the persistent floor
        /// gate. The callback must not wait or recursively acquire this gate.
        /// </summary>
        public TResult WithFloor<TResult>(Version compiledFloor, Func<Version, TResult> authorize)
        {
            ArgumentNullException.ThrowIfNull(authorize);
            if (!PackageAuthorizationPolicy.IsPackageVersion(compiledFloor))
            {
                throw new ArgumentException("The security floor must be a four-part PE version.", nameof(compiledFloor));
            }

            SecurePackageStaging.ValidateRootForInstall(this.rootPath, this.installRoot, this.additionalTrustedOwner);
            using (ProtectedDirectory root = ProtectedDirectory.OpenOrCreate(this.rootPath, this.additionalTrustedOwner))
            using (FileStream gate = root.OpenFile(LockFileName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Version storedFloor = null;
                try
                {
                    using (FileStream state = root.OpenFile(FloorFileName, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (state.Length > MaximumFloorBytes)
                        {
                            throw new InvalidDataException("The protected security floor is too large.");
                        }

                        using (StreamReader reader = new StreamReader(state, Encoding.ASCII, false, 128, true))
                        {
                            string text = reader.ReadToEnd();
                            if (!Version.TryParse(text, out storedFloor) ||
                                !PackageAuthorizationPolicy.IsPackageVersion(storedFloor) ||
                                !string.Equals(text, storedFloor.ToString(), StringComparison.Ordinal))
                            {
                                throw new InvalidDataException(
                                    $"The protected security floor '{root.GetChildPath(FloorFileName)}' is corrupt. " +
                                    "An administrator must restore the last known floor without reducing it.");
                            }
                        }
                    }
                }
                catch (FileNotFoundException)
                {
                    // Only an absent value initializes state. Access, ACL, lock,
                    // and parse errors must not reopen an old-package path.
                }

                Version effectiveFloor = storedFloor == null || compiledFloor > storedFloor ? compiledFloor : storedFloor;
                if (storedFloor != effectiveFloor)
                {
                    string temporaryName = "floor-" + Guid.NewGuid().ToString("N");
                    string temporaryPath = root.GetChildPath(temporaryName);
                    try
                    {
                        using (FileStream temporary = root.OpenFile(temporaryName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            byte[] bytes = Encoding.ASCII.GetBytes(effectiveFloor.ToString());
                            temporary.Write(bytes);
                            temporary.Flush(true);
                        }

                        root.CommitFile(temporaryName, FloorFileName);
                    }
                    catch (Exception failure)
                    {
                        try
                        {
                            File.Delete(temporaryPath);
                        }
                        catch (Exception cleanupFailure)
                        {
                            throw new AggregateException("Security-floor persistence and cleanup both failed.", failure, cleanupFailure);
                        }

                        throw;
                    }
                }

                return authorize(effectiveFloor);
            }
        }
    }
}
