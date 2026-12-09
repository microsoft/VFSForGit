using GVFS.Common;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace GVFS.Platform.Windows
{
    internal static class ServiceImage
    {
        public static void VerifyRunning(string expectedImage, int expectedProcessId)
        {
            using (ServiceController service = new ServiceController(GVFSConstants.Service.ServiceName))
            {
                IntPtr handle = service.ServiceHandle.DangerousGetHandle();
                if (!QueryServiceStatusEx(handle, 0, out ServiceStatus status, Marshal.SizeOf<ServiceStatus>(), out _))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the running service identity.");
                }

                if (status.State != 4 || status.ProcessId != expectedProcessId)
                {
                    throw new InvalidOperationException("The intended service process is not the running SCM service.");
                }

                QueryServiceConfigW(handle, IntPtr.Zero, 0, out uint size);
                if (size == 0 || size > 65536)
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
                    if (!string.Equals(image, "\"" + expectedImage + "\"", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The SCM service image does not name the intended protected version.");
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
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
        private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatus status, int size, out int needed);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryServiceConfigW(IntPtr service, IntPtr config, uint size, out uint needed);
    }
}
