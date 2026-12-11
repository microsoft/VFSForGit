using GVFS.Common;
using GVFS.Common.Database;
using GVFS.Common.FileSystem;
using GVFS.Common.NamedPipes;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class PathInspectionTests
    {
        private string root;

        [SetUp]
        public void SetUp()
        {
            this.root = Path.Combine(Path.GetTempPath(), "PathInspectionTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(this.root, "databases"));
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(this.root, recursive: true);
        }

        [TestCase("folder/../secret")]
        [TestCase("folder\\secret")]
        [TestCase("C:/secret")]
        [TestCase("folder/file:stream")]
        [TestCase("folder/\u0003secret")]
        [TestCase("folder/*")]
        [TestCase("/absolute")]
        public void RejectsUnsafeMountRequestPaths(string path)
        {
            Assert.That(new PathInspectionRequest { Path = path }.IsValid(), Is.False);
        }

        [TestCase("")]
        [TestCase("folder/file [1].txt")]
        [TestCase("folder/\u00e9.txt")]
        public void AcceptsLiteralRelativePaths(string path)
        {
            Assert.That(new PathInspectionRequest { Path = path }.IsValid(), Is.True);
        }

        [TestCase]
        public void MissingPlaceholderDatabaseDoesNotCreateOne()
        {
            InspectionSource result = PathInspectionReader.ReadPlaceholders(this.root, "folder/file");
            Assert.That(result.Status, Is.EqualTo("Failed"));
            Assert.That(result.Error, Is.Not.Empty);
            Assert.That(Directory.GetFiles(Path.Combine(this.root, "databases")), Is.Empty);
        }

        [TestCase]
        public void PlaceholderQueryIncludesAncestorsAndLiteralSqlCharactersOnly()
        {
            string path = Path.Combine(this.root, GVFSConstants.DotGVFS.Databases.VFSForGit);
            using (SqliteConnection connection = new SqliteConnection("Data Source=" + path + ";Pooling=False"))
            {
                connection.Open();
                PlaceholderTable.CreateTable(connection, caseSensitiveFileSystem: false);
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "INSERT INTO Placeholder VALUES ('folder', 1, NULL), ('folder\\a%''b.txt', 0, '0123456789012345678901234567890123456789'), ('folder\\other.txt', 0, 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'), ('folder\\wide.txt', 9223372036854775807, NULL);";
                    command.ExecuteNonQuery();
                }
            }

            byte[] before = File.ReadAllBytes(path);
            InspectionSource result = PathInspectionReader.ReadPlaceholders(this.root, "FOLDER/a%'b.txt");
            Assert.That(result.Status, Is.EqualTo("Complete"));
            Assert.That(result.Entries.Select(entry => entry.Path), Is.EquivalentTo(new[] { "folder", "folder\\a%'b.txt" }));
            Assert.That(result.Entries.Single(entry => entry.Path.EndsWith(".txt", StringComparison.Ordinal)).Sha,
                Is.EqualTo("0123456789012345678901234567890123456789"));
            Assert.That(result.Entries.Single(entry => entry.Path == "folder").Kind, Is.EqualTo("PartialFolder"));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            InspectionSource wide = PathInspectionReader.ReadPlaceholders(this.root, "folder/wide.txt");
            Assert.That(wide.Status, Is.EqualTo("Complete"));
            Assert.That(wide.Entries.Single(entry => entry.Path.EndsWith("wide.txt", StringComparison.Ordinal)).Kind,
                Is.EqualTo("Unknown(9223372036854775807)"));
        }

        [TestCase]
        [Category("ExceptionExpected")]
        public void MalformedPlaceholderRowsRemainASourceFailure()
        {
            string path = Path.Combine(this.root, GVFSConstants.DotGVFS.Databases.VFSForGit);
            using (SqliteConnection connection = new SqliteConnection("Data Source=" + path + ";Pooling=False"))
            {
                connection.Open();
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "CREATE TABLE Placeholder (path TEXT, pathType TINYINT, sha TEXT); INSERT INTO Placeholder VALUES ('folder\\file.txt', NULL, NULL);";
                    command.ExecuteNonQuery();
                }
            }

            InspectionSource result = PathInspectionReader.ReadPlaceholders(this.root, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Failed"));
            Assert.That(result.Error, Does.Contain("invalid row"));
        }

        [TestCase]
        public void ReplaysModifiedPathRemovalsAndRecursiveAncestorOwnership()
        {
            File.WriteAllText(
                Path.Combine(this.root, GVFSConstants.DotGVFS.Databases.ModifiedPaths),
                "A folder/file.txt\r\nD folder/file.txt\r\nA folder/\r\nA other/file.txt\r\n");
            InspectionSource result = PathInspectionReader.ReadModifiedPaths(this.root, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Complete"));
            Assert.That(result.Entries.Count, Is.EqualTo(1));
            Assert.That(result.Entries[0].Path, Is.EqualTo("folder/"));
            Assert.That(result.Entries[0].Kind, Is.EqualTo("RecursiveFolder"));
        }

        [TestCase]
        public void InvalidModifiedPathRecordsAreNotReportedAsAnEmptyDatabase()
        {
            File.WriteAllText(Path.Combine(this.root, GVFSConstants.DotGVFS.Databases.ModifiedPaths), "not a database record\r\n");
            InspectionSource result = PathInspectionReader.ReadModifiedPaths(this.root, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Failed"));
            Assert.That(result.Error, Does.Contain("invalid record"));
        }

        [TestCase]
        public void IncompleteAppendIsNotReportedAsACompleteModifiedPathSnapshot()
        {
            File.WriteAllText(Path.Combine(this.root, GVFSConstants.DotGVFS.Databases.ModifiedPaths), "A folder/file.txt\r\nA torn");
            InspectionSource result = PathInspectionReader.ReadModifiedPaths(this.root, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Partial"));
            Assert.That(result.Error, Does.Contain("incomplete final record"));
            Assert.That(result.Entries.Single().Path, Is.EqualTo("folder/file.txt"));
            Assert.That(result.RawTailBase64, Is.Not.Empty);
        }

        [TestCase]
        public void ReplayUsesExactDeleteKeysBeforeCaseInsensitiveMembership()
        {
            File.WriteAllText(Path.Combine(this.root, GVFSConstants.DotGVFS.Databases.ModifiedPaths),
                "A folder/File.txt\r\nD folder/file.txt\r\n");
            InspectionSource result = PathInspectionReader.ReadModifiedPaths(this.root, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Complete"));
            Assert.That(result.Entries.Single().Path, Is.EqualTo("folder/file.txt"));
        }

        [TestCase]
        public void ExcessiveDepthIsRejectedBeforeServerWork()
        {
            string path = string.Join("/", Enumerable.Repeat("x", 16384));
            Assert.That(new PathInspectionRequest { Path = path }.IsValid(), Is.False);
            Assert.That(new PathInspectionRequest { Path = "folder/file.txt" }.IsValid(), Is.True);
        }

        [TestCase]
        public void TerminalControlsAndFormatCharactersRemainEscaped()
        {
            Assert.That(DisplayString.Escape("name\u001b]0;title\u0007\u202e"), Is.EqualTo("name\\u001B]0;title\\u0007\\u202E"));
            Assert.That(DisplayString.Escape("tag\U000E0001"), Is.EqualTo("tag\\uDB40\\uDC01"));
        }

        [TestCase]
        public void LargeEscapedSnapshotsRetainTheTargetWithinTheWireBudget()
        {
            MountPathInspection response = new MountPathInspection { Status = "Complete" };
            string path = string.Empty;
            for (int i = 0; i < 250; i++)
            {
                path += (i == 0 ? string.Empty : "/") + new string('\u4e2d', 6);
                response.Projection.Entries.Add(new InspectionEntry { Path = path, Kind = "Folder" });
            }

            response.Path = path;
            response.Projection.Status = "Complete";
            Assert.That(new PathInspectionRequest { Path = path }.IsValid(), Is.True);
            string body = response.ToResponseBody();
            Assert.That(System.Text.Encoding.UTF8.GetByteCount(body), Is.LessThan(1024 * 1024));
            MountPathInspection decoded = GVFSJsonOptions.Deserialize<MountPathInspection>(body);
            Assert.That(decoded.Status, Is.EqualTo("Partial"));
            Assert.That(decoded.Projection.Entries.Single().Path, Is.EqualTo(path));
        }

        [TestCase]
        public void StructuredReportsRoundTripThroughTheAotSerializer()
        {
            PathInspection result = GVFSJsonOptions.Deserialize<PathInspection>(GVFSJsonOptions.Serialize(new PathInspection
            {
                Path = @"mock:\repo\src\file.txt",
                Mount = new MountPathInspection { Status = "Busy", Error = "The projection is busy." },
                Index = new IndexPathInspection { Status = "Complete" },
                FileSystem = new FileSystemPathInspection
                {
                    Status = "Complete",
                    Entries = new System.Collections.Generic.List<FileSystemPathEntry>
                    {
                        new FileSystemPathEntry
                        {
                            Path = @"mock:\repo\src\file.txt",
                            ReparseDataBase64 = "AAECAwQ=",
                            ProjFsReparseData = new ProjFsReparseData { Status = "Decoded", ContentIdKind = "AllNul" },
                        },
                    },
                },
            }));
            Assert.That(result.SchemaVersion, Is.EqualTo(1));
            Assert.That(result.Mount.Status, Is.EqualTo("Busy"));
            Assert.That(result.Index.Status, Is.EqualTo("Complete"));
            Assert.That(result.FileSystem.Entries[0].ReparseDataBase64, Is.EqualTo("AAECAwQ="));
            Assert.That(result.FileSystem.Entries[0].ProjFsReparseData.ContentIdKind, Is.EqualTo("AllNul"));
        }

        [TestCase]
        public void DiscoveryDoesNotUseAnAncestorWithUnknownReparseState()
        {
            FileSystemPathInspection snapshot = new FileSystemPathInspection();
            snapshot.Entries.Add(new FileSystemPathEntry { Path = @"mock:\repo", IsInspectionRoot = true, Presence = "Present", IsDirectory = true, ReparseTagValue = 0 });
            snapshot.Entries.Add(new FileSystemPathEntry { Path = @"mock:\repo\unsafe", Presence = "Present", IsDirectory = true });
            Assert.That(InspectionPaths.GetDiscoveryDirectory(snapshot), Is.EqualTo(@"mock:\repo"));
        }

        [TestCase]
        public void DiscoveryDoesNotUseContradictoryReparseEvidence()
        {
            FileSystemPathInspection snapshot = new FileSystemPathInspection();
            snapshot.Entries.Add(new FileSystemPathEntry
            {
                Path = @"mock:\unsafe",
                Presence = "Present",
                IsDirectory = true,
                ReparseTagValue = 0,
                DescendantSkipReason = "AncestorReparseStateInconsistent",
            });
            Assert.That(InspectionPaths.GetDiscoveryDirectory(snapshot), Is.Null);
        }

        [TestCase]
        public void PhysicalLongNamesResolveShortAliasesForLogicalQueries()
        {
            string drive = Path.GetPathRoot(this.root);
            FileSystemPathInspection snapshot = new FileSystemPathInspection();
            snapshot.Entries.Add(new FileSystemPathEntry { Path = drive, IsInspectionRoot = true });
            snapshot.Entries.Add(new FileSystemPathEntry { Path = Path.Combine(drive, "LONGNA~1"), PhysicalName = "LongName" });
            snapshot.Entries.Add(new FileSystemPathEntry { Path = Path.Combine(drive, "LONGNA~1", "FILENA~1.TXT"), PhysicalName = "FileName.txt" });
            Assert.That(InspectionPaths.GetCanonicalTarget(snapshot, Path.Combine(drive, "LONGNA~1", "FILENA~1.TXT")),
                Is.EqualTo(Path.Combine(drive, "LongName", "FileName.txt")));
        }

        [TestCase]
        public void TeardownCannotOverlapAnInspection()
        {
            PathInspectionGate gate = new PathInspectionGate();
            using (ManualResetEventSlim entered = new ManualResetEventSlim())
            using (ManualResetEventSlim release = new ManualResetEventSlim())
            {
                bool tornDown = false;
                Task capture = Task.Run(() => gate.Inspect("file.txt", () =>
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) { throw new TimeoutException(); }
                    Assert.That(tornDown, Is.False);
                    return new MountPathInspection { Status = "Complete" };
                }));
                try
                {
                    Assert.That(entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
                    Task teardown = Task.Run(() => gate.ExcludeInspection(() => tornDown = true));
                    Assert.That(teardown.Wait(100), Is.False);
                    release.Set();
                    Assert.That(Task.WaitAll(new[] { capture, teardown }, 10000), Is.True);
                    Assert.That(tornDown, Is.True);
                }
                finally
                {
                    release.Set();
                    capture.GetAwaiter().GetResult();
                }
            }
        }

        [TestCase]
        public void InspectionReturnsBusyDuringCallbackTeardown()
        {
            PathInspectionGate gate = new PathInspectionGate();
            using (ManualResetEventSlim entered = new ManualResetEventSlim())
            using (ManualResetEventSlim release = new ManualResetEventSlim())
            {
                Task teardown = Task.Run(() => gate.ExcludeInspection(() =>
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) { throw new TimeoutException(); }
                }));
                try
                {
                    Assert.That(entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
                    MountPathInspection result = gate.Inspect("file.txt", () => throw new InvalidOperationException("Capture must not run."));
                    Assert.That(result.Status, Is.EqualTo("Busy"));
                    Assert.That(result.Path, Is.EqualTo("file.txt"));
                }
                finally
                {
                    release.Set();
                    teardown.GetAwaiter().GetResult();
                }
            }
        }
    }
}
