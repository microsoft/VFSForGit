using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.FunctionalTests.Tools
{
    public static class ProcessHelper
    {
        private const int CleanupTimeoutMs = 5000;

        /// <summary>
        /// Default timeout in milliseconds for child processes. -1 means infinite.
        /// Set via GVFS_FT_PROCESS_TIMEOUT_SECONDS environment variable (applies to all
        /// ProcessHelper.Run calls) or override per-call via the timeoutMs parameter.
        /// </summary>
        public static int DefaultTimeoutMs { get; set; } = ReadTimeoutFromEnvironment();

        public static ProcessResult Run(string fileName, string arguments)
        {
            return Run(fileName, arguments, workingDirectory: null);
        }

        public static ProcessResult Run(string fileName, string arguments, string workingDirectory, int timeoutMs = -1)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo();
            startInfo.UseShellExecute = false;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.CreateNoWindow = true;
            startInfo.FileName = fileName;
            startInfo.Arguments = arguments;
            if (!string.IsNullOrEmpty(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            return Run(startInfo, timeoutMs: timeoutMs);
        }

        public static ProcessResult Run(
            ProcessStartInfo processInfo,
            string errorMsgDelimeter = "\r\n",
            object executionLock = null,
            Stream inputStream = null,
            int timeoutMs = -1)
        {
            int effectiveTimeout = timeoutMs > 0 ? timeoutMs : DefaultTimeoutMs;

            using Process executingProcess = new Process { StartInfo = processInfo };
            if (executionLock != null)
            {
                lock (executionLock)
                {
                    return StartProcess(executingProcess, inputStream, errorMsgDelimeter, effectiveTimeout);
                }
            }

            return StartProcess(executingProcess, inputStream, errorMsgDelimeter, effectiveTimeout);
        }

        private static ProcessResult StartProcess(Process executingProcess, Stream inputStream, string errorMsgDelimiter, int timeoutMs)
        {
            if (inputStream != null && !executingProcess.StartInfo.RedirectStandardInput)
            {
                throw new InvalidOperationException("Standard input must be redirected to supply an input stream.");
            }

            Stopwatch stopwatch = Stopwatch.StartNew();
            using CancellationTokenSource deadline = new CancellationTokenSource(timeoutMs > 0 ? timeoutMs : Timeout.Infinite);
            if (!executingProcess.Start())
            {
                throw new InvalidOperationException("The child process did not start.");
            }

            using StreamReader standardOutput = executingProcess.StartInfo.RedirectStandardOutput ? executingProcess.StandardOutput : null;
            using StreamReader standardError = executingProcess.StartInfo.RedirectStandardError ? executingProcess.StandardError : null;
            StreamWriter standardInput = inputStream != null ? executingProcess.StandardInput : null;
            using Stream inputPipe = standardInput?.BaseStream;

            Task<string> output = standardOutput?.ReadToEndAsync(deadline.Token) ?? Task.FromResult(string.Empty);
            Task<string> errors = standardError == null
                ? Task.FromResult(string.Empty)
                : ReadErrorsAsync(standardError, errorMsgDelimiter, deadline.Token);
            Task input = standardInput == null
                ? Task.CompletedTask
                : CopyInputAsync(inputStream, standardInput, deadline.Token);
            Task completion = Task.WhenAll(executingProcess.WaitForExitAsync(deadline.Token), output, errors, input);
            try
            {
                // A redirected pipe can remain open after the process exits.
                completion.WaitAsync(deadline.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
            {
                _ = completion.ContinueWith(
                    failed => { _ = failed.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                StopProcess(executingProcess);
                throw new TimeoutException(
                    $"Process timed out after {timeoutMs / 1000}s: {FormatProcessDescription(executingProcess)}",
                    exception);
            }

            if (timeoutMs > 0 && stopwatch.ElapsedMilliseconds > 30_000)
            {
                Console.WriteLine(
                    $"[{DateTime.Now:HH:mm:ss.fff}] [SLOW-PROCESS] {FormatProcessDescription(executingProcess)} " +
                    $"completed in {stopwatch.Elapsed.TotalSeconds:F1}s (timeout: {timeoutMs / 1000}s)");
                Console.Out.Flush();
            }

            return new ProcessResult(output.Result, errors.Result, executingProcess.ExitCode);
        }

        private static async Task<string> ReadErrorsAsync(StreamReader reader, string delimiter, CancellationToken cancellationToken)
        {
            StringBuilder errors = new StringBuilder();
            string line;
            while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) != null)
            {
                errors.Append(line).Append(delimiter);
            }

            return errors.ToString();
        }

        private static async Task CopyInputAsync(Stream source, StreamWriter destination, CancellationToken cancellationToken)
        {
            using (destination)
            {
                await source.CopyToAsync(destination.BaseStream, cancellationToken).ConfigureAwait(false);
            }
        }

        private static void StopProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) when (process.HasExited)
                    {
                    }
                    catch (Exception exception)
                    {
                        LogCleanupWarning($"Failed to kill process tree: {exception}");
                        if (!process.HasExited)
                        {
                            process.Kill();
                        }
                    }
                }

                if (!process.WaitForExit(CleanupTimeoutMs))
                {
                    LogCleanupWarning($"Child process did not exit after termination: {FormatProcessDescription(process)}");
                }
            }
            catch (Exception exception)
            {
                LogCleanupWarning($"Failed to stop child process: {exception}");
            }
        }

        private static void LogCleanupWarning(string message)
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [WARN] {message}");
            Console.Out.Flush();
        }

        private static string FormatProcessDescription(Process process)
        {
            string fileName = process.StartInfo.FileName;
            string args = process.StartInfo.Arguments;
            string workDir = process.StartInfo.WorkingDirectory;
            return $"'{fileName} {args}' (cwd: {workDir})";
        }

        private static int ReadTimeoutFromEnvironment()
        {
            string envValue = Environment.GetEnvironmentVariable("GVFS_FT_PROCESS_TIMEOUT_SECONDS");
            if (!string.IsNullOrEmpty(envValue) && int.TryParse(envValue, out int seconds) && seconds > 0)
            {
                return seconds * 1000;
            }

            return -1;
        }
    }
}
