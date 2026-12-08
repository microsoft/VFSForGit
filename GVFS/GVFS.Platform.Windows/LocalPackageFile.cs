using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace GVFS.Platform.Windows
{
    public static class LocalPackageFile
    {
        public static bool IsLocalPathSyntax(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 4 ||
                !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                path.IndexOfAny(new[] { '/', '\0', '"', '<', '>', '|', '*', '?' }) >= 0 ||
                path.IndexOf(':', 2) >= 0)
            {
                return false;
            }

            foreach (char character in path)
            {
                if (character < ' ')
                {
                    return false;
                }
            }

            foreach (string component in path.Substring(3).Split('\\'))
            {
                if (component.Length == 0 || component.EndsWith(' ') || component.EndsWith('.'))
                {
                    return false;
                }

                string name = component.Split('.')[0].TrimEnd(' ');
                if (name.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
                    (name.Length == 4 &&
                     (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                     ((name[3] >= '0' && name[3] <= '9') || name[3] == '\u00b9' || name[3] == '\u00b2' || name[3] == '\u00b3')))
                {
                    return false;
                }
            }

            return true;
        }

        public static FileStream OpenRead(string path)
        {
            if (!IsLocalPathSyntax(path) || new DriveInfo(path.Substring(0, 3)).DriveType != DriveType.Fixed)
            {
                throw new IOException("The package path must name a file on a fixed local drive.");
            }

            FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                string finalPath = GetFinalPath(stream.SafeFileHandle);
                if (!finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                    !IsLocalPathSyntax(finalPath.Substring(4)) ||
                    new DriveInfo(finalPath.Substring(4, 3)).DriveType != DriveType.Fixed ||
                    GetFileType(stream.SafeFileHandle) != 1)
                {
                    throw new IOException("The package handle does not resolve to a file on a fixed local drive.");
                }

                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private static string GetFinalPath(SafeFileHandle file)
        {
            StringBuilder buffer = new StringBuilder(32768);
            uint result = GetFinalPathNameByHandleW(file, buffer, (uint)buffer.Capacity, 0);
            if (result == 0 || result >= buffer.Capacity)
            {
                throw new IOException("Could not resolve the package handle.", new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            return buffer.ToString();
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint pathLength, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFileType(SafeFileHandle file);
    }
}
