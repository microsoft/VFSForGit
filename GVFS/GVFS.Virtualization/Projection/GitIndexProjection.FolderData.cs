using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.Virtualization.BlobSize;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GVFS.Virtualization.Projection
{
    public partial class GitIndexProjection
    {
        /// <summary>
        /// A folder that <see cref="SparseDirectoryExpander"/> added for a tree under a
        /// sparse-directory entry. It is not from the pools, so a later projection build can reuse
        /// it, with all of its files and folders, while the tree has the same id.
        /// </summary>
        internal class ExpandedFolderData : FolderData
        {
            public ExpandedFolderData(LazyUTF8String name, bool isIncluded, byte[] treeId, int pathLength)
            {
                this.ResetData(name, isIncluded);
                this.TreeId = treeId;
                this.PathLength = pathLength;
            }

            // The id of the tree that the expander read for this folder
            public byte[] TreeId { get; }

            // The length of the git path of the folder in UTF-8 bytes. Two paths can decode to the
            // same string and have different lengths, and the path length limit uses this length.
            public int PathLength { get; }
        }

        internal class FolderData : FolderEntryData
        {
            public override bool IsFolder => true;

            public SortedFolderEntries ChildEntries { get; private set; }
            public bool ChildrenHaveSizes { get; private set; }
            public bool IsIncluded { get; set; } = true;

            public int GetRecursiveFolderCount()
            {
                int count = 0;
                Stack<FolderData> stack = new Stack<FolderData>();
                stack.Push(this);

                while (stack.Count > 0)
                {
                    FolderData current = stack.Pop();
                    for (int i = 0; i < current.ChildEntries.Count; i++)
                    {
                        FolderData childFolder = current.ChildEntries[i] as FolderData;
                        if (childFolder != null)
                        {
                            count++;
                            stack.Push(childFolder);
                        }
                    }
                }

                return count;
            }

            public int GetRecursiveFileCount()
            {
                int count = 0;
                Stack<FolderData> stack = new Stack<FolderData>();
                stack.Push(this);

                while (stack.Count > 0)
                {
                    FolderData current = stack.Pop();
                    for (int i = 0; i < current.ChildEntries.Count; i++)
                    {
                        if (current.ChildEntries[i] is FolderData childFolder)
                        {
                            stack.Push(childFolder);
                        }
                        else
                        {
                            count++;
                        }
                    }
                }

                return count;
            }

            public void ResetData(LazyUTF8String name, bool isIncluded)
            {
                this.Name = name;
                this.ChildrenHaveSizes = false;
                this.IsIncluded = isIncluded;
                if (this.ChildEntries == null)
                {
                    this.ChildEntries = new SortedFolderEntries();
                }

                this.ChildEntries.Clear();
            }

            public FileData AddChildFile(LazyUTF8String name, byte[] shaBytes)
            {
                // A folder of an earlier build can have sizes for its other files
                this.ChildrenHaveSizes = false;
                return this.ChildEntries.AddFile(name, shaBytes);
            }

            /// <summary>
            /// Adds a file that is not from the pools (see <see cref="ExpandedFolderData"/>).
            /// </summary>
            public FileData AddExpandedChildFile(LazyUTF8String name, byte[] shaBytes)
            {
                this.ChildrenHaveSizes = false;
                return this.ChildEntries.AddExpandedFile(name, shaBytes);
            }

            public void Include()
            {
                this.IsIncluded = true;
                for (int i = 0; i < this.ChildEntries.Count; i++)
                {
                    if (this.ChildEntries[i].IsFolder)
                    {
                        FolderData folderData = (FolderData)this.ChildEntries[i];
                        folderData.Include();
                    }
                }
            }

            public string HashedChildrenNamesSha()
            {
                using (HashAlgorithm hash = SHA1.Create()) // CodeQL [SM02196] SHA-1 is acceptable here because this is Git's hashing algorithm, not used for cryptographic purposes
                {
                    for (int i = 0; i < this.ChildEntries.Count; i++)
                    {
                        FolderEntryData entry = this.ChildEntries[i];

                        // Name only
                        byte[] bytes = Encoding.UTF8.GetBytes(entry.Name.ToString());
                        hash.TransformBlock(bytes, 0, bytes.Length, null, 0);
                    }

                    hash.TransformFinalBlock(new byte[0], 0, 0);
                    return SHA1Util.HexStringFromBytes(hash.Hash);
                }
            }

            public void PopulateSizes(
                ITracer tracer,
                GVFSGitObjects gitObjects,
                BlobSizes.BlobSizesConnection blobSizesConnection,
                Dictionary<string, long> availableSizes,
                CancellationToken cancellationToken)
            {
                if (this.ChildrenHaveSizes)
                {
                    return;
                }

                HashSet<string> missingShas;
                List<FileMissingSize> childrenMissingSizes;
                this.PopulateSizesLocally(tracer, gitObjects, blobSizesConnection, availableSizes, out missingShas, out childrenMissingSizes);

                lock (this)
                {
                    // Check ChildrenHaveSizes again in case another
                    // thread has already done the work of setting the sizes
                    if (this.ChildrenHaveSizes)
                    {
                        return;
                    }

                    this.PopulateSizesFromRemote(
                        tracer,
                        gitObjects,
                        blobSizesConnection,
                        missingShas,
                        childrenMissingSizes,
                        cancellationToken);
                }
            }

            /// <summary>
            /// Populates the sizes of child entries in the folder using locally available data
            /// </summary>
            private void PopulateSizesLocally(
                ITracer tracer,
                GVFSGitObjects gitObjects,
                BlobSizes.BlobSizesConnection blobSizesConnection,
                Dictionary<string, long> availableSizes,
                out HashSet<string> missingShas,
                out List<FileMissingSize> childrenMissingSizes)
            {
                if (this.ChildrenHaveSizes)
                {
                    missingShas = null;
                    childrenMissingSizes = null;
                    return;
                }

                missingShas = new HashSet<string>();
                childrenMissingSizes = new List<FileMissingSize>();
                for (int i = 0; i < this.ChildEntries.Count; i++)
                {
                    FileData childEntry = this.ChildEntries[i] as FileData;
                    if (childEntry != null)
                    {
                        string sha;
                        if (!childEntry.TryPopulateSizeLocally(tracer, gitObjects, blobSizesConnection, availableSizes, out sha))
                        {
                            childrenMissingSizes.Add(new FileMissingSize(childEntry, sha));
                            missingShas.Add(sha);
                        }
                    }
                }

                if (childrenMissingSizes.Count == 0)
                {
                    this.ChildrenHaveSizes = true;
                }
            }

            /// <summary>
            /// Populate sizes using size data from the remote
            /// </summary>
            /// <param name="missingShas">Set of object shas whose sizes should be downloaded from the remote.  This set should contains all the distinct SHAs from
            /// in childrenMissingSizes.  PopulateSizesLocally can be used to generate this set</param>
            /// <param name="childrenMissingSizes">List of child entries whose sizes should be downloaded from the remote.  PopulateSizesLocally
            /// can be used to generate this list</param>
            private void PopulateSizesFromRemote(
                ITracer tracer,
                GVFSGitObjects gitObjects,
                BlobSizes.BlobSizesConnection blobSizesConnection,
                HashSet<string> missingShas,
                List<FileMissingSize> childrenMissingSizes,
                CancellationToken cancellationToken)
            {
                if (childrenMissingSizes != null && childrenMissingSizes.Count > 0)
                {
                    Dictionary<string, long> objectLengths = gitObjects.GetFileSizes(missingShas, cancellationToken).ToDictionary(s => s.Id, s => s.Size, StringComparer.OrdinalIgnoreCase);
                    foreach (FileMissingSize childNeedingSize in childrenMissingSizes)
                    {
                        long blobLength = 0;
                        if (objectLengths.TryGetValue(childNeedingSize.Sha, out blobLength))
                        {
                            childNeedingSize.Data.Size = blobLength;
                            blobSizesConnection.BlobSizesDatabase.AddSize(
                                childNeedingSize.Data.Sha,
                                blobLength);
                        }
                        else
                        {
                            EventMetadata metadata = CreateEventMetadata();
                            metadata.Add("SHA", childNeedingSize.Sha);
                            metadata.SetTelemetryAggregation("PopulateMissingSizesFromRemote", TelemetryFailureCategory.MissingObjectSize, "Failed");
                            tracer.RelatedError(metadata, "PopulateMissingSizesFromRemote: Failed to download size for child entry", Keywords.Network);
                            throw new SizesUnavailableException("Failed to download size for " + childNeedingSize.Sha);
                        }
                    }

                    blobSizesConnection.BlobSizesDatabase.Flush();
                }

                this.ChildrenHaveSizes = true;
            }

            // Wrapper for FileData that allows for caching string SHAs
            protected class FileMissingSize
            {
                public FileMissingSize(FileData fileData, string sha)
                {
                    this.Data = fileData;
                    this.Sha = sha;
                }

                public FileData Data { get; }

                public string Sha { get; }
            }
        }
    }
}
