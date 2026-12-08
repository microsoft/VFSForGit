using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GVFS.Platform.Windows
{
    /// <summary>
    /// Pins a local directory and its ancestors against rename or deletion.
    /// Existing unsafe state is rejected, not repaired or trusted after an ACL reset.
    /// </summary>
    public sealed class ProtectedDirectory : IDisposable
    {
        private static readonly SecurityIdentifier SystemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier AdminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier TrustedInstallerSid = new SecurityIdentifier(
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
        private readonly List<SafeFileHandle> directories = new List<SafeFileHandle>();
        private readonly SecurityIdentifier additionalTrustedOwner;
        private bool disposed;

        private ProtectedDirectory(string path, SecurityIdentifier additionalTrustedOwner)
        {
            this.Path = path;
            this.additionalTrustedOwner = additionalTrustedOwner;
        }

        public string Path { get; }

        public static ProtectedDirectory OpenOrCreate(string path)
        {
            return OpenOrCreate(path, null);
        }

        public static ProtectedDirectory OpenExisting(string path)
        {
            return OpenExisting(path, null);
        }

        public static bool HasSafeAccess(FileSystemSecurity security, bool privateDirectory, out string error)
        {
            return HasSafeAccess(security, privateDirectory, null, out error);
        }

        public FileStream OpenFile(string name, FileMode mode, FileAccess access, FileShare share)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (mode != FileMode.Open && mode != FileMode.OpenOrCreate && mode != FileMode.CreateNew)
            {
                throw new ArgumentException("Protected files must not be truncated before ACL validation.", nameof(mode));
            }

            string path = this.GetChildPath(name);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Protected file '{path}' is a reparse point.");
            }

            FileStream stream = new FileStream(path, mode, access, share, 4096, FileOptions.WriteThrough);
            try
            {
                FileSecurity security = new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
                if (!HasSafeAccess(security, false, this.additionalTrustedOwner, out string error))
                {
                    throw new UnauthorizedAccessException($"Protected file '{path}' is unsafe: {error}");
                }

                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public string GetChildPath(string name)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." ||
                name.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 ||
                !LocalPackageFile.IsLocalPathSyntax(System.IO.Path.Combine(this.Path, name)))
            {
                throw new ArgumentException("A single canonical file name is required.", nameof(name));
            }

            return System.IO.Path.Combine(this.Path, name);
        }

        public ProtectedDirectory CreateChild(string name)
        {
            string child = this.GetChildPath(name);
            new DirectoryInfo(child).Create(this.CreateSecurity());
            return OpenOrCreate(child, this.additionalTrustedOwner);
        }

        public void CommitFile(string temporaryName, string destinationName)
        {
            string temporary = this.GetChildPath(temporaryName);
            string destination = this.GetChildPath(destinationName);
            if (!MoveFileExW(temporary, destination, 0x1 | 0x8))
            {
                throw new IOException(
                    $"Could not commit protected state '{destination}'.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }
        }

        public void Dispose()
        {
            if (!this.disposed)
            {
                this.disposed = true;
                for (int i = this.directories.Count - 1; i >= 0; --i)
                {
                    this.directories[i].Dispose();
                }
            }
        }

        internal static ProtectedDirectory OpenOrCreate(string path, SecurityIdentifier additionalTrustedOwner)
        {
            return OpenDirectory(path, additionalTrustedOwner, true);
        }

        internal static ProtectedDirectory OpenExisting(string path, SecurityIdentifier additionalTrustedOwner)
        {
            return OpenDirectory(path, additionalTrustedOwner, false);
        }

        private static ProtectedDirectory OpenDirectory(string path, SecurityIdentifier additionalTrustedOwner, bool create)
        {
            ArgumentNullException.ThrowIfNull(path);
            string fullPath = System.IO.Path.GetFullPath(path).TrimEnd('\\');
            if (!LocalPackageFile.IsLocalPathSyntax(fullPath) ||
                !string.Equals(path, fullPath, StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(fullPath.Substring(0, 3)).DriveType != DriveType.Fixed)
            {
                throw new IOException("The protected directory must have a canonical fixed local path.");
            }

            ProtectedDirectory result = new ProtectedDirectory(fullPath, additionalTrustedOwner);
            try
            {
                string current = fullPath.Substring(0, 3);
                result.PinAndCheck(current, false);
                string[] components = fullPath.Substring(3).Split('\\');
                for (int i = 0; i < components.Length; ++i)
                {
                    current = System.IO.Path.Combine(current, components[i]);
                    bool last = i == components.Length - 1;
                    if (last && create)
                    {
                        new DirectoryInfo(current).Create(result.CreateSecurity());
                    }

                    result.PinAndCheck(current, last);
                }

                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        internal static bool HasSafeAccess(
            FileSystemSecurity security,
            bool privateDirectory,
            SecurityIdentifier additionalTrustedOwner,
            out string error)
        {
            IdentityReference owner = security.GetOwner(typeof(SecurityIdentifier));
            if (!IsTrusted(owner, additionalTrustedOwner) && (privateDirectory || !TrustedInstallerSid.Equals(owner)))
            {
                error = "The owner is not trusted.";
                return false;
            }

            if (privateDirectory && !security.AreAccessRulesProtected)
            {
                error = "The private directory must have a protected DACL.";
                return false;
            }

            const FileSystemRights UnsafeFileRights = FileSystemRights.Write |
                FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            const FileSystemRights UnsafeAncestorRights = FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
                FileSystemRights.TakeOwnership;
            AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            if (rules.Count == 0)
            {
                error = "An absent or empty DACL is not a protected-state contract.";
                return false;
            }

            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow ||
                    (!privateDirectory && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) ||
                    IsTrusted(rule.IdentityReference, additionalTrustedOwner))
                {
                    continue;
                }

                FileSystemRights forbidden = security is DirectorySecurity && !privateDirectory
                    ? UnsafeAncestorRights
                    : UnsafeFileRights;
                uint genericForbidden = security is DirectorySecurity && !privateDirectory
                    ? 0x10000000U
                    : 0x10000000U | 0x40000000U;
                if (privateDirectory || (rule.FileSystemRights & forbidden) != 0 ||
                    ((uint)rule.FileSystemRights & genericForbidden) != 0)
                {
                    error = "The DACL grants untrusted access to protected state.";
                    return false;
                }
            }

            error = null;
            return true;
        }

        private static bool IsTrusted(IdentityReference identity, SecurityIdentifier additionalTrustedOwner)
        {
            return SystemSid.Equals(identity) || AdminSid.Equals(identity) ||
                (additionalTrustedOwner != null && additionalTrustedOwner.Equals(identity));
        }

        private DirectorySecurity CreateSecurity()
        {
            DirectorySecurity security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(this.additionalTrustedOwner ?? SystemSid);
            foreach (SecurityIdentifier sid in this.additionalTrustedOwner == null
                ? new[] { SystemSid, AdminSid }
                : new[] { SystemSid, AdminSid, this.additionalTrustedOwner })
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    sid,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            return security;
        }

        private void PinAndCheck(string path, bool privateDirectory)
        {
            // Deny direct writes as well as deletion: ProgramData permits users
            // to create children, but must not be retargeted while we traverse it.
            // This does not deny access to separate child file objects.
            SafeFileHandle handle = CreateFileW(path, 0x20000 | 0x80, 1, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int nativeError = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new IOException($"Could not pin protected directory '{path}'.", new Win32Exception(nativeError));
            }

            this.directories.Add(handle);
            if ((File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Protected directory '{path}' is a reparse point.");
            }

            DirectorySecurity security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            if (!HasSafeAccess(security, privateDirectory, this.additionalTrustedOwner, out string error))
            {
                throw new UnauthorizedAccessException($"Protected directory '{path}' is unsafe: {error}");
            }
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExW(string source, string destination, uint flags);
    }
}
