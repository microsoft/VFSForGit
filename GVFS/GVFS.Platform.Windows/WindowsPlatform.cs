using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.Platform.Windows.DiskLayoutUpgrades;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;

namespace GVFS.Platform.Windows
{
    public partial class WindowsPlatform : GVFSPlatform
    {
        private const string WindowsVersionRegistryKey = "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion";
        private const string BuildLabRegistryValue = "BuildLab";
        private const string BuildLabExRegistryValue = "BuildLabEx";

        private const string ProfileListRegistryKey = "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList";
        private const string ProfileImagePathRegistryValue = "ProfileImagePath";
        private const string AdminProtectionProfilePrefix = "ADMIN_";

        // GetAncestor flag GA_ROOTOWNER (3): walk the owner chain to the root owned window.
        private const uint GA_ROOTOWNER = 3;

        public WindowsPlatform() : base(underConstruction: new UnderConstructionFlags())
        {
        }

        public override IKernelDriver KernelDriver { get; } = new ProjFSFilter();
        public override IGitInstallation GitInstallation { get; } = new WindowsGitInstallation();
        public override IDiskLayoutUpgradeData DiskLayoutUpgrade { get; } = new WindowsDiskLayoutUpgradeData();
        public override IPlatformFileSystem FileSystem { get; } = new WindowsFileSystem();
        public override IDisposable CreateNewInspectionDirectory(string path, string workingTree) => WindowsInspectionOutput.CreateNewDirectory(path, workingTree);

        public override string Name { get => "Windows"; }
        public override GVFSPlatformConstants Constants { get; } = new WindowsPlatformConstants();

        public override string GVFSConfigPath
        {
            get
            {
                string servicePath = GVFSPlatform.Instance.GetSecureDataRootForGVFSComponent(GVFSConstants.Service.ServiceName);
                string gvfsDirectory = Path.GetDirectoryName(servicePath);

                return Path.Combine(gvfsDirectory, LocalGVFSConfig.FileName);
            }
        }

        /// <summary>
        /// On Windows VFSForGit does not need to use system wide logs to track
        /// installer messages. VFSForGit is able to specifiy a custom installer
        /// log file as a commandline argument to the installer.
        /// </summary>
        public override bool SupportsSystemInstallLog
        {
            get
            {
                return false;
            }
        }

        public static string GetStringFromRegistry(string key, string valueName)
        {
            object value = GetValueFromRegistry(RegistryHive.LocalMachine, key, valueName);
            return value as string;
        }

        public static object GetValueFromRegistry(RegistryHive registryHive, string key, string valueName)
        {
            object value = GetValueFromRegistry(registryHive, key, valueName, RegistryView.Registry64);
            if (value == null)
            {
                value = GetValueFromRegistry(registryHive, key, valueName, RegistryView.Registry32);
            }

            return value;
        }

