using GVFS.Common.Sparse;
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
        [TestCase("does not stay", "set", "A")]
        [TestCase("does not stay", "add", "A")]
        [TestCase("manages the Git config that this command changes", "init", "--cone")]
        [TestCase("applies the cone to the index itself", "reapply")]
        [TestCase("does not turn off the sparse index of VFS for Git", "disable")]
        public void SubcommandsThatChangeTheConeStopWhenTheSparseIndexIsOn(string reason, params string[] arguments)
        {
            string[] message = GetStopMessage(arguments, SparseIndexMode.On, featureFlag: false, out int recordReads, out int flagReads);

            message.ShouldNotBeNull();
            recordReads.ShouldEqual(1);
            flagReads.ShouldEqual(0, "The state file decides, so a flag that was removed by hand does not stop the guard");
            message[0].ShouldContain($"Error: VFS for Git stopped 'git sparse-checkout {arguments[0]}'", "(the sparse index is on)");
            message[1].ShouldContain(reason);
            message.ShouldContain(line => line == "To turn the sparse index off, run 'gvfs sparse-index --disable'.");
            message.ShouldContain(line => line.Contains("'git sparse-checkout list'"));
        }

        [TestCase("set", "A")]
        [TestCase("disable")]
        public void SubcommandsThatChangeTheConeStopWhenTheFlagWasSetByHand(params string[] arguments)
        {
            string[] message = GetStopMessage(arguments, SparseIndexMode.Off, featureFlag: true, out _, out int flagReads);

            message.ShouldNotBeNull();
            flagReads.ShouldEqual(1);
            message[0].ShouldContain($"'git sparse-checkout {arguments[0]}'", "gvfs.auto-sparse-index is true, but the sparse index is off for this enlistment");
            string.Join("\n", message).ShouldContain("'gvfs sparse-index --enable'", "'git config --unset gvfs.auto-sparse-index'", "'gvfs sparse-index --disable'");
        }

        [TestCase("set", "A")]
        [TestCase("add", "A")]
        [TestCase("init")]
        [TestCase("reapply")]
        [TestCase("disable")]
        public void NothingStopsWhenTheSparseIndexIsOff(params string[] arguments)
        {
            GetStopMessage(arguments, SparseIndexMode.Off, featureFlag: false, out _, out _).ShouldBeNull();
        }

        [TestCase("set")]
        [TestCase("disable")]
        public void SubcommandsThatChangeTheConeStopWhenTheFlagCannotBeRead(string subcommand)
        {
            string[] message = GetStopMessage(new[] { subcommand }, SparseIndexMode.Off, featureFlag: null, out _, out _);

            message.ShouldNotBeNull();
            message[0].ShouldContain($"'git sparse-checkout {subcommand}'", "cannot read gvfs.auto-sparse-index");
        }

        [TestCase("set")]
        [TestCase("disable")]
        public void SubcommandsThatChangeTheConeStopWhenTheStateFileCannotBeRead(string subcommand)
        {
            string[] message = GetStopMessage(new[] { subcommand }, SparseIndexMode.Unreadable, featureFlag: false, out _, out int flagReads);

            message.ShouldNotBeNull();
            flagReads.ShouldEqual(0);
            message[0].ShouldContain($"'git sparse-checkout {subcommand}'", "cannot read the sparse-index state of this enlistment");
            message.ShouldContain(line => line.Contains("'gvfs sparse-index --status'"));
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
        public void OtherArgumentsRunWithoutARead(params string[] arguments)
        {
            GetStopMessage(arguments, SparseIndexMode.On, featureFlag: true, out int recordReads, out int flagReads).ShouldBeNull();
            recordReads.ShouldEqual(0);
            flagReads.ShouldEqual(0);
        }

        [TestCase]
        public void NoSubcommandRunsWithoutARead()
        {
            GetStopMessage(new string[0], SparseIndexMode.On, featureFlag: true, out int recordReads, out int flagReads).ShouldBeNull();
            recordReads.ShouldEqual(0);
            flagReads.ShouldEqual(0);
        }

        [TestCase]
        public void GlobalOptionsBeforeTheCommandDoNotChangeTheResult()
        {
            string[] args = { "pre-command", "-C", "sub", "-c", "core.x=y", "sparse-checkout", "set", "A", "--git-pid=1" };

            SparseCheckoutCommandGuard.GetStopMessage(args, () => SparseIndexMode.On, () => false).ShouldNotBeNull();
        }

        [TestCase("status")]
        [TestCase("add")]
        [TestCase("git-sparse-checkout-helper")]
        public void OtherCommandsRunWithoutARead(string command)
        {
            int reads = 0;
            string[] args = { "pre-command", command, "set", "--git-pid=1" };

            SparseCheckoutCommandGuard.GetStopMessage(args, () => { reads++; return SparseIndexMode.On; }, () => { reads++; return true; }).ShouldBeNull();
            reads.ShouldEqual(0);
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
            using (System.Diagnostics.Process process = git.GetGitProcess(git.Command, workingDirectory: null, dotGitDirectory: null, useReadObjectHook: true, gitObjectsDirectory: null, usePreCommandHook: git.UsePreCommandHook))
            {
                process.StartInfo.EnvironmentVariables["COMMAND_HOOK_LOCK"].ShouldEqual("true");
            }
        }

        [TestCase(true)]
        [TestCase(null)]
        public void NothingStopsInALinkedWorktree(bool? featureFlag)
        {
            // The shared flag shows through when config.worktree does not set it. The guard does
            // not read the state file of the primary.
            int reads = 0;
            SparseCheckoutCommandGuard.GetStopMessage(
                new[] { "pre-command", "sparse-checkout", "set", "A", "--git-pid=1234" },
                () => { reads++; return SparseIndexMode.On; },
                () => { reads++; return featureFlag; },
                linkedWorktree: true).ShouldBeNull();
            reads.ShouldEqual(0);
        }

        private static string[] GetStopMessage(string[] arguments, SparseIndexMode record, bool? featureFlag, out int recordReads, out int flagReads)
        {
            int records = 0;
            int flags = 0;
            List<string> args = new List<string> { "pre-command", "sparse-checkout" };
            args.AddRange(arguments);
            args.Add("--git-pid=1234");

            string[] message = SparseCheckoutCommandGuard.GetStopMessage(
                args.ToArray(),
                () => { records++; return record; },
                () => { flags++; return featureFlag; });
            recordReads = records;
            flagReads = flags;
            return message;
        }

        private sealed class RecordingGitProcess : GVFS.Common.Git.GitProcess
        {
            public RecordingGitProcess()
                : base(@"mock:\git\git.exe", @"mock:\repo\src")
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
