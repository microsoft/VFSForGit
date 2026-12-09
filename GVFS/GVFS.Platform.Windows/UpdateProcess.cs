using GVFS.Common;
using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace GVFS.Platform.Windows
{
    internal static class UpdateProcess
    {
        internal const uint BreakawayFromJob = 0x01000000;
        private const uint NoWindow = 0x08000000;

        public static (int ProcessId, DateTimeOffset Birth) LaunchHelper(string image, string workingDirectory, Guid attemptId)
        {
            StartupInfo startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            StringBuilder command = new StringBuilder(
                CommandLineEscaping.EscapeArgument(image) + " --run-update " + attemptId.ToString("N"));
            if (!CreateProcessW(
                image, command, IntPtr.Zero, IntPtr.Zero, false, BreakawayFromJob | NoWindow,
                IntPtr.Zero, workingDirectory, ref startup, out ProcessInformation process))
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    "Could not start the independent update helper with CREATE_BREAKAWAY_FROM_JOB. The installer did not start.");
            }

            using (SafeProcessHandle processHandle = new SafeProcessHandle(process.Process, true))
            using (SafeWaitHandle threadHandle = new SafeWaitHandle(process.Thread, true))
            {
                if (!GetProcessTimes(processHandle, out long birth, out _, out _, out _))
                {
                    throw new UpdateProcessStartedException("The update helper started, but its process identity could not be read.",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
                }

                return (checked((int)process.ProcessId), new DateTimeOffset(DateTime.FromFileTimeUtc(birth)));
            }
        }

        public static bool IsSameProcessAlive(int processId, DateTimeOffset birth)
        {
            using (SafeProcessHandle process = OpenProcess(0x00101000, false, processId))
            {
                if (process.IsInvalid)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error == 87)
                    {
                        return false;
                    }

                    throw new Win32Exception(error, "Could not inspect the update helper process.");
                }

                if (!GetProcessTimes(process, out long actualBirth, out _, out _, out _))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the update helper birth time.");
                }

                if (new DateTimeOffset(DateTime.FromFileTimeUtc(actualBirth)) != birth)
                {
                    return false;
                }

                uint wait = WaitForSingleObject(process, 0);
                if (wait != 0 && wait != 0x102)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not inspect update helper liveness.");
                }

                return wait == 0x102;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int Size;
            public string Reserved;
            public string Desktop;
            public string Title;
            public uint X;
            public uint Y;
            public uint XSize;
            public uint YSize;
            public uint XCountChars;
            public uint YCountChars;
            public uint FillAttribute;
            public uint Flags;
            public ushort ShowWindow;
            public ushort ReservedSize;
            public IntPtr ReservedBytes;
            public IntPtr StandardInput;
            public IntPtr StandardOutput;
            public IntPtr StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread;
            public uint ProcessId;
            public uint ThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(
            string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
            bool inheritHandles, uint flags, IntPtr environment, string directory,
            ref StartupInfo startup, out ProcessInformation process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    }

    internal sealed class UpdateProcessStartedException : IOException
    {
        public UpdateProcessStartedException(string message, Exception cause) : base(message, cause)
        {
        }
    }
}
