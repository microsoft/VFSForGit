using GVFS.Common;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FunctionalProcessHelper = GVFS.FunctionalTests.Tools.ProcessHelper;
using FunctionalProcessResult = GVFS.FunctionalTests.Tools.ProcessResult;
using IsolatedTestProcess = GVFS.FunctionalTests.Tools.IsolatedTestProcess;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    [TestFixture]
    public class ProcessHelperTests
    {
        private static readonly string PowerShellPath = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

        [TestCase]
        public void RunClosesStandardInputOfTheChild()
        {
            IsolatedTestProcess.Run(() =>
            {
                // With no file arguments, findstr reads standard input until end-of-file.
                string findstr = Path.Combine(Environment.SystemDirectory, "findstr.exe");
                Task<ProcessResult> run = Task.Run(() => ProcessHelper.Run(findstr, "gvfs"));

                run.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue("findstr waited for standard input");
                run.Result.ExitCode.ShouldEqual(1);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void FunctionalRunTimesOutWhileWaitingForExitOrInheritedStderr(bool inheritStderr)
        {
            IsolatedTestProcess.Run(() =>
            {
                string prefix = "Local\\GVFS.ProcessHelperTests." + Guid.NewGuid().ToString("N");
                using EventWaitHandle release = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".release");
                using EventWaitHandle ready = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".ready");
                using EventWaitHandle finished = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".finished");
                string script =
                    "$ErrorActionPreference = 'Stop';" +
                    $"$release = [Threading.EventWaitHandle]::OpenExisting('{prefix}.release');" +
                    $"$ready = [Threading.EventWaitHandle]::OpenExisting('{prefix}.ready');" +
                    $"$finished = [Threading.EventWaitHandle]::OpenExisting('{prefix}.finished');" +
                    "[Console]::Error.WriteLine('ready');" +
                    "$null = $ready.Set();" +
                    "try { $null = $release.WaitOne(15000) } finally { $null = $finished.Set() }";

                ProcessStartInfo startInfo = CreatePowerShellStartInfo(script);
                startInfo.RedirectStandardOutput = false;
                if (inheritStderr)
                {
                    // START without /wait lets cmd exit while PowerShell holds its stderr pipe open.
                    startInfo.Arguments = $"/d /c start \"\" /b \"{startInfo.FileName}\" {startInfo.Arguments}";
                    startInfo.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                }

                try
                {
                    Assert.Throws<TimeoutException>(() => FunctionalProcessHelper.Run(startInfo, timeoutMs: 5000));
                    // The descendant inherits stderr before its script starts. Allow startup to finish after the helper deadline.
                    ready.WaitOne(inheritStderr ? TimeSpan.FromSeconds(30) : TimeSpan.Zero)
                        .ShouldBeTrue("PowerShell did not reach its release wait.");
                    if (inheritStderr)
                    {
                        finished.WaitOne(0).ShouldBeFalse("The descendant must still hold stderr before release.");
                    }
                }
                finally
                {
                    release.Set();
                    if (inheritStderr && ready.WaitOne(0))
                    {
                        finished.WaitOne(TimeSpan.FromSeconds(5)).ShouldBeTrue("The descendant did not leave its wait after release.");
                    }
                }
            });
        }

        [TestCase]
        public void FunctionalRunPreservesInputOutputAndErrorDelimiter()
        {
            const string Text = "stdin round trip";
            using MemoryStream input = new MemoryStream(Encoding.ASCII.GetBytes(Text));
            ProcessStartInfo startInfo = CreatePowerShellStartInfo(
                "[Console]::Out.Write([Console]::In.ReadToEnd());" +
                "[Console]::Error.Write(\"first`r`n`r`nlast\"); exit 17");
            startInfo.RedirectStandardInput = true;

            FunctionalProcessResult result = FunctionalProcessHelper.Run(startInfo, errorMsgDelimeter: "|", inputStream: input, timeoutMs: 5000);

            result.Output.ShouldEqual(Text);
            result.Errors.ShouldEqual("first||last|");
            result.ExitCode.ShouldEqual(17);
        }

        private static ProcessStartInfo CreatePowerShellStartInfo(string script)
        {
            return new ProcessStartInfo(PowerShellPath)
            {
                Arguments = "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
        }
    }
}
