using GVFS.Common;
using System;
using System.Collections.Generic;
using System.Text;

namespace GVFS.Virtualization.Projection
{
    public partial class GitIndexProjection
    {
        /// <summary>
        /// Skips the modified paths in a projection seed, for the files that came from a
        /// sparse-directory entry of the seed source.
        /// </summary>
        /// <remarks>
        /// Git sets the skip-worktree bit on every file of a sparse-directory entry when it makes
        /// the seed. Without the seed, the projection expands the entry and skips each file that is
        /// a modified path or is under a modified folder (see <see cref="ModifiedPathsFilter"/>).
        /// This filter gives the same result for the seed. The other entries of the seed keep the
        /// skip-worktree bits of the source, so the filter does not change them.
        /// </remarks>
        internal class SeedModifiedPathsFilter
        {
            private readonly ModifiedPathsFilter modifiedPaths;

            // The UTF-8 paths, with a trailing '/', of the sparse directories that have a modified
            // path under them or that are under a modified folder.
            private readonly List<byte[]> checkedPrefixes = new List<byte[]>();

            /// <param name="modifiedPaths">Modified paths in git format. A folder path ends in '/'. Can be null.</param>
            /// <param name="sparseDirectories">The sparse-directory paths of the seed source, in git format without the trailing '/'.</param>
            public SeedModifiedPathsFilter(IEnumerable<string> modifiedPaths, IEnumerable<string> sparseDirectories)
            {
                this.modifiedPaths = ModifiedPathsFilter.Create(modifiedPaths);
                if (this.modifiedPaths.IsEmpty || sparseDirectories == null)
                {
                    return;
                }

                foreach (string sparseDirectory in sparseDirectories)
                {
                    if (this.modifiedPaths.ContainsFolderOrParentFolder(sparseDirectory) || this.modifiedPaths.HasEntriesUnder(sparseDirectory))
                    {
                        this.checkedPrefixes.Add(Encoding.UTF8.GetBytes(sparseDirectory + GVFSConstants.GitPathSeparatorString));
                    }
                }
            }

            /// <summary>The number of files that the filter skipped.</summary>
            public int FilesSkipped { get; private set; }

            /// <summary>True if the projection must not contain the file of <paramref name="entry"/>.</summary>
            public bool Skips(GitIndexEntry entry)
            {
                if (this.checkedPrefixes.Count == 0 || entry.IsSparseDirectory)
                {
                    return false;
                }

                ReadOnlySpan<byte> path = new ReadOnlySpan<byte>(entry.PathBuffer, 0, entry.PathLength);
                foreach (byte[] prefix in this.checkedPrefixes)
                {
                    if (path.StartsWith(prefix))
                    {
                        // As SparseDirectoryExpander: a modified file, or a modified folder above
                        // the file. A folder record at the path of the file itself does not count.
                        string gitPath = Encoding.UTF8.GetString(path);
                        int lastSeparator = gitPath.LastIndexOf(GVFSConstants.GitPathSeparator);
                        if (this.modifiedPaths.ContainsFile(gitPath) || this.modifiedPaths.ContainsFolderOrParentFolder(gitPath.Substring(0, lastSeparator)))
                        {
                            this.FilesSkipped++;
                            return true;
                        }

                        return false;
                    }
                }

                return false;
            }
        }
    }
}
