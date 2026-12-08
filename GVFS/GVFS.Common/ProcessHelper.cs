using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace GVFS.Common
{
    public static class ProcessHelper
    {
        private static readonly Lazy<string> CurrentProcessPath = new Lazy<string>(GetCurrentProcessPath);
        private static string currentProcessVersion = null;
        private static string currentProcessArchitecture = null;

        public static ProcessStartInfo CreateGitStartInfo(string gitBinPath)
        {
            ProcessStartInfo processInfo = new ProcessStartInfo(gitBinPath);

            // GVFS parses English Git diagnostics. The C locale also disables LANGUAGE overrides.
            processInfo.Environment["LC_ALL"] = "C";
            return processInfo;
        }

        public static ProcessResult RunGit(string gitBinPath, string args, bool redirectOutput = true)
        {
            return RunWithArguments(CreateGitStartInfo(gitBinPath), args, redirectOutput);
        }

        public static ProcessResult Run(string programName, string args, bool redirectOutput = true)
        {
            return RunWithArguments(new ProcessStartInfo(programName), args, redirectOutput);
        }

        /// <summary>
        /// Returns the directory of the running executable, with junctions
        /// resolved. A process started through <c>{app}\Current</c> gets the
        /// version directory it was loaded from, so it keeps finding its own
        /// version's siblings after <c>Current</c> is retargeted.
        /// </summary>
        public static string GetCurrentProcessLocation()
        {
            string processPath = CurrentProcessPath.Value;
            if (!string.IsNullOrEmpty(processPath))
            {
                return Path.GetDirectoryName(processPath);
            }

            return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        }

        /// <summary>
        /// Returns the full path of the running executable, with junctions
        /// resolved. Use it to start another instance of the same version; see
        /// <see cref="GetCurrentProcessLocation"/>.
        /// </summary>
        public static string GetCurrentProcessExecutablePath()
        {
            return CurrentProcessPath.Value;
        }

        public static string GetEntryClassName()
        {
            // AppDomain.FriendlyName is reliable even when Assembly.GetEntryAssembly() returns null.
            string friendlyName = AppDomain.CurrentDomain.FriendlyName;
            if (!string.IsNullOrEmpty(friendlyName))
            {
                return Path.GetFileNameWithoutExtension(friendlyName);
            }

            Assembly assembly = Assembly.GetEntryAssembly();
            if (assembly == null)
            {
                assembly = Assembly.GetExecutingAssembly();
            }

            return assembly.GetName().Name;
        }

        public static string GetCurrentProcessVersion()
        {
            if (currentProcessVersion == null)
            {
                string processPath = CurrentProcessPath.Value;
                if (!string.IsNullOrEmpty(processPath))
                {
                    FileVersionInfo fileVersionInfo = FileVersionInfo.GetVersionInfo(processPath);
                    currentProcessVersion = fileVersionInfo.ProductVersion;
                }
                else
                {
                    currentProcessVersion = "0.0.0.0";
                }
            }

            return currentProcessVersion;
        }

        /// <summary>
        /// Returns the architecture of the running process as a .NET RID-style
        /// lowercase string (e.g. "x64", "arm64"). Used by telemetry so each
        /// emitted event records which native build is running, which lets us
        /// distinguish ARM64-native installs from x64-under-Prism installs in
        /// downstream analysis.
        /// </summary>
        public static string GetCurrentProcessArchitecture()
        {
            if (currentProcessArchitecture == null)
            {
                currentProcessArchitecture = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => "x64",
                    Architecture.Arm64 => "arm64",
                    Architecture.X86 => "x86",
                    Architecture.Arm => "arm",
                    _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                };
            }

            return currentProcessArchitecture;
        }

        public static bool IsDevelopmentVersion()
        {
            // Official CI builds use version numbers where major > 0.
            // Development builds always start with 0.
            string version = ProcessHelper.GetCurrentProcessVersion();
            return version.StartsWith("0.");
        }

        public static string GetProgramLocation(string programLocaterCommand, string processName)
        {
            ProcessResult result = ProcessHelper.Run(programLocaterCommand, processName);
            if (result.ExitCode != 0)
            {
                return null;
            }

            string firstPath =
                string.IsNullOrWhiteSpace(result.Output)
                ? null
                : result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (firstPath == null)
            {
                return null;
            }

            try
            {
                return Path.GetDirectoryName(firstPath);
            }
            catch (IOException)
            {
                return null;
            }
        }

        public static ProcessResult Run(ProcessStartInfo processInfo, string errorMsgDelimeter = "\r\n", object executionLock = null)
        {
            using (Process executingProcess = new Process())
            {
                string output = string.Empty;
                string errors = string.Empty;

                // From https://msdn.microsoft.com/en-us/library/system.diagnostics.process.standardoutput.aspx
                // To avoid deadlocks, use asynchronous read operations on at least one of the streams.
                // Do not perform a synchronous read to the end of both redirected streams.
                executingProcess.StartInfo = processInfo;
                executingProcess.ErrorDataReceived += (sender, args) =>
                {
                    if (args.Data != null)
                    {
                        errors = errors + args.Data + errorMsgDelimeter;
                    }
                };

                if (executionLock != null)
                {
                    lock (executionLock)
                    {
                        output = StartProcess(executingProcess);
                    }
                }
                else
                {
                    output = StartProcess(executingProcess);
                }

                return new ProcessResult(output.ToString(), errors.ToString(), executingProcess.ExitCode);
            }
        }

        /// <summary>
        /// Returns the path of the running executable with junctions resolved.
        /// <see cref="Environment.ProcessPath"/> reports the path that the process
        /// was started with, so for a process started through <c>{app}\Current</c>
        /// it names whichever version the junction points at now. The image name
        /// that Windows records for the process is the resolved path of the file
        /// that was actually loaded.
        /// </summary>
        private static string GetCurrentProcessPath()
        {
            string imagePath = NativeMethods.GetCurrentProcessImagePath();
            if (!string.IsNullOrEmpty(imagePath))
            {
                return imagePath;
            }

            // Environment.ProcessPath can be null in NativeAOT or certain hosting scenarios.
            return Environment.ProcessPath;
        }

        private static ProcessResult RunWithArguments(ProcessStartInfo processInfo, string args, bool redirectOutput)
        {
            processInfo.UseShellExecute = false;
            processInfo.RedirectStandardInput = true;
            processInfo.RedirectStandardOutput = redirectOutput;
            processInfo.RedirectStandardError = redirectOutput;
            processInfo.WindowStyle = ProcessWindowStyle.Hidden;

            // CreateNoWindow=false avoids allocating a hidden conhost.exe per child
            // process. When redirectOutput is true, I/O goes through pipes so no
            // console is needed. When redirectOutput is false, the child inherits the
            // parent's console handles — this works when the parent has a console
            // (e.g., GVFS.Hooks invoked from a terminal), but output is silently lost
            // when the parent has no console (e.g., service context). This is
            // acceptable because CreateNoWindow=true would only send that output to
            // an invisible hidden console instead.
            processInfo.CreateNoWindow = false;
            processInfo.Arguments = args;

            return Run(processInfo);
        }

        private static string StartProcess(Process executingProcess)
        {
            executingProcess.Start();

            // No caller writes to stdin. Close it so that a child that reads stdin, such as
            // git with GIT_CONFIG=-, gets end-of-file instead of waiting forever.
            if (executingProcess.StartInfo.RedirectStandardInput)
            {
                executingProcess.StandardInput.Close();
            }

            if (executingProcess.StartInfo.RedirectStandardError)
            {
                executingProcess.BeginErrorReadLine();
            }

            string output = string.Empty;
            if (executingProcess.StartInfo.RedirectStandardOutput)
            {
                output = executingProcess.StandardOutput.ReadToEnd();
            }

            executingProcess.WaitForExit();

            return output;
        }
    }
}
