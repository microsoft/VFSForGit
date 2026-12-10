using System.Collections.Generic;

namespace GVFS.Common.FileSystem
{
    /// <summary>
    /// Physical, read-only metadata for a path and each of its ancestors, starting at the
    /// inspection root. Raw values are the primary evidence. Decoded values are provisional
    /// interpretations of those raw values.
    /// </summary>
    public class FileSystemPathInspection
    {
        /// <summary>Every planned entry was inspected, or was skipped only because an ancestor is not on disk.</summary>
        public const string StatusComplete = InspectionStatus.Complete;

        /// <summary>The input was rejected, or at least one entry failed, reported errors, or was skipped for safety.</summary>
        public const string StatusPartial = InspectionStatus.Partial;

        /// <summary>The platform does not implement physical path inspection.</summary>
        public const string StatusUnsupported = InspectionStatus.Unsupported;

        public string Status { get; set; }

        /// <summary>Set when the input paths were rejected or the platform is unsupported. No entries are inspected in either case.</summary>
        public string Error { get; set; }

        /// <summary>Explains a <see cref="StatusPartial"/> result after inspection. Null when the status is Complete.</summary>
        public string StatusDetail { get; set; }

        /// <summary>The total number of entries in every <see cref="FileSystemPathEntry.Errors"/> list.</summary>
        public int NativeErrorCount { get; set; }

        public List<FileSystemPathEntry> Entries { get; set; } = new List<FileSystemPathEntry>();

        public static FileSystemPathInspection CreateUnsupported(string error)
        {
            return new FileSystemPathInspection
            {
                Status = StatusUnsupported,
                Error = error,
            };
        }
    }

    public class FileSystemPathEntry
    {
        public const string PresencePresent = "Present";
        public const string PresenceNotOnDisk = "NotOnDisk";
        public const string PresenceSkippedAncestor = "SkippedAncestor";
        public const string PresenceFailed = "Failed";

        public const string SkipReasonAncestorNotOnDisk = "AncestorNotOnDisk";
        public const string SkipReasonAncestorInspectionFailed = "AncestorInspectionFailed";
        public const string SkipReasonAncestorTypeUnknown = "AncestorTypeUnknown";
        public const string SkipReasonAncestorNotDirectory = "AncestorNotDirectory";
        public const string SkipReasonAncestorReparseStateUnknown = "AncestorReparseStateUnknown";
        public const string SkipReasonAncestorReparseStateInconsistent = "AncestorReparseStateInconsistent";
        public const string SkipReasonAncestorNonProjFsReparsePoint = "AncestorNonProjFsReparsePoint";

        public const string ReparseQueryNotQueried = "NotQueried";
        public const string ReparseQueryReparsePoint = "ReparsePoint";
        public const string ReparseQueryNotAReparsePoint = "NotAReparsePoint";
        public const string ReparseQueryFailed = "Failed";

        public string Path { get; set; }

        /// <summary>True for the first entry, which is the workingDirectoryRoot argument (for example, a drive root).</summary>
        public bool IsInspectionRoot { get; set; }

        public bool IsTarget { get; set; }

        public string Presence { get; set; }

        /// <summary>
        /// True or false when the handle or physical enumeration returned attributes; otherwise null.
        /// A directory reparse point (for example, a junction) is also a directory.
        /// </summary>
        public bool? IsDirectory { get; set; }

        /// <summary>Set when <see cref="Presence"/> is <see cref="PresenceSkippedAncestor"/>.</summary>
        public string SkipReason { get; set; }
        public string DescendantSkipReason { get; set; }

        /// <summary>The native result that showed the entry is not on disk (ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND).</summary>
        public FileSystemNativeError NotOnDiskEvidence { get; set; }

        /// <summary>The name that physical-only enumeration returned for this entry.</summary>
        public string PhysicalName { get; set; }

        public uint? EnumerationAttributes { get; set; }

        /// <summary>The enumeration reparse tag. Set only when the enumeration attributes include FILE_ATTRIBUTE_REPARSE_POINT.</summary>
        public uint? EnumerationReparseTag { get; set; }

        /// <summary>Attributes from an open handle to the entry itself (the reparse point is not followed).</summary>
        public uint? Attributes { get; set; }

        public string AttributesText { get; set; }

        public uint? AttributeTagInfoAttributes { get; set; }

        public uint? AttributeTagInfoReparseTag { get; set; }

