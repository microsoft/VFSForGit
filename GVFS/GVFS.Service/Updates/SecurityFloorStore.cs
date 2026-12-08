using GVFS.Platform.Windows;
using System;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace GVFS.Service.Updates
{
    public sealed class SecurityFloorStore
    {
        internal const string FloorFileName = "security-floor";
        internal const string LockFileName = "security-floor.lock";
        private readonly string rootPath;
        private readonly SecurityIdentifier additionalTrustedOwner;

        public SecurityFloorStore()
            : this(SecurePackageStaging.MachineRootPath, null)
        {
        }

        internal SecurityFloorStore(string rootPath, SecurityIdentifier additionalTrustedOwner)
        {
            this.rootPath = rootPath;
            this.additionalTrustedOwner = additionalTrustedOwner;
        }

        /// <summary>
        /// Call at broker startup and before package authorization. Failure
        /// disables broker updates; it must not fall back to the compiled floor.
        /// </summary>
        public Version Ratchet(Version compiledFloor)
        {
            if (!PackageAuthorizationPolicy.IsPackageVersion(compiledFloor))
            {
                throw new ArgumentException("The security floor must be a four-part PE version.", nameof(compiledFloor));
            }

            using (ProtectedDirectory root = ProtectedDirectory.OpenOrCreate(this.rootPath, this.additionalTrustedOwner))
            using (FileStream gate = root.OpenFile(LockFileName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Version storedFloor = null;
                try
                {
                    using (FileStream state = root.OpenFile(FloorFileName, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (state.Length > 64)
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
                                throw new InvalidDataException("The protected security floor is corrupt. Repair requires an administrator.");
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
                    finally
                    {
                        File.Delete(temporaryPath);
                    }
                }

                return effectiveFloor;
            }
        }
    }
}