        /// <summary>
        /// Detects whether the current process token belongs to a Windows "Administrator protection" (AP)
        /// shadow admin account.
        ///
        /// Under AP, elevating produces a token whose user is a hidden, system-managed local account
        /// (MACHINE\admin_&lt;user&gt;, SID S-1-5-21-...) with its own user profile named ADMIN_&lt;user&gt;. That
        /// account's SID differs from the real (interactive) user's SID, so treating it as "the current user"
        /// for file-ownership purposes is wrong.
        ///
        /// This inspects the running process's own token (its effective elevation identity) rather than the
        /// TypeOfAdminApprovalMode policy value, so it is correct even across an AP policy change that has not
        /// yet been rebooted (where the policy value is pending but elevation still yields a shadow admin).
        /// </summary>
        public static bool IsCurrentUserAdminProtectionShadowAccount()
        {
            using (WindowsIdentity currentUser = WindowsIdentity.GetCurrent())
            {
                SecurityIdentifier userSid = currentUser.User;

                // AP shadow accounts are local machine accounts (S-1-5-21-...); the real interactive user is a
                // domain or Entra ID account (e.g. S-1-12-1-...), which is not an "account SID" in this sense.
                if (userSid == null || !userSid.IsAccountSid())
                {
                    return false;
                }

                string profilePath = GetStringFromRegistry(
                    $"{ProfileListRegistryKey}\\{userSid.Value}",
                    ProfileImagePathRegistryValue);
                if (string.IsNullOrEmpty(profilePath))
                {
                    return false;
                }

                string profileFolderName = Path.GetFileName(
                    profilePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                return profileFolderName.StartsWith(AdminProtectionProfilePrefix, StringComparison.OrdinalIgnoreCase);
            }
        }

        public static bool TrySetDWordInRegistry(RegistryHive registryHive, string key, string valueName, uint value)
        {
            RegistryKey localKey = RegistryKey.OpenBaseKey(registryHive, RegistryView.Registry64);
            RegistryKey localKeySub = localKey.OpenSubKey(key, writable: true);

            if (localKeySub == null)
            {
                localKey = RegistryKey.OpenBaseKey(registryHive, RegistryView.Registry32);
                localKeySub = localKey.OpenSubKey(key, writable: true);
            }

            if (localKeySub == null)
            {
                return false;
            }

            localKeySub.SetValue(valueName, value, RegistryValueKind.DWord);
            return true;
        }

        public override string GetOSVersionInformation()
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                string buildLabVersion = GetStringFromRegistry(WindowsVersionRegistryKey, BuildLabRegistryValue);
                sb.AppendFormat($"Windows BuildLab version {buildLabVersion}");
                sb.AppendLine();

                string buildLabExVersion = GetStringFromRegistry(WindowsVersionRegistryKey, BuildLabExRegistryValue);
                sb.AppendFormat($"Windows BuildLabEx version {buildLabExVersion}");
                sb.AppendLine();
            }
            catch (Exception e)
            {
                sb.AppendFormat($"Failed to record Windows version information. Exception: {e}");
            }

            return sb.ToString();
        }

        public override string GetSecureDataRootForGVFS()
        {
            return WindowsPlatform.GetSecureDataRootForGVFSImplementation();
        }

        public override string GetSecureDataRootForGVFSComponent(string componentName)
        {
            return WindowsPlatform.GetSecureDataRootForGVFSComponentImplementation(componentName);
        }

        public override string GetCommonAppDataRootForGVFS()
        {
            return WindowsPlatform.GetCommonAppDataRootForGVFSImplementation();
        }

        public override string GetLogsDirectoryForGVFSComponent(string componentName)
        {
            return WindowsPlatform.GetLogsDirectoryForGVFSComponentImplementation(componentName);
        }

