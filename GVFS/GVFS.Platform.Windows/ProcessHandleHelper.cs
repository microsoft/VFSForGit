using GVFS.Common;
using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GVFS.Platform.Windows
{
    /// <summary>
    /// Race-free liveness checks against a Win32 process handle.
    /// Unlike <see cref="System.Diagnostics.Process.GetProcessById(int)"/>,
    /// these helpers query an already-opened handle, so they cannot lose the
    /// race where the target exits between the caller starting it and the
    /// caller looking it up, and they cannot alias a reused PID. The kernel
    /// keeps the process object alive for as long as the handle is held,
    /// even after the child has exited and its PID has been reused.
    /// </summary>
    public static class ProcessHandleHelper
    {
        // From WinBase.h. WaitForSingleObject signals the process handle
        // immediately when the process has exited; we pass a zero timeout
        // so we never block.
        private const uint WaitObject0 = 0x00000000;
        private const uint WaitTimeout = 0x00000102;
        private const int ErrorInvalidParameter = 87;
        private const int ErrorAccessDenied = 5;

        internal static DateTimeOffset GetCreationTimeUtc(SafeProcessHandle process)
        {
            if (!GetProcessTimes(process, out long birth, out _, out _, out _))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the process creation time.");
            }

            return new DateTimeOffset(DateTime.FromFileTimeUtc(birth));
        }

        internal static bool IsSameProcessAlive(int processId, DateTimeOffset birth)
        {
            using (SafeFileHandle query = NativeMethods.OpenProcess(NativeMethods.ProcessAccessFlags.QueryLimitedInformation, false, processId))
            {
                if (query.IsInvalid)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error == ErrorInvalidParameter || error == ErrorAccessDenied)
                    {
                        // Our helper was queryable at creation. An inaccessible
                        // replacement is not that original unprotected process.
                        return false;
                    }

                    throw new Win32Exception(error, "Could not inspect the update helper process.");
                }

                if (!NativeMethods.GetProcessTimes(query, out long actualBirth, out _, out _, out _))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the update helper creation time.");
                }

                if (actualBirth != birth.UtcDateTime.ToFileTimeUtc())
                {
                    return false;
                }

                // Compare identity before requesting SYNCHRONIZE. Protected
                // replacement processes can allow a query but deny that right.
                using (SafeFileHandle waitable = NativeMethods.OpenProcess(
                    NativeMethods.ProcessAccessFlags.QueryLimitedInformation | NativeMethods.ProcessAccessFlags.Synchronize, false, processId))
                {
                    if (waitable.IsInvalid)
                    {
                        int error = Marshal.GetLastPInvokeError();
                        if (error == ErrorInvalidParameter)
                        {
                            return false;
                        }

                        throw new Win32Exception(error, "Could not inspect update helper liveness.");
                    }

                    if (!NativeMethods.GetProcessTimes(waitable, out actualBirth, out _, out _, out _))
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not verify the waitable helper identity.");
                    }

                    if (actualBirth != birth.UtcDateTime.ToFileTimeUtc())
                    {
                        return false;
                    }

                    uint wait = WaitForSingleObject(waitable, 0);
                    if (wait != WaitObject0 && wait != WaitTimeout)
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not inspect update helper liveness.");
                    }

                    return wait == WaitTimeout;
                }
            }
        }

        /// <summary>
        /// Returns <c>true</c> if the process has exited. Uses a non-blocking
        /// wait so it's safe to call from a polling loop.
        /// </summary>
        public static bool HasExited(SafeProcessHandle handle)
        {
            uint result = WaitForSingleObject(handle, 0);
            return result == WaitObject0;
        }

        /// <summary>
        /// Reads the process's exit code. Only meaningful after
        /// <see cref="HasExited"/> returns <c>true</c>. Returns <c>false</c>
        /// if the underlying Win32 call fails.
        /// </summary>
        public static bool TryGetExitCode(SafeProcessHandle handle, out int exitCode)
        {
            uint code;
            if (GetExitCodeProcess(handle, out code))
            {
                exitCode = unchecked((int)code);
                return true;
            }

            exitCode = -1;
            return false;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeoutMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeFileHandle process, uint milliseconds);
    }
}
