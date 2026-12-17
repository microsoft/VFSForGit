using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Maintenance;
using GVFS.Common.Tracing;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using GVFS.UnitTests.Prefetch;
using Moq;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.UnitTests.Maintenance
{
    [TestFixture]
    public class PackIndexDetectionTests
    {
        private Mock<PhysicalFileSystem> fileSystem;
        private Dictionary<string, byte[]> files;
        private MockTracer tracer;
        private MockGitProcess process;
        private GVFSContext context;
        private string indexPath;

        [SetUp]
        public void SetUp()
        {
            this.tracer = new MockTracer();
            this.process = new MockGitProcess();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(this.process);
            this.files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            this.fileSystem = new Mock<PhysicalFileSystem>();
            this.fileSystem.Setup(fs => fs.DirectoryExists(It.IsAny<string>())).Returns(true);
            this.fileSystem.Setup(fs => fs.FileExists(It.IsAny<string>())).Returns((string path) => this.files.ContainsKey(path));
            this.fileSystem.Setup(fs => fs.GetAttributes(It.IsAny<string>())).Returns((string path) =>
                this.files.ContainsKey(path) ? FileAttributes.Normal : throw new FileNotFoundException("File missing", path));
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                It.IsAny<string>(), FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Returns((string path, FileMode _, FileAccess _, FileShare _, FileOptions _, bool _) =>
                    this.files.TryGetValue(path, out byte[] bytes) ? new MemoryStream(bytes, writable: false) : throw new FileNotFoundException("File missing", path));
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                It.IsAny<string>(), FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, true))
                .Returns(() => new MemoryStream());
            this.fileSystem.Setup(fs => fs.EnumerateFiles(enlistment.GitPackRoot)).Returns(() => this.files.Keys.ToArray());
            this.fileSystem.Setup(fs => fs.ItemsInDirectory(enlistment.GitPackRoot)).Returns(() =>
                this.files.Select(pair => new DirectoryItemInfo
                {
                    Name = Path.GetFileName(pair.Key),
                    FullName = pair.Key,
                    Length = pair.Value.Length,
                }).ToArray());
            MockGitRepo repository = new MockGitRepo(this.tracer, enlistment, this.fileSystem.Object);
            this.context = new GVFSContext(this.tracer, this.fileSystem.Object, repository, enlistment);
            this.indexPath = this.AddPair("prefetch-1000-aaa");
            this.files[Path.ChangeExtension(this.indexPath, ".keep")] = Array.Empty<byte>();
        }

        [TearDown]
        public void TearDown()
        {
            this.context.Dispose();
        }

        [TestCase(PackIndexValidationLevel.Envelope, ExistingPackIndexStatus.Valid)]
        [TestCase(PackIndexValidationLevel.Checksum, ExistingPackIndexStatus.InvalidIndex)]
        public void ChecksumDamageDoesNotUpgradeEnvelopeAssurance(PackIndexValidationLevel level, ExistingPackIndexStatus expected)
        {
            this.files[this.indexPath][^1] ^= 1;
            ExistingPackIndexDiagnosis result = ExistingPackIndexValidator.Diagnose(this.fileSystem.Object, this.indexPath, level);
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(result.Level, Is.EqualTo(level));
            this.AssertNoMutation();
        }

        [TestCase(ExistingPackIndexStatus.MissingIndex)]
        [TestCase(ExistingPackIndexStatus.MissingPack)]
        [TestCase(ExistingPackIndexStatus.Incomplete)]
        [TestCase(ExistingPackIndexStatus.UnsupportedIndex)]
        [TestCase(ExistingPackIndexStatus.InvalidPack)]
        public void MissingUnsupportedAndInterruptedStatesStayDistinct(ExistingPackIndexStatus expected)
        {
            switch (expected)
            {
                case ExistingPackIndexStatus.MissingIndex:
                    this.files.Remove(this.indexPath);
                    break;
                case ExistingPackIndexStatus.MissingPack:
                    this.files.Remove(Path.ChangeExtension(this.indexPath, ".pack"));
                    break;
                case ExistingPackIndexStatus.Incomplete:
                    this.files[Path.ChangeExtension(this.indexPath, ".incomplete")] = Array.Empty<byte>();
                    break;
                case ExistingPackIndexStatus.UnsupportedIndex:
                    this.files[this.indexPath][0] = 0;
                    break;
                case ExistingPackIndexStatus.InvalidPack:
                    this.files[Path.ChangeExtension(this.indexPath, ".pack")][0] = 0;
                    break;
            }

            ExistingPackIndexDiagnosis result = ExistingPackIndexValidator.Diagnose(
                this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Checksum);
            Assert.That(result.Status, Is.EqualTo(expected));
            this.AssertNoMutation();
        }

        [TestCase(5, ExistingPackIndexStatus.AccessDenied)]
        [TestCase(32, ExistingPackIndexStatus.SharingViolation)]
        [TestCase(33, ExistingPackIndexStatus.SharingViolation)]
        [TestCase(21, ExistingPackIndexStatus.DeviceUnavailable)]
        [TestCase(1167, ExistingPackIndexStatus.DeviceUnavailable)]
        [TestCase(1117, ExistingPackIndexStatus.IoFailure)]
        public void IoErrorsAreNotInvalidBytes(int nativeError, ExistingPackIndexStatus expected)
        {
            IOException failure = new IOException("injected I/O failure", unchecked((int)0x80070000) | nativeError);
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false)).Throws(failure);
            ExistingPackIndexDiagnosis result = ExistingPackIndexValidator.Diagnose(
                this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Checksum);
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(result.Exception, Is.SameAs(failure));
            Assert.That(result.FailedPath, Is.EqualTo(this.indexPath));
            this.AssertNoMutation();
        }

        [Test]
        public void InvalidIndexDiagnosisDoesNotRequireAnAvailablePack()
        {
            this.files[this.indexPath][^1] ^= 1;
            this.files.Remove(Path.ChangeExtension(this.indexPath, ".pack"));
            Assert.That(ExistingPackIndexValidator.Diagnose(this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Checksum).Status,
                Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
        }

        [Test]
        public void FullChecksUseThePairedPacksOffsetBounds()
        {
            byte[] index = this.files[this.indexPath];
            PackTestData.SetUInt32(index, 1032 + (24 * 3), 100000);
            PackTestData.Resign(index);
            Assert.That(ExistingPackIndexValidator.Diagnose(this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Checksum).Status,
                Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
        }

        [Test]
        public void NegativeDiagnosisRequiresFreshChecksAndClearsAfterReplacement()
        {
            this.files[this.indexPath][^1] ^= 1;
            Assert.That(this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Checksum).Status,
                Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
            Assert.That(this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Envelope).IsValid, Is.True);
            Assert.That(this.context.PackIndexDiagnostics.RecheckKnownFailure().Status, Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
            this.AddPair("prefetch-1000-aaa");
            Assert.That(this.context.PackIndexDiagnostics.RecheckKnownFailure(), Is.Null);
        }

        [Test]
        public void BudgetsDeferInsteadOfAcceptingOrCallingTheFileCorrupt()
        {
            Assert.That(ExistingPackIndexValidator.Diagnose(
                this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Checksum, maximumIndexLength: 1).Status,
                Is.EqualTo(ExistingPackIndexStatus.Deferred));
            this.fileSystem.Setup(fs => fs.EnumerateFiles(this.context.Enlistment.GitPackRoot))
                .Returns(Enumerable.Repeat(Path.Combine(this.context.Enlistment.GitPackRoot, "unrelated"), PackIndexDiagnostics.MaximumDirectoryEntries + 1));
            Assert.That(this.context.PackIndexDiagnostics.Scan(this.context.Enlistment.GitPackRoot, Array.Empty<string>(), true).Status,
                Is.EqualTo(ExistingPackIndexStatus.Deferred));
            this.AssertNoMutation();
        }

        [Test]
        public void FileCountBudgetDoesNotClaimCompleteCoverage()
        {
            for (int i = 0; i < PackIndexDiagnostics.MaximumChecks; i++)
            {
                this.AddPair("pack-" + i);
            }

            Assert.That(this.context.PackIndexDiagnostics.Scan(this.context.Enlistment.GitPackRoot, Array.Empty<string>(), true).Status,
                Is.EqualTo(ExistingPackIndexStatus.Deferred));
            this.AssertNoMutation();
        }

        [Test]
        public void CheckpointReturnsThePrefixButDoesNotAuthorizeDownloadPastTheFailure()
        {
            string bad = this.AddPair("prefetch-2000-bbb");
            this.files[bad] = new byte[10];
            this.AddPair("prefetch-3000-ccc");
            PrefetchCheckpointDiagnosis checkpoint = this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot);
            Assert.That(checkpoint.Status, Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            Assert.That(checkpoint.Timestamp, Is.EqualTo(1000));
            Assert.That(checkpoint.Failure.IndexPath, Is.EqualTo(bad));
        }

        [Test]
        public void AnOrphanPublicationMarkerIsNotAnEmptyCache()
        {
            this.files.Clear();
            this.files[Path.ChangeExtension(this.indexPath, ".incomplete")] = Array.Empty<byte>();
            PrefetchCheckpointDiagnosis checkpoint = this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot);
            Assert.That(checkpoint.Status, Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            Assert.That(checkpoint.Failure.Status, Is.EqualTo(ExistingPackIndexStatus.Incomplete));
        }

        [Test]
        public void CancellationIsNotCorruption()
        {
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(() => ExistingPackIndexValidator.Diagnose(
                this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Checksum, cancellationToken: cancellation.Token));
        }

        [TestCase(true, 0)]
        [TestCase(true, 1)]
        [TestCase(false, 0)]
        public void MidxDiagnosticCandidatesAreIndependentlyCheckedWithoutDeletion(bool damaged, int exitCode)
        {
            if (damaged) this.files[this.indexPath][^1] ^= 1;
            if (!damaged)
            {
                this.SetHealthyMaintenanceResults();
            }

            this.process.SetExpectedCommandResult(
                "-c core.multiPackIndex=true multi-pack-index write ",
                () => new GitProcess.Result("", $"error: failed to open pack-index '{this.indexPath}'\nerror: wrong index v1 file size", exitCode),
                matchPrefix: true);

            new DetectionMaintenanceStep(this.context).Execute();

            if (damaged)
            {
                EventMetadata report = this.tracer.StartActivityTracer.TelemetryWarnings.Single();
                Assert.That(report["FailureCategory"], Is.EqualTo(nameof(ExistingPackIndexStatus.InvalidIndex)));
                Assert.That(report["GitExitCode"], Is.EqualTo(exitCode));
                Assert.That(report["AutomaticIndexRepairEnabled"], Is.False);
                Assert.That(this.process.CommandsRun, Has.Count.EqualTo(1));
            }
            else
            {
                Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings, Is.Empty);
                Assert.That(this.process.CommandsRun, Has.Count.EqualTo(5));
            }
            this.AssertNoMutation();
        }

        [Test]
        public void LegacyScanFindsDamageWithoutGitDiagnostics()
        {
            this.files[this.indexPath][^1] ^= 1;
            this.SetHealthyMaintenanceResults();
            new DetectionMaintenanceStep(this.context).Execute();
            Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings.Single()["FailureCategory"],
                Is.EqualTo(nameof(ExistingPackIndexStatus.InvalidIndex)));
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(1));
            this.AssertNoMutation();
        }

        [Test]
        public void LegacyScanDoesNotRequireAKeepFileOrAMidxWrite()
        {
            this.files.Remove(Path.ChangeExtension(this.indexPath, ".keep"));
            this.files[this.indexPath][^1] ^= 1;
            new DetectionMaintenanceStep(this.context).Execute();
            Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings.Single()["Source"], Is.EqualTo("LegacyScan"));
            Assert.That(this.process.CommandsRun, Is.Empty);
            this.AssertNoMutation();
        }

        [Test]
        public void DisabledDetectionDoesNotScanExistingBytes()
        {
            this.files[this.indexPath][^1] ^= 1;
            this.SetHealthyMaintenanceResults();
            new PackfileMaintenanceStep(this.context, requireObjectCacheLock: false, forceRun: true).Execute();
            this.fileSystem.Verify(fs => fs.EnumerateFiles(It.IsAny<string>()), Times.Never);
            this.fileSystem.Verify(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false), Times.Never);
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(5));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void InvalidOrIncompleteCheckpointStopsBeforeLaterPacksAndDownload(bool incomplete, bool previouslyDetectedChecksum)
        {
            this.AddPair("prefetch-2000-bbb");
            if (previouslyDetectedChecksum)
            {
                this.files[this.indexPath][^1] ^= 1;
                this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Checksum);
            }
            else if (incomplete)
            {
                this.files[Path.ChangeExtension(this.indexPath, ".incomplete")] = Array.Empty<byte>();
            }
            else
            {
                this.files[this.indexPath] = new byte[10];
            }

            Mock<GitObjects> objects = new Mock<GitObjects>(
                this.tracer, this.context.Enlistment, null, this.fileSystem.Object);
            DetectionPrefetchStep step = new DetectionPrefetchStep(this.context, objects.Object);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.That(step.TryPrefetchCommitsAndTrees(out string error, this.process), Is.False);
                Assert.That(error, Does.Contain(this.indexPath).Or.Contain(Path.ChangeExtension(this.indexPath, ".incomplete")));
            }

            Assert.That(step.TryPrefetchCommitsAndTreesForOffload(out string offloadError, out bool declined), Is.False);
            Assert.That(declined, Is.False);
            Assert.That(offloadError, Is.Not.Null);

            List<string> indexes = null;
            objects.Verify(value => value.TryDownloadPrefetchPacks(
                It.IsAny<GitProcess>(), It.IsAny<long>(), It.IsAny<bool>(), out indexes, It.IsAny<bool>()), Times.Never);
            objects.Verify(value => value.IndexPackFile(It.IsAny<string>(), It.IsAny<GitProcess>()), Times.Never);
            objects.Verify(value => value.DeleteStaleTempPrefetchPackAndIdxs(), Times.Never);
            this.AssertNoMutation();
        }

        private string AddPair(string name)
        {
            PackTestData data = PackTestData.Create();
            string path = Path.Combine(this.context.Enlistment.GitPackRoot, name);
            this.files[path + ".idx"] = data.Index;
            this.files[path + ".pack"] = data.Pack;
            return path + ".idx";
        }

        private void SetHealthyMaintenanceResults()
        {
            foreach (string command in new[]
            {
                "-c core.multiPackIndex=true multi-pack-index write ",
                "multi-pack-index expire ",
                "-c core.multiPackIndex=true multi-pack-index verify ",
                "-c pack.threads=1 -c repack.packKeptObjects=true multi-pack-index repack ",
            })
            {
                this.process.SetExpectedCommandResult(command, () => new GitProcess.Result("", "", 0), matchPrefix: true);
            }
        }

        private void AssertNoMutation()
        {
            this.fileSystem.Verify(fs => fs.DeleteFile(It.IsAny<string>()), Times.Never);
            this.fileSystem.Verify(fs => fs.MoveAndOverwriteFile(It.IsAny<string>(),
                It.Is<string>(path => !path.EndsWith(PackfileMaintenanceStep.PackfileLastRunFileName, StringComparison.Ordinal))), Times.Never);
        }

        private sealed class DetectionMaintenanceStep : PackfileMaintenanceStep
        {
            public DetectionMaintenanceStep(GVFSContext context)
                : base(context, requireObjectCacheLock: false, forceRun: true) { }
            protected override bool IsPackIndexDetectionEnabled() => true;
        }

        private sealed class DetectionPrefetchStep : PrefetchStep
        {
            public DetectionPrefetchStep(GVFSContext context, GitObjects objects)
                : base(context, objects, requireCacheLock: false) { }
            protected override bool IsPackIndexDetectionEnabled() => true;
        }
    }
}
