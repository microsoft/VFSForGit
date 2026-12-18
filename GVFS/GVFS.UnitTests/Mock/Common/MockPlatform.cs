using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.UnitTests.Mock.FileSystem;
using GVFS.UnitTests.Mock.Git;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace GVFS.UnitTests.Mock.Common
{
    public class MockPlatform : GVFSPlatform
    {
        public MockPlatform() : base(underConstruction: new UnderConstructionFlags())
        {
        }

        public string MockCurrentUser { get; set; }

        /// <summary>
        /// Controls the return value of <see cref="CurrentProcessHasVisibleConsoleWindow"/>. Defaults to true
        /// so tests keep the foreground behavior unless they opt into the background-process case.
        /// </summary>
        public bool HasVisibleWindow { get; set; } = true;

        /// <summary>
        /// When true, <see cref="CurrentProcessHasVisibleConsoleWindow"/> throws to simulate a native
        /// console probe that cannot run (missing entry point), so tests can cover the safe fallback.
        /// </summary>
        public bool ThrowOnConsoleProbe { get; set; }

        public List<(string HookName, string CommandHookPath)> GitCommandHookInstalls { get; } = new List<(string HookName, string CommandHookPath)>();

        public List<(string HookName, string CommandHookPath)> GitCommandHookConfigUpdates { get; } = new List<(string HookName, string CommandHookPath)>();

        public override IKernelDriver KernelDriver => throw new NotSupportedException();

        public override IGitInstallation GitInstallation { get; } = new MockGitInstallation();

        public override IDiskLayoutUpgradeData DiskLayoutUpgrade => throw new NotSupportedException();

        public override IPlatformFileSystem FileSystem { get; } = new MockPlatformFileSystem();

        public override string Name { get => "Mock"; }

        public override string GVFSConfigPath { get => Path.Combine("mock:", LocalGVFSConfig.FileName); }

        public override bool SupportsSystemInstallLog
        {
            get
            {
                return false;
            }
        }

        public override GVFSPlatformConstants Constants { get; } = new MockPlatformConstants();

        public HashSet<int> ActiveProcesses { get; } = new HashSet<int>();

        /// <summary>
        /// Optional per-PID start-time overrides used by tests that exercise PID-reuse
        /// detection. When a PID is in <see cref="ActiveProcesses"/> but not in this
        /// dictionary, <see cref="TryGetActiveProcessStartTime"/> returns the PID itself
        /// as a synthetic non-zero start time.
        /// </summary>
        public Dictionary<int, long> ProcessStartTimes { get; } = new Dictionary<int, long>();

        /// <summary>
        /// Optional per-PID result overrides for <see cref="TryGetActiveProcessStartTime"/>, used by
        /// tests that exercise the non-Success outcomes (Inaccessible / Indeterminate). When a PID is
        /// present here, the specified result is returned regardless of <see cref="ActiveProcesses"/>.
        /// </summary>
        public Dictionary<int, ProcessStartTimeResult> ProcessStartTimeResults { get; } = new Dictionary<int, ProcessStartTimeResult>();

        public override void ConfigureVisualStudio(string gitBinPath, ITracer tracer)
        {
            throw new NotSupportedException();
        }

        public override bool TryGetGVFSHooksVersion(out string hooksVersion, out string error)
        {
            throw new NotSupportedException();
        }

        public override bool TryInstallGitCommandHooks(GVFSContext context, string executingDirectory, string hookName, string commandHookPath, out string errorMessage)
        {
            this.GitCommandHookInstalls.Add((hookName, commandHookPath));
            errorMessage = null;
            return true;
        }

        public override bool TryUpdateGitCommandHookConfig(GVFSContext context, string hookName, string commandHookPath, out string errorMessage)
        {
            this.GitCommandHookConfigUpdates.Add((hookName, commandHookPath));
            errorMessage = null;
            return true;
        }

        public override string GetNamedPipeName(string enlistmentRoot)
        {
            return "GVFS_Mock_PipeName";
        }

        public override string GetGVFSServiceNamedPipeName(string serviceName)
        {
            return Path.Combine("GVFS_Mock_ServicePipeName", serviceName);
        }

        public override NamedPipeServerStream CreatePipeByName(string pipeName)
        {
            throw new NotSupportedException();
        }

        public override string GetCurrentUser()
        {
            return this.MockCurrentUser;
        }

        public override string GetUserIdFromLoginSessionId(int sessionId, ITracer tracer)
        {
            return sessionId.ToString();
        }

        public override string GetOSVersionInformation()
        {
            throw new NotSupportedException();
        }

        public override string GetSecureDataRootForGVFS()
        {
            return "mock:\\dataRoot";
        }

        public override string GetSecureDataRootForGVFSComponent(string componentName)
        {
            return Path.Combine(this.GetSecureDataRootForGVFS(), componentName);
        }

        public override string GetCommonAppDataRootForGVFS()
        {
            return this.GetSecureDataRootForGVFS();
        }

        public override string GetLogsDirectoryForGVFSComponent(string componentName)
        {
            return Path.Combine(
                this.GetCommonAppDataRootForGVFS(),
                componentName,
                "Logs");
        }

        public override Dictionary<string, string> GetPhysicalDiskInfo(string path, bool sizeStatsOnly)
        {
            return new Dictionary<string, string>();
        }

        public override string GetSystemInstallerLogPath()
        {
            return "MockPath";
        }

        public override bool IsElevated()
        {
            throw new NotSupportedException();
        }

        public override bool IsProcessActive(int processId)
        {
            return this.ActiveProcesses.Contains(processId);
        }

        public override ProcessStartTimeResult TryGetActiveProcessStartTime(int processId, out long startTime)
        {
            startTime = 0;

            // Explicit result override wins, so tests can exercise Inaccessible / Indeterminate.
            if (this.ProcessStartTimeResults.TryGetValue(processId, out ProcessStartTimeResult overrideResult))
            {
                if (overrideResult == ProcessStartTimeResult.Success)
                {
                    startTime = this.ProcessStartTimes.TryGetValue(processId, out long overrideTime) ? overrideTime : processId;
                }

                return overrideResult;
            }

            if (this.ActiveProcesses.Contains(processId))
            {
                // If the test populated an explicit start time use that, otherwise fall back
                // to a deterministic non-zero value so test scenarios that don't care about
                // PID identity (the existing majority of unit tests) keep working.
                startTime = this.ProcessStartTimes.TryGetValue(processId, out long stored) ? stored : processId;
                return ProcessStartTimeResult.Success;
            }

            return ProcessStartTimeResult.ProcessNotFound;
        }

        public override void IsServiceInstalledAndRunning(string name, out bool installed, out bool running)
        {
            throw new NotSupportedException();
        }

        public override bool TryGetGVFSEnlistmentRoot(string directory, out string enlistmentRoot, out string errorMessage)
        {
            throw new NotSupportedException();
        }

        public override bool TryGetDefaultLocalCacheRoot(string enlistmentRoot, out string localCacheRoot, out string localCacheRootError)
        {
            throw new NotImplementedException();
        }

        public override Process StartBackgroundVFS4GProcess(ITracer tracer, string programName, string[] args)
        {
            throw new NotSupportedException();
        }

        public override void PrepareProcessToRunInBackground()
        {
            throw new NotSupportedException();
        }

        public override bool CurrentProcessHasVisibleConsoleWindow()
        {
            if (this.ThrowOnConsoleProbe)
            {
                throw new EntryPointNotFoundException();
            }

            return this.HasVisibleWindow;
        }

        public override bool IsGitStatusCacheSupported()
        {
            return true;
        }

        public override FileBasedLock CreateFileBasedLock(PhysicalFileSystem fileSystem, ITracer tracer, string lockPath)
        {
            return new MockFileBasedLock(fileSystem, tracer, lockPath);
        }

        public override bool TryKillProcessTree(int processId, out int exitCode, out string error)
        {
            error = null;
            exitCode = 0;
            return true;
        }

        public override bool TryCopyPanicLogs(string copyToDir, out string error)
        {
            error = null;
            return true;
        }

        public class MockPlatformConstants : GVFSPlatformConstants
        {
            public override string ExecutableExtension
            {
                get { return ".mockexe"; }
            }

            public override string InstallerExtension
            {
                get { return ".mockexe"; }
            }

            public override string WorkingDirectoryBackingRootPath
            {
                get { return GVFSConstants.WorkingDirectoryRootName; }
            }

            public override string DotGVFSRoot
            {
                get { return ".mockvfsforgit"; }
            }

            public override string GVFSBinDirectoryPath
            {
                get { return Path.Combine("MockProgramFiles", this.GVFSBinDirectoryName); }
            }

            public override string GVFSBinDirectoryName
            {
                get { return "MockGVFS"; }
            }

            public override string GVFSExecutableName
            {
                get { return "MockGVFS" + this.ExecutableExtension; }
            }

            public override HashSet<string> UpgradeBlockingProcesses
            {
                get { return new HashSet<string>(this.PathComparer) { "GVFS", "GVFS.Mount", "git", "wish", "bash" }; }
            }

            public override bool SupportsUpgradeWhileRunning => false;

            public override int MaxPipePathLength => 250;

            public override string UpgradeInstallAdviceMessage
            {
                get { return "MockUpgradeInstallAdvice"; }
            }

            public override string UpgradeConfirmCommandMessage
            {
                get { return "MockUpgradeConfirmCommand"; }
            }

            public override string StartServiceCommandMessage
            {
                get { return "MockStartServiceCommand"; }
            }

            public override string RunUpdateMessage
            {
                get { return "MockRunUpdateMessage"; }
            }

            public override bool CaseSensitiveFileSystem => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        }
    }
}
