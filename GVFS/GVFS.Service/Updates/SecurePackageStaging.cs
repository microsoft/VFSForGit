using GVFS.Common;
using GVFS.Platform.Windows;
using System;
using System.IO;
using System.Security.Principal;

namespace GVFS.Service.Updates
{
    public sealed class SecurePackageStaging
    {
        public const long MaximumPackageBytes = 512L * 1024 * 1024;
        private const int CopyBufferBytes = 81920;
        private readonly string rootPath;
        private readonly SecurityIdentifier additionalTrustedOwner;
        private readonly string installRoot;

        public SecurePackageStaging()
            : this(MachineRootPath, null, GetCurrentInstallRoot())
        {
        }

        public SecurePackageStaging(string installRoot)
            : this(MachineRootPath, null, installRoot)
        {
        }

        internal SecurePackageStaging(string rootPath, SecurityIdentifier additionalTrustedOwner, string installRoot)
        {
            ArgumentNullException.ThrowIfNull(rootPath);
            ArgumentNullException.ThrowIfNull(installRoot);
            this.rootPath = rootPath;
            this.additionalTrustedOwner = additionalTrustedOwner;
            this.installRoot = installRoot;
        }

        public static string MachineRootPath => Path.Combine(
            WindowsPlatform.GetSecureDataRootForGVFSImplementation(), "UpdateBroker");

        /// <summary>
        /// The request handler must open the source as the pipe caller, then
        /// revert to the service identity before this call. This method does not
        /// impersonate or take ownership of the source stream.
        /// </summary>
        public StagedPackage Copy(FileStream source)
        {
            return this.Copy(source, Guid.NewGuid());
        }

        /// <summary>
        /// Durable callers record this server-generated ID before the copy.
        /// Recovery can then discard a partial attempt after process termination.
        /// </summary>
        public StagedPackage Copy(FileStream source, Guid id)
        {
            return this.Copy(source, id, MaximumPackageBytes);
        }

        internal StagedPackage Copy(FileStream source, Guid id, long maximumBytes)
        {
            ValidateId(id);
            ValidateRootForInstall(this.rootPath, this.installRoot, this.additionalTrustedOwner);
            LocalPackageFile.ValidateReadHandle(source);
            ProtectedDirectory root = ProtectedDirectory.OpenOrCreate(this.rootPath, this.additionalTrustedOwner);
            ProtectedDirectory directory = null;
            StagedPackage package = null;
            try
            {
                directory = root.CreateChild(GetDirectoryName(id));
                package = new StagedPackage(id, root, directory, false);
                using (FileStream destination = directory.OpenFile(
                    StagedPackage.InstallerFileName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    CopyBounded(source, destination, maximumBytes);
                    destination.Flush(true);
                }

                package.OpenReadHandle();
                return package;
            }
            catch (Exception failure)
            {
                try
                {
                    if (package != null)
                    {
                        package.Dispose();
                    }
                    else
                    {
                        directory?.Dispose();
                        root.Dispose();
                    }
                }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException("Package staging and cleanup both failed.", failure, cleanupFailure);
                }

                throw;
            }
        }

        public StagedPackage Open(Guid id)
        {
            ValidateId(id);
            ValidateRootForInstall(this.rootPath, this.installRoot, this.additionalTrustedOwner);
            ProtectedDirectory root = ProtectedDirectory.OpenExisting(this.rootPath, this.additionalTrustedOwner);
            ProtectedDirectory directory = null;
            StagedPackage package = null;
            try
            {
                directory = ProtectedDirectory.OpenExisting(root.GetChildPath(GetDirectoryName(id)), this.additionalTrustedOwner);
                package = new StagedPackage(id, root, directory, true);
                package.OpenReadHandle();
                return package;
            }
            catch
            {
                package?.Dispose();
                directory?.Dispose();
                root.Dispose();
                throw;
            }
        }

        /// <summary>
        /// The durable record owner calls this after a terminal result or expiry.
        /// Missing bytes are already discarded. Active leases, unsafe state, and
        /// unexpected files fail explicitly. Installed payloads are never touched.
        /// </summary>
        public void Discard(Guid id)
        {
            ValidateId(id);
            ProtectedDirectory root;
            try
            {
                root = ProtectedDirectory.OpenExisting(this.rootPath, this.additionalTrustedOwner);
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }

            using (root)
            {
                ProtectedDirectory directory;
                try
                {
                    directory = ProtectedDirectory.OpenExisting(root.GetChildPath(GetDirectoryName(id)), this.additionalTrustedOwner);
                }
                catch (DirectoryNotFoundException)
                {
                    return;
                }

                using (directory)
                {
                    using (FileStream lease = directory.OpenFile(
                        StagedPackage.LeaseFileName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Delete))
                    {
                        StagedPackage.DeleteKnownFiles(directory);
                    }
                }

                try
                {
                    Directory.Delete(directory.Path);
                }
                catch (DirectoryNotFoundException)
                {
                    // A concurrent terminal cleanup already removed the directory.
                }
            }
        }

