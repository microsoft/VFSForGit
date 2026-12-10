using GVFS.Common;
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace GVFS.Platform.Windows
{
    public static class LocalPackageFile
    {
        private const uint FileTypeDisk = 1;

        public static bool IsLocalPathSyntax(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 4 ||
                !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                path.IndexOfAny(new[] { '/', '\0', '"', '<', '>', '|', '*', '?' }) >= 0 ||
                path.IndexOf(':', 2) >= 0)
            {
                return false;
            }

            foreach (char character in path)
            {
                if (character < ' ')
                {
                    return false;
                }
            }

            foreach (string component in path.Substring(3).Split('\\'))
            {
                if (component.Length == 0 || component.EndsWith(' ') || component.EndsWith('.'))
                {
                    return false;
                }

                string name = component.Split('.')[0].TrimEnd(' ');
                if (name.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
                    (name.Length == 4 &&
                     (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                     ((name[3] >= '0' && name[3] <= '9') || name[3] == '\u00b9' || name[3] == '\u00b2' || name[3] == '\u00b3')))
                {
                    return false;
                }
            }

            return true;
        }

        public static FileStream OpenRead(string path)
        {
            return OpenRead(path, ProtectedDirectory.IsProtectedAncestor, null);
        }

        internal static FileStream OpenRead(
            string path,
            Func<SafeFileHandle, bool, bool> isProtectedAncestor,
            Action<string> afterDirectoryPin)
        {
            ArgumentNullException.ThrowIfNull(isProtectedAncestor);
            if (!IsLocalPathSyntax(path) || new DriveInfo(path.Substring(0, 3)).DriveType != DriveType.Fixed)
            {
                throw new IOException("The package path must name a file on a fixed local drive.");
            }

            List<SafeFileHandle> parents = new List<SafeFileHandle>();
            try
            {
                string current = path.Substring(0, 3);
                string[] components = path.Substring(3).Split('\\');
                bool mutableAncestor = false;
                for (int i = 0; i < components.Length; ++i)
                {
                    SafeFileHandle parent = CreateFileW(
                        current,
                        (uint)(NativeMethods.FileAccess.READ_CONTROL | NativeMethods.FileAccess.FILE_READ_ATTRIBUTES),
                        (uint)FileShare.ReadWrite, IntPtr.Zero, (uint)FileMode.Open,
                        (uint)(NativeMethods.FileAttributes.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FileAttributes.FILE_FLAG_OPEN_REPARSE_POINT),
                        IntPtr.Zero);
                    parents.Add(parent);
                    RejectInvalidOrReparse(parent, current);
                    mutableAncestor = mutableAncestor || !isProtectedAncestor(parent, i == 0);
                    if (mutableAncestor)
                    {
                        SafeFileHandle pin = CreateFileW(
                            current,
                            (uint)(NativeMethods.FileAccess.FILE_TRAVERSE | NativeMethods.FileAccess.FILE_READ_ATTRIBUTES),
                            (uint)FileShare.Read, IntPtr.Zero, (uint)FileMode.Open,
                            (uint)(NativeMethods.FileAttributes.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FileAttributes.FILE_FLAG_OPEN_REPARSE_POINT),
                            IntPtr.Zero);
                        parents.Add(pin);
                        RejectInvalidOrReparse(pin, current);
                    }

                    afterDirectoryPin?.Invoke(current);
                    current = Path.Combine(current, components[i]);
                }

                SafeFileHandle file = CreateFileW(
                    path, (uint)NativeMethods.FileAccess.GENERIC_READ, (uint)FileShare.Read,
                    IntPtr.Zero, (uint)FileMode.Open,
                    (uint)(NativeMethods.FileAttributes.FILE_FLAG_OPEN_REPARSE_POINT | NativeMethods.FileAttributes.FILE_FLAG_SEQUENTIAL_SCAN),
                    IntPtr.Zero);
                try
                {
                    RejectInvalidOrReparse(file, path);
                    FileStream stream = new FileStream(file, FileAccess.Read);
                    try
                    {
                        ValidateReadHandle(stream);
                        return stream;
                    }
                    catch
                    {
                        stream.Dispose();
                        throw;
                    }
                }
                catch
                {
                    file.Dispose();
                    throw;
                }
            }
            finally
            {
                for (int i = parents.Count - 1; i >= 0; --i)
                {
                    parents[i].Dispose();
                }
            }
        }

        public static void ValidateReadHandle(FileStream source)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!source.CanRead || GetFileType(source.SafeFileHandle) != FileTypeDisk ||
                (File.GetAttributes(source.SafeFileHandle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new IOException("The package source must be a readable regular file.");
            }

            string finalPath = GetFinalPath(source.SafeFileHandle);
            if (!IsLocalFinalPath(finalPath) || new DriveInfo(finalPath.Substring(4, 3)).DriveType != DriveType.Fixed)
            {
                throw new IOException("The package handle does not resolve to a file on a fixed local drive.");
            }
        }

        internal static bool IsLocalFinalPath(string path)
        {
            return path != null && path.StartsWith(@"\\?\", StringComparison.Ordinal) && IsLocalPathSyntax(path.Substring(4));
        }

        private static void RejectInvalidOrReparse(SafeFileHandle handle, string path)
        {
            if (handle.IsInvalid)
            {
                throw new IOException($"Could not open package source '{path}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            if ((File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Package source '{path}' is a reparse point.");
            }
        }

        internal static string GetFinalPath(SafeFileHandle file, uint volumeName = 0)
        {
            StringBuilder buffer = new StringBuilder(32768);
            uint result = GetFinalPathNameByHandleW(file, buffer, (uint)buffer.Capacity, volumeName);
            if (result == 0 || result >= buffer.Capacity)
            {
                throw new IOException("Could not resolve the local file handle.", new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            return buffer.ToString();
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint pathLength, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFileType(SafeFileHandle file);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    }
}
