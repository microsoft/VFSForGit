using GVFS.Common;
using GVFS.Common.Tracing;
using GVFS.PlatformLoader;
using GVFS.Platform.Windows;
using GVFS.Service.Handlers;
using GVFS.Service.Updates;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;

namespace GVFS.Service
{
    public static class Program
    {
        private const string ConsoleFlag = "--console";
        private const string SetCurrentVersionFlag = "--set-current-version";
        private const string RemoveFlatInstallFlag = "--remove-flat-install";
        private const string RunUpdateFlag = "--run-update";

        public static void Main(string[] args)
        {
            GVFSPlatformLoader.Initialize();

            AppDomain.CurrentDomain.UnhandledException += UnhandledExceptionHandler;

            if (args.Any(arg => arg.Equals(RunUpdateFlag, StringComparison.OrdinalIgnoreCase)))
            {
                Environment.Exit(RunUpdate(args));
                return;
            }

            int setCurrentVersionIndex = Array.FindIndex(
                args,
                arg => arg.Equals(SetCurrentVersionFlag, StringComparison.OrdinalIgnoreCase));

            if (setCurrentVersionIndex >= 0)
            {
                Environment.Exit(SetCurrentVersion(args, setCurrentVersionIndex));
            }
            else if (args.Any(arg => arg.Equals(RemoveFlatInstallFlag, StringComparison.OrdinalIgnoreCase)))
            {
                Environment.Exit(RemoveFlatInstall());
            }
            else if (args.Any(arg => arg.Equals(ConsoleFlag, StringComparison.OrdinalIgnoreCase)))
            {
                RunAsConsoleApp(args);
            }
            else
            {
                using (JsonTracer tracer = new JsonTracer(GVFSConstants.Service.ServiceName, GVFSConstants.Service.ServiceName))
                {
                    using (GVFSService service = new GVFSService(tracer))
                    {
                        // This will fail with a popup from a command prompt. To install as a service, run:
                        // %windir%\Microsoft.NET\Framework64\v4.0.30319\installutil GVFS.Service.exe
                        ServiceBase.Run(service);
                    }
                }
            }
        }

        private static int RunUpdate(string[] args)
        {
            using (JsonTracer tracer = new JsonTracer("GVFS.Update", "GVFS.Update"))
            {
                try
                {
                    if (args.Length != 2 || !args[0].Equals(RunUpdateFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("--run-update requires exactly one protected attempt ID.");
                    }

                    Guid id = RunUpdateHandler.ParseAttemptId(args[1]);
                    using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    {
                        if (!identity.IsSystem)
                        {
                            throw new UnauthorizedAccessException("--run-update requires the SYSTEM service identity.");
                        }
                    }

                    using (ProtectedDirectory logs = ProtectedDirectory.OpenExisting(SecurePackageStaging.MachineRootPath))
                    using (FileStream logLease = logs.OpenFile(
                        "attempt-" + id.ToString("N") + ".helper.log",
                        FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite))
                    {
                        tracer.AddLogFileEventListener(
                            logs.GetChildPath("attempt-" + id.ToString("N") + ".helper.log"), EventLevel.Verbose, Keywords.Any);
                        return new UpdateCoordinator(tracer).RunHelper(id);
                    }
                }
                catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error))
                {
                    tracer.RelatedError(new EventMetadata { { "Exception", error.ToString() } }, "The independent update helper failed.");
                    using (EventLog log = new EventLog("Application"))
                    {
                        log.Source = "Application";
                        log.WriteEntry(
                            $"GVFS update helper failed ({error.GetType().Name}, 0x{error.HResult:X8}). " +
                            "An administrator can inspect the protected update helper log.",
                            EventLogEntryType.Error);
                    }

                    return 1;
                }
            }
        }

        /// <summary>
        /// Applies the versioned install layout for the installer: copy a flat
        /// install into its version directory, then point <c>{app}\Current</c> at
        /// the given version. The flat install is left in place until the installer
        /// has moved the service registration off it; see
        /// <see cref="RemoveFlatInstall"/>.
        /// </summary>
        /// <returns>0 on success, 1 on failure.</returns>
        private static int SetCurrentVersion(string[] args, int flagIndex)
        {
            if (flagIndex + 1 >= args.Length)
            {
                Console.Error.WriteLine($"{SetCurrentVersionFlag} requires a version.");
                return 1;
            }

            string version = args[flagIndex + 1];

            if (!InstallLayout.IsValidVersionDirectoryName(version))
            {
                Console.Error.WriteLine($"'{version}' is not a valid version.");
                return 1;
            }

            // This mode retargets the junction that PATH and the service resolve
            // GVFS binaries through, so it is only for the elevated installer.
            if (!GVFSPlatform.Instance.IsElevated())
            {
                Console.Error.WriteLine($"{SetCurrentVersionFlag} must be run elevated.");
                return 1;
            }

            string installRoot = InstallLayout.GetInstallRoot(Configuration.AssemblyPath);

            Console.WriteLine($"Applying install layout for version {version} in '{installRoot}'");

            if (!InstallLayout.TryApplyLayout(installRoot, version, Console.WriteLine, out string errorMessage))
            {
                Console.Error.WriteLine($"Could not apply the install layout: {errorMessage}");
                return 1;
            }

            Console.WriteLine("Install layout applied.");
            return 0;
        }

        /// <summary>
        /// Deletes the payload of a legacy flat install that
        /// <see cref="SetCurrentVersion"/> already copied into its version
        /// directory. The installer runs this after the service registration points
        /// at a version directory. Deletion is best effort, so this mode fails only
        /// when it cannot run at all.
        /// </summary>
        /// <returns>0 when the removal ran, 1 when it could not run.</returns>
        private static int RemoveFlatInstall()
        {
            if (!GVFSPlatform.Instance.IsElevated())
            {
                Console.Error.WriteLine($"{RemoveFlatInstallFlag} must be run elevated.");
                return 1;
            }

            string installRoot = InstallLayout.GetInstallRoot(Configuration.AssemblyPath);
            Console.WriteLine($"Removing the flat install in '{installRoot}'");
            FlatInstallMigration.RemoveFlatInstall(installRoot, GetRegisteredServiceImagePath(), Console.WriteLine);
            return 0;
        }

        /// <summary>
        /// Returns the binary that the service control manager starts for the GVFS
        /// service, or <c>null</c> when it cannot be read.
        /// </summary>
        private static string GetRegisteredServiceImagePath()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{GVFSConstants.Service.ServiceName}"))
                {
                    string imagePath = key?.GetValue("ImagePath") as string;
                    if (string.IsNullOrWhiteSpace(imagePath))
                    {
                        return null;
                    }

                    // The installer registers the quoted path of the binary with no
                    // arguments.
                    return Environment.ExpandEnvironmentVariables(imagePath.Trim().Trim('"'));
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Could not read the service registration: {e.Message}");
                return null;
            }
        }

        private static void RunAsConsoleApp(string[] args)
        {
            using (JsonTracer tracer = new JsonTracer(GVFSConstants.Service.ServiceName, GVFSConstants.Service.ServiceName))
            {
                using (GVFSService service = new GVFSService(tracer))
                {
                    service.RunInConsoleMode(args);
                }
            }
        }

        private static void UnhandledExceptionHandler(object sender, UnhandledExceptionEventArgs e)
        {
            using (EventLog eventLog = new EventLog("Application"))
            {
                eventLog.Source = "Application";
                eventLog.WriteEntry(
                    "Unhandled exception in GVFS.Service: " + e.ExceptionObject.ToString(),
                    EventLogEntryType.Error);
            }
        }
    }
}