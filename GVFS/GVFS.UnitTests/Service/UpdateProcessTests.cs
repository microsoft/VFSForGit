using GVFS.Platform.Windows;
using Microsoft.Win32.SafeHandles;
using NUnit.Framework;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class UpdateProcessTests
    {
        [Test]
        public void HelperLivenessRequiresMatchingBirthTimeNotJustPid()
        {
            using (Process self = Process.GetCurrentProcess())
            {
                DateTimeOffset birth = new DateTimeOffset(self.StartTime.ToUniversalTime());
                Assert.That(ProcessHandleHelper.IsSameProcessAlive(self.Id, birth), Is.True);
                Assert.That(ProcessHandleHelper.IsSameProcessAlive(self.Id, birth.AddTicks(-1)), Is.False);
            }
        }

        [TestCase(0)]
        [TestCase(259)]
        public void ExitedHelperIsNotAliveEvenWhileItsKernelObjectExists(int exit)
        {
            using (Process child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c exit " + exit)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                DateTimeOffset birth = new DateTimeOffset(child.StartTime.ToUniversalTime());
                child.WaitForExit();
                Assert.That(ProcessHandleHelper.IsSameProcessAlive(child.Id, birth), Is.False);
            }
        }

        [Test]
        public void ReusedQueryableProcessThatDeniesSynchronizeIsNotTheOriginalHelper()
        {
            string id = Guid.NewGuid().ToString("N");
            using (EventWaitHandle ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "ready")))
            using (EventWaitHandle stop = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "stop")))
            using (EventWaitHandle done = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "done")))
            {
                ProcessStartInfo start = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("--run-update");
                start.ArgumentList.Add(id);
                using (Process child = Process.Start(start))
                {
                    try
                    {
                        Assert.That(ready.WaitOne(TimeSpan.FromSeconds(30)), Is.True);
                        DateTimeOffset birth = ProcessHandleHelper.GetCreationTimeUtc(child.SafeHandle);
                        string sid = WindowsIdentity.GetCurrent().User.Value;
                        RawSecurityDescriptor security = new RawSecurityDescriptor(
                            $"D:P(D;;0x00100000;;;{sid})(A;;GA;;;{sid})");
                        byte[] bytes = new byte[security.BinaryLength];
                        security.GetBinaryForm(bytes, 0);
                        Assert.That(SetKernelObjectSecurity(child.SafeHandle, 4, bytes), Is.True);
                        Assert.That(ProcessHandleHelper.IsSameProcessAlive(child.Id, birth.AddTicks(-1)), Is.False);
                    }
                    finally
                    {
                        stop.Set();
                        Assert.That(done.WaitOne(TimeSpan.FromSeconds(30)), Is.True);
                        child.WaitForExit();
                    }
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BreakawaySurvivesParentJobOrFailsExplicitly(bool allowBreakaway)
        {
            string id = Guid.NewGuid().ToString("N");
            using (EventWaitHandle ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "ready")))
            using (EventWaitHandle stop = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "stop")))
            using (EventWaitHandle done = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "done")))
            {
                ProcessStartInfo start = new ProcessStartInfo(Environment.ProcessPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                start.ArgumentList.Add("--update-job-parent");
                start.ArgumentList.Add(id);
                start.ArgumentList.Add(allowBreakaway.ToString());
                using (Process parent = Process.Start(start))
                {
                    try
                    {
                        Assert.That(ready.WaitOne(TimeSpan.FromSeconds(30)), Is.True, "The job parent did not report helper readiness or explicit rejection.");
                        Assert.That(parent.WaitForExit(30000), Is.True, "The parent must exit and close its kill-on-close job.");
                        if (allowBreakaway)
                        {
                            Assert.That(done.WaitOne(0), Is.False, "The child must still wait after its parent exits.");
                        }

                        stop.Set();
                        Assert.That(done.WaitOne(TimeSpan.FromSeconds(30)), Is.True, "The independent child must complete after its parent exits.");
                    }
                    finally
                    {
                        stop.Set();
                        if (!parent.HasExited)
                        {
                            parent.Kill();
                            parent.WaitForExit();
                        }
                    }
                }
            }
        }

        internal static bool TryRunChild(string[] args)
        {
            if (args.Length == 2 && args[0] == "--update-exit-probe" && args[1] == "17")
            {
                Environment.ExitCode = 17;
                return true;
            }

            if (args.Length == 2 && args[0] == "--run-update" && Guid.TryParseExact(args[1], "N", out _))
            {
                using (EventWaitHandle ready = EventWaitHandle.OpenExisting(EventName(args[1], "ready")))
                using (EventWaitHandle stop = EventWaitHandle.OpenExisting(EventName(args[1], "stop")))
                using (EventWaitHandle done = EventWaitHandle.OpenExisting(EventName(args[1], "done")))
                {
                    ready.Set();
                    if (stop.WaitOne(TimeSpan.FromSeconds(60)))
                    {
                        done.Set();
                    }
                }

                return true;
            }

            if (args.Length != 3 || args[0] != "--update-job-parent")
            {
                return false;
            }

            bool allow = bool.Parse(args[2]);
            using (SafeWaitHandle job = CreateJobObjectW(IntPtr.Zero, null))
            using (Process self = Process.GetCurrentProcess())
            {
                if (job.IsInvalid)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }

                ExtendedLimits limits = new ExtendedLimits
                {
                    Basic = new BasicLimits { Flags = 0x2000U | (allow ? 0x800U : 0U) }
                };
                if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()) ||
                    !AssignProcessToJobObject(job, self.Handle))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }

                try
                {
                    UpdateProcess.LaunchHelper(Environment.ProcessPath, AppContext.BaseDirectory.TrimEnd('\\'), Guid.ParseExact(args[1], "N"));
                    if (!allow)
                    {
                        throw new InvalidOperationException("The update launcher did not enforce explicit breakaway.");
                    }

                    using (EventWaitHandle ready = EventWaitHandle.OpenExisting(EventName(args[1], "ready")))
                    {
                        if (!ready.WaitOne(TimeSpan.FromSeconds(30)))
                        {
                            throw new TimeoutException("The independent child did not start.");
                        }
                    }
                }
                catch (Win32Exception error) when (!allow && error.NativeErrorCode == 5)
                {
                    using (EventWaitHandle ready = EventWaitHandle.OpenExisting(EventName(args[1], "ready")))
                    using (EventWaitHandle done = EventWaitHandle.OpenExisting(EventName(args[1], "done")))
                    {
                        ready.Set();
                        done.Set();
                    }
                }
            }

            return true;
        }

        private static string EventName(string id, string name)
        {
            return @"Local\GVFS.UpdateProcessTests." + id + "." + name;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            public long ProcessTime;
            public long JobTime;
            public uint Flags;
            public UIntPtr MinimumWorkingSet;
            public UIntPtr MaximumWorkingSet;
            public uint ActiveProcesses;
            public UIntPtr Affinity;
            public uint Priority;
            public uint Scheduling;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperations;
            public ulong WriteOperations;
            public ulong OtherOperations;
            public ulong ReadBytes;
            public ulong WriteBytes;
            public ulong OtherBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public BasicLimits Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemory;
            public UIntPtr JobMemory;
            public UIntPtr PeakProcessMemory;
            public UIntPtr PeakJobMemory;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeWaitHandle CreateJobObjectW(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeWaitHandle job, int informationClass, ref ExtendedLimits limits, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeWaitHandle job, IntPtr process);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetKernelObjectSecurity(SafeProcessHandle process, uint information, byte[] descriptor);
    }
}
