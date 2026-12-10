using GVFS.Common;
using GVFS.UnitTests.Mock.Git;
using GVFS.Virtualization.Projection;
using NUnit.Framework;
using System;
using System.IO;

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
            byte[] bytes = GitIndexV4Writer.Create(
                new GitIndexV4Writer.Entry("folder/file.txt"),
                new GitIndexV4Writer.Entry("folder/other.txt"));
            File.WriteAllBytes(index, bytes);
            IndexPathInspection result = GitIndexProjection.InspectIndex(index, "folder/file.txt");
            Assert.That(result.Status, Is.EqualTo("Complete"), result.Error);
            Assert.That(result.Entries.Count, Is.EqualTo(1));
            Assert.That(result.Entries[0].Path, Is.EqualTo("folder/file.txt"));
            Assert.That(result.Entries[0].Sha, Has.Length.EqualTo(40));
            Assert.That(result.Entries[0].Stage, Is.EqualTo(0));
            Assert.That(File.ReadAllBytes(index), Is.EqualTo(bytes));
        }

        [TestCase]
        public void MissingPathIsDistinctFromAnUnreadableIndex()
        {
            string index = Path.Combine(this.root, "index");
            File.WriteAllBytes(index, GitIndexV4Writer.Create(new GitIndexV4Writer.Entry("folder/file.txt")));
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
    }
}
