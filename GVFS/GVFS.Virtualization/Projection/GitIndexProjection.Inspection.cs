using GVFS.Common;
using GVFS.Common.Tracing;
using GVFS.Virtualization.Background;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GVFS.Virtualization.Projection
{
    public partial class GitIndexProjection
    {
        public static IndexPathInspection InspectIndex(string indexPath, string relativePath)
        {
            IndexPathInspection result = new IndexPathInspection { Source = "GitIndex" };
            try
            {
                FileInfo before = new FileInfo(indexPath);
                result.LastWriteUtc = before.LastWriteTimeUtc;
                result.Length = before.Length;
                using (FileStream stream = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    GitIndexParser.InspectPath(stream, relativePath, result);
                }

                FileInfo after = new FileInfo(indexPath);
                result.ChangedDuringRead = result.Length != after.Length || result.LastWriteUtc != after.LastWriteTimeUtc;
                result.Status = result.ChangedDuringRead.Value ? "Partial" : "Complete";
                if (result.ChangedDuringRead.Value)
                {
                    result.Error = "The index changed during inspection.";
                }
            }
            catch (SparseIndexNotSupportedException exception)
            {
                result.Status = InspectionStatus.Unsupported;
                result.Error = exception.Message;
                result.DiagnosticDetails = exception.ToString();
            }
            catch (Exception exception) when (InspectionPaths.IsExpectedReadException(exception) || exception is InvalidOperationException)
            {
                result.Status = InspectionStatus.Failed;
                result.Error = exception.Message;
                result.DiagnosticDetails = exception.ToString();
            }

            return result;
        }

        public MountPathInspection InspectProjection(string relativePath)
        {
            MountPathInspection result = new MountPathInspection { Path = relativePath };
            if (!this.projectionReadWriteLock.TryEnterReadLock(100))
            {
                result.Status = InspectionStatus.Busy;
                result.Error = "The projection is busy.";
                return result;
            }

            try
            {
                result.ProjectionGeneration = this.ProjectionGeneration;
                result.ProjectionInvalid = this.projectionInvalid;
                if (!this.projectionParseComplete.IsSet || this.projectionInvalid)
                {
                    result.Status = InspectionStatus.Busy;
                    result.Error = "The projection is not current.";
                    return result;
                }

                List<string> ancestors = InspectionPaths.Ancestors(relativePath);
                ancestors.Reverse();
                foreach (string path in ancestors)
                {
                    LazyUTF8String[] parts = Array.ConvertAll(path.Split('/'), part => new LazyUTF8String(part));
                    if (!this.TryGetFolderEntryDataFromTree(parts, out FolderEntryData data) ||
                        (data.IsFolder && !((FolderData)data).IsIncluded))
                    {
                        break;
                    }

                    result.Projection.Entries.Add(new InspectionEntry
                    {
                        Path = path,
                        Kind = data.IsFolder ? "Folder" : "File",
                        Sha = data.IsFolder ? null : ((FileData)data).Sha.ToString(),
                    });
                }

                result.Projection.Status = InspectionStatus.Complete;
                result.Status = InspectionStatus.Complete;
                return result;
            }
            finally
            {
                this.projectionReadWriteLock.ExitReadLock();
            }
        }

        internal partial class GitIndexParser
        {
            public static void InspectPath(Stream stream, string relativePath, IndexPathInspection result)
            {
                GitIndexParser parser = new GitIndexParser(null);
                FileSystemTaskResult outcome = parser.ParseIndex(
                    NullTracer.Instance,
                    stream,
                    parser.resuableProjectionBuildingIndexEntry,
                    entry =>
                    {
                        string path = Encoding.UTF8.GetString(entry.PathBuffer, 0, entry.PathLength);
                        if (path.Equals(relativePath, GVFSPlatform.Instance.Constants.PathComparison))
                        {
                            result.Entries.Add(new InspectionEntry
                            {
                                Path = path,
                                Kind = entry.TypeAndMode.Type.ToString(),
                                Sha = SHA1Util.HexStringFromBytes(entry.Sha),
                                Stage = (int)entry.MergeState,
                                SkipWorktree = entry.SkipWorktree,
                                Mode = entry.TypeAndMode.GetModeAsOctalString(),
                            });
                        }

                        return FileSystemTaskResult.Success;
                    },
                    readMode: true);
                if (outcome != FileSystemTaskResult.Success)
                {
                    throw new InvalidDataException("The index parser did not complete: " + outcome);
                }
            }
        }
    }
}
