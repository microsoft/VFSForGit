using GVFS.Common;
using GVFS.UnitTests.Mock.Git;
using GVFS.Virtualization.Projection;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace GVFS.UnitTests.Virtualization.Projection
{
    [TestFixture]
    public class PathInspectionIndexTests
    {
        private string root;

        [SetUp]
        public void SetUp()
        {
            this.root = Path.Combine(Path.GetTempPath(), "InspectIndex-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.root);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(this.root, recursive: true);
        }

        [TestCase]
        public void InspectsV4IndexWithoutChangingItsBytes()
        {
            string index = Path.Combine(this.root, "index");
            byte[] bytes = CreateIndex(
                new GitIndexV4Writer.Entry("folder/file.txt", GitIndexV4Writer.ExecutableFileMode, new string('a', 40))
                {
                    MergeState = GitIndexProjection.GitIndexParser.MergeStage.Yours,
                    SkipWorktree = false,
                },
                new GitIndexV4Writer.Entry("folder/other.txt"));
            File.WriteAllBytes(index, bytes);
            IndexPathInspection result = GitIndexProjection.InspectIndex(index, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Complete"), result.Error);
            Assert.That(result.Entries.Count, Is.EqualTo(1));
            Assert.That(result.Entries[0].Path, Is.EqualTo("folder/file.txt"));
            Assert.That(result.Entries[0].Sha, Is.EqualTo(new string('a', 40)));
            Assert.That(result.Entries[0].Stage, Is.EqualTo(2));
            Assert.That(result.Entries[0].SkipWorktree, Is.False);
            Assert.That(result.Entries[0].Mode, Is.EqualTo("755"));
            Assert.That(File.ReadAllBytes(index), Is.EqualTo(bytes));
        }

        [TestCase]
        public void MissingPathIsDistinctFromAnUnreadableIndex()
        {
            string index = Path.Combine(this.root, "index");
            File.WriteAllBytes(index, CreateIndex(new GitIndexV4Writer.Entry("folder/file.txt")));
            IndexPathInspection missing = GitIndexProjection.InspectIndex(index, "not-tracked.txt");
            Assert.That(missing.Status, Is.EqualTo("Complete"));
            Assert.That(missing.Entries, Is.Empty);
            File.WriteAllText(index, "invalid index");
            IndexPathInspection corrupt = GitIndexProjection.InspectIndex(index, "not-tracked.txt");
            Assert.That(corrupt.Status, Is.EqualTo("Failed"));
            Assert.That(corrupt.Error, Is.Not.Empty);
        }

        [TestCase]
        [Category("ExceptionExpected")]
        public void SparseIndexIsAnUnsupportedSourceRatherThanACommandFailure()
        {
            string index = Path.Combine(this.root, "index");
            File.WriteAllBytes(index, GitIndexV4Writer.Create(new GitIndexV4Writer.Entry("folder/", GitIndexV4Writer.SparseDirectoryMode)));
            IndexPathInspection result = GitIndexProjection.InspectIndex(index, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Unsupported"));
            Assert.That(result.Error, Does.Contain("sparse"));
            Assert.That(result.DiagnosticDetails, Does.Contain("SparseIndexNotSupportedException"));
        }

        [TestCase]
        [Category("ExceptionExpected")]
        public void MalformedCompressedPathIsAnIndexFailureRatherThanACommandFailure()
        {
            string index = Path.Combine(this.root, "index");
            byte[] bytes = GitIndexV4Writer.Create(new GitIndexV4Writer.Entry("folder/file.txt"));
            bytes[76] = 1;
            File.WriteAllBytes(index, bytes);
            IndexPathInspection result = GitIndexProjection.InspectIndex(index, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Failed"));
            Assert.That(result.Error, Does.Contain("prefix bounds"));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("ExceptionExpected")]
        public void IndexChecksumOrExplicitSkippedHashIsRequired(bool skippedHash)
        {
            string index = Path.Combine(this.root, "index");
            byte[] bytes = CreateIndex(new GitIndexV4Writer.Entry("folder/file.txt"));
            if (skippedHash) { Array.Clear(bytes, bytes.Length - 20, 20); }
            else { bytes[bytes.Length - 1] ^= 0xff; }
            File.WriteAllBytes(index, bytes);
            IndexPathInspection result = GitIndexProjection.InspectIndex(index, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo(skippedHash ? "Complete" : "Failed"));
        }

        [TestCase(8)]
        [TestCase(12)]
        [TestCase(75)]
        [TestCase(85)]
        [Category("ExceptionExpected")]
        public void TruncatedIndexCannotEstablishAbsence(int length)
        {
            string index = Path.Combine(this.root, "index");
            byte[] bytes = CreateIndex(new GitIndexV4Writer.Entry("folder/file.txt"));
            File.WriteAllBytes(index, bytes.Take(length).ToArray());
            IndexPathInspection result = GitIndexProjection.InspectIndex(index, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Failed"));
            Assert.That(result.Error, Is.Not.Empty);
        }

        [TestCase]
        [Category("ExceptionExpected")]
        public void OverflowingPrefixCannotEscapeTheIndexSourceBoundary()
        {
            string index = Path.Combine(this.root, "index");
            byte[] bytes = CreateIndex(new GitIndexV4Writer.Entry("folder/file.txt"));
            for (int i = 76; i < 82; i++) { bytes[i] = 0xff; }
            File.WriteAllBytes(index, bytes);
            Assert.That(GitIndexProjection.InspectIndex(index, "folder/file.txt").Status, Is.EqualTo("Failed"));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("ExceptionExpected")]
        public void ExtensionFramingIsRequiredWithASkippedHash(bool valid)
        {
            string index = Path.Combine(this.root, "index");
            byte[] header = GitIndexV4Writer.Create();
            byte[] extension = valid ? new byte[] { 84, 82, 69, 69, 0, 0, 0, 0 } : new byte[] { 84 };
            File.WriteAllBytes(index, header.Concat(extension).Concat(new byte[20]).ToArray());
            Assert.That(GitIndexProjection.InspectIndex(index, "missing.txt").Status, Is.EqualTo(valid ? "Complete" : "Failed"));
        }

        [TestCase]
        [Category("ExceptionExpected")]
        public void PrematureEofRemainsNonRetryableIndexCorruption()
        {
            using (MemoryStream stream = new MemoryStream(new byte[] { 68, 73, 82, 67, 0, 0, 0, 4 }))
            {
                Assert.Throws<InvalidDataException>(() => GitIndexProjection.GitIndexParser.ValidateIndex(GVFS.Common.Tracing.NullTracer.Instance, stream));
            }
        }

        [TestCase]
        public void ReadsEntriesAcrossARealPageBoundary()
        {
            string index = Path.Combine(this.root, "index");
            GitIndexV4Writer.Entry[] entries = Enumerable.Range(0, 9000)
                .Select(number => new GitIndexV4Writer.Entry("folder/file-" + number.ToString("D5") + ".txt")).ToArray();
            byte[] bytes = CreateIndex(entries);
            Assert.That(bytes.Length, Is.GreaterThan(512 * 1024));
            File.WriteAllBytes(index, bytes);
            IndexPathInspection result = GitIndexProjection.InspectIndex(index, "folder/file-08999.txt");
            Assert.That(result.Status, Is.EqualTo("Complete"), result.Error);
            Assert.That(result.Entries.Single().Path, Is.EqualTo("folder/file-08999.txt"));
        }

        private static byte[] CreateIndex(params GitIndexV4Writer.Entry[] entries)
        {
            byte[] contents = GitIndexV4Writer.Create(entries);
            return contents.Concat(SHA1.HashData(contents)).ToArray();
        }
    }
}
