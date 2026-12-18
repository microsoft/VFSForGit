using GVFS.Common.FileSystem;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace GVFS.Common.Tracing
{
    public static class PathInspectionTelemetry
    {
        // The collector wraps this JSON in a string property with an 8192-character limit.
        public const int MaximumPayloadLength = 3000;
        private const int MaximumPathLength = 128;

        public static EventMetadata CreateMetadata(PathInspection report, int exitCode)
        {
            ArgumentNullException.ThrowIfNull(report);
            EventMetadata records = new EventMetadata();
            EventMetadata metadata = new EventMetadata
            {
                ["InspectionSchemaVersion"] = 1,
                ["State"] = report.State,
                ["ExitCode"] = exitCode,
                ["InspectionDurationMs"] = Math.Max(0, (report.CompletedUtc - report.StartedUtc).TotalMilliseconds),
                ["FileSystemStatus"] = report.FileSystem?.Status,
                ["NativeErrorCount"] = report.FileSystem?.NativeErrorCount,
                ["IndexStatus"] = report.Index?.Status,
                ["IndexChangedDuringRead"] = report.Index?.ChangedDuringRead,
                ["MountStatus"] = report.Mount?.Status,
                ["ProjectionStatus"] = report.Mount?.Projection?.Status,
                ["ProjectionGeneration"] = report.Mount?.ProjectionGeneration,
                ["RequestedProjectionGeneration"] = report.Mount?.RequestedProjectionGeneration,
                ["ProjectionInvalid"] = report.Mount?.ProjectionInvalid,
                ["PlaceholderDatabaseStatus"] = report.PlaceholderDatabase?.Status,
                ["ModifiedPathsStatus"] = report.ModifiedPaths?.Status,
                ["ModifiedPathsSource"] = report.ModifiedPaths?.Source == null ? null
                    : report.ModifiedPaths.Source == "LiveModifiedPaths" || report.ModifiedPaths.Source == "ModifiedPathsFile"
                        ? report.ModifiedPaths.Source : "Unknown",
                ["ModifiedPathsHasTornTail"] = report.ModifiedPaths?.RawTailBase64 != null,
                ["Records"] = records,
                ["OmittedRecords"] = 0,
            };

            bool hasPath = IsRelativePath(report.RelativePath) && report.WorkingTree != null && Path.IsPathFullyQualified(report.WorkingTree);
            metadata["PathAvailable"] = hasPath;
            if (!hasPath)
            {
                return metadata;
            }

            AddPath(metadata, report.RelativePath);
            List<(int Distance, EventMetadata Data)> candidates = new List<(int, EventMetadata)>();

            // Do not serialize the local report: it contains absolute paths, raw bytes, and exception text.
            foreach (FileSystemPathEntry entry in report.FileSystem?.Entries ?? new List<FileSystemPathEntry>())
            {
                string path = InspectionPaths.GetCanonicalTarget(report.FileSystem, entry.Path);
                path = Path.GetRelativePath(report.WorkingTree, path).Replace('\\', '/');
                if (path == ".") { path = string.Empty; }
                if (!IsRelativePath(path)) { continue; }

                EventMetadata data = CreateRecord("FileSystem", path, report.RelativePath);
                data["Presence"] = entry.Presence;
                data["IsDirectory"] = entry.IsDirectory;
                data["SkipReason"] = entry.SkipReason;
                data["DescendantSkipReason"] = entry.DescendantSkipReason;
                data["Attributes"] = (long?)entry.Attributes;
                data["EnumerationAttributes"] = (long?)entry.EnumerationAttributes;
                data["AttributeTagInfoAttributes"] = (long?)entry.AttributeTagInfoAttributes;
                data["EnumerationReparseTag"] = (long?)entry.EnumerationReparseTag;
                data["AttributeTagInfoReparseTag"] = (long?)entry.AttributeTagInfoReparseTag;
                data["ReparseTag"] = (long?)entry.ReparseTagValue;
                data["ReparseQuery"] = entry.ReparsePointQueryResult;
                data["Length"] = entry.Length?.ToString(CultureInfo.InvariantCulture);
                data["NumberOfLinks"] = (long?)entry.NumberOfLinks;
                data["CaseSensitiveInfoFlags"] = (long?)entry.CaseSensitiveInfoFlags;
                data["InstanceIdMatchesRoot"] = entry.VirtualizationInstanceIdMatchesVirtualizationRoot;
                EventMetadata errors = new EventMetadata();
                foreach (FileSystemNativeError error in entry.Errors)
                {
                    errors[errors.Count.ToString(CultureInfo.InvariantCulture)] = error.Win32Error;
                }

                if (entry.NotOnDiskEvidence != null)
                {
                    data["NotOnDiskWin32Error"] = entry.NotOnDiskEvidence.Win32Error;
                }

                if (errors.Count > 0) { data["Win32Errors"] = errors; }
                ProjFsReparseData reparse = entry.ProjFsReparseData;
                if (reparse != null)
                {
                    data["DecodeStatus"] = reparse.Status;
                    data["BufferLength"] = reparse.BufferLength;
                    data["DeclaredDataLength"] = reparse.DeclaredDataLength;
                    data["ReparseVersion"] = (long?)reparse.Version;
                    data["Flags"] = (long?)reparse.Flags;
                    data["ProviderVersion"] = reparse.ProviderIdFirstByte;
                    data["ContentIdKind"] = reparse.ContentIdKind;
                    AddObjectId(data, reparse.ContentIdSha);
                    data["ContentIdHasNonZeroTrailingBytes"] = reparse.ContentIdHasNonZeroTrailingBytes;
                    data["NameLength"] = reparse.NameLength;
                    data["VirtualNameMatchesPhysicalName"] = reparse.VirtualName == null || entry.PhysicalName == null
                        ? (bool?)null
                        : reparse.VirtualName.Equals(entry.PhysicalName, StringComparison.Ordinal);
                }

                candidates.Add((GetDistance(path, report.RelativePath), data));
            }

            AddSource(candidates, "Index", report.Index, report.RelativePath);
            AddSource(candidates, "Projection", report.Mount?.Projection, report.RelativePath);
            AddSource(candidates, "PlaceholderDatabase", report.PlaceholderDatabase, report.RelativePath);
            AddSource(candidates, "ModifiedPaths", report.ModifiedPaths, report.RelativePath);
            EventMetadata counts = new EventMetadata
            {
                ["FileSystem"] = 0,
                ["Index"] = 0,
                ["Projection"] = 0,
                ["PlaceholderDatabase"] = 0,
                ["ModifiedPaths"] = 0,
            };
            foreach (IGrouping<string, (int Distance, EventMetadata Data)> source in candidates.GroupBy(candidate => (string)candidate.Data["Source"]))
            {
                counts[source.Key] = source.Count();
            }

            metadata["RecordCounts"] = counts;
            metadata["TotalRecords"] = candidates.Count;
            metadata["OmittedRecords"] = candidates.Count;
            foreach ((int distance, EventMetadata data) in candidates.OrderBy(candidate => candidate.Distance))
            {
                string key = records.Count.ToString(CultureInfo.InvariantCulture);
                records[key] = data;
                metadata["OmittedRecords"] = candidates.Count - records.Count;
                // JsonTracer.Stop adds DurationMs after this snapshot is built.
                if (EventMetadataConverter.SerializeToString(metadata).Length > MaximumPayloadLength - 64)
                {
                    records.Remove(key);
                    metadata["OmittedRecords"] = candidates.Count - records.Count;
                }
            }

            return metadata;
        }

        private static void AddSource(List<(int Distance, EventMetadata Data)> candidates, string source, InspectionSource inspection, string target)
        {
            foreach (InspectionEntry entry in inspection?.Entries ?? new List<InspectionEntry>())
            {
                string path = entry.Path?.Replace('\\', '/').TrimEnd('/');
                if (!IsRelativePath(path)) { continue; }

                EventMetadata data = CreateRecord(source, path, target);
                data["Kind"] = entry.Kind;
                AddObjectId(data, entry.Sha);
                data["Stage"] = entry.Stage;
                data["SkipWorktree"] = entry.SkipWorktree;
                if (source == "Index") { data["Mode"] = entry.Mode; }
                candidates.Add((GetDistance(path, target), data));
            }
        }

        private static EventMetadata CreateRecord(string source, string path, string target)
        {
            EventMetadata data = new EventMetadata { ["Source"] = source };
            if (path.Equals(target, StringComparison.Ordinal))
            {
                data["IsTarget"] = true;
            }
            else
            {
                AddPath(data, path);
            }

            return data;
        }

        private static void AddPath(EventMetadata data, string path)
        {
            int start = Math.Max(0, path.Length - MaximumPathLength);
            if (start > 0 && char.IsLowSurrogate(path[start]) && char.IsHighSurrogate(path[start - 1])) { ++start; }
            data["Path"] = path.Substring(start);
            data["PathLength"] = path.Length;
            data["PathTruncated"] = start > 0;
        }

        private static void AddObjectId(EventMetadata data, string sha)
        {
            if (sha == null) { return; }
            bool valid = sha.Length == 40 && sha.All(character =>
                (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f') || (character >= 'A' && character <= 'F'));
            if (valid) { data["Sha"] = sha; }
            data["ShaKind"] = valid ? "GitSha" : sha.Length == 40 && sha.All(character => character == '\0') ? "AllNul" : "Invalid";
        }

        private static bool IsRelativePath(string path)
        {
            return path != null && !Path.IsPathRooted(path) && !path.Contains(':') &&
                path.Split('/', '\\').All(part => part != "." && part != "..");
        }

        private static int GetDistance(string path, string target)
        {
            return target.Count(character => character == '/') - path.Count(character => character == '/');
        }
    }
}
