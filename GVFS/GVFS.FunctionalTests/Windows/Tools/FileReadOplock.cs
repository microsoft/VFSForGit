using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace GVFS.FunctionalTests.Tools
{
    internal sealed class FileReadOplock : IDisposable
    {
        private const uint RequestLevelOneOplock = 0x00090000;
        private const uint GenericRead = 0x80000000;
        private const uint OverlappedIo = 0x40000000;
        private const int IoPending = 997;

        private readonly SafeFileHandle file;
        private readonly ManualResetEvent breakRequested = new ManualResetEvent(false);
        private IntPtr overlapped;

        public FileReadOplock(string path)
        {
            // A native handle avoids .NET's completion-port binding for manually allocated OVERLAPPED storage.
            this.file = NativeMethods.CreateFile(
                path, GenericRead, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, OverlappedIo, IntPtr.Zero);
            if (this.file.IsInvalid)
            {
                int openError = Marshal.GetLastWin32Error();
                this.file.Dispose();
                this.breakRequested.Dispose();
                throw new Win32Exception(openError, "Failed to open the blob read barrier.");
            }

            this.overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
            Marshal.StructureToPtr(
                new NativeOverlapped { EventHandle = this.breakRequested.SafeWaitHandle.DangerousGetHandle() },
                this.overlapped,
                fDeleteOld: false);

            if (DeviceIoControl(
                this.file, RequestLevelOneOplock, IntPtr.Zero, 0, IntPtr.Zero, 0, out uint _, this.overlapped))
            {
                this.Dispose();
                throw new IOException("The oplock request completed without a pending lock.");
            }

            int error = Marshal.GetLastWin32Error();
            if (error != IoPending)
            {
                this.file.Dispose();
                Marshal.FreeHGlobal(this.overlapped);
                this.overlapped = IntPtr.Zero;
                this.breakRequested.Dispose();
                throw new Win32Exception(error, "Failed to acquire the blob read barrier.");
            }
        }

        public bool WaitForBlockedReader(int millisecondsTimeout)
        {
            return this.breakRequested.WaitOne(millisecondsTimeout);
        }

        public void Dispose()
        {
            if (this.overlapped == IntPtr.Zero)
            {
                return;
            }

            // Closing the handle acknowledges the break and releases the pending reader.
            this.file.Dispose();
            this.breakRequested.WaitOne();
            Marshal.FreeHGlobal(this.overlapped);
            this.overlapped = IntPtr.Zero;
            this.breakRequested.Dispose();
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle device,
            uint controlCode,
            IntPtr input,
            uint inputSize,
            IntPtr output,
            uint outputSize,
            out uint bytesReturned,
            IntPtr overlapped);
    }
}
