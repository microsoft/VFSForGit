using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;

namespace GVFS.Common
{
    public abstract class GVFSPlatform
    {
        public GVFSPlatform(UnderConstructionFlags underConstruction)
        {
            this.UnderConstruction = underConstruction;
        }

        public static GVFSPlatform Instance { get; private set; }

        public abstract IKernelDriver KernelDriver { get; }
        public abstract IGitInstallation GitInstallation { get; }
        public abstract IDiskLayoutUpgradeData DiskLayoutUpgrade { get; }
        public abstract IPlatformFileSystem FileSystem { get; }

        public abstract GVFSPlatformConstants Constants { get; }
        public UnderConstructionFlags UnderConstruction { get; }
        public virtual IDisposable CreateNewInspectionDirectory(string path, string workingTree)
        {
            throw new PlatformNotSupportedException("Evidence directory reservation is not supported on this platform.");
        }

        public abstract string Name { get; }

        public abstract string GVFSConfigPath { get; }

        /// <summary>
        /// Returns true if the platform keeps a system-wide installer log.
        /// </summary>
        public abstract bool SupportsSystemInstallLog { get; }

        public static void Register(GVFSPlatform platform)
        {
            if (GVFSPlatform.Instance != null)
            {
                throw new InvalidOperationException("Cannot register more than one platform");
            }

            GVFSPlatform.Instance = platform;
        }

        /// <summary>
        /// Starts a VFS for Git process in the background.
        /// </summary>
        /// <remarks>
        /// This method should only be called by processes whose code we own as the background process must
        /// do some extra work after it starts.
        /// </remarks>
        public abstract Process StartBackgroundVFS4GProcess(ITracer tracer, string programName, string[] args);

        /// <summary>
        /// Adjusts the current process for running in the background.
        /// </summary>
        /// <remarks>
        /// This method should be called after starting by processes launched using <see cref="GVFSPlatform.StartBackgroundVFS4GProcess"/>
        /// </remarks>
        /// <exception cref="Win32Exception">
        /// Failed to prepare process to run in background.
        /// </exception>
        public abstract void PrepareProcessToRunInBackground();

        /// <summary>
        /// Returns true if the current process owns a visible console window that a child process
        /// (e.g. git launching the credential manager) can use as the owner for an interactive prompt.
        /// </summary>
        /// <remarks>
        /// This inspects the current process's console window and its root owner, not arbitrary GUI
        /// windows. Background processes such as GVFS.Mount run with a hidden console, so this returns
        /// false for them; foreground processes launched from a visible console return true. Credential
        /// helpers launched by a process with no visible console window should be started detached from
        /// the console, so the credential manager parents its prompt to a topmost stub window instead
        /// of the hidden console.
        /// </remarks>
        public abstract bool CurrentProcessHasVisibleConsoleWindow();

        public abstract bool IsProcessActive(int processId);

        /// <summary>
        /// Attempts to read an opaque, OS-supplied process-identity token (e.g. process creation
        /// time on Windows) for the process with the given PID. The token has no meaning beyond
        /// identity comparison: two calls for the same underlying process yield equal tokens, and
        /// a call after the OS has recycled the PID to a different process yields a different token.
        /// </summary>
        /// <param name="processId">The PID to inspect.</param>
        /// <param name="startTime">The identity token, valid only when the result is <see cref="ProcessStartTimeResult.Success"/>.</param>
        /// <returns>
        /// A <see cref="ProcessStartTimeResult"/> describing the outcome. Callers making a
        /// release-versus-hold decision about a lock holder must only treat
        /// <see cref="ProcessStartTimeResult.ProcessNotFound"/> and
        /// <see cref="ProcessStartTimeResult.Inaccessible"/> as evidence the original holder is gone;
        /// <see cref="ProcessStartTimeResult.Indeterminate"/> means "unknown" and must not trigger a release.
        /// </returns>
        public abstract ProcessStartTimeResult TryGetActiveProcessStartTime(int processId, out long startTime);

        public abstract void IsServiceInstalledAndRunning(string name, out bool installed, out bool running);
        public abstract string GetNamedPipeName(string enlistmentRoot);
        public abstract string GetGVFSServiceNamedPipeName(string serviceName);
        public abstract NamedPipeServerStream CreatePipeByName(string pipeName);

        public virtual bool IsPipeClientCurrentUser(NamedPipeServerStream pipe, out string error)
        {
            error = "Client identity checks are unavailable on this platform.";
            return false;
        }

        public virtual bool IsPipeServerCurrentUser(NamedPipeClientStream pipe, out string error)
        {
            error = "Server identity checks are unavailable on this platform.";
            return false;
        }

        public abstract string GetOSVersionInformation();
        public abstract string GetSecureDataRootForGVFS();
        public abstract string GetSecureDataRootForGVFSComponent(string componentName);
        public abstract string GetCommonAppDataRootForGVFS();
        public abstract string GetLogsDirectoryForGVFSComponent(string componentName);
        public abstract bool IsElevated();
        public abstract string GetCurrentUser();
        public abstract string GetUserIdFromLoginSessionId(int sessionId, ITracer tracer);
        public abstract string GetSystemInstallerLogPath();

        public abstract void ConfigureVisualStudio(string gitBinPath, ITracer tracer);

        public abstract bool TryCopyPanicLogs(string copyToDir, out string error);

        public abstract bool TryGetGVFSHooksVersion(out string hooksVersion, out string error);
        public abstract bool TryInstallGitCommandHooks(GVFSContext context, string executingDirectory, string hookName, string commandHookPath, out string errorMessage);

