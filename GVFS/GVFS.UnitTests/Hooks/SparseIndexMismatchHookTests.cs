using GVFS.Hooks;
using GVFS.Tests.Should;
using NUnit.Framework;
using System.IO;
using System.Linq;
using System.Text;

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

        [TestCase]
        public void ACommandThatWritesTheIndexStops()
        {
            this.CommandStops(ConeCommandKind.WritesIndex);
        }

        [TestCase]
        public void ACommandThatUnstagesStops()
        {
            this.CommandStops(ConeCommandKind.Unstage);
        }

        [TestCase]
        public void AReadOnlyCommandRunsWithAWarning()
        {
            string[] message = SparseIndexMismatchHook.GetMessage(ConeCommandKind.Other, "status", Mismatch, out bool stop);

            stop.ShouldBeFalse();
            message[0].ShouldContain("Warning: The sparse-index settings do not agree.", "stops commands that write the index");
            message.Skip(1).ShouldMatchInOrder(Mismatch);
        }

        [TestCase]
        public void TheLinesOfTheFileAreTheMessage()
        {
            byte[] content = Encoding.UTF8.GetBytes(string.Join("\r\n", Mismatch) + "\r\n\r\n");

            SparseIndexMismatchHook.ReadLines("m", path => content, trace: null).ShouldMatchInOrder(Mismatch);
        }

        [TestCase]
        public void AFileThatWasDeletedIsNoMismatch()
        {
            // The mount can delete the file after the hook found it.
            SparseIndexMismatchHook.ReadLines("m", path => throw new FileNotFoundException(), trace: null).ShouldBeNull();
        }

        [TestCase]
        public void AFileThatCannotBeReadOrIsEmptyOrTooLargeIsStillAMismatch()
        {
            string[] unreadable = SparseIndexMismatchHook.ReadLines("m", path => throw new IOException("locked"), trace: null);
            string[] empty = SparseIndexMismatchHook.ReadLines("m", path => new byte[0], trace: null);
            string[] tooLarge = SparseIndexMismatchHook.ReadLines("m", path => new byte[GVFS.Common.Sparse.SparseIndexState.MaxMismatchFileBytes + 1], trace: null);

            foreach (string[] lines in new[] { unreadable, empty, tooLarge })
            {
                lines.ShouldNotBeNull();
                string.Join("\n", lines).ShouldContain("do not agree", "'gvfs sparse-index --status'");
            }
        }

        private void CommandStops(ConeCommandKind kind)
        {
            string[] message = SparseIndexMismatchHook.GetMessage(kind, "add", Mismatch, out bool stop);

            stop.ShouldBeTrue();
            message[0].ShouldEqual("Error: VFS for Git stopped 'git add', because the sparse-index settings do not agree. Git did not run the command.");
            message.Skip(1).ShouldMatchInOrder(Mismatch);
        }
    }
}
