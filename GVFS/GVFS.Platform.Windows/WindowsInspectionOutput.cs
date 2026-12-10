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
                    SafeFileHandle leaf = CreateLeaf(reservation.ParentHandle, path, descriptor);
                    reservation.KeepAndValidate(leaf, path);
                }
                finally
                {
                    LocalFree(descriptor);
                }

                return reservation;
            }
            catch
            {
                reservation.Dispose();
                throw;
            }
        }

        private static SafeFileHandle CreateLeaf(SafeFileHandle parent, string path, IntPtr descriptor)
        {
            string name = Path.GetFileName(path);
            IntPtr nameBuffer = Marshal.StringToHGlobalUni(name);
            IntPtr unicodeBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<NativeUnicodeString>());
            bool addedReference = false;
            try
            {
                NativeUnicodeString unicode = new NativeUnicodeString
                {
                    Length = checked((ushort)(name.Length * sizeof(char))),
                    MaximumLength = checked((ushort)(name.Length * sizeof(char))),
                    Buffer = nameBuffer,
                };
                Marshal.StructureToPtr(unicode, unicodeBuffer, false);
                parent.DangerousAddRef(ref addedReference);
                NativeObjectAttributes attributes = new NativeObjectAttributes
                {
                    Length = Marshal.SizeOf<NativeObjectAttributes>(),
                    RootDirectory = parent.DangerousGetHandle(),
                    Name = unicodeBuffer,
                    Attributes = 0x40,
                    SecurityDescriptor = descriptor,
                };
                // Write sharing permits child-file publication. The private DACL and denied delete sharing protect the leaf.
                int status = NtCreateFile(out SafeFileHandle leaf, 0x100081, ref attributes, out _,
                    IntPtr.Zero, 0x10, 3, 2, 0x200021, IntPtr.Zero, 0);
                if (status < 0)
                {
                    leaf?.Dispose();
                    ThrowNativeError(path, (int)RtlNtStatusToDosError(status));
                }

                return leaf;
            }
            finally
            {
                if (addedReference) { parent.DangerousRelease(); }
                Marshal.FreeHGlobal(unicodeBuffer);
                Marshal.FreeHGlobal(nameBuffer);
            }
        }

        private static string GetFinalName(SafeFileHandle handle)
        {
            StringBuilder name = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
            if (length == 0 || length >= name.Capacity)
            {
                throw new IOException("Could not resolve the evidence directory identity.");
            }

            string resolved = name.ToString();
            return (resolved.StartsWith(@"\\?\", StringComparison.Ordinal) ? resolved.Substring(4) : resolved).TrimEnd('\\');
        }

        private static void ThrowNativeError(string path, int? nativeError = null)
        {
            int error = nativeError ?? Marshal.GetLastWin32Error();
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
                if (excludedWorkingTree != null)
                {
                    using (SafeFileHandle handle = CreateFileW(@"\\?\" + excludedWorkingTree, 0x80, 7, IntPtr.Zero, 3, 0x02300000, IntPtr.Zero))
                    {
                        if (handle.IsInvalid) { throw new IOException("Could not resolve the working-tree identity."); }
                        this.excludedWorkingTree = GetFinalName(handle);
                    }
                }
            }

            public SafeFileHandle ParentHandle => this.handles.Count == 0
                ? throw new ArgumentException("The output must name a child directory.")
                : this.handles[this.handles.Count - 1];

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

                this.KeepAndValidate(handle, directory);
            }

            public void KeepAndValidate(SafeFileHandle handle, string directory)
            {
                this.handles.Add(handle);
                if (this.excludedWorkingTree != null)
                {
                    string resolved = GetFinalName(handle);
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
        private struct NativeUnicodeString
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeObjectAttributes
        {
            public int Length;
            public IntPtr RootDirectory;
            public IntPtr Name;
            public uint Attributes;
            public IntPtr SecurityDescriptor;
            public IntPtr SecurityQualityOfService;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeIoStatus
        {
            public IntPtr Status;
            public IntPtr Information;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
        [DllImport("ntdll.dll")]
        private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref NativeObjectAttributes attributes,
            out NativeIoStatus status, IntPtr allocationSize, uint fileAttributes, uint share, uint disposition,
            uint options, IntPtr extendedAttributes, uint extendedAttributesLength);
        [DllImport("ntdll.dll")]
        private static extern uint RtlNtStatusToDosError(int status);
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
