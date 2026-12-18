using GVFS.Common.FileSystem;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text;

namespace GVFS.Common
{
    public class PathInspection
    {
        public int SchemaVersion { get; set; } = 1;
        public string Path { get; set; }
        public string RelativePath { get; set; }
        public string WorkingTree { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime CompletedUtc { get; set; }
        public string Consistency { get; set; } = "BestEffort";
        public string State { get; set; } = "Initial";
        public string CommandError { get; set; }
        public string DiagnosticDetails { get; set; }
        public FileSystemPathInspection FileSystem { get; set; }
        public IndexPathInspection Index { get; set; }
        public MountPathInspection Mount { get; set; }
        public InspectionSource PlaceholderDatabase { get; set; }
        public InspectionSource ModifiedPaths { get; set; }
    }

    public class InspectionSource
    {
        public string Status { get; set; } = "Unavailable";
        public string Source { get; set; }
        public string Error { get; set; }
        public string DiagnosticDetails { get; set; }
        public string RawTailBase64 { get; set; }
        public DateTime CapturedUtc { get; set; } = DateTime.UtcNow;
        [JsonRequired]
        public List<InspectionEntry> Entries { get; set; } = new List<InspectionEntry>();
    }

    public class InspectionEntry
    {
        public string Path { get; set; }
        public string Kind { get; set; }
        public string Sha { get; set; }
        public int? Stage { get; set; }
        public bool? SkipWorktree { get; set; }
        public string Mode { get; set; }
    }

    public class IndexPathInspection : InspectionSource
    {
        public long? Length { get; set; }
        public DateTime? LastWriteUtc { get; set; }
        public bool? ChangedDuringRead { get; set; }
    }

    public class MountPathInspection
    {
        public const int MaximumResponseBytes = 1024 * 1024;
        public int SchemaVersion { get; set; } = 1;
        public string Status { get; set; } = "Unavailable";
        public string Error { get; set; }
        public string DiagnosticDetails { get; set; }
        public DateTime CapturedUtc { get; set; } = DateTime.UtcNow;
        public string Path { get; set; }
        public long? ProjectionGeneration { get; set; }
        public long? RequestedProjectionGeneration { get; set; }
        public bool? ProjectionInvalid { get; set; }
        public InspectionSource Projection { get; set; } = new InspectionSource { Source = "LiveProjection" };
        public InspectionSource ModifiedPaths { get; set; } = new InspectionSource { Source = "LiveModifiedPaths" };

        public string ToResponseBody()
        {
            string body = GVFSJsonOptions.Serialize(this);
            if (Encoding.UTF8.GetByteCount(body) > MaximumResponseBytes - 128)
            {
                this.Status = InspectionStatus.Partial;
                this.Error = "The snapshot exceeded the response budget. Only the nearest matching records are retained.";
                if (this.Projection.Entries.Count > 1)
                {
                    this.Projection.Entries = this.Projection.Entries.TakeLast(1).ToList();
                    this.Projection.Status = InspectionStatus.Partial;
                }

                if (this.ModifiedPaths.Entries.Count > 1)
                {
                    this.ModifiedPaths.Entries = this.ModifiedPaths.Entries.Take(1).ToList();
                    this.ModifiedPaths.Status = InspectionStatus.Partial;
                }

                body = GVFSJsonOptions.Serialize(this);
            }

            return body;
        }
    }

    public static class InspectionPaths
    {
        public const uint ProjFsReparseTag = 0x9000001C;

        public static string GetDiscoveryDirectory(FileSystemPathInspection snapshot)
        {
            string directory = snapshot.Entries
                .Where(entry => entry.Presence == FileSystemPathEntry.PresencePresent && entry.IsDirectory == true &&
                    entry.DescendantSkipReason == null &&
                    (entry.ReparseTagValue == 0 || entry.ReparseTagValue == ProjFsReparseTag))
                .OrderByDescending(entry => entry.Path.Length)
                .Select(entry => entry.Path)
                .FirstOrDefault();
            return directory == null ? null : GetCanonicalTarget(snapshot, directory);
        }

