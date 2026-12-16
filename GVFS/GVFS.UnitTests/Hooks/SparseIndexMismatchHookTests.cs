using GVFS.Hooks;
using GVFS.Tests.Should;
using NUnit.Framework;
using System.Linq;

namespace GVFS.UnitTests.Hooks
{
    [TestFixture]
    public class SparseIndexMismatchHookTests
    {
        private static readonly string[] Mismatch =
        {
            "The sparse index is on for this enlistment, but these Git settings are not true: gvfs.auto-sparse-index.",
            "To keep the sparse index on, run 'gvfs sparse-index --enable'. To turn it off, run 'gvfs sparse-index --disable'.",
        };

        [TestCase("add", "add", "--", "a.txt")]
        [TestCase("commit", "commit", "-a", "-m", "x")]
        [TestCase("checkout", "checkout", "main")]
        [TestCase("reset", "reset", "--", "a.txt")]
        [TestCase("restore", "restore", "--staged", "a.txt")]
        [TestCase("reset", "reset", "-p")]
        [TestCase("reset", "reset", "--pathspec-from-file=-")]
        public void ACommandThatWritesTheIndexOrUnstagesStops(string command, params string[] arguments)
        {
            // An unstage command stops even though no cone is managed: the sparse index can be
            // off with a flag that was set by hand.
            string[] message = SparseIndexMismatchHook.GetMessage(command, HookArgs(arguments), Mismatch, out bool stop);

            stop.ShouldBeTrue();
            message[0].ShouldEqual($"Error: VFS for Git stopped 'git {command}', because the sparse-index settings do not agree. Git did not run the command.");
            message.Skip(1).ShouldMatchInOrder(Mismatch);
        }

        [TestCase("status", "status")]
        [TestCase("log", "log", "-1")]
        [TestCase("diff", "diff")]
        public void AReadOnlyCommandRunsWithAWarning(string command, params string[] arguments)
        {
            string[] message = SparseIndexMismatchHook.GetMessage(command, HookArgs(arguments), Mismatch, out bool stop);

            stop.ShouldBeFalse();
            message[0].ShouldContain("Warning: The sparse-index settings do not agree.", "stops commands that write the index");
            message.Skip(1).ShouldMatchInOrder(Mismatch);
        }

        private static string[] HookArgs(string[] arguments)
        {
            return new[] { "pre-command" }.Concat(arguments).Concat(new[] { "--git-pid=1234" }).ToArray();
        }
    }
}
