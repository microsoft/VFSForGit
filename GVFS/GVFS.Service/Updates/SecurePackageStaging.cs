using GVFS.Platform.Windows;
using System;
using System.IO;
using System.Security.Principal;

namespace GVFS.Service.Updates
{
    public sealed class SecurePackageStaging
    {
        private readonly string rootPath;
        private readonly SecurityIdentifier additionalTrustedOwner;

        public SecurePackageStaging()
            : this(MachineRootPath, null)
        {
        }

        internal SecurePackageStaging(string rootPath, SecurityIdentifier additionalTrustedOwner)
        {
            this.rootPath = rootPath;
            this.additionalTrustedOwner = additionalTrustedOwner;
        }

        // A direct ProgramData child avoids the user-writable legacy service
        // data tree. The private root is never supplied by a pipe request.
        public static string MachineRootPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GVFS.UpdateBroker");

        public StagedPackage Copy(string sourcePath)
        {
            using (FileStream source = LocalPackageFile.OpenRead(sourcePath))
            {
                ProtectedDirectory root = ProtectedDirectory.OpenOrCreate(this.rootPath, this.additionalTrustedOwner);
                ProtectedDirectory directory = null;
                StagedPackage package = null;
                try
                {
                    Guid id = Guid.NewGuid();
                    directory = root.CreateChild(GetDirectoryName(id));
                    package = new StagedPackage(id, root, directory);
                    using (FileStream destination = directory.OpenFile(
                        StagedPackage.InstallerFileName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        source.CopyTo(destination);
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
        }

        public StagedPackage Open(Guid id)
        {
            if (id == Guid.Empty)
            {
                throw new ArgumentException("A package ID is required.", nameof(id));
            }

            ProtectedDirectory root = ProtectedDirectory.OpenExisting(this.rootPath, this.additionalTrustedOwner);
            ProtectedDirectory directory = null;
            try
            {
                directory = ProtectedDirectory.OpenExisting(root.GetChildPath(GetDirectoryName(id)), this.additionalTrustedOwner);
                StagedPackage package = new StagedPackage(id, root, directory);
                package.OpenReadHandle();
                return package;
            }
            catch
            {
                directory?.Dispose();
                root.Dispose();
                throw;
            }
        }

        private static string GetDirectoryName(Guid id)
        {
            return "package-" + id.ToString("N");
        }
    }

    /// <summary>
    /// Owns the secure copy and its read-only, deny-write/deny-delete handle.
    /// Keep this lease alive until every consumer of the installer exits.
    /// Disposal removes only this package, never other packages or payloads.
    /// </summary>
    public sealed class StagedPackage : IDisposable
    {
        internal const string InstallerFileName = "SetupGVFS.exe";
        private readonly ProtectedDirectory root;
        private readonly ProtectedDirectory directory;
        private FileStream file;
        private bool disposed;
        private bool retained;

        internal StagedPackage(Guid id, ProtectedDirectory root, ProtectedDirectory directory)
        {
            this.Id = id;
            this.root = root;
            this.directory = directory;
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

        /// <summary>
        /// Leaves the private copy on disk after disposal. A later consumer must
        /// reopen by ID and repeat trust and authorization, not trust a record path.
        /// </summary>
        public void Retain()
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            this.retained = true;
        }

        public void Dispose()
        {
            if (!this.disposed)
            {
                string path = this.Path;
                this.disposed = true;
                try
                {
                    this.file?.Dispose();
                    if (!this.retained)
                    {
                        System.IO.File.Delete(path);
                    }

                    this.directory.Dispose();
                    if (!this.retained)
                    {
                        Directory.Delete(this.directory.Path);
                    }
                }
                finally
                {
                    this.directory.Dispose();
                    this.root.Dispose();
                }
            }
        }

        internal void OpenReadHandle()
        {
            this.file = this.directory.OpenFile(InstallerFileName, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
    }
}
