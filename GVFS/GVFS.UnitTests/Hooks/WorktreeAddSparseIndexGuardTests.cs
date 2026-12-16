using GVFS.Common.Sparse;
using GVFS.Hooks;
using GVFS.Tests.Should;
using NUnit.Framework;

namespace GVFS.UnitTests.Hooks
{
    [TestFixture]
    public class WorktreeAddSparseIndexGuardTests
    {
        [TestCase]
        public void AddRunsWhileTheSparseIndexIsOff()
        {
            WorktreeAddSparseIndexGuard.GetStopMessage(() => SparseIndexMode.Off).ShouldBeNull();
        }

        [TestCase]
        public void AddStopsWhileTheSparseIndexIsOn()
        {
            string message = string.Join("\n", WorktreeAddSparseIndexGuard.GetStopMessage(() => SparseIndexMode.On));

            message.ShouldContain(
                "stopped 'git worktree add', because the sparse index is on",
                "does not support linked worktrees yet",
                "run 'gvfs sparse-index --disable' in the primary enlistment first");
        }

        [TestCase]
        public void AddStopsWhenTheStateFileCannotBeRead()
        {
            // An unreadable state file can record "on", so the add must not run.
            string message = string.Join("\n", WorktreeAddSparseIndexGuard.GetStopMessage(() => SparseIndexMode.Unreadable));

            message.ShouldContain("cannot read the sparse-index state", "'gvfs sparse-index --status'", "'gvfs sparse-index --disable'");
        }
    }
}
