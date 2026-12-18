using GVFS.Common.FileSystem;
using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace GVFS.Platform.Windows
{
    /// <summary>
    /// Collects read-only physical metadata for a path under a ProjFS working directory root.
    /// </summary>
    /// <remarks>
    /// This class does not read file content, hydrate, create placeholders, or call
    /// PrjGetOnDiskFileState (which can call back into the provider). It confirms each entry
    /// with physical-only enumeration before it opens a handle, because an open by name of a
    /// projected-only entry makes ProjFS create a placeholder. Handles open the reparse point
    /// itself, not its target. It inspects entries root-first and does not descend through an
    /// ancestor that is not a plain directory or a ProjFS directory.
    /// </remarks>
    public static class WindowsPathInspector
    {
        internal const uint ProjFsReparseTag = 0x9000001C;

        internal const int ReparseHeaderLength = 8;

        // Offsets in the reparse data that follows the 8-byte REPARSE_DATA_BUFFER header.
        internal const int ProjFsVersionOffset = 0;
        internal const int ProjFsFlagsOffset = 4;
        internal const int ProjFsInstanceIdOffset = 8;
        internal const int ProjFsProviderIdOffset = 24;
        internal const int ProjFsContentIdOffset = 152;
        internal const int ProjFsIdLength = 128;
        internal const int ProjFsNameLengthOffset = 280;
        internal const int ProjFsNameOffset = 282;

        private const int ShaStringLength = 40;
        private const int ShaUtf16ByteLength = ShaStringLength * 2;

        private const uint FileAttributeDirectory = 0x10;
        private const uint FileAttributeReparsePoint = 0x400;

        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        private const int ErrorNotAReparsePoint = 4390;

        private const uint FileReadAttributes = 0x80;
        private const uint FileShareAll = 0x1 | 0x2 | 0x4;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FileFlagOpenNoRecall = 0x00100000;
        private const uint MetadataOpenFlags = FileFlagBackupSemantics | FileFlagOpenReparsePoint | FileFlagOpenNoRecall;

        private const int FindExInfoBasic = 1;
        private const int FindExSearchNameMatch = 0;
        private const uint FindFirstExOnDiskEntriesOnly = 0x4;

        private const int FileAttributeTagInfoClass = 9;
        private const int FileIdInfoClass = 18;
        private const int FileCaseSensitiveInfoClass = 23;

        private const uint FsctlGetReparsePoint = 0x000900A8;
        private const int MaximumReparseDataBufferSize = 16 * 1024;

        private const string ExtendedPathPrefix = @"\\?\";

        private const uint ProjFsVirtualizationRootFlag = 0x10;

        private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

        private static readonly (uint Flag, string Name)[] ProjFsFlagNames = new (uint, string)[]
        {
            (0x01, "Immutable"),
            (0x02, "Dirty"),
            (0x04, "FullyPopulated"),
            (0x08, "SawPreRename"),
            (0x10, "VirtualizationRoot"),
            (0x20, "FullData"),
        };

        public static FileSystemPathInspection Inspect(string fullPath, string workingDirectoryRoot)
        {
            FileSystemPathInspection inspection = new FileSystemPathInspection();
            if (!TryCreateInspectionPlan(fullPath, workingDirectoryRoot, out List<string> plannedPaths, out string error))
            {
                inspection.Status = FileSystemPathInspection.StatusPartial;
                inspection.Error = error;
                return inspection;
            }

            string skipReason = null;
            for (int i = 0; i < plannedPaths.Count; i++)
            {
                FileSystemPathEntry entry = new FileSystemPathEntry
                {
                    Path = plannedPaths[i],
                    IsInspectionRoot = i == 0,
                    IsTarget = i == plannedPaths.Count - 1,
                };

                if (skipReason != null)
                {
                    entry.Presence = FileSystemPathEntry.PresenceSkippedAncestor;
                    entry.SkipReason = skipReason;
                }
                else
                {
                    InspectEntry(entry);
                    uint? attributes = entry.Attributes ?? entry.EnumerationAttributes;
                    if (attributes != null)
                    {
                        entry.IsDirectory = (attributes.Value & FileAttributeDirectory) != 0;
                    }

                    skipReason = GetDescendantSkipReason(entry);
                    entry.DescendantSkipReason = skipReason;
                }

                inspection.NativeErrorCount += entry.Errors.Count;
                inspection.Entries.Add(entry);
            }

            SetVirtualizationInstanceIdMatches(inspection.Entries);
            inspection.Status = GetInspectionStatus(inspection.Entries, out string statusDetail);
            inspection.StatusDetail = statusDetail;
            return inspection;
        }

        /// <summary>
        /// Lexically validates both paths and returns the root-first list of paths to inspect.
        /// Rejects relative, UNC, device, alternate-stream, wildcard, and dot-segment paths, and
        /// targets outside the root. This method does not access the file system.
        /// </summary>
        internal static bool TryCreateInspectionPlan(string fullPath, string workingDirectoryRoot, out List<string> plannedPaths, out string error)
        {
            plannedPaths = null;
            if (!TryNormalizeLocalPath(workingDirectoryRoot, nameof(workingDirectoryRoot), out string root, out error) ||
                !TryNormalizeLocalPath(fullPath, nameof(fullPath), out string target, out error))
            {
                return false;
            }

            List<string> paths = new List<string> { root };
            if (target.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                plannedPaths = paths;
                return true;
            }

            string rootPrefix = root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
            if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                error = "The path '" + target + "' is not under the working directory root '" + root + "'.";
                return false;
            }

            for (int i = rootPrefix.Length; i < target.Length; i++)
            {
                if (target[i] == '\\')
                {
                    paths.Add(target.Substring(0, i));
                }
            }

            paths.Add(target);
            plannedPaths = paths;
            return true;
        }

        /// <summary>
        /// Returns why descendants of <paramref name="ancestor"/> must not be inspected, or null
        /// when the ancestor is a physically present directory that is not a reparse point or
        /// is a ProjFS reparse point. Junctions, symbolic links, and other reparse points are not followed.
        /// </summary>
        internal static string GetDescendantSkipReason(FileSystemPathEntry ancestor)
        {
            if (ancestor.Presence == FileSystemPathEntry.PresenceNotOnDisk)
            {
                return FileSystemPathEntry.SkipReasonAncestorNotOnDisk;
            }

            if (ancestor.Presence != FileSystemPathEntry.PresencePresent)
            {
                return FileSystemPathEntry.SkipReasonAncestorInspectionFailed;
            }

            uint? attributes = ancestor.Attributes ?? ancestor.EnumerationAttributes;
            if (attributes == null)
            {
                return FileSystemPathEntry.SkipReasonAncestorTypeUnknown;
            }

            if ((attributes.Value & FileAttributeDirectory) == 0)
            {
                return FileSystemPathEntry.SkipReasonAncestorNotDirectory;
            }

            if (ancestor.ReparseTagValue == null)
            {
                return FileSystemPathEntry.SkipReasonAncestorReparseStateUnknown;
            }

            if (ancestor.ReparseTagValue.Value == 0)
            {
                if (HasReparseAttribute(ancestor.Attributes) ||
                    HasReparseAttribute(ancestor.EnumerationAttributes) ||
                    HasReparseAttribute(ancestor.AttributeTagInfoAttributes))
                {
                    return FileSystemPathEntry.SkipReasonAncestorReparseStateInconsistent;
                }

                return null;
            }

            if (ancestor.ReparseTagValue.Value != ProjFsReparseTag)
            {
                return FileSystemPathEntry.SkipReasonAncestorNonProjFsReparsePoint;
            }

            if ((ancestor.EnumerationReparseTag != null && ancestor.EnumerationReparseTag.Value != ProjFsReparseTag) ||
                (ancestor.AttributeTagInfoReparseTag != null && ancestor.AttributeTagInfoReparseTag.Value != 0 && ancestor.AttributeTagInfoReparseTag.Value != ProjFsReparseTag))
            {
                return FileSystemPathEntry.SkipReasonAncestorReparseStateInconsistent;
            }

            return null;
        }

        internal static string GetInspectionStatus(List<FileSystemPathEntry> entries, out string statusDetail)
        {
            foreach (FileSystemPathEntry entry in entries)
            {
                if (entry.Errors.Count > 0)
                {
                    statusDetail = "Native errors occurred for '" + entry.Path + "'.";
                    return FileSystemPathInspection.StatusPartial;
                }

                switch (entry.Presence)
                {
                    case FileSystemPathEntry.PresencePresent:
                    case FileSystemPathEntry.PresenceNotOnDisk:
                        break;
                    case FileSystemPathEntry.PresenceSkippedAncestor:
                        if (entry.SkipReason != FileSystemPathEntry.SkipReasonAncestorNotOnDisk)
                        {
                            statusDetail = "'" + entry.Path + "' was not inspected: " + entry.SkipReason + ".";
                            return FileSystemPathInspection.StatusPartial;
                        }

                        break;
                    default:
                        statusDetail = "Inspection failed for '" + entry.Path + "'.";
                        return FileSystemPathInspection.StatusPartial;
                }
            }

            statusDetail = null;
            return FileSystemPathInspection.StatusComplete;
        }

        /// <summary>
        /// Compares each decoded ProjFS entry with the nearest earlier entry whose decoded data has the
        /// virtualization root flag. The inspection root can be above the virtualization root.
        /// </summary>
        internal static void SetVirtualizationInstanceIdMatches(List<FileSystemPathEntry> entries)
        {
            string virtualizationRootInstanceId = null;
            foreach (FileSystemPathEntry entry in entries)
            {
                string instanceId = GetDecodedInstanceId(entry);
                if (instanceId == null)
                {
                    continue;
                }

                if (virtualizationRootInstanceId != null)
                {
                    entry.VirtualizationInstanceIdMatchesVirtualizationRoot = string.Equals(virtualizationRootInstanceId, instanceId, StringComparison.OrdinalIgnoreCase);
                }

                if (entry.ProjFsReparseData.IsVirtualizationRoot == true)
                {
                    virtualizationRootInstanceId = instanceId;
                }
            }
        }

        /// <summary>
        /// Decodes a complete REPARSE_DATA_BUFFER as a provisional GV_REPARSE_INFO. Every length is
        /// validated before it is used. Callers must keep the raw buffer, because the layout is private.
        /// </summary>
        internal static ProjFsReparseData DecodeReparseData(byte[] buffer)
        {
            ProjFsReparseData decoded = new ProjFsReparseData { BufferLength = buffer.Length };
            if (buffer.Length < ReparseHeaderLength)
            {
                decoded.Status = ProjFsReparseData.StatusTruncatedHeader;
                return decoded;
            }

            ReadOnlySpan<byte> bytes = buffer;
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            int dataLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4));
            decoded.Tag = tag;
            decoded.TagHex = FormatHex(tag);
            decoded.DeclaredDataLength = dataLength;
            if (ReparseHeaderLength + dataLength != buffer.Length)
            {
                decoded.Status = ProjFsReparseData.StatusLengthMismatch;
                return decoded;
            }

            if (tag != ProjFsReparseTag)
            {
                decoded.Status = ProjFsReparseData.StatusNotProjFsTag;
                return decoded;
            }

            if (dataLength < ProjFsNameOffset)
            {
                decoded.Status = ProjFsReparseData.StatusTruncatedProjFsData;
                return decoded;
            }

            ReadOnlySpan<byte> data = bytes.Slice(ReparseHeaderLength);
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(ProjFsVersionOffset));
            decoded.Version = version;
            if (version != 1 && version != 2)
            {
                decoded.Status = ProjFsReparseData.StatusUnsupportedVersion;
                return decoded;
            }

            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(ProjFsNameLengthOffset));
            decoded.NameLength = nameLength;
            if ((nameLength % 2) != 0 || ProjFsNameOffset + nameLength != dataLength)
            {
                decoded.Status = ProjFsReparseData.StatusUnexpectedNameLength;
                return decoded;
            }

            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(ProjFsFlagsOffset));
            decoded.Flags = flags;
            decoded.FlagNames = GetProjFsFlagNames(flags);
            decoded.IsVirtualizationRoot = (flags & ProjFsVirtualizationRootFlag) != 0;
            decoded.VirtualizationInstanceId = new Guid(data.Slice(ProjFsInstanceIdOffset, 16)).ToString();

            ReadOnlySpan<byte> providerId = data.Slice(ProjFsProviderIdOffset, ProjFsIdLength);
            decoded.ProviderIdHex = Convert.ToHexString(providerId);
            decoded.ProviderIdFirstByte = providerId[0];

            ReadOnlySpan<byte> contentId = data.Slice(ProjFsContentIdOffset, ProjFsIdLength);
            decoded.ContentIdHex = Convert.ToHexString(contentId);
            decoded.ContentIdKind = ClassifyContentId(contentId.Slice(0, ShaUtf16ByteLength), out string sha);
            decoded.ContentIdSha = sha;
            decoded.ContentIdHasNonZeroTrailingBytes = contentId.Slice(ShaUtf16ByteLength).IndexOfAnyExcept((byte)0) >= 0;

            decoded.VirtualName = Encoding.Unicode.GetString(data.Slice(ProjFsNameOffset, nameLength));
            decoded.Status = ProjFsReparseData.StatusDecoded;
            return decoded;
        }

        private static string GetDecodedInstanceId(FileSystemPathEntry entry)
        {
            if (entry.ProjFsReparseData != null && entry.ProjFsReparseData.Status == ProjFsReparseData.StatusDecoded)
            {
                return entry.ProjFsReparseData.VirtualizationInstanceId;
            }

            return null;
        }

        private static string ClassifyContentId(ReadOnlySpan<byte> shaBytes, out string sha)
        {
            sha = null;
            if (shaBytes.IndexOfAnyExcept((byte)0) < 0)
            {
                return ProjFsReparseData.ContentIdKindAllNul;
            }

            char[] characters = new char[ShaStringLength];
            bool allZero = true;
            for (int i = 0; i < ShaStringLength; i++)
            {
                char c = (char)BinaryPrimitives.ReadUInt16LittleEndian(shaBytes.Slice(i * 2));
                if (!char.IsAsciiHexDigit(c))
                {
                    return ProjFsReparseData.ContentIdKindOther;
                }

                allZero &= c == '0';
                characters[i] = c;
            }

            sha = new string(characters);
            return allZero ? ProjFsReparseData.ContentIdKindAllZeroHexSha : ProjFsReparseData.ContentIdKindGitSha;
        }

        private static List<string> GetProjFsFlagNames(uint flags)
        {
            List<string> names = new List<string>();
            uint knownFlags = 0;
            foreach ((uint flag, string name) in ProjFsFlagNames)
            {
                knownFlags |= flag;
                if ((flags & flag) != 0)
                {
                    names.Add(name);
                }
            }

            uint unknownFlags = flags & ~knownFlags;
            if (unknownFlags != 0)
            {
                names.Add("Unknown:" + FormatHex(unknownFlags));
            }

            return names;
        }

        private static bool TryNormalizeLocalPath(string path, string parameterName, out string normalizedPath, out string error)
        {
            normalizedPath = null;
            if (string.IsNullOrEmpty(path))
            {
                error = parameterName + " is empty.";
                return false;
            }

            if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            {
                error = parameterName + " must be a fully qualified local drive path: '" + path + "'.";
                return false;
            }

            for (int i = 0; i < path.Length; i++)
            {
                char c = path[i];
                if (c < 0x20 || c == '/' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|' || (c == ':' && i != 1))
                {
                    error = parameterName + " contains an unsupported character at index " + i + ": '" + path + "'.";
                    return false;
                }
            }

            string trimmed = path.Length > 3 && path[path.Length - 1] == '\\' ? path.Substring(0, path.Length - 1) : path;
            if (trimmed.Length > 3)
            {
                foreach (string segment in trimmed.Substring(3).Split('\\'))
                {
                    if (segment.Length == 0 ||
                        segment == "." ||
                        segment == ".." ||
                        segment[segment.Length - 1] == '.' ||
                        segment[segment.Length - 1] == ' ')
                    {
                        error = parameterName + " contains an empty, dot, or non-canonical segment: '" + path + "'.";
                        return false;
                    }
                }
            }

            normalizedPath = trimmed;
            error = null;
            return true;
        }

        private static void InspectEntry(FileSystemPathEntry entry)
        {
            string extendedPath = ExtendedPathPrefix + entry.Path;

            // A drive root has no parent directory to enumerate.
            if (entry.Path.Length > 3 && !TryFindPhysicalEntry(extendedPath, entry))
            {
                return;
            }

            SafeFileHandle handle = CreateFileW(extendedPath, FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting, MetadataOpenFlags, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                entry.Errors.Add(CreateError("CreateFileW(FILE_READ_ATTRIBUTES)", error));
                handle.Dispose();
                if (error == ErrorAccessDenied)
                {
                    // FSCTL_GET_REPARSE_POINT accepts a handle without access rights.
                    handle = CreateFileW(extendedPath, 0, FileShareAll, IntPtr.Zero, OpenExisting, MetadataOpenFlags, IntPtr.Zero);
                    if (handle.IsInvalid)
                    {
                        entry.Errors.Add(CreateError("CreateFileW(0)", Marshal.GetLastWin32Error()));
                    }
                }
            }

            using (handle)
            {
                if (handle.IsInvalid)
                {
                    if (entry.Presence == null)
                    {
                        entry.Presence = FileSystemPathEntry.PresenceFailed;
                    }

                    return;
                }

                entry.Presence = FileSystemPathEntry.PresencePresent;
                QueryHandleInformation(handle, entry);
                QueryAttributeTagInfo(handle, entry);
                QueryFileIdInfo(handle, entry);
                QueryReparsePoint(handle, entry);

                uint? attributes = entry.Attributes ?? entry.EnumerationAttributes;
                if (attributes != null && (attributes.Value & FileAttributeDirectory) != 0)
                {
                    QueryCaseSensitiveInfo(handle, entry);
                }
            }
        }

        private static bool TryFindPhysicalEntry(string extendedPath, FileSystemPathEntry entry)
        {
            // FIND_FIRST_EX_ON_DISK_ENTRIES_ONLY excludes projected entries, so this query cannot create placeholders.
            IntPtr findHandle = FindFirstFileExW(extendedPath, FindExInfoBasic, out Win32FindData findData, FindExSearchNameMatch, IntPtr.Zero, FindFirstExOnDiskEntriesOnly);
            if (findHandle == InvalidHandleValue)
            {
                int error = Marshal.GetLastWin32Error();
                FileSystemNativeError nativeError = CreateError("FindFirstFileExW(FIND_FIRST_EX_ON_DISK_ENTRIES_ONLY)", error);
                if (error == ErrorFileNotFound || error == ErrorPathNotFound)
                {
                    entry.Presence = FileSystemPathEntry.PresenceNotOnDisk;
                    entry.NotOnDiskEvidence = nativeError;
                }
                else
                {
                    entry.Presence = FileSystemPathEntry.PresenceFailed;
                    entry.Errors.Add(nativeError);
                }

                return false;
            }

            if (!FindClose(findHandle))
            {
                entry.Errors.Add(CreateError("FindClose", Marshal.GetLastWin32Error()));
            }

            entry.Presence = FileSystemPathEntry.PresencePresent;
            entry.PhysicalName = findData.FileName;
            entry.EnumerationAttributes = findData.FileAttributes;
            if ((findData.FileAttributes & FileAttributeReparsePoint) != 0)
            {
                entry.EnumerationReparseTag = findData.Reserved0;
            }

            return true;
        }

        private static void QueryHandleInformation(SafeFileHandle handle, FileSystemPathEntry entry)
        {
            if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info))
            {
                entry.Errors.Add(CreateError("GetFileInformationByHandle", Marshal.GetLastWin32Error()));
                return;
            }

            entry.Attributes = info.FileAttributes;
            entry.AttributesText = ((FileAttributes)info.FileAttributes).ToString();
            entry.VolumeSerialNumber = FormatHex(info.VolumeSerialNumber);
            entry.FileIndex = "0x" + info.FileIndexHigh.ToString("X8") + info.FileIndexLow.ToString("X8");
            entry.Length = ((ulong)info.FileSizeHigh << 32) | info.FileSizeLow;
            entry.NumberOfLinks = info.NumberOfLinks;
            entry.CreationTimeFileTime = info.CreationTime.ToInt64();
            entry.LastWriteTimeFileTime = info.LastWriteTime.ToInt64();
        }

        private static void QueryAttributeTagInfo(SafeFileHandle handle, FileSystemPathEntry entry)
        {
            byte[] buffer = new byte[8];
            if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, buffer, (uint)buffer.Length))
            {
                entry.Errors.Add(CreateError("GetFileInformationByHandleEx(FileAttributeTagInfo)", Marshal.GetLastWin32Error()));
                return;
            }

            entry.AttributeTagInfoAttributes = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            entry.AttributeTagInfoReparseTag = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4));
        }

        private static void QueryFileIdInfo(SafeFileHandle handle, FileSystemPathEntry entry)
        {
            byte[] buffer = new byte[24];
            if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, buffer, (uint)buffer.Length))
            {
                entry.Errors.Add(CreateError("GetFileInformationByHandleEx(FileIdInfo)", Marshal.GetLastWin32Error()));
                return;
            }

            entry.FileIdInfoVolumeSerialNumber = "0x" + BinaryPrimitives.ReadUInt64LittleEndian(buffer).ToString("X16");
            entry.FileIdInfoFileId = Convert.ToHexString(buffer, 8, 16);
        }

        private static void QueryReparsePoint(SafeFileHandle handle, FileSystemPathEntry entry)
        {
            // Query even when no attribute reports a reparse point, because ProjFS can hide that attribute.
            byte[] buffer = new byte[MaximumReparseDataBufferSize];
            if (!DeviceIoControl(handle, FsctlGetReparsePoint, IntPtr.Zero, 0, buffer, (uint)buffer.Length, out uint bytesReturned, IntPtr.Zero))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorNotAReparsePoint)
                {
                    entry.ReparsePointQueryResult = FileSystemPathEntry.ReparseQueryNotAReparsePoint;
                    entry.ReparseTagValue = 0;
                    entry.ReparseTag = FormatHex(0);
                }
                else
                {
                    entry.ReparsePointQueryResult = FileSystemPathEntry.ReparseQueryFailed;
                    entry.Errors.Add(CreateError("DeviceIoControl(FSCTL_GET_REPARSE_POINT)", error));
                }

                return;
            }

            byte[] reparseData = buffer.AsSpan(0, (int)Math.Min(bytesReturned, (uint)buffer.Length)).ToArray();
            entry.ReparsePointQueryResult = FileSystemPathEntry.ReparseQueryReparsePoint;
            entry.ReparseDataBase64 = Convert.ToBase64String(reparseData);
            if (reparseData.Length >= sizeof(uint))
            {
                entry.ReparseTagValue = BinaryPrimitives.ReadUInt32LittleEndian(reparseData);
                entry.ReparseTag = FormatHex(entry.ReparseTagValue.Value);
            }

            entry.ProjFsReparseData = DecodeReparseData(reparseData);
        }

        private static void QueryCaseSensitiveInfo(SafeFileHandle handle, FileSystemPathEntry entry)
        {
            byte[] buffer = new byte[4];
            if (!GetFileInformationByHandleEx(handle, FileCaseSensitiveInfoClass, buffer, (uint)buffer.Length))
            {
                entry.Errors.Add(CreateError("GetFileInformationByHandleEx(FileCaseSensitiveInfo)", Marshal.GetLastWin32Error()));
                return;
            }

            entry.CaseSensitiveInfoFlags = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        }

        private static bool HasReparseAttribute(uint? attributes)
        {
            return attributes != null && (attributes.Value & FileAttributeReparsePoint) != 0;
        }

        private static FileSystemNativeError CreateError(string api, int win32Error)
        {
            int hresult = win32Error <= 0 ? win32Error : unchecked((int)(((uint)win32Error & 0xFFFF) | 0x80070000));
            return new FileSystemNativeError
            {
                Api = api,
                Win32Error = win32Error,
                HResult = "0x" + hresult.ToString("X8"),
                Message = Marshal.GetPInvokeErrorMessage(win32Error),
            };
        }

        private static string FormatHex(uint value)
        {
            return "0x" + value.ToString("X8");
        }

        [DllImport("kernel32.dll", EntryPoint = "FindFirstFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileExW(
            string fileName,
            int infoLevelId,
            out Win32FindData findFileData,
            int searchOp,
            IntPtr searchFilter,
            uint additionalFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr findFile);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation fileInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, byte[] fileInformation, uint bufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle device,
            uint ioControlCode,
            IntPtr inBuffer,
            uint inBufferSize,
            byte[] outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr overlapped);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeFileTime
        {
            public uint LowDateTime;
            public uint HighDateTime;

            public long ToInt64()
            {
                return unchecked((long)(((ulong)this.HighDateTime << 32) | this.LowDateTime));
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Win32FindData
        {
            public uint FileAttributes;
            public NativeFileTime CreationTime;
            public NativeFileTime LastAccessTime;
            public NativeFileTime LastWriteTime;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint Reserved0;
            public uint Reserved1;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string FileName;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string AlternateFileName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public NativeFileTime CreationTime;
            public NativeFileTime LastAccessTime;
            public NativeFileTime LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }
    }
}
