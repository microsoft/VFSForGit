using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Platform.Windows;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class ProcessHelperTests
    {
        private const string LocationOutputVariable = "GVFS_UNITTESTS_PROCESS_LOCATION_OUTPUT";

        [TestCase]
        public void RunClosesStandardInputOfTheChild()
        {
            // With no file arguments, findstr reads standard input until end-of-file.
            string findstr = Path.Combine(Environment.SystemDirectory, "findstr.exe");
            Task<ProcessResult> run = Task.Run(() => ProcessHelper.Run(findstr, "gvfs"));

            run.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue("findstr waited for standard input");
            run.Result.ExitCode.ShouldEqual(1);
        }

        [TestCase]
        public void ProcessStartedThroughAJunctionUsesTheJunctionTarget()
        {
            // An installed GVFS process is started through {app}\Current. It must
            // keep using its own version's binaries, and the hooks it installs
            // must point at them, after Current is retargeted.
            string realDirectory = Path.GetDirectoryName(Environment.ProcessPath);
            string root = Path.Combine(Path.GetTempPath(), "GVFS.ProcessHelperTests", Guid.NewGuid().ToString("N"));
            string junction = Path.Combine(root, "Current");
            string output = Path.Combine(root, "location.txt");
            Directory.CreateDirectory(root);

            try
            {
                DirectoryJunction.TryCreateOrUpdate(junction, realDirectory, out string error).ShouldBeTrue(error);

                ProcessStartInfo startInfo = new ProcessStartInfo(Path.Combine(junction, Path.GetFileName(Environment.ProcessPath)))
                {
                    Arguments = $"--test={typeof(ProcessHelperTests).FullName}.{nameof(this.WriteProcessLocation)}",
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                startInfo.Environment[LocationOutputVariable] = output;

                using (Process process = Process.Start(startInfo))
                {
                    Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
                    Task<string> standardError = process.StandardError.ReadToEndAsync();
                    process.WaitForExit((int)TimeSpan.FromMinutes(2).TotalMilliseconds).ShouldBeTrue("The child test run did not finish");
                    File.Exists(output).ShouldBeTrue($"The child test run wrote nothing:{Environment.NewLine}{standardOutput.Result}{standardError.Result}");
                }

                string[] lines = File.ReadAllLines(output);
                lines.Length.ShouldEqual(2);
                string.Equals(lines[0], realDirectory, StringComparison.OrdinalIgnoreCase)
                    .ShouldBeTrue($"The process location is '{lines[0]}', not '{realDirectory}'");

                string expectedHook = Path.Combine(realDirectory, GVFSPlatform.Instance.Constants.GVFSHooksExecutableName);
                (lines[1].IndexOf(expectedHook, StringComparison.OrdinalIgnoreCase) >= 0)
                    .ShouldBeTrue($"The hooks point at '{lines[1]}', not '{expectedHook}'");
            }
            finally
            {
                if (Directory.Exists(junction))
                {
                    Directory.Delete(junction);
                }

                Directory.Delete(root, recursive: true);
            }
        }

        [TestCase]
        public void WriteProcessLocation()
        {
            // ProcessStartedThroughAJunctionUsesTheJunctionTarget runs this test in
            // a process that it starts through a junction, with the variable set.
            string output = Environment.GetEnvironmentVariable(LocationOutputVariable);
            if (string.IsNullOrEmpty(output))
            {
                Assert.Pass($"{LocationOutputVariable} is not set");
            }

            File.WriteAllLines(
                output,
                new[]
                {
                    ProcessHelper.GetCurrentProcessLocation(),
                    HooksInstaller.MergeHooksData(Array.Empty<string>(), "pre-command.hooks", GVFSConstants.DotGit.Hooks.PreCommandHookName),
                });
        }
    }
}
