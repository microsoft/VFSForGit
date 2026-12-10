using GVFS.Common;
using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace GVFS.Platform.Windows
{
    /// <summary>
    /// Validates local ancestor ACLs and pins the private directory against deletion.
    /// Existing unsafe state is rejected, not repaired or trusted after an ACL reset.
    /// </summary>
    public sealed class ProtectedDirectory : IDisposable
    {
        private const uint OwnerAndDaclSecurityInformation = 0x5;
        private const uint GenericAll = 0x10000000;
        private const uint GenericWrite = 0x40000000;
        private const int ErrorInsufficientBuffer = 122;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorSharingViolation = 32;
        private const int ErrorLockViolation = 33;
        private const uint VolumeNameGuid = 1;
        private const int FileDispositionInfoEx = 21;
        private const int FileRenameInfoEx = 22;
        private const int MaximumAtomicAttempts = 5;
        private const uint ReplaceOrDeleteWithPosixSemantics = 0x3;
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

        internal static void VerifyPublicDirectory(SafeFileHandle directory, SecurityIdentifier additionalTrustedOwner)
        {
            if (!HasSafeAccess(ReadSecurity(directory, true), false, additionalTrustedOwner, out string error))
            {
                throw new UnauthorizedAccessException("The directory handle has unsafe ownership or access: " + error);
            }
        }

        public FileStream OpenFile(string name, FileMode mode, FileAccess access, FileShare share)
        {
            return this.OpenFile(name, mode, access, share, 0);
        }

        private FileStream OpenFile(string name, FileMode mode, FileAccess access, FileShare share, uint additionalAccess)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (mode != FileMode.Open && mode != FileMode.OpenOrCreate && mode != FileMode.CreateNew)
            {
                throw new ArgumentException("Protected files must not be truncated before ACL validation.", nameof(mode));
            }

            string path = this.GetChildPath(name);
            uint desiredAccess = (uint)NativeMethods.FileAccess.READ_CONTROL | additionalAccess;
            if ((access & FileAccess.Read) != 0)
            {
                desiredAccess |= (uint)NativeMethods.FileAccess.GENERIC_READ;
            }

            if ((access & FileAccess.Write) != 0)
            {
                desiredAccess |= (uint)NativeMethods.FileAccess.GENERIC_WRITE;
            }

            uint disposition = (uint)mode;
            SafeFileHandle handle = CreateFileW(
                path, desiredAccess, (uint)share, IntPtr.Zero, disposition,
                (uint)(NativeMethods.FileAttributes.FILE_FLAG_OPEN_REPARSE_POINT | NativeMethods.FileAttributes.FILE_FLAG_WRITE_THROUGH),
                IntPtr.Zero);
            try
            {
                ThrowIfInvalid(handle, path, false);
                if ((File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException($"Protected file '{path}' is a reparse point.");
                }

                FileSystemSecurity security = ReadSecurity(handle, false);
                if (!HasSafeAccess(security, false, this.additionalTrustedOwner, out string error))
                {
                    throw new UnauthorizedAccessException($"Protected file '{path}' is unsafe: {error}");
                }

                return new FileStream(handle, access);
            }
            catch
            {
                handle.Dispose();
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
            new DirectoryInfo(child).Create(CreateSecurity(this.additionalTrustedOwner));
            return OpenOrCreate(child, this.additionalTrustedOwner);
        }

        public void CommitFile(string temporaryName, string destinationName)
        {
            string temporary = this.GetChildPath(temporaryName);
            string destination = this.GetChildPath(destinationName);
            try
            {
                NativeMethods.MoveFile(
                    temporary, destination,
                    NativeMethods.MoveFileFlags.MoveFileReplaceExisting | NativeMethods.MoveFileFlags.MoveFileWriteThrough);
            }
            catch (Win32Exception error)
            {
                throw new IOException($"Could not commit protected state '{destination}'.", error);
            }
        }

        public void CommitFileWithReaders(string temporaryName, string destinationName)
        {
            this.CommitFileWithReaders(temporaryName, destinationName, SetFileInformation);
        }

        internal void CommitFileWithReaders(
            string temporaryName, string destinationName, Func<SafeFileHandle, int, byte[], int> setInformation)
        {
            string destination = this.GetChildPath(destinationName);
            byte[] name = MemoryMarshal.AsBytes(destination.AsSpan()).ToArray();
            // FILE_RENAME_INFO aligns RootDirectory to the native pointer size.
            int lengthOffset = 2 * IntPtr.Size;
            int nameOffset = lengthOffset + sizeof(uint);
            int headerSize = (nameOffset + sizeof(char) + IntPtr.Size - 1) & ~(IntPtr.Size - 1);
            byte[] information = new byte[checked(headerSize + name.Length)];
            BinaryPrimitives.WriteUInt32LittleEndian(information, ReplaceOrDeleteWithPosixSemantics);
            BinaryPrimitives.WriteInt32LittleEndian(information.AsSpan(lengthOffset), name.Length);
            name.CopyTo(information, nameOffset);
            this.SetAtomicInformation(temporaryName, destination, FileRenameInfoEx, information, setInformation);
        }

        public void DeleteFileWithReaders(string name)
        {
            byte[] information = new byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(information, ReplaceOrDeleteWithPosixSemantics);
            this.SetAtomicInformation(name, this.GetChildPath(name), FileDispositionInfoEx, information, SetFileInformation);
        }

        private static int SetFileInformation(SafeFileHandle file, int informationClass, byte[] information)
        {
            return SetFileInformationByHandle(file, informationClass, information, (uint)information.Length)
                ? 0 : Marshal.GetLastPInvokeError();
        }

        private void SetAtomicInformation(
            string sourceName,
            string destination,
            int informationClass,
            byte[] information,
            Func<SafeFileHandle, int, byte[], int> setInformation)
        {
            ArgumentNullException.ThrowIfNull(setInformation);
            if (!string.Equals(new DriveInfo(System.IO.Path.GetPathRoot(this.Path)).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Protected update records require NTFS atomic replacement support. Run the installer directly as an administrator.");
            }

            FileAccess access = informationClass == FileDispositionInfoEx ? FileAccess.Read : FileAccess.ReadWrite;
            for (int attempt = 1; ; ++attempt)
            {
                int error;
                try
                {
                    using (FileStream source = this.OpenFile(
                        sourceName, FileMode.Open, access, FileShare.Read | FileShare.Delete, (uint)NativeMethods.FileAccess.DELETE))
                    {
                        error = setInformation(source.SafeFileHandle, informationClass, information);
                        if (error == 0)
                        {
                            source.Flush(true);
                            return;
                        }
                    }
                }
                catch (ProtectedStateBusyException busy)
                {
                    if (busy.InnerException is not Win32Exception cause)
                    {
                        throw;
                    }

                    error = cause.NativeErrorCode;
                }

                Win32Exception failure = new Win32Exception(error);
                if (error != ErrorSharingViolation && error != ErrorLockViolation)
                {
                    throw new IOException(
                        $"Atomic protected-state operation for '{destination}' failed (Win32 {error}). " +
                        "NTFS and supported POSIX file-information operations are required. No legacy fallback is used.", failure);
                }

                if (attempt == MaximumAtomicAttempts)
                {
                    throw new ProtectedStateBusyException(destination, failure, attempt);
                }

                Thread.Sleep(10 << (attempt - 1));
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
                        new DirectoryInfo(current).Create(CreateSecurity(additionalTrustedOwner));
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
            out string error,
            bool volumeRoot = false)
        {
            ArgumentNullException.ThrowIfNull(security);
            bool privateObject = privateDirectory || security is FileSecurity;
            IdentityReference owner = security.GetOwner(typeof(SecurityIdentifier));
            if (!IsTrusted(owner, additionalTrustedOwner) && (privateObject || !TrustedInstallerSid.Equals(owner)))
            {
                error = $"The owner '{owner}' is not trusted.";
                return false;
            }

            if (privateDirectory && !security.AreAccessRulesProtected)
            {
                error = "The private directory must have a protected DACL.";
                return false;
            }

            const FileSystemRights UnsafeAncestorRights = FileSystemRights.Write | FileSystemRights.Delete |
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
                    (!privateObject && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) ||
                    IsTrusted(rule.IdentityReference, additionalTrustedOwner) ||
                    (!privateDirectory && security is DirectorySecurity && TrustedInstallerSid.Equals(rule.IdentityReference)))
                {
                    continue;
                }

                FileSystemRights forbidden = UnsafeAncestorRights;
                if (volumeRoot)
                {
                    forbidden &= ~(FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories);
                }

                if (privateObject || (rule.FileSystemRights & forbidden) != 0 ||
                    ((uint)rule.FileSystemRights & (GenericAll | GenericWrite)) != 0)
                {
                    error = $"The DACL grants '{rule.IdentityReference}' untrusted access ({rule.FileSystemRights}).";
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

        internal static DirectorySecurity CreateSecurity(SecurityIdentifier additionalTrustedOwner)
        {
            DirectorySecurity security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(additionalTrustedOwner ?? SystemSid);
            foreach (SecurityIdentifier sid in additionalTrustedOwner == null
                ? new[] { SystemSid, AdminSid }
                : new[] { SystemSid, AdminSid, additionalTrustedOwner })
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

        internal static bool IsProtectedAncestor(SafeFileHandle handle, bool volumeRoot)
        {
            return HasSafeAccess(ReadSecurity(handle, true), false, null, out _, volumeRoot);
        }

        internal static string GetCanonicalPath(string path, SecurityIdentifier additionalTrustedOwner)
        {
            ArgumentNullException.ThrowIfNull(path);
            string full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
            string volume = System.IO.Path.GetPathRoot(full);
            if (!System.IO.Path.IsPathFullyQualified(path) ||
                new DriveInfo(volume).DriveType != DriveType.Fixed ||
                (full != volume && !LocalPackageFile.IsLocalPathSyntax(full)))
            {
                throw new IOException("The protected path must name a fixed local drive.");
            }

            using (ProtectedDirectory inspected = new ProtectedDirectory(full, additionalTrustedOwner))
            {
                inspected.PinAndCheck(volume, false);
                string[] components = full.Substring(volume.Length).Split('\\', StringSplitOptions.RemoveEmptyEntries);
                string current = volume;
                int missing = components.Length;
                SafeFileHandle lastExisting = inspected.directories[0];
                for (int i = 0; i < components.Length; ++i)
                {
                    current = System.IO.Path.Combine(current, components[i]);
                    try
                    {
                        inspected.PinAndCheck(current, false);
                        lastExisting = inspected.directories[inspected.directories.Count - 1];
                    }
                    catch (DirectoryNotFoundException)
                    {
                        missing = i;
                        break;
                    }
                }

                string canonical = LocalPackageFile.GetFinalPath(lastExisting, VolumeNameGuid);
                for (int i = missing; i < components.Length; ++i)
                {
                    canonical = System.IO.Path.Combine(canonical, components[i]);
                }

                return canonical.TrimEnd('\\');
            }
        }

        private void PinAndCheck(string path, bool privateDirectory)
        {
            // Only private directories need share reservations. A user can hold
            // an exclusive read handle on public ancestors; their ACLs instead
            // prevent namespace changes. Permit atomic updates to child entries.
            NativeMethods.FileAccess access = NativeMethods.FileAccess.READ_CONTROL | NativeMethods.FileAccess.FILE_READ_ATTRIBUTES;
            if (privateDirectory)
            {
                access |= NativeMethods.FileAccess.FILE_LIST_DIRECTORY;
            }

            SafeFileHandle handle = CreateFileW(
                path, (uint)access,
                (uint)FileShare.ReadWrite, IntPtr.Zero, (uint)FileMode.Open,
                (uint)(NativeMethods.FileAttributes.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FileAttributes.FILE_FLAG_OPEN_REPARSE_POINT),
                IntPtr.Zero);
            this.directories.Add(handle);
            ThrowIfInvalid(handle, path, true);
            FileAttributes attributes = File.GetAttributes(handle);
            if ((attributes & FileAttributes.Directory) == 0)
            {
                throw new IOException($"Protected path '{path}' is not a directory.");
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Protected directory '{path}' is a reparse point.");
            }

            FileSystemSecurity security = ReadSecurity(handle, true);
            bool volumeRoot = string.Equals(System.IO.Path.GetPathRoot(path), path, StringComparison.OrdinalIgnoreCase);
            if (!HasSafeAccess(security, privateDirectory, this.additionalTrustedOwner, out string error, volumeRoot))
            {
                throw new UnauthorizedAccessException($"Protected directory '{path}' is unsafe: {error}");
            }
        }

        private static FileSystemSecurity ReadSecurity(SafeFileHandle handle, bool directory)
        {
            if (!GetKernelObjectSecurity(handle, OwnerAndDaclSecurityInformation, null, 0, out uint required) &&
                Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the protected handle security descriptor.");
            }

            byte[] descriptor = new byte[required];
            if (!GetKernelObjectSecurity(handle, OwnerAndDaclSecurityInformation, descriptor, required, out _))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the protected handle security descriptor.");
            }

            FileSystemSecurity security = directory ? new DirectorySecurity() : new FileSecurity();
            security.SetSecurityDescriptorBinaryForm(descriptor, AccessControlSections.Owner | AccessControlSections.Access);
            return security;
        }

        private static void ThrowIfInvalid(SafeFileHandle handle, string path, bool directory)
        {
            if (!handle.IsInvalid)
            {
                return;
            }

            int error = Marshal.GetLastPInvokeError();
            if (error == ErrorFileNotFound || error == ErrorPathNotFound)
            {
                if (directory || error == ErrorPathNotFound)
                {
                    throw new DirectoryNotFoundException($"Protected directory '{path}' is missing.");
                }

                throw new FileNotFoundException("The protected file is missing.", path);
            }

            Win32Exception cause = new Win32Exception(error);
            if (error == ErrorSharingViolation || error == ErrorLockViolation)
            {
                throw new ProtectedStateBusyException(path, cause);
            }

            throw new IOException($"Could not open protected state '{path}'.", cause);
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte[] information, uint length);

        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetKernelObjectSecurity(
            SafeFileHandle handle, uint information, [Out] byte[] descriptor, uint length, out uint required);
    }

    public sealed class ProtectedStateBusyException : IOException
    {
        internal ProtectedStateBusyException(string path, Exception cause, int attempts = 0)
            : base(attempts == 0
                ? $"Protected state '{path}' is in use. Retry the request after the active operation ends."
                : $"Protected state '{path}' is still in use after {attempts} atomic-replacement attempts. Retry the operation.", cause)
        {
        }
    }
}
