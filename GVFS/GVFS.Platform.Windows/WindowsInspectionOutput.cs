using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Security.Principal;

namespace GVFS.Platform.Windows
{
    public static class WindowsInspectionOutput
    {
        public static IDisposable CreateNewDirectory(string path, string excludedWorkingTree = null)
        {
            Reservation reservation = new Reservation(excludedWorkingTree);
            try
            {
                Stack<string> parents = new Stack<string>();
                string parent = Path.GetDirectoryName(path);
                while (parent != null)
                {
                    parents.Push(parent);
                    parent = Path.GetDirectoryName(parent);
                }

                while (parents.Count != 0)
                {
                    string directory = parents.Pop();
                    if (directory != Path.GetPathRoot(directory) &&
                        !CreateDirectoryW(@"\\?\" + directory, IntPtr.Zero) && Marshal.GetLastWin32Error() != 183)
                    {
                        ThrowNativeError(directory);
                    }

                    reservation.Pin(directory);
                }

                IntPtr descriptor;
                string owner;
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) { owner = identity.User.Value; }
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    "O:" + owner + "D:P(A;OICI;FA;;;" + owner + ")(A;OICI;FA;;;SY)", 1, out descriptor, out _))
                {
                    ThrowNativeError(path);
                }

                try
                {
                    SecurityAttributes security = new SecurityAttributes
                    {
                        Length = Marshal.SizeOf<SecurityAttributes>(),
                        Descriptor = descriptor,
                    };
                    if (!CreateDirectoryWithSecurityW(@"\\?\" + path, ref security))
                    {
                        ThrowNativeError(path);
                    }
                }
                finally
                {
                    LocalFree(descriptor);
                }

                reservation.Pin(path);
                return reservation;
            }
            catch
            {
                reservation.Dispose();
                throw;
            }
        }

        private static void ThrowNativeError(string path)
        {
            int error = Marshal.GetLastWin32Error();
            throw new IOException(
                "Could not reserve the evidence directory '" + path + "': " + new Win32Exception(error).Message,
                unchecked((int)(0x80070000u | (uint)error)));
        }

        private sealed class Reservation : IDisposable
        {
            private readonly List<SafeFileHandle> handles = new List<SafeFileHandle>();
            private readonly string excludedWorkingTree;

            public Reservation(string excludedWorkingTree)
            {
                this.excludedWorkingTree = excludedWorkingTree?.TrimEnd('\\');
            }

            public void Pin(string directory)
            {
                // FILE_LIST_DIRECTORY makes the handle participate in write and delete sharing checks.
                SafeFileHandle handle = CreateFileW(@"\\?\" + directory, 0x81, 1, IntPtr.Zero, 3, 0x02300000, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new IOException("Could not protect the evidence directory: " + directory, new Win32Exception(error));
                }

                this.handles.Add(handle);
                if (this.excludedWorkingTree != null)
                {
                    StringBuilder finalName = new StringBuilder(32768);
                    uint length = GetFinalPathNameByHandleW(handle, finalName, (uint)finalName.Capacity, 0);
                    if (length == 0 || length >= finalName.Capacity)
                    {
                        throw new IOException("Could not resolve the evidence directory identity: " + directory);
                    }

                    string resolved = finalName.ToString();
                    if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) { resolved = resolved.Substring(4); }
                    if (resolved.Equals(this.excludedWorkingTree, StringComparison.OrdinalIgnoreCase) ||
                        resolved.StartsWith(this.excludedWorkingTree + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException("The output directory must be outside the working tree.");
                    }
                }

                byte[] buffer = new byte[16384];
                if (DeviceIoControl(handle, 0x900A8, IntPtr.Zero, 0, buffer, buffer.Length, out _, IntPtr.Zero))
                {
                    throw new IOException("The evidence directory has a reparse ancestor: " + directory);
                }

                int queryError = Marshal.GetLastWin32Error();
                if (queryError != 4390)
                {
                    throw new IOException("Could not inspect the evidence directory: " + directory, new Win32Exception(queryError));
                }
            }

            public void Dispose()
            {
                for (int i = this.handles.Count - 1; i >= 0; --i) { this.handles[i].Dispose(); }
                this.handles.Clear();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int Length;
            public IntPtr Descriptor;
            [MarshalAs(UnmanagedType.Bool)]
            public bool InheritHandle;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryWithSecurityW(string path, ref SecurityAttributes securityAttributes);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out IntPtr descriptor, out uint size);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr pointer);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder name, uint size, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
    }
}
