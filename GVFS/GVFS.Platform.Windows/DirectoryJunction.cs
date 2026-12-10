using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace GVFS.Platform.Windows
{
    /// <summary>
    /// Creates and retargets NTFS directory junctions (mount points).
    ///
    /// A junction is retargeted <em>in place</em>: the existing directory entry is
    /// opened and its reparse data is rewritten with a single
    /// FSCTL_SET_REPARSE_POINT. The directory entry is never removed, so the
    /// junction path is readable by other processes for the whole operation.
    /// The common "mklink /J, rmdir, ren" sequence is not equivalent — it leaves
    /// the junction absent for tens of milliseconds, and any reader that resolves
    /// the path during that window fails.
    ///
    /// The reparse point is also never deleted before it is set, because
    /// FSCTL_DELETE_REPARSE_POINT reintroduces the same gap.
    ///
    /// No privilege is required. The operation is controlled by the DACL on the
    /// junction directory. .NET exposes no managed API for it, so the calls below
    /// are direct P/Invokes. They use blittable arguments only, so they work
    /// under native AOT.
    /// </summary>
    public static class DirectoryJunction
    {
        private const uint GenericWrite = 0x40000000;
        private const uint GenericRead = 0x80000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint FileShareDelete = 0x00000004;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOpenReparsePoint = 0x00200000;

        private const uint FsctlSetReparsePoint = 0x000900A4;
        private const uint FsctlGetReparsePoint = 0x000900A8;

        private const uint IoReparseTagMountPoint = 0xA0000003;

        private const int MaximumReparseDataBufferSize = 16 * 1024;

        private const int ErrorAlreadyExists = 183;

        // ULONG ReparseTag, USHORT ReparseDataLength, USHORT Reserved,
        // USHORT SubstituteNameOffset, USHORT SubstituteNameLength,
        // USHORT PrintNameOffset, USHORT PrintNameLength.
        private const int MountPointHeaderSize = 16;

        /// <summary>
        /// Creates the junction at <paramref name="junctionPath"/>, or retargets it
        /// in place when it already exists.
        /// </summary>
        /// <param name="junctionPath">Full path of the junction directory.</param>
        /// <param name="targetPath">Full path of the directory to point at.</param>
        /// <param name="errorMessage">Failure description, or <c>null</c> on success.</param>
        public static bool TryCreateOrUpdate(string junctionPath, string targetPath, out string errorMessage)
        {
            errorMessage = null;

            if (!Path.IsPathFullyQualified(junctionPath))
            {
                errorMessage = $"Junction path must be fully qualified: '{junctionPath}'";
                return false;
            }

            if (!Path.IsPathFullyQualified(targetPath))
            {
                errorMessage = $"Junction target must be fully qualified: '{targetPath}'";
                return false;
            }

            bool exists;
            try
            {
                exists = Directory.Exists(junctionPath);
                if (exists && !IsJunction(junctionPath))
                {
                    errorMessage = $"'{junctionPath}' exists and is a real directory, not a junction";
                    return false;
                }
            }
            catch (Exception e)
            {
                errorMessage = $"Could not inspect '{junctionPath}': {e.Message}";
                return false;
            }

            if (!exists)
            {
                if (!CreateDirectoryW(junctionPath, IntPtr.Zero))
                {
                    int createError = Marshal.GetLastPInvokeError();

                    // Another installer can create the directory between the check
                    // above and this call. That is the state we wanted only if it
                    // is still something this method may retarget.
                    if (createError != ErrorAlreadyExists)
                    {
                        errorMessage = FormatError($"Could not create directory '{junctionPath}'", createError);
                        return false;
                    }

                    bool hasContent;
                    try
                    {
                        hasContent = !IsJunction(junctionPath) && Directory.EnumerateFileSystemEntries(junctionPath).Any();
                    }
                    catch (Exception e)
                    {
                        errorMessage = $"Could not inspect '{junctionPath}': {e.Message}";
                        return false;
                    }

                    if (hasContent)
                    {
                        errorMessage = $"'{junctionPath}' was created concurrently as a real directory with content";
                        return false;
                    }
                }
            }

            using (SafeFileHandle handle = OpenReparsePoint(junctionPath, GenericWrite))
            {
                if (handle.IsInvalid)
                {
                    errorMessage = FormatError($"Could not open '{junctionPath}'", Marshal.GetLastPInvokeError());
                    return false;
                }

                int error = SetMountPoint(handle, targetPath);
                if (error != 0)
                {
                    errorMessage = FormatError($"Could not point '{junctionPath}' at '{targetPath}'", error);
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Reads the target of an existing junction. The target is the path stored in
        /// the reparse point; it is not guaranteed to exist.
        /// </summary>
        public static bool TryGetTarget(string junctionPath, out string target, out string errorMessage)
        {
            return TryGetTarget(junctionPath, null, out target, out errorMessage);
        }

        internal static bool TryGetTarget(
            string junctionPath, Action<SafeFileHandle> verifyHandle, out string target, out string errorMessage)
        {
            target = null;
            errorMessage = null;

            using (SafeFileHandle handle = OpenReparsePoint(junctionPath, GenericRead))
            {
                if (handle.IsInvalid)
                {
                    errorMessage = FormatError($"Could not open '{junctionPath}'", Marshal.GetLastPInvokeError());
                    return false;
                }

                verifyHandle?.Invoke(handle);
                IntPtr buffer = Marshal.AllocHGlobal(MaximumReparseDataBufferSize);
                try
                {
                    if (!DeviceIoControl(
                        handle,
                        FsctlGetReparsePoint,
                        IntPtr.Zero,
                        0,
                        buffer,
                        MaximumReparseDataBufferSize,
                        out uint bytesReturned,
                        IntPtr.Zero))
                    {
                        errorMessage = FormatError($"Could not read the reparse point at '{junctionPath}'", Marshal.GetLastPInvokeError());
                        return false;
                    }

                    if (bytesReturned < MountPointHeaderSize)
                    {
                        errorMessage = $"Reparse data at '{junctionPath}' is too short ({bytesReturned} bytes)";
                        return false;
                    }

                    uint tag = unchecked((uint)Marshal.ReadInt32(buffer, 0));
                    if (tag != IoReparseTagMountPoint)
                    {
                        errorMessage = $"'{junctionPath}' is not a junction (reparse tag 0x{tag:X8})";
                        return false;
                    }

                    ushort substituteNameOffset = unchecked((ushort)Marshal.ReadInt16(buffer, 8));
                    ushort substituteNameLength = unchecked((ushort)Marshal.ReadInt16(buffer, 10));

                    // The offsets come from the file system. Reject any that point
                    // outside the bytes it returned rather than reading past them.
                    if (substituteNameLength % 2 != 0 ||
                        MountPointHeaderSize + substituteNameOffset + substituteNameLength > bytesReturned)
                    {
                        errorMessage = $"Reparse data at '{junctionPath}' is malformed";
                        return false;
                    }

                    string substituteName = Marshal.PtrToStringUni(
                        buffer + MountPointHeaderSize + substituteNameOffset,
                        substituteNameLength / 2);

                    // The substitute name is an NT object path, e.g. \??\C:\Dir.
                    target = substituteName.StartsWith(@"\??\", StringComparison.Ordinal)
                        ? substituteName.Substring(4)
                        : substituteName;
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        /// <summary>
        /// Returns <c>true</c> if the path is an existing directory that carries a
        /// reparse point. A junction whose target is missing still returns
        /// <c>true</c> here, and also returns <c>true</c> from
        /// <see cref="Directory.Exists(string)"/>, so neither call proves that the
        /// junction resolves.
        /// </summary>
        public static bool IsJunction(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return attributes.HasFlag(FileAttributes.Directory)
                    && attributes.HasFlag(FileAttributes.ReparsePoint);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static SafeFileHandle OpenReparsePoint(string directory, uint access)
        {
            return CreateFileW(
                directory,
                access,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
        }

        /// <summary>
        /// Writes mount-point reparse data onto an open directory handle.
        /// Returns 0 on success, otherwise a Win32 error code.
        /// </summary>
        private static int SetMountPoint(SafeFileHandle handle, string targetFullPath)
        {
            string substituteName = @"\??\" + targetFullPath.TrimEnd('\\');
            string printName = targetFullPath.TrimEnd('\\');

            int substituteBytes = substituteName.Length * 2;
            int printBytes = printName.Length * 2;

            // PathBuffer holds the substitute name, a null, the print name, and a null.
            int pathBufferBytes = substituteBytes + 2 + printBytes + 2;
            int totalBytes = MountPointHeaderSize + pathBufferBytes;

            IntPtr buffer = Marshal.AllocHGlobal(totalBytes);
            try
            {
                Marshal.WriteInt32(buffer, 0, unchecked((int)IoReparseTagMountPoint));

                // ReparseDataLength counts the mount-point fields and the path buffer.
                Marshal.WriteInt16(buffer, 4, unchecked((short)(8 + pathBufferBytes)));
                Marshal.WriteInt16(buffer, 6, 0);
                Marshal.WriteInt16(buffer, 8, 0);
                Marshal.WriteInt16(buffer, 10, unchecked((short)substituteBytes));
                Marshal.WriteInt16(buffer, 12, unchecked((short)(substituteBytes + 2)));
                Marshal.WriteInt16(buffer, 14, unchecked((short)printBytes));

                WriteNullTerminatedString(buffer, MountPointHeaderSize, substituteName);
                WriteNullTerminatedString(buffer, MountPointHeaderSize + substituteBytes + 2, printName);

                if (!DeviceIoControl(
                    handle,
                    FsctlSetReparsePoint,
                    buffer,
                    (uint)totalBytes,
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero))
                {
                    return Marshal.GetLastPInvokeError();
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return 0;
        }

        private static void WriteNullTerminatedString(IntPtr buffer, int offset, string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                Marshal.WriteInt16(buffer, offset + (i * 2), unchecked((short)value[i]));
            }

            Marshal.WriteInt16(buffer, offset + (value.Length * 2), 0);
        }

        private static string FormatError(string context, int win32Error)
        {
            return $"{context}: {new System.ComponentModel.Win32Exception(win32Error).Message} ({win32Error})";
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle device,
            uint ioControlCode,
            IntPtr inBuffer,
            uint inBufferSize,
            IntPtr outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr overlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryW(string pathName, IntPtr securityAttributes);
    }
}
