using GVFS.Common;
using GVFS.Common.Tracing;
using GVFS.Virtualization.Background;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Security.Cryptography;

namespace GVFS.Virtualization.Projection
{
    public partial class GitIndexProjection
    {
        private long builtProjectionGeneration;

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
                    ValidateInspectionChecksum(stream);
                }

                FileInfo after = new FileInfo(indexPath);
                result.ChangedDuringRead = result.Length != after.Length || result.LastWriteUtc != after.LastWriteTimeUtc;
                result.Status = result.ChangedDuringRead.Value ? InspectionStatus.Partial : InspectionStatus.Complete;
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
            catch (Exception exception) when (InspectionPaths.IsExpectedReadException(exception) ||
                exception is InvalidOperationException || exception is NotSupportedException)
            {
                result.Status = exception is NotSupportedException ? InspectionStatus.Unsupported : InspectionStatus.Failed;
                result.Error = exception.Message;
                result.DiagnosticDetails = exception.ToString();
            }

            return result;
        }

        private static void ValidateInspectionChecksum(Stream stream)
        {
            if (stream.Length < 32)
            {
                throw new InvalidDataException("The Git index checksum is missing.");
            }

            // Git uses SHA-1 for its index checksum, not for a security decision.
            using (IncrementalHash checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
            {
                stream.Position = 0;
                long remaining = stream.Length - 20;
                byte[] buffer = new byte[65536];
                while (remaining > 0)
                {
                    int count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (count == 0)
                    {
                        throw new EndOfStreamException("The Git index changed during its checksum read.");
                    }

                    checksum.AppendData(buffer, 0, count);
                    remaining -= count;
                }

                byte[] expected = new byte[20];
                stream.ReadExactly(expected);
                bool skipped = true;
                foreach (byte value in expected) { skipped &= value == 0; }
                if (!skipped && !CryptographicOperations.FixedTimeEquals(checksum.GetHashAndReset(), expected))
                {
                    throw new InvalidDataException("The Git index checksum does not match.");
                }
            }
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
                result.ProjectionGeneration = this.builtProjectionGeneration;
                result.RequestedProjectionGeneration = this.ProjectionGeneration;
                result.ProjectionInvalid = this.projectionInvalid;
                if (!this.projectionParseComplete.IsSet || this.projectionInvalid)
                {
                    result.Status = InspectionStatus.Busy;
                    result.Error = "The projection is not current.";
                    result.Projection.Status = InspectionStatus.Busy;
                    result.Projection.Error = result.Error;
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
                if (result.ProjectionGeneration != result.RequestedProjectionGeneration ||
                    result.RequestedProjectionGeneration != this.ProjectionGeneration || this.projectionInvalid)
                {
                    result.Status = InspectionStatus.Partial;
                    result.Projection.Status = InspectionStatus.Partial;
                    result.Error = "Projection currency is uncertain because its generation changed.";
                    result.Projection.Error = result.Error;
                }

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
                    inspectionOnly: true);
                if (outcome != FileSystemTaskResult.Success)
                {
                    throw new InvalidDataException("The index parser did not complete: " + outcome);
                }

                long entriesEnd = stream.Position - parser.pageLength + parser.nextByteIndex;
                long trailer = stream.Length - 20;
                if (entriesEnd > trailer)
                {
                    throw new InvalidDataException("The Git index entries overlap the checksum.");
                }

                stream.Position = entriesEnd;
                byte[] extensionHeader = new byte[8];
                while (stream.Position < trailer)
                {
                    if (trailer - stream.Position < extensionHeader.Length)
                    {
                        throw new InvalidDataException("The Git index extension header is truncated.");
                    }

                    stream.ReadExactly(extensionHeader);
                    uint length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(extensionHeader.AsSpan(4));
                    if (length > trailer - stream.Position)
                    {
                        throw new InvalidDataException("The Git index extension data is truncated.");
                    }

                    if (extensionHeader[0] < 'A' || extensionHeader[0] > 'Z')
                    {
                        throw new NotSupportedException("The Git index requires an unsupported extension: " +
                            DisplayString.Escape(Encoding.ASCII.GetString(extensionHeader, 0, 4)));
                    }

                    stream.Position += length;
                }
            }
        }
    }
}
