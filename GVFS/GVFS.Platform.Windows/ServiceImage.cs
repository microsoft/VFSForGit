using GVFS.Common;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace GVFS.Platform.Windows
{
    internal static class ServiceImage
    {
        private const uint MaximumConfigurationBytes = 65536;

        public static void VerifyRunning(string expectedImage, int expectedProcessId)
        {
            using (ServiceController service = new ServiceController(GVFSConstants.Service.ServiceName))
            using (SafeHandle handle = service.ServiceHandle)
            {
                if (!QueryServiceStatusEx(handle, 0, out ServiceStatus status, Marshal.SizeOf<ServiceStatus>(), out _))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the running service identity.");
                }

                QueryServiceConfigW(handle, IntPtr.Zero, 0, out uint size);
                if (size == 0 || size > MaximumConfigurationBytes)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not size the service configuration.");
                }

                IntPtr buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (!QueryServiceConfigW(handle, buffer, size, out _))
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the service configuration.");
                    }

                    ServiceConfiguration config = Marshal.PtrToStructure<ServiceConfiguration>(buffer);
                    string image = Marshal.PtrToStringUni(config.BinaryPath);
                    VerifySnapshot(image, status.State, status.ProcessId, expectedImage, expectedProcessId);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        internal static void VerifySnapshot(string image, uint state, int processId, string expectedImage, int expectedProcessId)
        {
            if (state == (uint)ServiceControllerStatus.StartPending || state == (uint)ServiceControllerStatus.StopPending)
            {
                throw new ProtectedStateBusyException(GVFSConstants.Service.ServiceName, new InvalidOperationException("The SCM service transition is pending."));
            }

            if (state != (uint)ServiceControllerStatus.Running || processId != expectedProcessId)
            {
                throw new InvalidOperationException("The intended service process is not the running SCM service.");
            }

            if (!string.Equals(image, "\"" + expectedImage + "\"", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The SCM service image does not name the intended protected version.");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatus
        {
            public uint Type;
            public uint State;
            public uint ControlsAccepted;
            public uint Win32ExitCode;
            public uint ServiceSpecificExitCode;
            public uint CheckPoint;
            public uint WaitHint;
            public int ProcessId;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceConfiguration
        {
            public uint Type;
            public uint StartType;
            public uint ErrorControl;
            public IntPtr BinaryPath;
            public IntPtr LoadOrderGroup;
            public uint TagId;
            public IntPtr Dependencies;
            public IntPtr StartName;
            public IntPtr DisplayName;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(SafeHandle service, int level, out ServiceStatus status, int size, out int needed);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryServiceConfigW(SafeHandle service, IntPtr config, uint size, out uint needed);
    }
}
