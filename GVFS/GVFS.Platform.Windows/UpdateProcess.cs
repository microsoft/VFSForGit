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
                try
                {
                    return (checked((int)process.ProcessId), ProcessHandleHelper.GetCreationTimeUtc(processHandle));
                }
                catch (Win32Exception error)
                {
                    throw new UpdateProcessStartedException("The update helper started, but its process identity could not be read.", error);
                }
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
    }

    internal sealed class UpdateProcessStartedException : IOException
    {
        public UpdateProcessStartedException(string message, Exception cause) : base(message, cause)
        {
        }
    }
}
