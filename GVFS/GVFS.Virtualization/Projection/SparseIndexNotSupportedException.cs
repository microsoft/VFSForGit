using System;

namespace GVFS.Virtualization.Projection
{
    /// <summary>
    /// The git index is a sparse index (git index.sparse), and sparse-index support
    /// (see SparseIndexState) is off, so the projection cannot use the index.
    /// The message tells the user how to expand the index.
    /// </summary>
    /// <remarks>
    /// Do not derive from IOException. The index parsing thread retries an IOException, and a
    /// sparse index does not change when the parse is retried.
    /// </remarks>
    public class SparseIndexNotSupportedException : Exception
    {
        public SparseIndexNotSupportedException(string message, string linkedWorktreeMessage = null)
            : base(message)
        {
            this.LinkedWorktreeMessage = linkedWorktreeMessage;
        }

        /// <summary>
        /// The message for a linked worktree, which never uses the sparse index. It names other
        /// recovery steps, because <c>gvfs sparse-index</c> does not run in a linked worktree.
        /// Null when the message is the same.
        /// </summary>
        public string LinkedWorktreeMessage { get; }

        /// <summary>Return the message for a linked worktree or for the primary enlistment.</summary>
        public string GetMessage(bool linkedWorktree)
        {
            return linkedWorktree && this.LinkedWorktreeMessage != null ? this.LinkedWorktreeMessage : this.Message;
        }
    }
}
