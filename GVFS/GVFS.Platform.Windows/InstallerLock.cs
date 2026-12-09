using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace GVFS.Platform.Windows
{
    internal sealed class InstallerLock : IDisposable
    {
        private const string NamespaceName = "GVFS.Installer";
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
            try
            {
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

                result.objectNamespace = CreatePrivateNamespaceW(IntPtr.Zero, result.boundary, NamespaceName);
                if (result.objectNamespace == IntPtr.Zero)
                {
                    result.objectNamespace = OpenPrivateNamespaceW(result.boundary, NamespaceName);
                }

                if (result.objectNamespace == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not open the installer namespace.");
                }

                result.mutex = CreateMutexW(IntPtr.Zero, false, NamespaceName + "\\Mutex");
                if (result.mutex.IsInvalid)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not open the installer mutex.");
                }

                uint wait = WaitForSingleObject(result.mutex, 0);
                result.held = wait == 0 || wait == 0x80;
                if (!result.held)
                {
                    if (wait == 0x102)
                    {
                        throw new ProtectedStateBusyException(NamespaceName + "\\Mutex", new Win32Exception(170));
                    }

                    throw new Win32Exception(
                        Marshal.GetLastPInvokeError(),
                        "Another installer holds the installer mutex. Retry after it completes.");
                }

                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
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
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreatePrivateNamespaceW(IntPtr attributes, IntPtr boundary, string alias);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenPrivateNamespaceW(IntPtr boundary, string alias);
        [DllImport("kernel32.dll")]
        private static extern bool ClosePrivateNamespace(IntPtr objectNamespace, uint flags);
        [DllImport("kernel32.dll")]
        private static extern void DeleteBoundaryDescriptor(IntPtr boundary);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeWaitHandle CreateMutexW(IntPtr attributes, bool initialOwner, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint timeout);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReleaseMutex(SafeWaitHandle handle);
    }
}