        public static List<InspectionEntry> GetModifiedEntries(string relativePath, Func<string, bool, bool> contains)
        {
            List<InspectionEntry> result = new List<InspectionEntry>();
            foreach (string path in Ancestors(relativePath))
            {
                if (contains(path, true))
                {
                    result.Add(new InspectionEntry { Path = path + "/", Kind = "RecursiveFolder" });
                }
                else if (path.Equals(relativePath, GVFSPlatform.Instance.Constants.PathComparison) && contains(path, false))
                {
                    result.Add(new InspectionEntry { Path = path, Kind = "File" });
                }
            }

            return result;
        }

        public static string NormalizeTarget(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
            {
                throw new ArgumentException("Specify a fully qualified file or directory path.", nameof(path));
            }

            string fullPath = System.IO.Path.GetFullPath(path);
            if (fullPath.Length > 32767 || fullPath.IndexOfAny(new[] { '*', '?', '\0', '"', '<', '>', '|' }) >= 0 ||
                fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
                fullPath.Substring(System.IO.Path.GetPathRoot(fullPath).Length).Contains(':'))
            {
                throw new ArgumentException("Device paths, network paths, wildcards, and alternate data streams are not supported.", nameof(path));
            }

            foreach (char character in fullPath)
            {
                if (character < 32)
                {
                    throw new ArgumentException("Control characters are not supported in inspection paths.", nameof(path));
                }

            }

            if (!IsWithinWorkLimit(fullPath.Substring(System.IO.Path.GetPathRoot(fullPath).Length).Replace('\\', '/')))
            {
                throw new ArgumentException("The path exceeds the inspection depth or prefix budget.", nameof(path));
            }

            return System.IO.Path.TrimEndingDirectorySeparator(fullPath);
        }

        public static bool IsWithinWorkLimit(string relativePath)
        {
            long prefixes = relativePath.Length;
            int depth = 1;
            for (int i = 0; i < relativePath.Length; i++)
            {
                if (relativePath[i] == '/')
                {
                    prefixes += i + 1;
                    if (++depth > 256 || prefixes > 262144) { return false; }
                }
            }

            return prefixes <= 262144;
        }

        public static string GetCanonicalTarget(FileSystemPathInspection snapshot, string requestedPath)
        {
            string path = snapshot.Entries.FirstOrDefault(entry => entry.IsInspectionRoot)?.Path ?? System.IO.Path.GetPathRoot(requestedPath);
            foreach (FileSystemPathEntry entry in snapshot.Entries)
            {
                if (!entry.IsInspectionRoot)
                {
                    path = System.IO.Path.Combine(path, entry.PhysicalName ?? System.IO.Path.GetFileName(entry.Path));
                }

                if (entry.Path.Equals(requestedPath, StringComparison.OrdinalIgnoreCase)) { break; }
            }

            return path;
        }

        public static string RelativeToWorkingTree(string fullPath, string workingTree)
        {
            string relative = System.IO.Path.GetRelativePath(workingTree, fullPath);
            if (System.IO.Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new ArgumentException("The path is outside the working tree.", nameof(fullPath));
            }

            return relative == "." ? string.Empty : relative.Replace('\\', '/');
        }

        public static List<string> Ancestors(string relativePath)
        {
            List<string> result = new List<string>();
            string current = relativePath.Replace('\\', '/').TrimEnd('/');
            while (current.Length > 0)
            {
                result.Add(current);
                int separator = current.LastIndexOf('/');
                current = separator < 0 ? string.Empty : current.Substring(0, separator);
            }

            return result;
        }

        public static bool IsExpectedReadException(Exception exception)
        {
            return exception is IOException || exception is InvalidDataException || exception is UnauthorizedAccessException ||
                exception is Database.GVFSDatabaseException || exception is Microsoft.Data.Sqlite.SqliteException;
        }
    }

    public static class InspectionStatus
    {
        public const string Complete = "Complete";
        public const string Partial = "Partial";
        public const string Failed = "Failed";
        public const string Unavailable = "Unavailable";
        public const string Unsupported = "Unsupported";
        public const string Busy = "Busy";
        public const string TimedOut = "TimedOut";
    }
}