        internal static void CopyBounded(Stream source, Stream destination, long maximumBytes)
        {
            byte[] buffer = new byte[CopyBufferBytes];
            long copied = 0;
            int read;
            // Read one extra byte to detect overflow without trusting Length.
            while ((read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, maximumBytes - copied + 1))) != 0)
            {
                if (read > maximumBytes - copied)
                {
                    throw new InvalidDataException($"The package exceeds the maximum size of {maximumBytes} bytes.");
                }

                destination.Write(buffer, 0, read);
                copied += read;
            }
        }

        internal static string GetCurrentInstallRoot()
        {
            return InstallLayout.GetInstallRoot(ProcessHelper.GetCurrentProcessLocation());
        }

        internal string GetInstallerPath(Guid id)
        {
            ValidateId(id);
            return Path.Combine(this.rootPath, GetDirectoryName(id), StagedPackage.InstallerFileName);
        }

        internal static void ValidateRootForInstall(string root, string installRoot, SecurityIdentifier additionalTrustedOwner)
        {
            string canonicalRoot = ProtectedDirectory.GetCanonicalPath(root, additionalTrustedOwner);
            string canonicalInstall = ProtectedDirectory.GetCanonicalPath(installRoot, additionalTrustedOwner);
            if (string.Equals(canonicalRoot, canonicalInstall, StringComparison.OrdinalIgnoreCase) ||
                canonicalRoot.StartsWith(canonicalInstall + "\\", StringComparison.OrdinalIgnoreCase) ||
                canonicalInstall.StartsWith(canonicalRoot + "\\", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Broker state '{root}' overlaps install directory '{installRoot}'. " +
                    "Run the installer directly as an administrator.");
            }
        }

        private static void ValidateId(Guid id)
        {
            if (id == Guid.Empty)
            {
                throw new ArgumentException("A package ID is required.", nameof(id));
            }
        }

        private static string GetDirectoryName(Guid id)
        {
            return "package-" + id.ToString("N");
        }
    }

    /// <summary>
    /// Owns an exclusive package lease and a read-only installer handle that
    /// denies writes and deletion. Keep the lease until all installer consumers
    /// exit. Reopened packages stay on disk unless their owner requests deletion.
    /// </summary>
    public sealed class StagedPackage : IDisposable
    {
        internal const string InstallerFileName = "SetupGVFS.exe";
        internal const string LeaseFileName = "package.lease";
        private readonly ProtectedDirectory root;
        private readonly ProtectedDirectory directory;
        private readonly FileStream lease;
        private FileStream file;
        private bool disposed;
        private bool retained;

        internal StagedPackage(Guid id, ProtectedDirectory root, ProtectedDirectory directory, bool existing)
        {
            this.Id = id;
            this.root = root;
            this.directory = directory;
            this.retained = existing;
            this.lease = directory.OpenFile(
                LeaseFileName, existing ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
        }

        public Guid Id { get; }

        public string Path
        {
            get
            {
                ObjectDisposedException.ThrowIf(this.disposed, this);
                return this.directory.GetChildPath(InstallerFileName);
            }
        }

        public string WorkingDirectory
        {
            get
            {
                ObjectDisposedException.ThrowIf(this.disposed, this);
                return this.directory.Path;
            }
        }

        internal FileStream File => this.file;

        public void Retain()
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            this.retained = true;
        }

        public void DeleteOnDispose()
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            this.retained = false;
        }

        public void Dispose()
        {
            if (!this.disposed)
            {
                this.disposed = true;
                try
                {
                    this.file?.Dispose();
                    if (!this.retained)
                    {
                        DeleteKnownFiles(this.directory);
                    }

                    this.lease.Dispose();
                    this.directory.Dispose();
                    if (!this.retained)
                    {
                        Directory.Delete(this.directory.Path);
                    }
                }
                finally
                {
                    this.lease.Dispose();
                    this.directory.Dispose();
                    this.root.Dispose();
                }
            }
        }

        internal static void DeleteKnownFiles(ProtectedDirectory directory)
        {
            try
            {
                // Verify the exact file's ACL and reparse status before deletion.
                using (FileStream existing = directory.OpenFile(InstallerFileName, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                }
            }
            catch (FileNotFoundException)
            {
                // Cleanup after an interrupted deletion does not need the installer.
            }

            System.IO.File.Delete(directory.GetChildPath(InstallerFileName));
            // Mark the lease for deletion while it still excludes new owners.
            // Reopen requires this marker and cannot recreate it.
            System.IO.File.Delete(directory.GetChildPath(LeaseFileName));
        }

        internal void OpenReadHandle()
        {
            this.file = this.directory.OpenFile(InstallerFileName, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
    }
}
