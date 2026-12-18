using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Tracing;
using NUnit.Framework;
using System;
using System.Linq;
using System.Text.Json;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class PathInspectionTelemetryTests
    {
        private const string Sha = "abcdef0123456789abcdef0123456789abcdef01";

        [TestCase]
        public void RetainsRelativeNamesAndObjectIdsWithoutRawOrMachineSpecificEvidence()
        {
            PathInspection report = CreateReport();
            string before = GVFSJsonOptions.Serialize(report);
            string payload = EventMetadataConverter.SerializeToString(PathInspectionTelemetry.CreateMetadata(report, 0));
            using (JsonDocument json = JsonDocument.Parse(payload))
            {
                JsonElement root = json.RootElement;
                Assert.That(root.GetProperty("InspectionSchemaVersion").GetInt32(), Is.EqualTo(1));
                Assert.That(root.GetProperty("Path").GetString(), Is.EqualTo("folder/file.txt"));
                JsonElement[] records = root.GetProperty("Records").EnumerateObject().Select(property => property.Value).ToArray();
                foreach (string source in new[] { "Index", "Projection", "PlaceholderDatabase", "ModifiedPaths" })
                {
                    JsonElement entry = records.Single(record => record.GetProperty("Source").GetString() == source);
                    Assert.That(entry.GetProperty("IsTarget").GetBoolean(), Is.True);
                    Assert.That(entry.GetProperty("Sha").GetString(), Is.EqualTo(Sha));
                }

                JsonElement physical = records.Single(record =>
                    record.GetProperty("Source").GetString() == "FileSystem" &&
                    record.TryGetProperty("IsTarget", out JsonElement target) && target.GetBoolean());
                Assert.That(physical.GetProperty("ReparseTag").GetInt64(), Is.EqualTo(0x9000001CL));
                Assert.That(physical.GetProperty("ContentIdKind").GetString(), Is.EqualTo("AllNul"));
                Assert.That(physical.GetProperty("InstanceIdMatchesRoot").GetBoolean(), Is.False);
                Assert.That(physical.GetProperty("Win32Errors").GetProperty("0").GetInt32(), Is.EqualTo(87));
            }

            Assert.That(payload, Does.Not.Contain("private"));
            Assert.That(payload, Does.Not.Contain("RawTailBase64"));
            Assert.That(payload, Does.Not.Contain("ReparseDataBase64"));
            Assert.That(payload, Does.Not.Contain("DiagnosticDetails"));
            Assert.That(GVFSJsonOptions.Serialize(report), Is.EqualTo(before));
        }

        [TestCase("Unavailable", "ModifiedPathsFile", 0)]
        [TestCase("Unsupported", "ModifiedPathsFile", 0)]
        [TestCase("Failed", "ModifiedPathsFile", 3)]
        public void RetainsUnmountedAndFailedSourceOutcomes(string mountStatus, string modifiedSource, int exitCode)
        {
            PathInspection report = CreateReport();
            report.Mount.Status = mountStatus;
            report.ModifiedPaths.Source = modifiedSource;
            using (JsonDocument json = JsonDocument.Parse(EventMetadataConverter.SerializeToString(PathInspectionTelemetry.CreateMetadata(report, exitCode))))
            {
                Assert.That(json.RootElement.GetProperty("MountStatus").GetString(), Is.EqualTo(mountStatus));
                Assert.That(json.RootElement.GetProperty("ModifiedPathsSource").GetString(), Is.EqualTo(modifiedSource));
                Assert.That(json.RootElement.GetProperty("ExitCode").GetInt32(), Is.EqualTo(exitCode));
            }
        }

        [TestCase(null)]
        [TestCase("../private/outside")]
        [TestCase("C:/private/outside")]
        public void DiscoveryFailureDoesNotGuessARelativePath(string relativePath)
        {
            PathInspection report = CreateReport();
            report.RelativePath = relativePath;
            report.State = "Failed";
            string payload = EventMetadataConverter.SerializeToString(PathInspectionTelemetry.CreateMetadata(report, 3));
            using (JsonDocument json = JsonDocument.Parse(payload))
            {
                Assert.That(json.RootElement.GetProperty("PathAvailable").GetBoolean(), Is.False);
                Assert.That(json.RootElement.GetProperty("Records").EnumerateObject(), Is.Empty);
            }

            Assert.That(payload, Does.Not.Contain("private"));
        }

        [TestCase("private-not-a-git-object")]
        [TestCase("\0\0\0\0")]
        public void InvalidStoredObjectIdsDoNotBecomeArbitraryTelemetryStrings(string value)
        {
            PathInspection report = CreateReport();
            report.Index.Entries[0].Sha = value;
            string payload = EventMetadataConverter.SerializeToString(PathInspectionTelemetry.CreateMetadata(report, 0));
            using (JsonDocument json = JsonDocument.Parse(payload))
            {
                JsonElement index = json.RootElement.GetProperty("Records").EnumerateObject()
                    .Select(property => property.Value).Single(record => record.GetProperty("Source").GetString() == "Index");
                Assert.That(index.GetProperty("ShaKind").GetString(), Is.EqualTo("Invalid"));
                Assert.That(index.TryGetProperty("Sha", out _), Is.False);
            }

            Assert.That(payload, Does.Not.Contain("private"));
        }

        [TestCase]
        public void LongEscapedSnapshotsStayBoundedAndDiscloseOmissions()
        {
            PathInspection report = CreateReport();
            report.RelativePath = new string('\u00e9', 240) + "/file.txt";
            report.FileSystem = null;
            foreach (InspectionSource source in new[] { report.Index, report.Mount.Projection, report.PlaceholderDatabase, report.ModifiedPaths })
            {
                for (int i = 0; i < 40; ++i)
                {
                    source.Entries.Add(new InspectionEntry { Path = report.RelativePath, Kind = "File", Sha = Sha });
                }
            }

            string payload = EventMetadataConverter.SerializeToString(PathInspectionTelemetry.CreateMetadata(report, 0));
            Assert.That(payload.Length, Is.LessThanOrEqualTo(3000));
            using (JsonDocument json = JsonDocument.Parse(payload))
            {
                Assert.That(json.RootElement.GetProperty("PathTruncated").GetBoolean(), Is.True);
                Assert.That(json.RootElement.GetProperty("PathLength").GetInt32(), Is.EqualTo(report.RelativePath.Length));
                Assert.That(json.RootElement.GetProperty("OmittedRecords").GetInt32(), Is.GreaterThan(0));
                Assert.That(json.RootElement.GetProperty("Records").EnumerateObject().Count() +
                    json.RootElement.GetProperty("OmittedRecords").GetInt32(),
                    Is.EqualTo(json.RootElement.GetProperty("TotalRecords").GetInt32()));
            }
        }

        [TestCase]
        public void UnvalidatedPeerProvenanceAndModeDoNotLeakIntoTheSnapshot()
        {
            PathInspection report = CreateReport();
            report.ModifiedPaths.Source = new string('x', 8192) + "private-source";
            report.Mount.Projection.Entries[0].Mode = "private-mode";
            string payload = EventMetadataConverter.SerializeToString(PathInspectionTelemetry.CreateMetadata(report, 0));
            Assert.That(payload.Length, Is.LessThanOrEqualTo(3000));
            Assert.That(payload, Does.Not.Contain("private"));
            using (JsonDocument json = JsonDocument.Parse(payload))
            {
                Assert.That(json.RootElement.GetProperty("ModifiedPathsSource").GetString(), Is.EqualTo("Unknown"));
            }
        }

        private static PathInspection CreateReport()
        {
            PathInspection report = new PathInspection
            {
                Path = @"C:\private-user\repo\src\folder\file.txt",
                WorkingTree = @"C:\private-user\repo\src",
                RelativePath = "folder/file.txt",
                State = "Complete",
                StartedUtc = DateTime.UtcNow.AddSeconds(-1),
                CompletedUtc = DateTime.UtcNow,
                CommandError = "private-error",
                DiagnosticDetails = "private-stack",
                FileSystem = new FileSystemPathInspection { Status = "Complete", NativeErrorCount = 1 },
                Index = new IndexPathInspection { Status = "Complete" },
                Mount = new MountPathInspection { Status = "Complete" },
                PlaceholderDatabase = new InspectionSource { Status = "Complete" },
                ModifiedPaths = new InspectionSource { Status = "Complete", Source = "LiveModifiedPaths", RawTailBase64 = "private-tail" },
            };
            report.FileSystem.Entries.Add(new FileSystemPathEntry { Path = @"C:\private-user", IsInspectionRoot = true, PhysicalName = "private-user" });
            report.FileSystem.Entries.Add(new FileSystemPathEntry { Path = @"C:\private-user\repo", PhysicalName = "repo" });
            report.FileSystem.Entries.Add(new FileSystemPathEntry { Path = report.WorkingTree, PhysicalName = "src" });
            report.FileSystem.Entries.Add(new FileSystemPathEntry { Path = report.WorkingTree + @"\folder", PhysicalName = "folder" });
            FileSystemPathEntry target = new FileSystemPathEntry
            {
                Path = report.Path,
                PhysicalName = "file.txt",
                IsTarget = true,
                Presence = "Present",
                IsDirectory = false,
                ReparseTagValue = 0x9000001C,
                ReparseDataBase64 = "private-buffer",
                FileIndex = "private-file-id",
                VirtualizationInstanceIdMatchesVirtualizationRoot = false,
                ProjFsReparseData = new ProjFsReparseData
                {
                    Status = "Decoded",
                    Version = 1,
                    Flags = 3,
                    ProviderIdFirstByte = 1,
                    ContentIdKind = "AllNul",
                    ContentIdHex = "private-content",
                    ProviderIdHex = "private-provider",
                    VirtualizationInstanceId = "private-instance",
                    VirtualName = "private-name",
                },
            };
            target.Errors.Add(new FileSystemNativeError { Api = "private-api", Win32Error = 87, Message = "private-native-error" });
            report.FileSystem.Entries.Add(target);
            foreach (InspectionSource source in new[] { report.Index, report.Mount.Projection, report.PlaceholderDatabase, report.ModifiedPaths })
            {
                source.Status = "Complete";
                source.DiagnosticDetails = "private-source-stack";
                source.Entries.Add(new InspectionEntry { Path = report.RelativePath, Kind = "File", Sha = Sha });
            }

            return report;
        }
    }
}
