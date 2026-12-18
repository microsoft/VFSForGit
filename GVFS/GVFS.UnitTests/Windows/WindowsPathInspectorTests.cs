using GVFS.Common.FileSystem;
using GVFS.Platform.Windows;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace GVFS.UnitTests.Windows
{
    [TestFixture]
    public class WindowsPathInspectorTests
    {
        private const uint SymbolicLinkTag = 0xA000000C;
        private const uint MountPointTag = 0xA0000003;
        private const uint DirectoryAttribute = 0x10;
        private const uint ReparsePointAttribute = 0x400;
        private const string GitSha = "0123456789abcdef0123456789ABCDEF01234567";

        private static readonly Guid InstanceId = new Guid("3a6c7d42-5b1e-4f0a-9c8d-112233445566");

        private string tempDirectory;

        [SetUp]
        public void SetUp()
        {
            this.tempDirectory = Path.Combine(Path.GetTempPath(), "GVFSWindowsPathInspectorTests_" + Guid.NewGuid());
            Directory.CreateDirectory(this.tempDirectory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(this.tempDirectory))
            {
                Directory.Delete(this.tempDirectory, recursive: true);
            }
        }

        [TestCase(1u)]
        [TestCase(2u)]
        public void DecodeReparseDataDecodesFilePlaceholder(uint version)
        {
            byte[] buffer = CreateProjFsBuffer(version: version, flags: 0x1, contentId: Encoding.Unicode.GetBytes(GitSha), name: "dir\\file.txt");

            ProjFsReparseData decoded = WindowsPathInspector.DecodeReparseData(buffer);

            decoded.Status.ShouldEqual(ProjFsReparseData.StatusDecoded);
            decoded.Tag.ShouldEqual(WindowsPathInspector.ProjFsReparseTag);
            decoded.TagHex.ShouldEqual("0x9000001C");
            decoded.Version.ShouldEqual(version);
            decoded.FlagNames.ShouldMatchInOrder("Immutable");
            decoded.IsVirtualizationRoot.ShouldEqual(false);
            decoded.VirtualizationInstanceId.ShouldEqual(InstanceId.ToString());
            decoded.ProviderIdFirstByte.ShouldEqual(1);
            decoded.ContentIdKind.ShouldEqual(ProjFsReparseData.ContentIdKindGitSha);
            decoded.ContentIdSha.ShouldEqual(GitSha);
            decoded.ContentIdHasNonZeroTrailingBytes.ShouldEqual(false);
            decoded.NameLength.ShouldEqual(24);
            decoded.VirtualName.ShouldEqual("dir\\file.txt");
        }

        [TestCase]
        public void DecodeReparseDataDistinguishesAllNulRootFromAllZeroHexFolder()
        {
            ProjFsReparseData root = WindowsPathInspector.DecodeReparseData(CreateProjFsBuffer(flags: 0x10, contentId: new byte[0], name: string.Empty));
            root.Status.ShouldEqual(ProjFsReparseData.StatusDecoded);
            root.IsVirtualizationRoot.ShouldEqual(true);
            root.FlagNames.ShouldMatchInOrder("VirtualizationRoot");
            root.ContentIdKind.ShouldEqual(ProjFsReparseData.ContentIdKindAllNul);
            root.ContentIdSha.ShouldBeNull();
            root.VirtualName.ShouldEqual(string.Empty);

            ProjFsReparseData folder = WindowsPathInspector.DecodeReparseData(CreateProjFsBuffer(contentId: Encoding.Unicode.GetBytes(new string('0', 40))));
            folder.Status.ShouldEqual(ProjFsReparseData.StatusDecoded);
            folder.IsVirtualizationRoot.ShouldEqual(false);
            folder.ContentIdKind.ShouldEqual(ProjFsReparseData.ContentIdKindAllZeroHexSha);
            folder.ContentIdSha.ShouldEqual(new string('0', 40));
        }

        [TestCase]
        public void DecodeReparseDataReportsUnexpectedContentAndFlags()
        {
            byte[] contentId = new byte[128];
            Encoding.Unicode.GetBytes(GitSha.Substring(0, 39) + "g").CopyTo(contentId, 0);
            contentId[100] = 0xFF;

            ProjFsReparseData decoded = WindowsPathInspector.DecodeReparseData(CreateProjFsBuffer(flags: 0x10 | 0x400, contentId: contentId));

            decoded.Status.ShouldEqual(ProjFsReparseData.StatusDecoded);
            decoded.ContentIdKind.ShouldEqual(ProjFsReparseData.ContentIdKindOther);
            decoded.ContentIdSha.ShouldBeNull();
            decoded.ContentIdHasNonZeroTrailingBytes.ShouldEqual(true);
            decoded.FlagNames.ShouldMatchInOrder("VirtualizationRoot", "Unknown:0x00000400");
        }

        [TestCase(0)]
        [TestCase(7)]
        public void DecodeReparseDataRejectsTruncatedHeader(int length)
        {
            ProjFsReparseData decoded = WindowsPathInspector.DecodeReparseData(new byte[length]);

            decoded.Status.ShouldEqual(ProjFsReparseData.StatusTruncatedHeader);
            decoded.BufferLength.ShouldEqual(length);
            Assert.That(decoded.Tag, Is.Null);
        }

        [TestCase(1)]
        [TestCase(-1)]
        public void DecodeReparseDataRejectsDeclaredLengthMismatch(int delta)
        {
            byte[] buffer = CreateProjFsBuffer();
            int declared = buffer.Length - 8 + delta;
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)declared);

            ProjFsReparseData decoded = WindowsPathInspector.DecodeReparseData(buffer);

            decoded.Status.ShouldEqual(ProjFsReparseData.StatusLengthMismatch);
            decoded.DeclaredDataLength.ShouldEqual(declared);
            Assert.That(decoded.Version, Is.Null);
        }

        [TestCase]
        public void DecodeReparseDataDoesNotDecodeOtherTags()
        {
            byte[] buffer = CreateProjFsBuffer();
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, SymbolicLinkTag);

            ProjFsReparseData decoded = WindowsPathInspector.DecodeReparseData(buffer);

            decoded.Status.ShouldEqual(ProjFsReparseData.StatusNotProjFsTag);
            decoded.TagHex.ShouldEqual("0xA000000C");
            Assert.That(decoded.Version, Is.Null);
        }

        [TestCase]
        public void DecodeReparseDataRejectsTruncatedProjFsData()
        {
            byte[] buffer = new byte[8 + WindowsPathInspector.ProjFsNameOffset - 1];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, WindowsPathInspector.ProjFsReparseTag);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)(buffer.Length - 8));

            WindowsPathInspector.DecodeReparseData(buffer).Status.ShouldEqual(ProjFsReparseData.StatusTruncatedProjFsData);
        }

        [TestCase(0u)]
        [TestCase(3u)]
        public void DecodeReparseDataRejectsUnsupportedVersion(uint version)
        {
            ProjFsReparseData decoded = WindowsPathInspector.DecodeReparseData(CreateProjFsBuffer(version: version));

            decoded.Status.ShouldEqual(ProjFsReparseData.StatusUnsupportedVersion);
            decoded.Version.ShouldEqual(version);
            decoded.VirtualName.ShouldBeNull();
        }

        [TestCase(23)]
        [TestCase(26)]
        [TestCase(22)]
        [TestCase(65535)]
        public void DecodeReparseDataRejectsUnexpectedNameLength(int nameLength)
        {
            byte[] buffer = CreateProjFsBuffer(name: "dir\\file.txt");
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8 + WindowsPathInspector.ProjFsNameLengthOffset), (ushort)nameLength);

            ProjFsReparseData decoded = WindowsPathInspector.DecodeReparseData(buffer);

            decoded.Status.ShouldEqual(ProjFsReparseData.StatusUnexpectedNameLength);
            decoded.NameLength.ShouldEqual(nameLength);
            decoded.VirtualName.ShouldBeNull();
        }

        [TestCase]
        public void TryCreateInspectionPlanListsAncestorsRootFirst()
        {
            WindowsPathInspector.TryCreateInspectionPlan(@"C:\Repo\src\a\b.txt", @"c:\repo\SRC\", out List<string> paths, out string error).ShouldBeTrue(error);

            paths.ShouldMatchInOrder(@"c:\repo\SRC", @"C:\Repo\src\a", @"C:\Repo\src\a\b.txt");
        }

        [TestCase]
        public void TryCreateInspectionPlanAcceptsDriveRoot()
        {
            WindowsPathInspector.TryCreateInspectionPlan(@"D:\repo\file", @"D:\", out List<string> paths, out string error).ShouldBeTrue(error);

            paths.ShouldMatchInOrder(@"D:\", @"D:\repo", @"D:\repo\file");
        }

        [TestCase]
        public void TryCreateInspectionPlanAcceptsTargetEqualToRoot()
        {
            WindowsPathInspector.TryCreateInspectionPlan(@"C:\repo\src\", @"C:\REPO\src", out List<string> paths, out string error).ShouldBeTrue(error);

            paths.ShouldMatchInOrder(@"C:\REPO\src");
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(@"repo\src\file")]
        [TestCase(@"C:repo\file")]
        [TestCase(@"\\server\share\src\file")]
        [TestCase(@"\\?\C:\repo\src\file")]
        [TestCase(@"C:/repo/src/file")]
        [TestCase(@"C:\repo\src\file:stream")]
        [TestCase(@"C:\repo\src\*.txt")]
        [TestCase(@"C:\repo\src\fi?e")]
        [TestCase(@"C:\repo\src\..\other\file")]
        [TestCase(@"C:\repo\src\.\file")]
        [TestCase(@"C:\repo\src\\file")]
        [TestCase(@"C:\repo\src\file.")]
        [TestCase(@"C:\repo\src\file ")]
        [TestCase(@"C:\repo\src2\file")]
        [TestCase(@"C:\repo\file")]
        [TestCase(@"D:\repo\src\file")]
        public void TryCreateInspectionPlanRejectsUnsafeOrOutsideTarget(string target)
        {
            WindowsPathInspector.TryCreateInspectionPlan(target, @"C:\repo\src", out List<string> paths, out string error).ShouldBeFalse();

            paths.ShouldBeNull();
            error.ShouldNotBeNull();
        }

        [TestCase]
        public void TryCreateInspectionPlanRejectsControlCharacters()
        {
            WindowsPathInspector.TryCreateInspectionPlan("C:\\repo\\src\\fi\0le", @"C:\repo\src", out List<string> paths, out string error).ShouldBeFalse();
            WindowsPathInspector.TryCreateInspectionPlan("C:\\repo\\src\\fi\u001Fle", @"C:\repo\src", out paths, out error).ShouldBeFalse();
        }

        [TestCase(@"C:\repo\..\src")]
        [TestCase(@"C:")]
        [TestCase(null)]
        public void TryCreateInspectionPlanRejectsUnsafeRoot(string root)
        {
            WindowsPathInspector.TryCreateInspectionPlan(@"C:\src\file", root, out List<string> paths, out string error).ShouldBeFalse();

            paths.ShouldBeNull();
            error.ShouldContain("workingDirectoryRoot");
        }

        [TestCase(DirectoryAttribute, 0u, null)]
        [TestCase(DirectoryAttribute, WindowsPathInspector.ProjFsReparseTag, null)]
        [TestCase(DirectoryAttribute | ReparsePointAttribute, WindowsPathInspector.ProjFsReparseTag, null)]
        [TestCase(DirectoryAttribute | ReparsePointAttribute, MountPointTag, FileSystemPathEntry.SkipReasonAncestorNonProjFsReparsePoint)]
        [TestCase(DirectoryAttribute | ReparsePointAttribute, SymbolicLinkTag, FileSystemPathEntry.SkipReasonAncestorNonProjFsReparsePoint)]
        [TestCase(DirectoryAttribute | ReparsePointAttribute, 0u, FileSystemPathEntry.SkipReasonAncestorReparseStateInconsistent)]
        [TestCase(0x20u, 0u, FileSystemPathEntry.SkipReasonAncestorNotDirectory)]
        public void GetDescendantSkipReasonFollowsOnlyPlainOrProjFsDirectories(uint attributes, uint reparseTag, string expectedReason)
        {
            FileSystemPathEntry ancestor = new FileSystemPathEntry
            {
                Presence = FileSystemPathEntry.PresencePresent,
                Attributes = attributes,
                ReparseTagValue = reparseTag,
            };

            WindowsPathInspector.GetDescendantSkipReason(ancestor).ShouldEqual(expectedReason);
        }

        [TestCase]
        public void GetDescendantSkipReasonStopsWhenAncestorStateIsNotKnown()
        {
            WindowsPathInspector.GetDescendantSkipReason(new FileSystemPathEntry { Presence = FileSystemPathEntry.PresenceNotOnDisk })
                .ShouldEqual(FileSystemPathEntry.SkipReasonAncestorNotOnDisk);
            WindowsPathInspector.GetDescendantSkipReason(new FileSystemPathEntry { Presence = FileSystemPathEntry.PresenceFailed })
                .ShouldEqual(FileSystemPathEntry.SkipReasonAncestorInspectionFailed);
            WindowsPathInspector.GetDescendantSkipReason(new FileSystemPathEntry { Presence = FileSystemPathEntry.PresencePresent, ReparseTagValue = 0 })
                .ShouldEqual(FileSystemPathEntry.SkipReasonAncestorTypeUnknown);
            WindowsPathInspector.GetDescendantSkipReason(new FileSystemPathEntry { Presence = FileSystemPathEntry.PresencePresent, EnumerationAttributes = DirectoryAttribute })
                .ShouldEqual(FileSystemPathEntry.SkipReasonAncestorReparseStateUnknown);
            WindowsPathInspector.GetDescendantSkipReason(new FileSystemPathEntry
            {
                Presence = FileSystemPathEntry.PresencePresent,
                Attributes = DirectoryAttribute | ReparsePointAttribute,
                EnumerationReparseTag = MountPointTag,
                ReparseTagValue = WindowsPathInspector.ProjFsReparseTag,
            }).ShouldEqual(FileSystemPathEntry.SkipReasonAncestorReparseStateInconsistent);
        }

        [TestCase]
        public void GetInspectionStatusTreatsOnlyMissingAncestorsAsComplete()
        {
            List<FileSystemPathEntry> entries = new List<FileSystemPathEntry>
            {
                new FileSystemPathEntry { Path = "a", Presence = FileSystemPathEntry.PresencePresent },
                new FileSystemPathEntry { Path = "b", Presence = FileSystemPathEntry.PresenceNotOnDisk },
                new FileSystemPathEntry { Path = "c", Presence = FileSystemPathEntry.PresenceSkippedAncestor, SkipReason = FileSystemPathEntry.SkipReasonAncestorNotOnDisk },
            };
            WindowsPathInspector.GetInspectionStatus(entries, out string detail).ShouldEqual(FileSystemPathInspection.StatusComplete);
            detail.ShouldBeNull();

            entries[2].SkipReason = FileSystemPathEntry.SkipReasonAncestorNonProjFsReparsePoint;
            WindowsPathInspector.GetInspectionStatus(entries, out detail).ShouldEqual(FileSystemPathInspection.StatusPartial);
            detail.ShouldContain("'c'", FileSystemPathEntry.SkipReasonAncestorNonProjFsReparsePoint);

            entries[2].SkipReason = FileSystemPathEntry.SkipReasonAncestorNotOnDisk;
            entries[0].Errors.Add(new FileSystemNativeError { Api = "Test", Win32Error = 5 });
            WindowsPathInspector.GetInspectionStatus(entries, out detail).ShouldEqual(FileSystemPathInspection.StatusPartial);
            detail.ShouldContain("'a'");

            entries[0].Errors.Clear();
            entries[1].Presence = FileSystemPathEntry.PresenceFailed;
            WindowsPathInspector.GetInspectionStatus(entries, out detail).ShouldEqual(FileSystemPathInspection.StatusPartial);
            detail.ShouldContain("'b'");
        }

        [TestCase]
        public void SetVirtualizationInstanceIdMatchesComparesWithNearestVirtualizationRoot()
        {
            Guid otherInstanceId = Guid.NewGuid();
            List<FileSystemPathEntry> entries = new List<FileSystemPathEntry>
            {
                new FileSystemPathEntry(),
                CreateDecodedEntry(InstanceId, flags: 0),
                CreateDecodedEntry(InstanceId, flags: 0x10),
                CreateDecodedEntry(InstanceId, flags: 0),
                CreateDecodedEntry(otherInstanceId, flags: 0),
                new FileSystemPathEntry(),
            };
            entries[5].ProjFsReparseData = new ProjFsReparseData { Status = ProjFsReparseData.StatusUnsupportedVersion };

            WindowsPathInspector.SetVirtualizationInstanceIdMatches(entries);

            entries.Select(entry => entry.VirtualizationInstanceIdMatchesVirtualizationRoot).ShouldMatchInOrder(null, null, null, true, false, null);
        }

        [TestCase]
        public void InspectReportsPhysicalPlainFile()
        {
            string directory = Path.Combine(this.tempDirectory, "dir");
            string file = Path.Combine(directory, "file.txt");
            Directory.CreateDirectory(directory);
            File.WriteAllText(file, "contents");

            FileSystemPathInspection inspection = WindowsPathInspector.Inspect(file, this.tempDirectory);

            inspection.Status.ShouldEqual(FileSystemPathInspection.StatusComplete, inspection.StatusDetail);
            inspection.Error.ShouldBeNull();
            inspection.NativeErrorCount.ShouldEqual(0);
            inspection.Entries.Select(entry => entry.Path).ShouldMatchInOrder(this.tempDirectory, directory, file);
            inspection.Entries[0].IsInspectionRoot.ShouldBeTrue();
            inspection.Entries[0].IsDirectory.ShouldEqual(true);
            inspection.Entries[1].IsDirectory.ShouldEqual(true);

            FileSystemPathEntry target = inspection.Entries[2];
            target.IsTarget.ShouldBeTrue();
            target.Presence.ShouldEqual(FileSystemPathEntry.PresencePresent);
            target.IsDirectory.ShouldEqual(false);
            target.PhysicalName.ShouldEqual("file.txt");
            target.ReparsePointQueryResult.ShouldEqual(FileSystemPathEntry.ReparseQueryNotAReparsePoint);
            target.ReparseTagValue.ShouldEqual(0u);
            target.ReparseTag.ShouldEqual("0x00000000");
            target.ReparseDataBase64.ShouldBeNull();
            target.Length.ShouldEqual(8ul);
            target.FileIndex.ShouldNotBeNull();
            target.FileIdInfoFileId.ShouldNotBeNull();
            target.Errors.ShouldBeEmpty();
        }

        [TestCase]
        public void InspectSkipsDescendantsOfMissingAncestor()
        {
            string missing = Path.Combine(this.tempDirectory, "missing");
            string target = Path.Combine(missing, "file.txt");

            FileSystemPathInspection inspection = WindowsPathInspector.Inspect(target, this.tempDirectory);

            inspection.Status.ShouldEqual(FileSystemPathInspection.StatusComplete, inspection.StatusDetail);
            inspection.Entries[1].Presence.ShouldEqual(FileSystemPathEntry.PresenceNotOnDisk);
            Assert.That(inspection.Entries[1].IsDirectory, Is.Null);
            inspection.Entries[1].NotOnDiskEvidence.Win32Error.ShouldEqual(2);
            inspection.Entries[2].Presence.ShouldEqual(FileSystemPathEntry.PresenceSkippedAncestor);
            inspection.Entries[2].SkipReason.ShouldEqual(FileSystemPathEntry.SkipReasonAncestorNotOnDisk);
            Directory.Exists(missing).ShouldBeFalse();
        }

        [TestCase]
        public void InspectHandlesUnicodeLongPath()
        {
            string directory = this.tempDirectory;
            while (directory.Length < 300)
            {
                directory = Path.Combine(directory, "ディレクトリ_" + new string('x', 40));
            }

            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, "ファイル.txt");
            File.WriteAllText(file, "contents");

            FileSystemPathInspection inspection = WindowsPathInspector.Inspect(file, this.tempDirectory);

            inspection.Status.ShouldEqual(FileSystemPathInspection.StatusComplete, inspection.StatusDetail);
            inspection.Entries.Last().Presence.ShouldEqual(FileSystemPathEntry.PresencePresent);
            inspection.Entries.Last().PhysicalName.ShouldEqual("ファイル.txt");
        }

        [TestCase]
        public void InspectStartsAtDriveRoot()
        {
            string file = Path.Combine(this.tempDirectory, "file.txt");
            File.WriteAllText(file, "contents");
            string driveRoot = Path.GetPathRoot(file);

            FileSystemPathInspection inspection = WindowsPathInspector.Inspect(file, driveRoot);

            inspection.Error.ShouldBeNull();
            inspection.Entries.First().Path.ShouldEqual(driveRoot);
            inspection.Entries.Last().Path.ShouldEqual(file);
            FileSystemPathEntry root = inspection.Entries.First();
            root.IsInspectionRoot.ShouldBeTrue();
            root.Presence.ShouldEqual(FileSystemPathEntry.PresencePresent);
            root.IsDirectory.ShouldEqual(true);
            root.PhysicalName.ShouldBeNull();
            root.ReparseTag.ShouldEqual("0x00000000");
            inspection.Entries.ShouldNotContain(entry => entry.Presence == FileSystemPathEntry.PresenceFailed);
        }

        [TestCase]
        public void InspectRejectsTargetOutsideRootWithoutEntries()
        {
            FileSystemPathInspection inspection = WindowsPathInspector.Inspect(Path.GetTempPath(), this.tempDirectory);

            inspection.Status.ShouldEqual(FileSystemPathInspection.StatusPartial);
            inspection.Error.ShouldNotBeNull();
            inspection.Entries.ShouldBeEmpty();
        }

        private static FileSystemPathEntry CreateDecodedEntry(Guid instanceId, uint flags)
        {
            return new FileSystemPathEntry
            {
                ProjFsReparseData = WindowsPathInspector.DecodeReparseData(CreateProjFsBuffer(flags: flags, instanceId: instanceId)),
            };
        }

        private static byte[] CreateProjFsBuffer(uint version = 1, uint flags = 0, Guid? instanceId = null, byte[] contentId = null, string name = "file.txt")
        {
            byte[] nameBytes = Encoding.Unicode.GetBytes(name);
            int dataLength = WindowsPathInspector.ProjFsNameOffset + nameBytes.Length;
            byte[] buffer = new byte[WindowsPathInspector.ReparseHeaderLength + dataLength];
            Span<byte> data = buffer.AsSpan(WindowsPathInspector.ReparseHeaderLength);

            BinaryPrimitives.WriteUInt32LittleEndian(buffer, WindowsPathInspector.ProjFsReparseTag);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)dataLength);
            BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(WindowsPathInspector.ProjFsVersionOffset), version);
            BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(WindowsPathInspector.ProjFsFlagsOffset), flags);
            (instanceId ?? InstanceId).TryWriteBytes(data.Slice(WindowsPathInspector.ProjFsInstanceIdOffset, 16)).ShouldBeTrue();
            data[WindowsPathInspector.ProjFsProviderIdOffset] = 1;
            (contentId ?? Encoding.Unicode.GetBytes(GitSha)).CopyTo(data.Slice(WindowsPathInspector.ProjFsContentIdOffset));
            BinaryPrimitives.WriteUInt16LittleEndian(data.Slice(WindowsPathInspector.ProjFsNameLengthOffset), (ushort)nameBytes.Length);
            nameBytes.CopyTo(data.Slice(WindowsPathInspector.ProjFsNameOffset));
            return buffer;
        }
    }
}
