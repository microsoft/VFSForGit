using GVFS.Common;
using GVFS.Platform.Windows;
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace GVFS.Service.Updates
{
    internal interface IUpdateOperations
    {
        (int ProcessId, DateTimeOffset Birth) LaunchHelper(Guid attemptId);
        int Install(UpdateAttempt attempt);
        void VerifyInstallation(UpdateAttempt attempt);
        bool IsHelperAlive(int processId, DateTimeOffset birth);
    }

    internal sealed class WindowsUpdateOperations : IUpdateOperations
    {
        internal static readonly string[] SignedExecutables =
        {
            "GitHooksLoader.exe", "GVFS.exe", "GVFS.Hooks.exe", "GVFS.Mount.exe",
            "GVFS.PostIndexChangedHook.exe", "GVFS.ReadObjectHook.exe", "GVFS.Service.exe",
            "GVFS.VirtualFileSystemHook.exe"
        };
        private readonly string installRoot;

        public WindowsUpdateOperations(string installRoot)
        {
            this.installRoot = installRoot;
        }

        public (int ProcessId, DateTimeOffset Birth) LaunchHelper(Guid attemptId)
        {
            string payload = this.GetCurrentProcessPayload();
            this.VerifyCurrent(payload);
            ServiceImage.VerifyRunning(Path.Combine(payload, "GVFS.Service.exe"), Environment.ProcessId);
            return UpdateProcess.LaunchHelper(Path.Combine(payload, "GVFS.Service.exe"), payload, attemptId);
        }

        public bool IsHelperAlive(int processId, DateTimeOffset birth)
        {
            return ProcessHandleHelper.IsSameProcessAlive(processId, birth);
        }

        public int Install(UpdateAttempt attempt)
        {
            this.GetCurrentProcessPayload();
            using (AuthorizedPackage package = new InstallerVerifier(this.installRoot).VerifyStaged(
                attempt.PackageId, UpdateRecordStore.ParseVersion(attempt.ExpectedVersion)))
            {
                // Reopening retains the protected file and exclusive package lease
                // until the installer exits. Retention is not authorization.
                return RunInstaller(
                    InstallerLock.Acquire,
                    () =>
                    {
                        this.VerifyCurrent(ProcessHelper.GetCurrentProcessLocation());
                        EnsureVersionAbsent(this.installRoot, attempt.ExpectedVersion);
                    },
                    () => RunInstallerProcess(CreateInstallerStartInfo(package.Path, package.WorkingDirectory, attempt.InstallerLogPath), Process.Start));
            }
        }

        internal static int RunInstaller(Func<IDisposable> acquire, Action preflight, Func<int> execute)
        {
            using (IDisposable installation = acquire())
            {
                preflight();
            }

            // Setup takes the same mutex. Never hold it while waiting for Setup.
            return execute();
        }

        internal static int RunInstallerProcess(ProcessStartInfo start, Func<ProcessStartInfo, Process> startProcess)
        {
            using (Process installer = startProcess(start))
            {
                if (installer == null)
                {
                    throw new InvalidOperationException("The update installer did not start.");
                }

                try
                {
                    installer.WaitForExit();
                    return installer.ExitCode;
                }
                catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error))
                {
                    throw new UpdateExecutionUncertainException(
                        "The installer started, but its exit code could not be read. An administrator must inspect the update log.", error);
                }
            }
        }

        public void VerifyInstallation(UpdateAttempt attempt)
        {
            if (attempt.InstallerExitCode != 0)
            {
                throw new InvalidOperationException("The installer did not exit with code zero.");
            }

            string expected = InstallLayout.GetVersionDirectory(this.installRoot, attempt.ExpectedVersion);
            string running = this.GetCurrentProcessPayload();
            VerifyInstalledPayload(
                expected, running, attempt.ExpectedVersion, typeof(Program).Assembly.GetName().Version,
                InstallerLock.Acquire,
                () =>
                {
                    this.VerifyCurrent(expected);
                    ServiceImage.VerifyRunning(Path.Combine(expected, "GVFS.Service.exe"), Environment.ProcessId);
                },
                () => VerifyPayload(expected, attempt.ExpectedVersion, VerifySignature));
        }

        internal static void VerifyInstalledPayload(
            string expected, string running, string version, Version runningCode,
            Func<IDisposable> acquire, Action verifyIdentity, Action verifyPayload)
        {
            if (!string.Equals(running, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The running service is not the expected version.");
            }

            VerifyRunningVersion(version, runningCode);

            using (IDisposable installation = acquire())
            {
                verifyIdentity();
            }

            // Online trust must not hold the installer's mutex. Recheck the
            // serialized identity snapshot after all signatures pass.
            verifyPayload();
            using (IDisposable installation = acquire())
            {
                verifyIdentity();
            }
        }

        internal static ProcessStartInfo CreateInstallerStartInfo(string installer, string directory, string log)
        {
            ProcessStartInfo start = new ProcessStartInfo(installer)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = directory
            };
            start.ArgumentList.Add("/VERYSILENT");
            start.ArgumentList.Add("/SUPPRESSMSGBOXES");
            start.ArgumentList.Add("/STAGEIFMOUNTED=true");
            start.ArgumentList.Add("/LOG=" + log);
            return start;
        }

        internal static void EnsureVersionAbsent(string installRoot, string version)
        {
            UpdateRecordStore.ParseVersion(version);
            ProtectedDirectory.GetCanonicalPath(InstallLayout.GetVersionsDirectory(installRoot), null);
            string path = InstallLayout.GetVersionDirectory(installRoot, version);
            try
            {
                File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }

            throw new InvalidOperationException(
                $"Version {version} already exists. Run the installer directly as an administrator for a repair.");
        }

        internal static void VerifyPayload(string directory, string version, Action<string, FileStream> verifySignature)
        {
            foreach (string name in SignedExecutables)
            {
                string path = Path.Combine(directory, name);
                using (FileStream binary = LocalPackageFile.OpenRead(path))
                {
                    verifySignature(path, binary);
                    if (!string.Equals(InstallLayout.GetBinaryVersion(path), version, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"The signed payload file '{name}' does not match version {version}.");
                    }
                }
            }
        }

        internal static void VerifyRunningVersion(string expected, Version running)
        {
            if (running != UpdateRecordStore.ParseVersion(expected))
            {
                throw new InvalidOperationException("The running service code is not the expected version.");
            }
        }

        internal static void VerifySignature(string path, FileStream file)
        {
            using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(path, file.SafeFileHandle))
            {
                if (!AuthenticodeVerifier.IsMicrosoftPublisher(certificate))
                {
                    throw new CryptographicException("A payload executable is not signed by Microsoft Corporation.");
                }
            }

            try
            {
                using (PEReader image = new PEReader(file, PEStreamOptions.LeaveOpen))
                {
                    Machine expected = PackageAuthorizationPolicy.GetProcessArchitecture() switch
                    {
                        PackageArchitecture.X64 => Machine.Amd64,
                        PackageArchitecture.Arm64 => Machine.Arm64,
                        _ => throw new InvalidOperationException("The service architecture is not supported.")
                    };
                    if (image.PEHeaders.CoffHeader.Machine != expected)
                    {
                        throw new InvalidDataException("A signed payload executable has the wrong architecture.");
                    }
                }
            }
            catch (BadImageFormatException error)
            {
                throw new InvalidDataException("A signed payload executable is not a valid PE image.", error);
            }
        }

        private string GetCurrentProcessPayload()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                if (!identity.IsSystem)
                {
                    throw new UnauthorizedAccessException("The update helper requires the SYSTEM service identity.");
                }
            }

            string directory = ProcessHelper.GetCurrentProcessLocation();
            string version = Path.GetFileName(directory);
            UpdateRecordStore.ParseVersion(version);
            ProtectedDirectory.GetCanonicalPath(directory, null);
            if (!string.Equals(directory, InstallLayout.GetVersionDirectory(this.installRoot, version), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The update helper must run from an installed protected version.");
            }

            return directory;
        }

        private void VerifyCurrent(string expected)
        {
            VerifyCurrentTarget(this.installRoot, expected);
        }

        internal static void VerifyCurrentTarget(string installRoot, string expected, SecurityIdentifier additionalTrustedOwner = null)
        {
            ProtectedDirectory.GetCanonicalPath(expected, additionalTrustedOwner);
            if (!DirectoryJunction.TryGetTarget(
                InstallLayout.GetCurrentJunctionPath(installRoot),
                handle => ProtectedDirectory.VerifyPublicDirectory(handle, additionalTrustedOwner),
                out string current, out string error) ||
                !string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Current does not point at the intended protected version: " + error);
            }
        }
    }

    internal sealed class UpdateExecutionUncertainException : IOException
    {
        public UpdateExecutionUncertainException(string message, Exception cause) : base(message, cause)
        {
        }
    }
}