        public override Process StartBackgroundVFS4GProcess(ITracer tracer, string programName, string[] args)
        {
            string programArguments = string.Empty;
            try
            {
                programArguments = string.Join(" ", args.Select(arg => CommandLineEscaping.EscapeArgument(arg)));
                ProcessStartInfo processInfo = new ProcessStartInfo(programName, programArguments);

                // UseShellExecute=true uses ShellExecuteEx which does NOT inherit
                // the parent's handles. This is critical: without it, the background
                // mount process inherits the parent's redirected stdout pipe handle,
                // causing callers' Process.StandardOutput.ReadToEnd() to hang forever
                // (the pipe never closes because the mount daemon holds a copy).
                processInfo.UseShellExecute = true;
                processInfo.WindowStyle = ProcessWindowStyle.Hidden;

                // Set the working directory to the program's own directory so the
                // background process does not hold a handle on the caller's CWD.
                // This allows callers (e.g. bootstrapping tools) to clean up or
                // delete their own directory after launching gvfs clone/mount.
                processInfo.WorkingDirectory = Path.GetDirectoryName(programName);

                Process executingProcess = new Process();
                executingProcess.StartInfo = processInfo;
                executingProcess.Start();
                return executingProcess;
            }
            catch (Exception ex)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add(nameof(programName), programName);
                metadata.Add(nameof(programArguments), programArguments);
                metadata.Add("Exception", ex.ToString());
                tracer.RelatedError(10509, metadata, "Failed to start background process.");
                throw;
            }
        }

        public override void PrepareProcessToRunInBackground()
        {
            // No additional work required
        }

        public override bool CurrentProcessHasVisibleConsoleWindow()
        {
            IntPtr consoleWindow = GetConsoleWindow();
            if (consoleWindow == IntPtr.Zero)
            {
                // The process has no console at all (e.g. a GUI process), so there is no console
                // window to own an interactive prompt.
                return false;
            }

            // GVFS.Mount runs with a hidden console, so its console window exists but its root
            // owner is not visible. Only treat the window as usable when its root owner is visible.
            IntPtr rootOwner = GetAncestor(consoleWindow, GA_ROOTOWNER);
            return rootOwner != IntPtr.Zero && IsWindowVisible(rootOwner);
        }

        public override NamedPipeServerStream CreatePipeByName(string pipeName)
        {
            PipeSecurity security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));

            NamedPipeServerStream pipe = NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.WriteThrough | PipeOptions.Asynchronous,
                0, // default inBufferSize
                0, // default outBufferSize
                security,
                HandleInheritability.None);

            return pipe;
        }

        public override bool IsPipeClientCurrentUser(NamedPipeServerStream pipe, out string error)
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    bool same = false;
                    pipe.RunAsClient(() =>
                    {
                        using (WindowsIdentity client = WindowsIdentity.GetCurrent(ifImpersonating: true))
                        {
                            same = client?.User != null && client.User.Equals(identity.User);
                        }
                    });
                    error = same ? null : "The inspection client does not own this mount.";
                    return same;
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException ||
                exception is System.Security.SecurityException)
            {
                error = "The inspection client identity is unavailable: " + exception.Message;
                return false;
            }
        }

        public override bool IsPipeServerCurrentUser(NamedPipeClientStream pipe, out string error)
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint processId))
            {
                error = "Could not identify the inspection server. Win32 error: " + Marshal.GetLastWin32Error();
                return false;
            }

            try
            {
                using (Microsoft.Win32.SafeHandles.SafeProcessHandle process = OpenInspectionProcess(0x1000, false, processId))
                {
                    if (process.IsInvalid || !OpenInspectionProcessToken(process, 8, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token))
                    {
                        error = "Could not read the inspection server identity. Win32 error: " + Marshal.GetLastWin32Error();
                        return false;
                    }

                    using (token)
                    using (WindowsIdentity server = new WindowsIdentity(token.DangerousGetHandle()))
                    using (WindowsIdentity current = WindowsIdentity.GetCurrent())
                    {
                        bool same = server.User != null && server.User.Equals(current.User);
                        error = same ? null : "The inspection server belongs to another Windows user.";
                        return same;
                    }
                }
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException ||
                exception is System.ComponentModel.Win32Exception || exception is UnauthorizedAccessException)
            {
                error = "The inspection server identity is unavailable: " + exception.Message;
                return false;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

        [DllImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenInspectionProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

        [DllImport("advapi32.dll", EntryPoint = "OpenProcessToken", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenInspectionProcessToken(Microsoft.Win32.SafeHandles.SafeProcessHandle process, uint access, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);

        public override bool IsElevated()
        {
            return WindowsPlatform.IsElevatedImplementation();
        }

        public override bool IsProcessActive(int processId)
        {
            return WindowsPlatform.IsProcessActiveImplementation(processId, tryGetProcessById: true);
        }

        public override ProcessStartTimeResult TryGetActiveProcessStartTime(int processId, out long startTime)
        {
            return WindowsPlatform.TryGetActiveProcessStartTimeImplementation(processId, out startTime);
        }

        public override void IsServiceInstalledAndRunning(string name, out bool installed, out bool running)
        {
            ServiceController service = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(name, StringComparison.Ordinal));

            installed = service != null;
            running = service != null ? service.Status == ServiceControllerStatus.Running : false;
        }

        public override string GetNamedPipeName(string enlistmentRoot)
        {
            return WindowsPlatform.GetNamedPipeNameImplementation(enlistmentRoot);
        }

        public override string GetGVFSServiceNamedPipeName(string serviceName)
        {
            return serviceName + ".pipe";
        }

        public override void ConfigureVisualStudio(string gitBinPath, ITracer tracer)
        {
            try
            {
                const string GitBinPathEnd = "\\cmd\\git.exe";
                const string VSRegistryKeyRoot = @"Software\Microsoft\VSCommon";
                const string GitVSRegistrySubKey = @"TeamFoundation\GitSourceControl";
                const string GitVSRegistryValueName = "GitPath";

                if (!gitBinPath.EndsWith(GitBinPathEnd))
                {
                    return;
                }

                string regKeyValue = gitBinPath.Substring(0, gitBinPath.Length - GitBinPathEnd.Length);

                /* Get all versions of Visual Studio that exist in the registry at least 15.0.
                 * This attempts to future proof (current version is 17.0), but may need to be
                 * revisited in the future if VS changes how it stores this. */
                var vsVersions = Registry.CurrentUser.OpenSubKey(VSRegistryKeyRoot)
                    ?.GetSubKeyNames()
                    .Where(name => Version.TryParse(name, out var version) && version.Major >= 15)
                    .ToArray() ?? Array.Empty<string>();

                foreach (string version in vsVersions)
                {
                    var registryKeyName = $@"{Registry.CurrentUser.Name}\{VSRegistryKeyRoot}\{version}\{GitVSRegistrySubKey}";
                    Registry.SetValue(registryKeyName, GitVSRegistryValueName, regKeyValue);
                }
            }
            catch (Exception ex)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Operation", nameof(this.ConfigureVisualStudio));
                metadata.Add("Exception", ex.ToString());
                tracer.RelatedWarning(10510, metadata, "Error while trying to set Visual Studio’s GitSourceControl regkey");
            }
        }

        public override bool TryGetGVFSHooksVersion(out string hooksVersion, out string error)
        {
            error = null;
            hooksVersion = null;
            string hooksPath = Path.Combine(ProcessHelper.GetCurrentProcessLocation(), GVFSPlatform.Instance.Constants.GVFSHooksExecutableName);
            if (hooksPath == null || !File.Exists(hooksPath))
            {
                error = "Could not find " + GVFSPlatform.Instance.Constants.GVFSHooksExecutableName;
                return false;
            }

            FileVersionInfo hooksFileVersionInfo = FileVersionInfo.GetVersionInfo(hooksPath);
            hooksVersion = hooksFileVersionInfo.ProductVersion;
            return true;
        }

        public override bool TryInstallGitCommandHooks(GVFSContext context, string executingDirectory, string hookName, string commandHookPath, out string errorMessage)
        {
            // The GitHooksLoader requires the following setup to invoke a hook:
            //      Copy GithooksLoader.exe to hook-name.exe
            //      Create a text file named hook-name.hooks that lists the applications to execute for the hook, one application per line

            string gitHooksloaderPath = Path.Combine(executingDirectory, GVFSConstants.DotGit.Hooks.LoaderExecutable);
            if (!HooksInstaller.TryHooksInstallationAction(
                () => HooksInstaller.CopyHook(context, gitHooksloaderPath, commandHookPath + GVFSPlatform.Instance.Constants.ExecutableExtension),
                out errorMessage))
            {
                errorMessage = "Failed to copy " + GVFSConstants.DotGit.Hooks.LoaderExecutable + " to " + commandHookPath + GVFSPlatform.Instance.Constants.ExecutableExtension + "\n" + errorMessage;
                return false;
            }

            return this.TryUpdateGitCommandHookConfig(context, hookName, commandHookPath, out errorMessage);
        }

        public override bool TryUpdateGitCommandHookConfig(GVFSContext context, string hookName, string commandHookPath, out string errorMessage)
        {
            if (!HooksInstaller.TryHooksInstallationAction(
                () => WindowsGitHooksInstaller.CreateHookCommandConfig(context, hookName, commandHookPath),
                out errorMessage))
            {
                errorMessage = "Failed to create " + commandHookPath + GVFSConstants.GitConfig.HooksExtension + "\n" + errorMessage;
                return false;
            }

            return true;
        }

        public override string GetCurrentUser()
        {
            WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new WindowsPrincipal(identity);
            return identity.User.Value;
        }

        public override string GetUserIdFromLoginSessionId(int sessionId, ITracer tracer)
        {
            using (CurrentUser currentUser = new CurrentUser(tracer, sessionId))
            {
                return currentUser.Identity.User.Value;
            }
        }

        public override string GetSystemInstallerLogPath()
        {
            return null;
        }

        public override Dictionary<string, string> GetPhysicalDiskInfo(string path, bool sizeStatsOnly) => WindowsPhysicalDiskInfo.GetPhysicalDiskInfo(path, sizeStatsOnly);

        public override FileSystemPathInspection InspectFileSystemPath(string fullPath, string workingDirectoryRoot) => WindowsPathInspector.Inspect(fullPath, workingDirectoryRoot);

        public override bool IsGitStatusCacheSupported()
        {
            return File.Exists(Path.Combine(GVFSPlatform.Instance.GetSecureDataRootForGVFSComponent(GVFSConstants.Service.ServiceName), GVFSConstants.GitStatusCache.EnableGitStatusCacheTokenFile));
        }

        public override FileBasedLock CreateFileBasedLock(
            PhysicalFileSystem fileSystem,
            ITracer tracer,
            string lockPath)
        {
            return new WindowsFileBasedLock(fileSystem, tracer, lockPath);
        }

        public override bool TryGetGVFSEnlistmentRoot(string directory, out string enlistmentRoot, out string errorMessage)
        {
            return WindowsPlatform.TryGetGVFSEnlistmentRootImplementation(directory, out enlistmentRoot, out errorMessage);
        }

        public override bool TryGetDefaultLocalCacheRoot(string enlistmentRoot, out string localCacheRoot, out string localCacheRootError)
        {
            string pathRoot;

            try
            {
                pathRoot = Path.GetPathRoot(enlistmentRoot);
            }
            catch (ArgumentException e)
            {
                localCacheRoot = null;
                localCacheRootError = $"Failed to determine the root of '{enlistmentRoot}'): {e.Message}";
                return false;
            }

            if (string.IsNullOrEmpty(pathRoot))
            {
                localCacheRoot = null;
                localCacheRootError = $"Failed to determine the root of '{enlistmentRoot}', path does not contain root directory information";
                return false;
            }

            try
            {
                localCacheRoot = Path.Combine(pathRoot, GVFSConstants.DefaultGVFSCacheFolderName);
                localCacheRootError = null;
                return true;
            }
            catch (ArgumentException e)
            {
                localCacheRoot = null;
                localCacheRootError = $"Failed to build local cache path using root directory '{pathRoot}'): {e.Message}";
                return false;
            }
        }

        public override bool TryKillProcessTree(int processId, out int exitCode, out string error)
        {
            ProcessResult result = ProcessHelper.Run("taskkill", $"/pid {processId} /f /t");
            error = result.Errors;
            exitCode = result.ExitCode;
            return result.ExitCode == 0;
        }

        public override bool TryCopyPanicLogs(string copyToDir, out string error)
        {
            error = null;
            return true;
        }

        private static object GetValueFromRegistry(RegistryHive registryHive, string key, string valueName, RegistryView view)
        {
            RegistryKey localKey = RegistryKey.OpenBaseKey(registryHive, view);
            RegistryKey localKeySub = localKey.OpenSubKey(key);

            object value = localKeySub == null ? null : localKeySub.GetValue(valueName);
            return value;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        public class WindowsPlatformConstants : GVFSPlatformConstants
        {
            public override string ExecutableExtension
            {
                get { return ".exe"; }
            }

            public override string InstallerExtension
            {
                get { return ".exe"; }
            }

            public override bool SupportsUpgradeWhileRunning => false;

            public override string WorkingDirectoryBackingRootPath
            {
                get { return GVFSConstants.WorkingDirectoryRootName; }
            }

            public override string DotGVFSRoot
            {
                get { return WindowsPlatform.DotGVFSRoot; }
            }

            public override string GVFSBinDirectoryPath
            {
                get
                {
                    return Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        this.GVFSBinDirectoryName);
                }
            }

            public override string GVFSBinDirectoryName
            {
                get { return "GVFS"; }
            }

            public override string GVFSExecutableName
            {
                get { return "GVFS" + this.ExecutableExtension; }
            }

            public override HashSet<string> UpgradeBlockingProcesses
            {
                get { return new HashSet<string>(GVFSPlatform.Instance.Constants.PathComparer) { "GVFS", "GVFS.Mount", "git", "ssh-agent", "wish", "bash" }; }
            }

            // Tests show that 250 is the max supported pipe name length
            public override int MaxPipePathLength => 250;

            public override string UpgradeInstallAdviceMessage
            {
                get { return $"When ready, run {this.UpgradeConfirmCommandMessage} from an elevated command prompt."; }
            }

            public override string UpgradeConfirmCommandMessage
            {
                get { return UpgradeConfirmMessage; }
            }

            public override string StartServiceCommandMessage
            {
                get { return $"`sc start GVFS.Service`";  }
            }

            public override string RunUpdateMessage
            {
                get { return $"Run {UpgradeConfirmMessage} from an elevated command prompt."; }
            }

            public override bool CaseSensitiveFileSystem => false;
        }
    }
}
