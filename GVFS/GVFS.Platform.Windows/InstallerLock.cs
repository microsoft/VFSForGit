using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GVFS.Platform.Windows
{
    internal sealed class InstallerLock : IDisposable
    {
        private const string NamespaceName = "GVFS.Installer";
        private const uint WaitObject = 0;
        private const uint WaitAbandoned = 0x80;
        private const uint WaitTimeout = 0x102;
        private const int ErrorAccessDenied = 5;
        private IntPtr boundary;
        private IntPtr objectNamespace;
        private SafeWaitHandle mutex;
        private bool held;

        private InstallerLock()
        {
        }

        public static InstallerLock Acquire()
        {
            InstallerLock result = new InstallerLock();
            RawSecurityDescriptor security = new RawSecurityDescriptor("D:P(A;;GA;;;SY)(A;;GA;;;BA)");
            byte[] descriptor = new byte[security.BinaryLength];
            security.GetBinaryForm(descriptor, 0);
            GCHandle pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
            try
            {
                SecurityAttributes attributes = new SecurityAttributes
                {
                    Length = Marshal.SizeOf<SecurityAttributes>(),
                    Descriptor = pinned.AddrOfPinnedObject()
                };
                result.boundary = CreateBoundaryDescriptorW(NamespaceName, 0);
                if (result.boundary == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create the installer boundary.");
                }

                SecurityIdentifier administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                byte[] sid = new byte[administrators.BinaryLength];
                administrators.GetBinaryForm(sid, 0);
                if (!AddSIDToBoundaryDescriptor(ref result.boundary, sid))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not secure the installer boundary.");
                }

                result.objectNamespace = CreatePrivateNamespaceW(ref attributes, result.boundary, NamespaceName);
                if (result.objectNamespace == IntPtr.Zero)
                {
                    result.objectNamespace = OpenPrivateNamespaceW(result.boundary, NamespaceName);
                }

                if (result.objectNamespace == IntPtr.Zero)
                {
                    ThrowOpenError("Could not open the installer namespace.");
                }

                result.mutex = CreateMutexW(ref attributes, false, NamespaceName + "\\Mutex");
                if (result.mutex.IsInvalid)
                {
                    ThrowOpenError("Could not open the installer mutex.");
                }

                uint wait = WaitForSingleObject(result.mutex, 0);
                result.held = wait == WaitObject || wait == WaitAbandoned;
                if (!result.held)
                {
                    if (wait == WaitTimeout)
                    {
                        throw new ProtectedStateBusyException(NamespaceName + "\\Mutex", new InvalidOperationException("Another installer holds the mutex."));
                    }

                    throw new Win32Exception(
                        Marshal.GetLastPInvokeError(),
                        "Could not wait for the installer mutex.");
                }

                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
            finally
            {
                pinned.Free();
            }
        }

        private static void ThrowOpenError(string message)
        {
            Win32Exception error = new Win32Exception(Marshal.GetLastPInvokeError(), message);
            if (error.NativeErrorCode == ErrorAccessDenied)
            {
                throw new ProtectedStateBusyException(NamespaceName, error);
            }

            throw error;
        }

        public void Dispose()
        {
            if (this.held)
            {
                ReleaseMutex(this.mutex);
                this.held = false;
            }

            this.mutex?.Dispose();
            if (this.objectNamespace != IntPtr.Zero)
            {
                ClosePrivateNamespace(this.objectNamespace, 0);
                this.objectNamespace = IntPtr.Zero;
            }

            if (this.boundary != IntPtr.Zero)
            {
                DeleteBoundaryDescriptor(this.boundary);
                this.boundary = IntPtr.Zero;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateBoundaryDescriptorW(string name, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AddSIDToBoundaryDescriptor(ref IntPtr boundary, byte[] sid);
        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int Length;
            public IntPtr Descriptor;
            public int InheritHandle;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreatePrivateNamespaceW(ref SecurityAttributes attributes, IntPtr boundary, string alias);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenPrivateNamespaceW(IntPtr boundary, string alias);
        [DllImport("kernel32.dll")]
        private static extern bool ClosePrivateNamespace(IntPtr objectNamespace, uint flags);
        [DllImport("kernel32.dll")]
        private static extern void DeleteBoundaryDescriptor(IntPtr boundary);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeWaitHandle CreateMutexW(ref SecurityAttributes attributes, bool initialOwner, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint timeout);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReleaseMutex(SafeWaitHandle handle);
    }
}
