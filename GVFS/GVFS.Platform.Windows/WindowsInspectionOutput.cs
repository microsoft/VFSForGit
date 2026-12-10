using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace GVFS.Platform.Windows
{
    public static class WindowsInspectionOutput
    {
        public static void CreateNewDirectory(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (!CreateDirectoryW(@"\\?\" + path, IntPtr.Zero))
            {
                int error = Marshal.GetLastWin32Error();
                throw new IOException(
                    "Could not reserve the evidence directory '" + path + "': " + new Win32Exception(error).Message,
                    unchecked((int)(0x80070000u | (uint)error)));
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
    }
}
