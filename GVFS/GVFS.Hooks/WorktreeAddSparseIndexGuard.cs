using GVFS.Common.Sparse;
using System;

namespace GVFS.Hooks
{
    /// <summary>
    /// Decides if the pre-command hook stops <c>git worktree add</c>, because the sparse index
    /// does not support linked worktrees yet.
    /// </summary>
    /// <remarks>
    /// A linked worktree reads the shared Git config and the state file of the primary
    /// enlistment. While the sparse index is on, a new worktree would get a copy of the sparse
    /// index of the primary and run its own cone, but <c>gvfs sparse-index --disable</c> in the
    /// primary would not make that worktree full. Thus the hook stops the add while the state file
    /// records "on", or when it cannot be read. <c>gvfs sparse-index --enable</c> refuses while
    /// linked worktrees exist, so the two checks keep the sparse index and linked worktrees apart.
    /// Other worktree subcommands (for example <c>list</c>, <c>remove</c>, and <c>prune</c>) run.
    /// </remarks>
    internal static class WorktreeAddSparseIndexGuard
    {
        /// <summary>Return the error message when the hook must stop the add, or null.</summary>
        /// <param name="readPrimaryRecord">Returns the mode of the state file of the primary enlistment.</param>
        public static string[] GetStopMessage(Func<SparseIndexMode> readPrimaryRecord)
        {
            ArgumentNullException.ThrowIfNull(readPrimaryRecord);

            switch (readPrimaryRecord())
            {
                case SparseIndexMode.Off:
                    return null;

                case SparseIndexMode.On:
                    return new[]
                    {
                        "Error: VFS for Git stopped 'git worktree add', because the sparse index is on for this enlistment, and the sparse index does not support linked worktrees yet.",
                        $"To add a worktree, run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}' in the primary enlistment first.",
                    };

                default:
                    return new[]
                    {
                        "Error: VFS for Git stopped 'git worktree add', because it cannot read the sparse-index state of this enlistment, and the sparse index does not support linked worktrees yet.",
                        $"To show the details, run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.StatusOption}' in the primary enlistment. " +
                        $"To turn the sparse index off, run 'gvfs {SparseIndexOptIn.VerbName} {SparseIndexOptIn.DisableOption}' there.",
                    };
            }
        }
    }
}