        /// <summary>
        /// Writes only the hook command configuration for a command hook. Unlike
        /// <see cref="TryInstallGitCommandHooks"/>, this does not replace the hook executable.
        /// </summary>
        public abstract bool TryUpdateGitCommandHookConfig(GVFSContext context, string hookName, string commandHookPath, out string errorMessage);

        public abstract Dictionary<string, string> GetPhysicalDiskInfo(string path, bool sizeStatsOnly);

        /// <summary>
        /// Collects read-only physical metadata for <paramref name="fullPath"/> and each ancestor,
        /// starting at <paramref name="workingDirectoryRoot"/> (which can be a drive root).
        /// Implementations must not read content, hydrate, or create placeholders.
        /// </summary>
        public virtual FileSystemPathInspection InspectFileSystemPath(string fullPath, string workingDirectoryRoot)
        {
            return FileSystemPathInspection.CreateUnsupported("Physical path inspection is not supported on " + this.Name + ".");
        }

        public abstract bool TryKillProcessTree(int processId, out int exitCode, out string error);

        public abstract bool TryGetGVFSEnlistmentRoot(string directory, out string enlistmentRoot, out string errorMessage);
        public abstract bool TryGetDefaultLocalCacheRoot(string enlistmentRoot, out string localCacheRoot, out string localCacheRootError);

        public abstract bool IsGitStatusCacheSupported();

        public abstract FileBasedLock CreateFileBasedLock(
            PhysicalFileSystem fileSystem,
            ITracer tracer,
            string lockPath);

        public bool TryGetNormalizedPathRoot(string path, out string pathRoot, out string errorMessage)
        {
            pathRoot = null;
            errorMessage = null;
            string normalizedPath = null;

            if (!this.FileSystem.TryGetNormalizedPath(path, out normalizedPath, out errorMessage))
            {
                return false;
            }

            pathRoot = Path.GetPathRoot(normalizedPath);
            return true;
        }

        public abstract class GVFSPlatformConstants
        {
            public static readonly char PathSeparator = Path.DirectorySeparatorChar;
            public abstract int MaxPipePathLength { get; }
            public abstract string ExecutableExtension { get; }
            public abstract string InstallerExtension { get; }

            /// <summary>
            /// Indicates whether the platform supports running the upgrade application while
            /// the upgrade verb is running.
            /// </summary>
            public abstract bool SupportsUpgradeWhileRunning { get; }
            public abstract string UpgradeInstallAdviceMessage { get; }
            public abstract string RunUpdateMessage { get; }
            public abstract string UpgradeConfirmCommandMessage { get; }
            public abstract string StartServiceCommandMessage { get; }
            public abstract string WorkingDirectoryBackingRootPath { get; }
            public abstract string DotGVFSRoot { get; }

            public abstract string GVFSBinDirectoryPath { get; }

            public abstract string GVFSBinDirectoryName { get; }

            public abstract string GVFSExecutableName { get; }


            /// <summary>
            /// Different platforms can have different requirements
            /// around which processes can block upgrade. For example,
            /// on Windows, we will block upgrade if any GVFS commands
            /// are running, but on POSIX platforms, we relax this
            /// constraint to allow upgrade to run while the upgrade
            /// command is running. Another example is that
            /// Non-windows platforms do not block upgrade when bash
            /// is running.
            /// </summary>
            public abstract HashSet<string> UpgradeBlockingProcesses { get; }

            public abstract bool CaseSensitiveFileSystem { get; }

            public StringComparison PathComparison
            {
                get
                {
                    return this.CaseSensitiveFileSystem ?
                        StringComparison.Ordinal :
                        StringComparison.OrdinalIgnoreCase;
                }
            }

            public StringComparer PathComparer
            {
                get
                {
                    return this.CaseSensitiveFileSystem ?
                        StringComparer.Ordinal :
                        StringComparer.OrdinalIgnoreCase;
                }
            }

            public string GVFSHooksExecutableName
            {
                get { return "GVFS.Hooks" + this.ExecutableExtension; }
            }

            public string GVFSReadObjectHookExecutableName
            {
                get { return "GVFS.ReadObjectHook" + this.ExecutableExtension; }
            }

            public string GVFSVirtualFileSystemHookExecutableName
            {
                get { return "GVFS.VirtualFileSystemHook" + this.ExecutableExtension; }
            }

            public string GVFSPostIndexChangedHookExecutableName
            {
                get { return "GVFS.PostIndexChangedHook" + this.ExecutableExtension; }
            }

            public string MountExecutableName
            {
                get { return "GVFS.Mount" + this.ExecutableExtension; }
            }
        }

        public class UnderConstructionFlags
        {
            public UnderConstructionFlags(
                bool supportsGVFSUpgrade = true,
                bool supportsGVFSConfig = true,
                bool supportsNuGetEncryption = true,
                bool supportsNuGetVerification = true)
            {
                this.SupportsGVFSUpgrade = supportsGVFSUpgrade;
                this.SupportsGVFSConfig = supportsGVFSConfig;
                this.SupportsNuGetEncryption = supportsNuGetEncryption;
                this.SupportsNuGetVerification = supportsNuGetVerification;
            }

            public bool SupportsGVFSUpgrade { get; }
            public bool SupportsGVFSConfig { get; }
            public bool SupportsNuGetEncryption { get; }
            public bool SupportsNuGetVerification { get; }
        }
    }
}
