using GVFS.Common;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.Virtualization.Projection
{
    public partial class GitIndexProjection
    {
        /// <summary>
        /// This class stores the list of FolderEntryData objects for a FolderData ChildEntries in sorted order.
        /// The entries can be either FolderData objects or FileData objects in the sortedEntries list.
        /// </summary>
        internal class SortedFolderEntries
        {
            private static ObjectPool<FolderData> folderPool;
            private static ObjectPool<FileData> filePool;

            private List<FolderEntryData> sortedEntries;

            public SortedFolderEntries()
            {
                this.sortedEntries = new List<FolderEntryData>();
            }

            public int Count
            {
                get { return this.sortedEntries.Count; }
            }

            public FolderEntryData this[int index]
            {
                get
                {
                   return this.sortedEntries[index];
                }
            }

            public static void InitializePools(ITracer tracer, uint indexEntryCount)
            {
                if (folderPool == null)
                {
                    folderPool = new ObjectPool<FolderData>(tracer, Convert.ToInt32(indexEntryCount * PoolAllocationMultipliers.FolderDataPool), () => new FolderData());
                }

                if (filePool == null)
                {
                    filePool = new ObjectPool<FileData>(tracer, Convert.ToInt32(indexEntryCount * PoolAllocationMultipliers.FileDataPool), () => new FileData());
                }
            }

            public static void ResetPool(ITracer tracer, uint indexEntryCount)
            {
                folderPool = new ObjectPool<FolderData>(tracer, Convert.ToInt32(indexEntryCount * PoolAllocationMultipliers.FolderDataPool), () => new FolderData());
                filePool = new ObjectPool<FileData>(tracer, Convert.ToInt32(indexEntryCount * PoolAllocationMultipliers.FileDataPool), () => new FileData());
            }

            public static void FreePool()
            {
                if (folderPool != null)
                {
                    folderPool.FreeAll();
                }

                if (filePool != null)
                {
                    filePool.FreeAll();
                }
            }

            public static void ShrinkPool()
            {
                folderPool.Shrink();
                filePool.Shrink();
            }

            /// <summary>
            /// Clears the child entries of the folders that the last build did not use. A folder
            /// of an earlier build can refer to expanded folders that are no longer in the
            /// projection (see <see cref="ExpandedFolderData"/>), and the pool keeps it.
            /// </summary>
            public static void ClearUnusedFolders()
            {
                folderPool?.ForEachUnused(folder => folder?.ChildEntries?.Clear());
            }

            public static int FolderPoolSize()
            {
                return folderPool.Size;
            }

            public static int FilePoolSize()
            {
                return filePool.Size;
            }

            public void Clear()
            {
                this.sortedEntries.Clear();
            }

            public FileData AddFile(LazyUTF8String name, byte[] shaBytes)
            {
                int insertionIndex = this.GetInsertionIndex(name);
                return this.InsertFile(name, shaBytes, insertionIndex);
            }

            public FolderData GetOrAddFolder(
                LazyUTF8String[] pathParts,
                int partIndex,
                bool parentIsIncluded,
                SparseFolderData rootSparseFolderData)
            {
                int index = this.GetSortedEntriesIndexOfName(pathParts[partIndex]);
                if (index >= 0)
                {
                    return (FolderData)this.sortedEntries[index];
                }

                bool isIncluded = IsNewFolderIncluded(pathParts, partIndex, parentIsIncluded, rootSparseFolderData);
                return this.InsertFolder(pathParts[partIndex], ~index, isIncluded: isIncluded);
            }

            /// <summary>
            /// Returns whether the gvfs sparse folders include a new folder at the path
            /// <paramref name="pathParts"/>[0..<paramref name="partIndex"/>].
            /// </summary>
            public static bool IsNewFolderIncluded(
                LazyUTF8String[] pathParts,
                int partIndex,
                bool parentIsIncluded,
                SparseFolderData rootSparseFolderData)
            {
                bool isIncluded = true;
                if (rootSparseFolderData.Children.Count > 0)
                {
                    if (parentIsIncluded)
                    {
                        // Need to check if this child folder should be included
                        SparseFolderData folderData = rootSparseFolderData;
                        for (int i = 0; i <= partIndex; i++)
                        {
                            if (folderData.IsRecursive)
                            {
                                break;
                            }

                            string childFolderName = pathParts[i].GetString();
                            if (!folderData.Children.ContainsKey(childFolderName))
                            {
                                isIncluded = false;
                                break;
                            }
                            else
                            {
                                folderData = folderData.Children[childFolderName];
                            }
                        }
                    }
                    else
                    {
                        isIncluded = false;
                    }
                }

                return isIncluded;
            }

            /// <summary>
            /// Returns the child folder with the given name, or adds it if no entry has the name.
            /// Name matching is the same as <see cref="GetOrAddFolder(LazyUTF8String[], int, bool, SparseFolderData)"/>,
            /// so two folder names that differ only in case share one folder on a case-insensitive
            /// file system. The new folder gets <paramref name="isIncluded"/>. An existing folder
            /// keeps its own inclusion state.
            /// </summary>
            /// <exception cref="InvalidDataException">A file has the name</exception>
            public FolderData GetOrAddFolder(LazyUTF8String name, bool isIncluded)
            {
                int index = this.GetSortedEntriesIndexOfName(name);
                if (index >= 0)
                {
                    FolderData existingFolder = this.sortedEntries[index] as FolderData;
                    if (existingFolder == null)
                    {
                        throw new InvalidDataException($"Found a file where a folder was expected: {GitIndexParser.EscapeForDisplay(name.GetString())}");
                    }

                    return existingFolder;
                }

                return this.InsertFolder(name, ~index, isIncluded);
            }

            public bool TryGetValue(LazyUTF8String name, out FolderEntryData value)
            {
                int index = this.GetSortedEntriesIndexOfName(name);
                if (index >= 0)
                {
                    value = this.sortedEntries[index];
                    return true;
                }

                value = null;
                return false;
            }

            /// <summary>
            /// Adds a file that is not from the pools (see <see cref="ExpandedFolderData"/>).
            /// </summary>
            public FileData AddExpandedFile(LazyUTF8String name, byte[] shaBytes)
            {
                int insertionIndex = this.GetInsertionIndex(name);
                FileData data = new FileData();
                data.ResetData(name, shaBytes);
                this.sortedEntries.Insert(insertionIndex, data);
                return data;
            }

            /// <summary>
            /// Returns the child folder with the given name, as <see cref="GetOrAddFolder(LazyUTF8String, bool)"/>
            /// does, but a new folder is an <see cref="ExpandedFolderData"/>, not a folder from the pools.
            /// </summary>
            /// <param name="added">False if a folder with the name (with a match that ignores case on a case-insensitive file system) was there</param>
            /// <exception cref="InvalidDataException">A file has the name</exception>
            public FolderData GetOrAddExpandedFolder(LazyUTF8String name, bool isIncluded, byte[] treeId, int pathLength, out bool added)
            {
                int index = this.GetSortedEntriesIndexOfName(name);
                if (index >= 0)
                {
                    FolderData existingFolder = this.sortedEntries[index] as FolderData;
                    if (existingFolder == null)
                    {
                        throw new InvalidDataException($"Found a file where a folder was expected: {GitIndexParser.EscapeForDisplay(name.GetString())}");
                    }

                    added = false;
                    return existingFolder;
                }

                ExpandedFolderData folder = new ExpandedFolderData(name, isIncluded, treeId, pathLength);
                this.sortedEntries.Insert(~index, folder);
                added = true;
                return folder;
            }

            /// <summary>
            /// Inserts a folder from an earlier projection build. Returns false, and inserts
            /// nothing, if an entry has the same name.
            /// </summary>
            public bool TryInsertExistingFolder(ExpandedFolderData folder)
            {
                int index = this.GetSortedEntriesIndexOfName(folder.Name);
                if (index >= 0)
                {
                    return false;
                }

                this.sortedEntries.Insert(~index, folder);
                return true;
            }

            /// <summary>
            /// Returns the child folder whose name is <paramref name="name"/> with the same case,
            /// if it is an <see cref="ExpandedFolderData"/>.
            /// </summary>
            public ExpandedFolderData GetExpandedFolder(LazyUTF8String name)
            {
                int index = this.GetSortedEntriesIndexOfName(name);
                if (index >= 0 &&
                    this.sortedEntries[index] is ExpandedFolderData folder &&
                    string.Equals(folder.Name.GetString(), name.GetString(), StringComparison.Ordinal))
                {
                    return folder;
                }

                return null;
            }

            private int GetInsertionIndex(LazyUTF8String name)
            {
                int insertionIndex = 0;
                if (this.sortedEntries.Count != 0)
                {
                    insertionIndex = this.GetSortedEntriesIndexOfName(name);
                    if (insertionIndex >= 0)
                    {
                        throw new InvalidOperationException($"All entries should be unique, non-unique entry: {name.GetString()}");
                    }

                    // When the name is not found the returned value is the bitwise complement of
                    // where the name should be inserted to keep the sortedEntries in sorted order
                    insertionIndex = ~insertionIndex;
                }

                return insertionIndex;
            }

            private FolderData InsertFolder(LazyUTF8String name, int insertionIndex, bool isIncluded)
            {
                FolderData data = folderPool.GetNew();
                data.ResetData(name, isIncluded);
                this.sortedEntries.Insert(insertionIndex, data);
                return data;
            }

            private FileData InsertFile(LazyUTF8String name, byte[] shaBytes, int insertionIndex)
            {
                FileData data = filePool.GetNew();
                data.ResetData(name, shaBytes);
                this.sortedEntries.Insert(insertionIndex, data);
                return data;
            }

            /// <summary>
            /// Get the index of the name in the sorted folder entries list
            /// </summary>
            /// <param name="name">The name to search for in the entries</param>
            /// <returns>
            /// The zero based index of the entry if found;
            /// otherwise, a negative number that is the bitwise complement of the index of the next element that is larger than item or,
            /// if there is no larger element, the bitwise complement of this.entries.ObjectsUsed.
            /// </returns>
            private int GetSortedEntriesIndexOfName(LazyUTF8String name)
            {
                if (this.sortedEntries.Count == 0)
                {
                    return -1;
                }

                // Insertions are almost always at the end, because the inputs are pre-sorted by git.
                // We only have to insert at a different spot where Windows/Mac and git disagree on the sort order;
                // on Linux we use a case-sensitive comparsion, which we expect to align with git.
                bool caseSensitive = GVFSPlatform.Instance.Constants.CaseSensitiveFileSystem;
                int compareResult = this.sortedEntries[this.sortedEntries.Count - 1].Name.Compare(name, caseSensitive);
                if (compareResult == 0)
                {
                    return this.sortedEntries.Count - 1;
                }
                else if (compareResult < 0)
                {
                    return ~this.sortedEntries.Count;
                }

                int left = 0;
                int right = this.sortedEntries.Count - 2;

                while (right - left > 2)
                {
                    int middle = left + ((right - left) / 2);
                    int comparison = this.sortedEntries[middle].Name.Compare(name, caseSensitive);

                    if (comparison == 0)
                    {
                        return middle;
                    }

                    if (comparison < 0)
                    {
                        left = middle + 1;
                    }
                    else
                    {
                        right = middle - 1;
                    }
                }

                for (int i = right; i >= left; i--)
                {
                    compareResult = this.sortedEntries[i].Name.Compare(name, caseSensitive);
                    if (compareResult == 0)
                    {
                        return i;
                    }
                    else if (compareResult < 0)
                    {
                        return ~(i + 1);
                    }
                }

                return ~left;
            }
        }
    }
}