        /// <summary>
        /// The tag from FSCTL_GET_REPARSE_POINT, or 0 when the entry is not a reparse point.
        /// Null when the query failed or did not run. ProjFS can hide its reparse attribute
        /// from attribute queries, so this value is authoritative.
        /// </summary>
        public uint? ReparseTagValue { get; set; }

        /// <summary>
        /// <see cref="ReparseTagValue"/> as canonical uppercase hex, for example "0x00000000" or
        /// "0x9000001C". Null when <see cref="ReparseTagValue"/> is null.
        /// </summary>
        public string ReparseTag { get; set; }

        public string ReparsePointQueryResult { get; set; } = ReparseQueryNotQueried;

        /// <summary>The complete raw REPARSE_DATA_BUFFER returned by FSCTL_GET_REPARSE_POINT.</summary>
        public string ReparseDataBase64 { get; set; }

        /// <summary>A provisional decoding of <see cref="ReparseDataBase64"/>. The raw data is authoritative.</summary>
        public ProjFsReparseData ProjFsReparseData { get; set; }

        /// <summary>
        /// For an entry below the nearest ancestor whose decoded ProjFS data has the virtualization root
        /// flag: true or false when this entry also has decoded ProjFS data; otherwise null.
        /// </summary>
        public bool? VirtualizationInstanceIdMatchesVirtualizationRoot { get; set; }

        public string VolumeSerialNumber { get; set; }

        public string FileIndex { get; set; }

        public string FileIdInfoVolumeSerialNumber { get; set; }

        public string FileIdInfoFileId { get; set; }

        public ulong? Length { get; set; }

        public uint? NumberOfLinks { get; set; }

        public long? CreationTimeFileTime { get; set; }

        public long? LastWriteTimeFileTime { get; set; }

        public uint? CaseSensitiveInfoFlags { get; set; }

        public List<FileSystemNativeError> Errors { get; set; } = new List<FileSystemNativeError>();
    }

    public class FileSystemNativeError
    {
        public string Api { get; set; }

        public int Win32Error { get; set; }

        public string HResult { get; set; }

        public string Message { get; set; }
    }

    /// <summary>
    /// A provisional decoding of a ProjFS reparse buffer. The layout is the private
    /// GV_REPARSE_INFO structure (versions 1 and 2), not a public Windows ABI.
    /// </summary>
    public class ProjFsReparseData
    {
        public const string LayoutDescription = "GV_REPARSE_INFO (private ProjFS layout, provisional)";

        public const string StatusDecoded = "Decoded";
        public const string StatusTruncatedHeader = "TruncatedHeader";
        public const string StatusLengthMismatch = "LengthMismatch";
        public const string StatusNotProjFsTag = "NotProjFsTag";
        public const string StatusTruncatedProjFsData = "TruncatedProjFsData";
        public const string StatusUnsupportedVersion = "UnsupportedVersion";
        public const string StatusUnexpectedNameLength = "UnexpectedNameLength";

        public const string ContentIdKindGitSha = "GitSha";
        public const string ContentIdKindAllZeroHexSha = "AllZeroHexSha";
        public const string ContentIdKindAllNul = "AllNul";
        public const string ContentIdKindOther = "Other";

        public string Status { get; set; }

        public string Layout { get; set; } = LayoutDescription;

        public int BufferLength { get; set; }

        public uint? Tag { get; set; }

        public string TagHex { get; set; }

        public int? DeclaredDataLength { get; set; }

        public uint? Version { get; set; }

        public uint? Flags { get; set; }

        public List<string> FlagNames { get; set; }

        public bool? IsVirtualizationRoot { get; set; }

        public string VirtualizationInstanceId { get; set; }

        public string ProviderIdHex { get; set; }

        /// <summary>The first ProviderID byte. VFS for Git stores its placeholder version there.</summary>
        public int? ProviderIdFirstByte { get; set; }

        public string ContentIdHex { get; set; }

        /// <summary>The classification of the first 40 UTF-16 code units of the ContentID.</summary>
        public string ContentIdKind { get; set; }

        /// <summary>The ContentID SHA text. Set only when <see cref="ContentIdKind"/> is a SHA kind.</summary>
        public string ContentIdSha { get; set; }

        public bool? ContentIdHasNonZeroTrailingBytes { get; set; }

        public int? NameLength { get; set; }

        public string VirtualName { get; set; }
    }
}
