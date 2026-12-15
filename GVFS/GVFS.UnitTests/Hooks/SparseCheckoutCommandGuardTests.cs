using GVFS.Hooks;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;

namespace GVFS.UnitTests.Hooks
{
    [TestFixture]
    public class SparseCheckoutCommandGuardTests
    {
        [TestCase("set", "A")]
        [TestCase("add", "A")]
        [TestCase("init", "--cone")]
        [TestCase("reapply")]
        [TestCase("disable")]
        public void SubcommandsThatChangeTheConeStopWhenTheFeatureIsOn(params string[] arguments)
        {
            string[] message = GetStopMessage(arguments, featureFlag: true, out int flagReads);

            message.ShouldNotBeNull();
            flagReads.ShouldEqual(1);
            message[0].ShouldContain($"'git sparse-checkout {arguments[0]}'", "gvfs.auto-sparse-index is true");
            message.ShouldContain(line => line == SparseCheckoutCommandGuard.TurnOffLine);
            message.ShouldContain(line => line.Contains("'git sparse-checkout list'"));
        }

        [TestCase("set", "A")]
        [TestCase("add", "A")]
        [TestCase("init")]
        [TestCase("reapply")]
        [TestCase("disable")]
        public void NothingStopsWhenTheFeatureIsOff(params string[] arguments)
        {
            GetStopMessage(arguments, featureFlag: false, out _).ShouldBeNull();
        }

        [TestCase("set")]
        [TestCase("disable")]
        public void SubcommandsThatChangeTheConeStopWhenTheFlagCannotBeRead(string subcommand)
        {
            string[] message = GetStopMessage(new[] { subcommand }, featureFlag: null, out _);

            message.ShouldNotBeNull();
            message[0].ShouldContain($"'git sparse-checkout {subcommand}'", "cannot read gvfs.auto-sparse-index");
        }

        [TestCase("list")]
        [TestCase("check-rules", "-z")]
        [TestCase("clean", "-f")]
        [TestCase("future-subcommand")]
        [TestCase("SET")]
        [TestCase("se")]
        [TestCase("--", "set")]
        [TestCase("--end-of-options", "set")]
        [TestCase("-h")]
        public void OtherArgumentsRunWithoutAConfigRead(params string[] arguments)
        {
            GetStopMessage(arguments, featureFlag: true, out int flagReads).ShouldBeNull();
            flagReads.ShouldEqual(0);
        }

        [TestCase]
        public void NoSubcommandRunsWithoutAConfigRead()
        {
            GetStopMessage(new string[0], featureFlag: true, out int flagReads).ShouldBeNull();
            flagReads.ShouldEqual(0);
        }

        [TestCase]
        public void GlobalOptionsBeforeTheCommandDoNotChangeTheResult()
        {
            string[] args = { "pre-command", "-C", "sub", "-c", "core.x=y", "sparse-checkout", "set", "A", "--git-pid=1" };

            SparseCheckoutCommandGuard.GetStopMessage(args, () => true).ShouldNotBeNull();
        }

        [TestCase("status")]
        [TestCase("add")]
        [TestCase("git-sparse-checkout-helper")]
        public void OtherCommandsRunWithoutAConfigRead(string command)
        {
            int flagReads = 0;
            string[] args = { "pre-command", command, "set", "--git-pid=1" };

            SparseCheckoutCommandGuard.GetStopMessage(args, () => { flagReads++; return true; }).ShouldBeNull();
            flagReads.ShouldEqual(0);
        }

        [TestCase]
        public void TheMountsOwnReapplySkipsThePreCommandHook()
        {
            // The guard stops "sparse-checkout reapply" from a user. The mount runs the same
            // command, and Git runs no pre-command hook when COMMAND_HOOK_LOCK is true.
            RecordingGitProcess git = new RecordingGitProcess();

            git.ReapplySparseCheckout();

            git.Command.ShouldContain("sparse-checkout reapply");
            git.UsePreCommandHook.ShouldBeFalse("The mount's reapply must not run the pre-command hook");
            git.GetGitProcess(git.Command, workingDirectory: null, dotGitDirectory: null, useReadObjectHook: true, gitObjectsDirectory: null, usePreCommandHook: git.UsePreCommandHook)
                .StartInfo.EnvironmentVariables["COMMAND_HOOK_LOCK"].ShouldEqual("true");
        }

        private static string[] GetStopMessage(string[] arguments, bool? featureFlag, out int flagReads)
        {
            int reads = 0;
            List<string> args = new List<string> { "pre-command", "sparse-checkout" };
            args.AddRange(arguments);
            args.Add("--git-pid=1234");

            string[] message = SparseCheckoutCommandGuard.GetStopMessage(args.ToArray(), () => { reads++; return featureFlag; });
            flagReads = reads;
            return message;
        }

        private sealed class RecordingGitProcess : GVFS.Common.Git.GitProcess
        {
            public RecordingGitProcess()
                : base(@"C:\not-run\git.exe", @"C:\repo\src")
            {
            }

            public string Command { get; private set; }

            public bool UsePreCommandHook { get; private set; }

            protected override Result InvokeGitImpl(
                string command,
                string workingDirectory,
                string dotGitDirectory,
                bool useReadObjectHook,
                Action<System.IO.StreamWriter> writeStdIn,
                Action<string> parseStdOutLine,
                int timeoutMs,
                string gitObjectsDirectory = null,
                bool usePreCommandHook = true,
                Action<string> parseStdOutToken = null,
                bool mayRequireAuth = false,
                bool? hasVisibleConsoleWindow = null)
            {
                this.Command = command;
                this.UsePreCommandHook = usePreCommandHook;
                return new Result(string.Empty, string.Empty, 0);
            }
        }
    }
}
