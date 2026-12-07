using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace GVFS.Common.Tracing
{
    public class LogRetentionFile
    {
        private static readonly Regex FileNamePattern = new Regex(
            @"\Agvfs_(clone|dehydrate|health|mount_verb|mount_process|mount_repoupgrade|prefetch|repair|service|sparse|productupgrade_verb|productupgrade_process|productupgrade_system_installer)_(\d{8}_\d{6})(_[0-9a-fA-F]{32})?(?:_part([0-9]{6,}))?\.log\z",
            RegexOptions.CultureInvariant);

        public string Name { get; set; }
        public string LogType { get; private set; }
        public string Invocation { get; private set; }
        public DateTime StartTime { get; private set; }
        public long Part { get; private set; }
        public long Length { get; set; }
        public DateTime LastWriteTimeUtc { get; set; }
        public DateTime CreationTimeUtc { get; set; }
        public bool IsInUse { get; set; }
        public bool IsUnsafe { get; set; }
        public bool IsReparsePoint { get; set; }
        public bool IsDirectory { get; set; }
        public bool IsInaccessible { get; set; }
        public bool IsCompleteSegment { get; set; } = true;
        public ulong FileId { get; set; }
        public uint VolumeId { get; set; }

        public static bool TryParse(string name, out LogRetentionFile file)
        {
            file = null;
            Match match = FileNamePattern.Match(name);
            if (!match.Success ||
                !DateTime.TryParseExact(match.Groups[2].Value, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime startTime))
            {
                return false;
            }

            long part = 0;
            if (match.Groups[4].Success &&
                (!long.TryParse(match.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out part) || part == 0))
            {
                return false;
            }

            file = new LogRetentionFile
            {
                Name = name,
                LogType = match.Groups[1].Value,
                Invocation = "gvfs_" + match.Groups[1].Value + "_" + match.Groups[2].Value + match.Groups[3].Value,
                StartTime = startTime,
                Part = part,
            };
            return true;
        }
    }
}
