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
using System.Threading.Tasks;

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
            this.fileSystem.Setup(fs => fs.DeleteFile(It.IsAny<string>())).Callback((string path) => this.files.Remove(path));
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
        [TestCase(32, ExistingPackIndexStatus.SharingViolation, true)]
        [TestCase(21, ExistingPackIndexStatus.DeviceUnavailable, true)]
        public void IoErrorsAreNotInvalidBytes(int nativeError, ExistingPackIndexStatus expected, bool packFailure = false)
        {
            IOException failure = new IOException("injected I/O failure", unchecked((int)0x80070000) | nativeError);
            string failedPath = packFailure ? Path.ChangeExtension(this.indexPath, ".pack") : this.indexPath;
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                failedPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false)).Throws(failure);
            ExistingPackIndexDiagnosis result = ExistingPackIndexValidator.Diagnose(
                this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Checksum);
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(result.Exception, Is.SameAs(failure));
            Assert.That(result.FailedPath, Is.EqualTo(failedPath));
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
        public void AValidIndexWithADifferentPackHasPairMismatchAtAdmission()
        {
            byte[] pack = this.files[Path.ChangeExtension(this.indexPath, ".pack")];
            pack[^1] ^= 1;
            ExistingPackIndexDiagnosis diagnosis = ExistingPackIndexValidator.Diagnose(
                this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Envelope);
            Assert.That(diagnosis.Status, Is.EqualTo(ExistingPackIndexStatus.PairMismatch));
        }

        [Test]
        public void FullChecksUseThePairedPacksOffsetBounds()
        {
            byte[] index = this.files[this.indexPath];
            PackTestData.SetUInt32(index, 1032 + (24 * 3), 100000);
            PackTestData.Resign(index);
            Assert.That(ExistingPackIndexValidator.Diagnose(this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Checksum).Status,
                Is.EqualTo(ExistingPackIndexStatus.PairMismatch));
        }

        [Test]
        public void NegativeDiagnosisRequiresFreshChecksAndClearsAfterReplacement()
        {
            this.files[this.indexPath][^1] ^= 1;
            Assert.That(this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Checksum).Status,
                Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
            Assert.That(this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Envelope).IsValid, Is.True);
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Failure.Status,
                Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
            this.AddPair("prefetch-1000-aaa");
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.EnvelopeChecked));
        }

        [Test]
        public void RetainedPairMismatchKeepsItsStrongerAssurance()
        {
            byte[] index = this.files[this.indexPath];
            PackTestData.SetUInt32(index, 1032 + (24 * 3), 100000);
            PackTestData.Resign(index);
            Assert.That(this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Checksum).Status,
                Is.EqualTo(ExistingPackIndexStatus.PairMismatch));
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            this.AddPair("prefetch-1000-aaa");
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.EnvelopeChecked));
        }

        [Test]
        public void AContentReplacementBeyondTheBudgetStaysBlockedRatherThanLosingAssurance()
        {
            PackIndexDiagnostics diagnostics = new PackIndexDiagnostics(this.fileSystem.Object, byteBudget: 8000);
            this.files[this.indexPath] = this.files[this.indexPath].Take(1000).ToArray();
            Assert.That(diagnostics.CheckCandidate(this.indexPath).Status, Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
            PackTestData replacement = PackTestData.Create(count: 10);
            this.files[this.indexPath] = replacement.Index;
            this.files[Path.ChangeExtension(this.indexPath, ".pack")] = replacement.Pack;
            PrefetchCheckpointDiagnosis checkpoint = diagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot);
            Assert.That(checkpoint.Status, Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            Assert.That(checkpoint.Failure.Status, Is.EqualTo(ExistingPackIndexStatus.Deferred));
            Assert.That(checkpoint.Failure.Source, Is.EqualTo(PackIndexDiagnosisSource.KnownFailure));
            Assert.That(checkpoint.Failure.IsAdvisory, Is.False);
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
            PrefetchCheckpointDiagnosis checkpoint = this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot);
            Assert.That(checkpoint.Status, Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            Assert.That(checkpoint.Failure.Status, Is.EqualTo(ExistingPackIndexStatus.Deferred));
            Assert.That(checkpoint.Failure.FailedPath, Is.EqualTo(this.context.Enlistment.GitPackRoot));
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
        public void ExactFileCountBudgetIncludesASuccessfulNegativeRecheck()
        {
            for (int i = 0; i < PackIndexDiagnostics.MaximumChecks - 1; i++)
            {
                this.AddPair("pack-" + i);
            }
            this.files[this.indexPath][^1] ^= 1;
            this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Checksum);
            this.AddPair("prefetch-1000-aaa");
            Assert.That(this.context.PackIndexDiagnostics.Scan(this.context.Enlistment.GitPackRoot, new[] { this.indexPath }, true), Is.Null);
            this.fileSystem.Verify(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false), Times.Exactly(2));
        }

        [Test]
        public void SuccessfulNegativeRecheckConsumesTheSameByteBudget()
        {
            PackIndexDiagnostics diagnostics = new PackIndexDiagnostics(this.fileSystem.Object, byteBudget: 8000);
            this.files[this.indexPath][^1] ^= 1;
            diagnostics.Check(this.indexPath, PackIndexValidationLevel.Checksum);
            this.AddPair("prefetch-1000-aaa");
            this.AddPair("pack-second");
            ExistingPackIndexDiagnosis result = diagnostics.Scan(this.context.Enlistment.GitPackRoot, new[] { this.indexPath }, true);
            Assert.That(result.Status, Is.EqualTo(ExistingPackIndexStatus.Deferred));
            Assert.That(result.IsAdvisory, Is.True);
            this.fileSystem.Verify(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false), Times.Exactly(2));
        }

        [Test]
        public void ARecoveredTransientRecheckDoesNotReplaceTheFullScan()
        {
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Throws(new IOException("sharing violation", unchecked((int)0x80070020)));
            this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Envelope);
            this.files[this.indexPath][^1] ^= 1;
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Returns(() => new MemoryStream(this.files[this.indexPath]));
            ExistingPackIndexDiagnosis diagnosis = this.context.PackIndexDiagnostics.Scan(
                this.context.Enlistment.GitPackRoot, new[] { this.indexPath }, true);
            Assert.That(diagnosis.Status, Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
            Assert.That(diagnosis.Level, Is.EqualTo(PackIndexValidationLevel.Checksum));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TimeBudgetDistinguishesSamplingFromAConcreteCandidate(bool legacyScan)
        {
            TestTimeProvider clock = new TestTimeProvider();
            PackIndexDiagnostics diagnostics = new PackIndexDiagnostics(this.fileSystem.Object, clock);
            if (legacyScan)
            {
                this.fileSystem.Setup(fs => fs.EnumerateFiles(this.context.Enlistment.GitPackRoot)).Returns(() =>
                {
                    clock.Expire();
                    return this.files.Keys.ToArray();
                });
            }
            else
            {
                this.fileSystem.Setup(fs => fs.GetAttributes(this.indexPath)).Returns(() =>
                {
                    clock.Expire();
                    return FileAttributes.Normal;
                });
            }

            ExistingPackIndexDiagnosis diagnosis = diagnostics.Scan(this.context.Enlistment.GitPackRoot,
                legacyScan ? Array.Empty<string>() : new[] { this.indexPath }, legacyScan);
            Assert.That(diagnosis.Status, Is.EqualTo(ExistingPackIndexStatus.Deferred));
            Assert.That(diagnosis.IsAdvisory, Is.EqualTo(legacyScan));
        }

        [Test]
        public void ATransientFailureOnALargeEnvelopeDoesNotCreateAChecksumLatch()
        {
            const uint ObjectCount = 4000000;
            PackTestData data = PackTestData.Create();
            byte[] indexHeader = data.Index.Take(1032).ToArray();
            for (int i = 0; i < 256; i++) PackTestData.SetUInt32(indexHeader, 8 + (4 * i), ObjectCount);
            byte[] packHeader = data.Pack.Take(12).ToArray();
            PackTestData.SetUInt32(packHeader, 8, ObjectCount);
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Throws(new IOException("sharing violation", unchecked((int)0x80070020)));
            Assert.That(this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Envelope).Status,
                Is.EqualTo(ExistingPackIndexStatus.SharingViolation));
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Returns(() => new SparseEnvelopeStream(indexHeader, data.Index.TakeLast(40).ToArray(), 1072 + (28L * ObjectCount)));
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                Path.ChangeExtension(this.indexPath, ".pack"), FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Returns(() => new SparseEnvelopeStream(packHeader, data.Pack.TakeLast(20).ToArray(), ObjectCount + 32L));
            Assert.That(this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Envelope).IsValid, Is.True);
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.EnvelopeChecked));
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
        [TestCase(false, 1)]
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
                Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings.Any(warning => warning.ContainsKey("FailureCategory")), Is.False);
                Assert.That(this.process.CommandsRun, Has.Count.EqualTo(exitCode == 0 ? 5 : 6));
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
            Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings.Single()["Source"], Is.EqualTo("LegacyScan"));
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(1));
            this.AssertNoMutation();
        }

        [TestCase("expire", 2)]
        [TestCase("verify-first", 3)]
        [TestCase("repack", 4)]
        [TestCase("verify-last", 5)]
        public void LaterMidxResultsStopAtTheirOwnDetectionBoundary(string phase, int commands)
        {
            this.SetHealthyMaintenanceResults();
            string command = phase == "expire" ? "multi-pack-index expire "
                : phase == "repack" ? "-c pack.threads=1 -c repack.packKeptObjects=true multi-pack-index repack "
                : "-c core.multiPackIndex=true multi-pack-index verify ";
            int calls = 0;
            this.process.SetExpectedCommandResult(command, () =>
            {
                if (++calls == (phase == "verify-last" ? 2 : 1))
                {
                    this.files[this.indexPath][^1] ^= 1;
                    if (phase == "expire")
                    {
                        this.files[Path.Combine(this.context.Enlistment.GitPackRoot, "pack-orphan.idx")] = Array.Empty<byte>();
                    }
                    return new GitProcess.Result("", $"failed to open pack-index {this.indexPath}", 0);
                }
                return new GitProcess.Result("", "", 0);
            }, matchPrefix: true);

            new DetectionMaintenanceStep(this.context).Execute();
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(commands));
            Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings.Single()["Source"], Is.EqualTo("GitDiagnostic"));
            this.fileSystem.Verify(fs => fs.OpenFileStream(It.IsAny<string>(),
                FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, true), Times.Never);
            this.AssertNoMutation();
        }

        [Test]
        public void RepeatedDiagnosticsCannotHideALaterInvalidCandidate()
        {
            string badIndex = this.AddPair("pack-second");
            this.SetHealthyMaintenanceResults();
            this.process.SetExpectedCommandResult("multi-pack-index expire ", () =>
            {
                this.files[badIndex][^1] ^= 1;
                string errors = string.Concat(Enumerable.Repeat($"failed to open pack-index {this.indexPath}\n", 33))
                    + $"failed to open pack-index {badIndex}\n";
                return new GitProcess.Result("", errors, 0);
            }, matchPrefix: true);
            new DetectionMaintenanceStep(this.context).Execute();
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(2));
            Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings.Single()["FailureCategory"],
                Is.EqualTo(nameof(ExistingPackIndexStatus.InvalidIndex)));
        }

        [Test]
        public void SamplingDeferralDoesNotSuppressHealthyBaselineMaintenance()
        {
            for (int i = 0; i < PackIndexDiagnostics.MaximumChecks; i++) this.AddPair("pack-" + i);
            this.SetHealthyMaintenanceResults();
            new DetectionMaintenanceStep(this.context).Execute();
            EventMetadata report = this.tracer.StartActivityTracer.TelemetryWarnings.Single();
            Assert.That(report["FailureCategory"], Is.EqualTo("Deferred"));
            Assert.That(report["CoverageOnly"], Is.True);
            Assert.That(report["OperationStopped"], Is.False);
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(5));
            this.fileSystem.Verify(fs => fs.OpenFileStream(It.IsAny<string>(),
                FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, true), Times.Once);
        }

        [Test]
        public void SamplingContinuesFromConsumedWorkAndFindsTheTailFault()
        {
            for (int i = 0; i < PackIndexDiagnostics.MaximumChecks; i++) this.AddPair("pack-" + i);
            this.files[this.indexPath][^1] ^= 1;
            ExistingPackIndexDiagnosis first = this.context.PackIndexDiagnostics.Scan(
                this.context.Enlistment.GitPackRoot, Array.Empty<string>(), true);
            Assert.That(first.Status, Is.EqualTo(ExistingPackIndexStatus.Deferred));
            Assert.That(first.IsAdvisory, Is.True);
            ExistingPackIndexDiagnosis second = this.context.PackIndexDiagnostics.Scan(
                this.context.Enlistment.GitPackRoot, Array.Empty<string>(), true);
            Assert.That(second.Status, Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
            Assert.That(second.IndexPath, Is.EqualTo(this.indexPath));
        }

        [Test]
        public void AnOversizedSampleDoesNotHideTheFollowingFault()
        {
            string oversized = this.AddPair("pack-000");
            this.files[this.indexPath][^1] ^= 1;
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                oversized, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Returns(() => new SparseEnvelopeStream(Array.Empty<byte>(), Array.Empty<byte>(), PackIndexDiagnostics.ScanByteBudget));
            ExistingPackIndexDiagnosis result = this.context.PackIndexDiagnostics.Scan(
                this.context.Enlistment.GitPackRoot, Array.Empty<string>(), true);
            Assert.That(result.Status, Is.EqualTo(ExistingPackIndexStatus.InvalidIndex));
            Assert.That(result.IndexPath, Is.EqualTo(this.indexPath));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TruncatedDiagnosticsRequireCompleteFallbackCoverage(bool completeCoverage)
        {
            if (!completeCoverage)
            {
                for (int i = 0; i < PackIndexDiagnostics.MaximumChecks; i++) this.AddPair("pack-" + i);
            }
            this.SetHealthyMaintenanceResults();
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => new GitProcess.Result("", "truncated diagnostic", 0, outputTruncated: false, errorsTruncated: true), matchPrefix: true);
            new DetectionMaintenanceStep(this.context).Execute();
            if (completeCoverage)
            {
                Assert.That(this.process.CommandsRun, Has.Count.EqualTo(5));
            }
            else
            {
                Assert.That(this.process.CommandsRun, Has.Count.EqualTo(1));
                EventMetadata report = this.tracer.StartActivityTracer.TelemetryWarnings.Single(warning => warning.ContainsKey("FailureCategory"));
                Assert.That(report["GitErrorsTruncated"], Is.True);
                Assert.That(report["Source"], Is.EqualTo("GitDiagnostic"));
                Assert.That(report["CoverageOnly"], Is.False);
                Assert.That(report["OperationStopped"], Is.True);
            }
        }

        [Test]
        public void TruncatedLateDiagnosticsStillScanForTheActualFault()
        {
            this.SetHealthyMaintenanceResults();
            this.process.SetExpectedCommandResult("multi-pack-index expire ", () =>
            {
                this.files[this.indexPath][^1] ^= 1;
                return new GitProcess.Result("", "truncated diagnostic", 0, outputTruncated: false, errorsTruncated: true);
            }, matchPrefix: true);
            new DetectionMaintenanceStep(this.context).Execute();
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(2));
            Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings.Single(warning => warning.ContainsKey("FailureCategory"))["FailureCategory"],
                Is.EqualTo("InvalidIndex"));
        }

        [Test]
        public void AZeroExitRewriteDiagnosticStillStopsPackMaintenance()
        {
            this.SetHealthyMaintenanceResults();
            int writes = 0;
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ", () =>
            {
                if (++writes == 1) return new GitProcess.Result("", "MIDX metadata failure", 1);
                this.files[this.indexPath][^1] ^= 1;
                return new GitProcess.Result("", $"failed to open pack-index {this.indexPath}", 0);
            }, matchPrefix: true);
            new DetectionMaintenanceStep(this.context).Execute();
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(2));
            Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings.Single(warning => warning.ContainsKey("FailureCategory"))["FailureCategory"],
                Is.EqualTo("InvalidIndex"));
            this.AssertNoMutation();
        }

        [TestCase("expire", 2)]
        [TestCase("repack", 4)]
        public void CommandsWithoutTheLegacyRecoveryEntryStopOnMalformedPacks(string phase, int commands)
        {
            this.SetHealthyMaintenanceResults();
            string command = phase == "expire" ? "multi-pack-index expire "
                : "-c pack.threads=1 -c repack.packKeptObjects=true multi-pack-index repack ";
            this.process.SetExpectedCommandResult(command, () =>
            {
                this.files[Path.ChangeExtension(this.indexPath, ".pack")][0] ^= 1;
                return new GitProcess.Result("", $"could not load pack 0\npackfile {this.indexPath} does not match index", 1);
            }, matchPrefix: true);
            new DetectionMaintenanceStep(this.context).Execute();
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(commands));
            EventMetadata report = this.tracer.StartActivityTracer.TelemetryWarnings.Single(warning => warning.ContainsKey("FailureCategory"));
            Assert.That(report["FailureCategory"], Is.EqualTo("InvalidPack"));
            Assert.That(report["OperationStopped"], Is.True);
            this.AssertNoMutation();
        }

        [Test]
        public void AbsentOrDeviceShapedDiagnosticTokensDoNotPoisonTheContext()
        {
            this.SetHealthyMaintenanceResults();
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => new GitProcess.Result("", "failed to open /other/pack-gone.idx\nNUL.idx CON.idx", 0), matchPrefix: true);
            new DetectionMaintenanceStep(this.context).Execute();
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(5));
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.EnvelopeChecked));
            this.fileSystem.Verify(fs => fs.OpenFileStream(
                It.Is<string>(path => path.EndsWith("NUL.idx") || path.EndsWith("CON.idx") || path.EndsWith("pack-gone.idx")),
                FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false), Times.Never);
        }

        [TestCase(true, 1)]
        [TestCase(false, 1)]
        [TestCase(true, 0)]
        [TestCase(true, 1, false)]
        [TestCase(false, 1, false)]
        [TestCase(true, 0, false)]
        [TestCase(true, 1, true, 1)]
        [TestCase(false, 1, true, 1)]
        [TestCase(true, 1, true, 2)]
        [TestCase(false, 1, true, 2)]
        [TestCase(false, 1, true, 0, true)]
        public void MalformedPackRecoveryRequiresTheOriginalEntryAndRecoveryPolicy(
            bool recoveryEnabled, int exitCode, bool prefetch = true, int verificationPhase = 0, bool rewriteFails = false)
        {
            if (!prefetch)
            {
                this.files.Clear();
                this.indexPath = this.AddPair("pack-ordinary");
                this.files[Path.ChangeExtension(this.indexPath, ".keep")] = Array.Empty<byte>();
            }
            if (verificationPhase == 0) this.files[Path.ChangeExtension(this.indexPath, ".pack")][0] ^= 1;
            this.SetHealthyMaintenanceResults();
            int writes = 0;
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => ++writes == 1 && verificationPhase == 0
                    ? new GitProcess.Result("", "could not load pack 0", exitCode)
                    : writes > 1 && rewriteFails ? new GitProcess.Result("", "could not load pack 0", 1) : new GitProcess.Result("", "", 0),
                matchPrefix: true);
            int verifications = 0;
            if (verificationPhase > 0)
            {
                this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index verify ", () =>
                {
                    if (++verifications != verificationPhase) return new GitProcess.Result("", "", 0);
                    this.files[Path.ChangeExtension(this.indexPath, ".pack")][0] ^= 1;
                    return new GitProcess.Result("", $"could not load pack 0\npackfile {this.indexPath} does not match index", exitCode);
                }, matchPrefix: true);
            }
            this.process.SetExpectedCommandResult("verify-pack ", () => new GitProcess.Result("", "verification failed", 1), matchPrefix: true);
            int restores = 0;
            new DetectionMaintenanceStep(this.context, recoveryEnabled, () => restores++).Execute();
            bool removed = recoveryEnabled && exitCode != 0;
            Assert.That(this.files.ContainsKey(Path.ChangeExtension(this.indexPath, ".pack")), Is.EqualTo(!removed));
            Assert.That(this.files.ContainsKey(this.indexPath), Is.EqualTo(!removed));
            Assert.That(restores, Is.EqualTo(removed && prefetch ? 1 : 0));
            EventMetadata report = this.tracer.StartActivityTracer.TelemetryWarnings.First(warning => warning.ContainsKey("FailureCategory"));
            Assert.That(report["FailureCategory"], Is.EqualTo("InvalidPack"));
            Assert.That(report["PackfileRecoveryEnabled"], Is.EqualTo(recoveryEnabled));
            Assert.That(report["OperationStopped"], Is.EqualTo(exitCode == 0));
            if (verificationPhase == 0 && !recoveryEnabled && exitCode != 0)
            {
                Assert.That(this.process.CommandsRun.Any(command => command.StartsWith("multi-pack-index expire ")), Is.False);
            }
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(removed ? PrefetchCheckpointStatus.Empty : PrefetchCheckpointStatus.Blocked));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void IndexOnlyFailureCannotEnterLegacyPackDeletion(bool recoveryEnabled)
        {
            this.files[this.indexPath][^1] ^= 1;
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => new GitProcess.Result("", $"could not load pack 0\nfailed to open pack-index {this.indexPath}", 1), matchPrefix: true);
            new DetectionMaintenanceStep(this.context, recoveryEnabled).Execute();
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(1));
            Assert.That(this.tracer.StartActivityTracer.TelemetryWarnings.Single()["PackfileRecoveryEnabled"], Is.EqualTo(recoveryEnabled));
            this.AssertNoMutation();
        }

        [TestCase(true)]
        [TestCase(false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void BulkRecoveryCannotDeleteAnyPairWhenAnotherFailureIsIndexOnly(bool fixStrongFirst, bool ordinaryWeak = false)
        {
            string weakName = ordinaryWeak ? "pack-ordinary-weak" : "prefetch-1000-aaa";
            string weakIndex = ordinaryWeak ? this.AddPair(weakName) : this.indexPath;
            this.files[Path.ChangeExtension(weakIndex, ".pack")][0] ^= 1;
            string indexOnly = this.AddPair("prefetch-2000-bbb");
            this.files[indexOnly][^1] ^= 1;
            this.SetHealthyMaintenanceResults();
            int writes = 0;
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => ++writes == 1 ? new GitProcess.Result("", "could not load pack 0", 1) : new GitProcess.Result("", "", 0),
                matchPrefix: true);
            this.process.SetExpectedCommandResult("verify-pack ", () => new GitProcess.Result("", "", 0), matchPrefix: true);
            this.process.SetExpectedCommandResult($"verify-pack \"{weakIndex}\"",
                () => new GitProcess.Result("", "verification failed", 1));
            this.process.SetExpectedCommandResult($"verify-pack \"{indexOnly}\"",
                () => new GitProcess.Result("", "verification failed", 1));
            int restores = 0;
            new DetectionMaintenanceStep(this.context, true, () => restores++).Execute();
            Assert.That(this.files.ContainsKey(this.indexPath), Is.True);
            Assert.That(this.files.ContainsKey(Path.ChangeExtension(this.indexPath, ".pack")), Is.True);
            Assert.That(this.files.ContainsKey(indexOnly), Is.True);
            Assert.That(this.files.ContainsKey(weakIndex), Is.True);
            Assert.That(restores, Is.Zero);
            this.AssertNoMutation();
            this.AddPair(fixStrongFirst ? "prefetch-2000-bbb" : weakName);
            PrefetchCheckpointDiagnosis remaining = this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot);
            Assert.That(remaining.Status, Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            Assert.That(remaining.Failure.IndexPath, Is.EqualTo(fixStrongFirst ? weakIndex : indexOnly));
            this.AddPair(fixStrongFirst ? weakName : "prefetch-2000-bbb");
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.EnvelopeChecked));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SelectiveRecoveryCannotClearAnUnrelatedRetainedFailure(bool prefetchTarget)
        {
            string retained = this.AddPair("pack-retained");
            string target = this.AddPair(prefetchTarget ? "prefetch-2000-bbb" : "pack-target");
            this.files[Path.ChangeExtension(retained, ".pack")][0] ^= 1;
            this.files[Path.ChangeExtension(target, ".pack")][0] ^= 1;
            this.context.PackIndexDiagnostics.CheckCandidate(retained);
            this.SetHealthyMaintenanceResults();
            int writes = 0;
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => ++writes == 1 ? new GitProcess.Result("", $"could not load pack 0\npackfile {target} does not match index", 1)
                    : new GitProcess.Result("", "", 0), matchPrefix: true);
            this.process.SetExpectedCommandResult($"verify-pack \"{target}\"",
                () => new GitProcess.Result("", "verification failed", 1));
            int restores = 0;
            new DetectionMaintenanceStep(this.context, true, () => restores++).Execute();
            Assert.That(this.files.ContainsKey(target), Is.False);
            Assert.That(this.files.ContainsKey(retained), Is.True);
            Assert.That(restores, Is.Zero);
            PrefetchCheckpointDiagnosis checkpoint = this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot);
            Assert.That(checkpoint.Status, Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            Assert.That(checkpoint.Failure.IndexPath, Is.EqualTo(retained));
            this.AddPair("pack-retained");
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.EnvelopeChecked));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void AFailedGitVerificationWithValidReadOnlyChecksCannotAuthorizePackDeletion(int verificationPhase)
        {
            this.SetHealthyMaintenanceResults();
            int writes = 0;
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => ++writes == 1 && verificationPhase == 0 ? new GitProcess.Result("", "could not load pack 0", 1) : new GitProcess.Result("", "", 0),
                matchPrefix: true);
            int verifications = 0;
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index verify ",
                () => ++verifications == verificationPhase ? new GitProcess.Result("", "could not load pack 0", 1) : new GitProcess.Result("", "", 0),
                matchPrefix: true);
            this.process.SetExpectedCommandResult("verify-pack ", () => new GitProcess.Result("", "verification failed", 1), matchPrefix: true);
            new DetectionMaintenanceStep(this.context).Execute();
            EventMetadata report = this.tracer.StartActivityTracer.TelemetryWarnings.Single(warning => warning.ContainsKey("FailureCategory"));
            Assert.That(report["FailureCategory"], Is.EqualTo("UnverifiedPackFailure"));
            Assert.That(report["Source"], Is.EqualTo("RecoveryVerification"));
            Assert.That(this.process.CommandsRun.Any(command => command.StartsWith("multi-pack-index expire ")), Is.EqualTo(verificationPhase != 0));
            this.AssertNoMutation();
        }

        [Test]
        public void PartialLegacySuffixRemovalCannotAdvanceTheCheckpointOrRequestRestore()
        {
            this.files[Path.ChangeExtension(this.indexPath, ".pack")][0] ^= 1;
            string later = this.AddPair("prefetch-2000-bbb");
            string laterPack = Path.ChangeExtension(later, ".pack");
            this.SetHealthyMaintenanceResults();
            int writes = 0;
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => ++writes == 1 ? new GitProcess.Result("", "could not load pack 0", 1) : new GitProcess.Result("", "", 0),
                matchPrefix: true);
            this.process.SetExpectedCommandResult("verify-pack ", () => new GitProcess.Result("", "", 0), matchPrefix: true);
            this.process.SetExpectedCommandResult($"verify-pack \"{this.indexPath}\"",
                () => new GitProcess.Result("", "verification failed", 1));
            this.fileSystem.Setup(fs => fs.DeleteFile(laterPack)).Throws(new IOException("sharing violation"));
            int restores = 0;
            new DetectionMaintenanceStep(this.context, true, () => restores++).Execute();
            Assert.That(restores, Is.Zero);
            Assert.That(this.files.ContainsKey(laterPack), Is.True);
            Assert.That(this.process.CommandsRun.Any(command => command.StartsWith("multi-pack-index expire ")), Is.False);
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            this.files.Remove(laterPack);
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.Empty));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MixedPackRecoveryMustObserveTheActualPrefetchBoundary(bool ordinaryFirst)
        {
            string retained = this.AddPair(ordinaryFirst ? "pack-000" : "prefetch-3000-ccc");
            string later = this.AddPair("prefetch-2000-bbb");
            string laterPack = Path.ChangeExtension(later, ".pack");
            if (!ordinaryFirst)
            {
                for (int i = 0; i < PackIndexDiagnostics.MaximumChecks - 1; i++) this.AddPair("pack-seed-" + i);
                Assert.That(this.context.PackIndexDiagnostics.Scan(this.context.Enlistment.GitPackRoot, Array.Empty<string>(), true).IsAdvisory, Is.True);
            }
            this.files[Path.ChangeExtension(this.indexPath, ".pack")][0] ^= 1;
            this.files[Path.ChangeExtension(retained, ".pack")][0] ^= 1;
            this.SetHealthyMaintenanceResults();
            int writes = 0;
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => ++writes == 1 ? new GitProcess.Result("", "could not load pack 0", 1) : new GitProcess.Result("", "", 0),
                matchPrefix: true);
            this.process.SetExpectedCommandResult("verify-pack ", () => new GitProcess.Result("", "", 0), matchPrefix: true);
            this.process.SetExpectedCommandResult($"verify-pack \"{this.indexPath}\"",
                () => new GitProcess.Result("", "verification failed", 1));
            this.process.SetExpectedCommandResult($"verify-pack \"{retained}\"",
                () => new GitProcess.Result("", "verification failed", 1));
            this.fileSystem.Setup(fs => fs.DeleteFile(laterPack)).Throws(new IOException("sharing violation"));
            this.fileSystem.Setup(fs => fs.DeleteFile(later)).Throws(new IOException("sharing violation"));
            int restores = 0;
            new DetectionMaintenanceStep(this.context, true, () => restores++).Execute();
            Assert.That(restores, Is.Zero);
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            this.AddPair(Path.GetFileNameWithoutExtension(retained));
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.Blocked));
            this.files.Remove(retained);
            this.files.Remove(Path.ChangeExtension(retained, ".pack"));
            this.files.Remove(laterPack);
            this.files.Remove(later);
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.Empty));
        }

        [Test]
        public void ARemovedOrdinaryPairDoesNotRemainAnIncrementalCheckpoint()
        {
            string ordinary = this.AddPair("pack-ordinary");
            this.files[ordinary][^1] ^= 1;
            this.context.PackIndexDiagnostics.CheckCandidate(ordinary);
            this.files.Remove(ordinary);
            this.files.Remove(Path.ChangeExtension(ordinary, ".pack"));
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.EnvelopeChecked));
        }

        [Test]
        public void ExternalRemovalOfAKnownBadPrefetchPairDoesNotEraseItsGap()
        {
            this.files[this.indexPath][^1] ^= 1;
            this.context.PackIndexDiagnostics.CheckCandidate(this.indexPath);
            this.files.Clear();
            Assert.That(this.context.PackIndexDiagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.Blocked));
        }

        [Test]
        public void RecoveryTargetsBeyondTheBoundCannotStartDeletion()
        {
            this.files[Path.ChangeExtension(this.indexPath, ".pack")][0] ^= 1;
            this.context.PackIndexDiagnostics.CheckCandidate(this.indexPath);
            ExistingPackIndexDiagnosis result = this.context.PackIndexDiagnostics.BeginLegacyRecovery(
                this.context.Enlistment.GitPackRoot,
                Enumerable.Repeat(this.indexPath, PackIndexDiagnostics.MaximumDirectoryEntries + 1), 1000);
            Assert.That(result.Status, Is.EqualTo(ExistingPackIndexStatus.Deferred));
            Assert.That(result.IsAdvisory, Is.False);
            this.AssertNoMutation();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CheckpointAndCandidateDeadlinesKeepUnknownStateBlocked(bool checkpoint)
        {
            TestTimeProvider clock = new TestTimeProvider();
            PackIndexDiagnostics diagnostics = new PackIndexDiagnostics(this.fileSystem.Object, clock);
            if (checkpoint)
            {
                this.fileSystem.Setup(fs => fs.EnumerateFiles(this.context.Enlistment.GitPackRoot)).Returns(() =>
                {
                    clock.Expire();
                    return this.files.Keys.ToArray();
                });
                PrefetchCheckpointDiagnosis result = diagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot);
                Assert.That(result.Status, Is.EqualTo(PrefetchCheckpointStatus.Blocked));
                Assert.That(result.Failure.Status, Is.EqualTo(ExistingPackIndexStatus.Deferred));
            }
            else
            {
                this.fileSystem.Setup(fs => fs.OpenFileStream(
                    this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                    .Returns(() =>
                    {
                        clock.Expire();
                        return new MemoryStream(this.files[this.indexPath]);
                    });
                ExistingPackIndexDiagnosis result = diagnostics.CheckCandidate(this.indexPath);
                Assert.That(result.Status, Is.EqualTo(ExistingPackIndexStatus.Deferred));
                Assert.That(result.IsAdvisory, Is.False);
            }
        }

        [Test]
        public void RecoveryObservationCannotClearItsScopeAfterTheDeadline()
        {
            TestTimeProvider clock = new TestTimeProvider();
            PackIndexDiagnostics diagnostics = new PackIndexDiagnostics(this.fileSystem.Object, clock);
            this.files[Path.ChangeExtension(this.indexPath, ".pack")][0] ^= 1;
            diagnostics.CheckCandidate(this.indexPath);
            Assert.That(diagnostics.BeginLegacyRecovery(this.context.Enlistment.GitPackRoot, new[] { this.indexPath }, 1000), Is.Null);
            this.files.Remove(this.indexPath);
            this.files.Remove(Path.ChangeExtension(this.indexPath, ".pack"));
            this.fileSystem.Setup(fs => fs.GetAttributes(this.indexPath)).Returns(() =>
            {
                clock.Expire();
                throw new FileNotFoundException();
            });
            ExistingPackIndexDiagnosis result = diagnostics.ObserveLegacyRecovery(CancellationToken.None);
            Assert.That(result.Status, Is.EqualTo(ExistingPackIndexStatus.Deferred));
            Assert.That(result.IsAdvisory, Is.False);
            this.fileSystem.Setup(fs => fs.GetAttributes(this.indexPath)).Throws(new FileNotFoundException());
            Assert.That(diagnostics.DiagnosePrefetchCheckpoint(this.context.Enlistment.GitPackRoot).Status,
                Is.EqualTo(PrefetchCheckpointStatus.Empty));
        }

        [Test]
        public void ConcreteCandidateByteUncertaintyStopsMaintenance()
        {
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Returns(() => new SparseEnvelopeStream(Array.Empty<byte>(), Array.Empty<byte>(), PackIndexDiagnostics.ScanByteBudget));
            this.process.SetExpectedCommandResult("-c core.multiPackIndex=true multi-pack-index write ",
                () => new GitProcess.Result("", $"failed to open pack-index {this.indexPath}", 0), matchPrefix: true);
            new DetectionMaintenanceStep(this.context).Execute();
            EventMetadata report = this.tracer.StartActivityTracer.TelemetryWarnings.Single();
            Assert.That(report["FailureCategory"], Is.EqualTo("Deferred"));
            Assert.That(report["Source"], Is.EqualTo("GitDiagnostic"));
            Assert.That(report["CoverageOnly"], Is.False);
            Assert.That(report["OperationStopped"], Is.True);
            Assert.That(this.process.CommandsRun, Has.Count.EqualTo(1));
            this.AssertNoMutation();
        }

        [Test]
        public void ConcreteCandidateAccessUncertaintyRemainsBlockedOnRecheck()
        {
            this.fileSystem.Setup(fs => fs.GetAttributes(this.indexPath)).Throws(new UnauthorizedAccessException("access denied"));
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Throws(new UnauthorizedAccessException("access denied"));
            ExistingPackIndexDiagnosis first = this.context.PackIndexDiagnostics.Scan(
                this.context.Enlistment.GitPackRoot, new[] { this.indexPath }, false);
            ExistingPackIndexDiagnosis second = this.context.PackIndexDiagnostics.Scan(
                this.context.Enlistment.GitPackRoot, Array.Empty<string>(), false);
            Assert.That(first.Status, Is.EqualTo(ExistingPackIndexStatus.AccessDenied));
            Assert.That(first.IsAdvisory, Is.False);
            Assert.That(second.Source, Is.EqualTo(PackIndexDiagnosisSource.KnownFailure));
            Assert.That(second.Status, Is.EqualTo(ExistingPackIndexStatus.AccessDenied));
        }

        [Test]
        public void AccessAndDirectoryFailuresRemainPrecise()
        {
            this.fileSystem.Setup(fs => fs.GetAttributes(Path.ChangeExtension(this.indexPath, ".incomplete")))
                .Throws(new DirectoryNotFoundException("directory missing"));
            Assert.That(ExistingPackIndexValidator.Diagnose(this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Envelope).Status,
                Is.EqualTo(ExistingPackIndexStatus.MissingDirectory));
            this.fileSystem.Setup(fs => fs.GetAttributes(Path.ChangeExtension(this.indexPath, ".incomplete")))
                .Throws(new FileNotFoundException());
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Throws(new UnauthorizedAccessException("access denied"));
            Assert.That(ExistingPackIndexValidator.Diagnose(this.fileSystem.Object, this.indexPath, PackIndexValidationLevel.Envelope).Status,
                Is.EqualTo(ExistingPackIndexStatus.AccessDenied));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void StopCancelsResponsiveDiagnosisAndDisposesItsStream(bool prefetch)
        {
            if (prefetch)
            {
                this.files[this.indexPath][^1] ^= 1;
                this.context.PackIndexDiagnostics.Check(this.indexPath, PackIndexValidationLevel.Checksum);
                this.AddPair("prefetch-1000-aaa");
            }
            this.SetHealthyMaintenanceResults();
            Mock<GitObjects> objects = new Mock<GitObjects>(this.tracer, this.context.Enlistment, null, this.fileSystem.Object);
            GitMaintenanceStep step = prefetch ? new DetectionPrefetchStep(this.context, objects.Object) : new DetectionMaintenanceStep(this.context);
            MemoryStream index = new MemoryStream(this.files[this.indexPath]);
            this.fileSystem.Setup(fs => fs.OpenFileStream(
                this.indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false)).Returns(() =>
                {
                    step.Stop();
                    return index;
                });
            Assert.DoesNotThrow(() => step.Execute());
            Assert.That(index.CanRead, Is.False);
            Assert.That(this.tracer.RelatedInfoEvents.Any(message => message.Contains("diagnosis canceled")), Is.True);
            this.AssertNoMutation();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void EmptyOffloadDeclinesInBothGateModes(bool detectionEnabled)
        {
            this.files.Clear();
            this.fileSystem.Setup(fs => fs.GetFiles(this.context.Enlistment.GitPackRoot, "prefetch-*.pack")).Returns(Array.Empty<string>());
            Mock<GitObjects> objects = new Mock<GitObjects>(this.tracer, this.context.Enlistment, null, this.fileSystem.Object);
            DetectionPrefetchStep step = new DetectionPrefetchStep(this.context, objects.Object, detectionEnabled);
            Assert.That(step.TryPrefetchCommitsAndTreesForOffload(out string error, out bool declined), Is.False);
            Assert.That(declined, Is.True);
            Assert.That(error, Is.Null);
            objects.Verify(value => value.DeleteStaleTempPrefetchPackAndIdxs(), Times.Never);
            objects.Verify(value => value.DeleteTemporaryFiles(), Times.Never);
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
            EventMetadata report = this.tracer.TelemetryWarnings.First();
            Assert.That(report["Source"], Is.EqualTo(previouslyDetectedChecksum ? "KnownFailure" : "PrefetchCheckpoint"));
            Assert.That(report["OperationSource"], Is.EqualTo("PrefetchCheckpoint"));
            Assert.That(report["PackfileRecoveryEnabled"], Is.True);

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
            private readonly bool recoveryEnabled;
            public DetectionMaintenanceStep(GVFSContext context, bool recoveryEnabled = true, Action requestPrefetch = null)
                : base(context, requireObjectCacheLock: false, forceRun: true, requestPrefetch: requestPrefetch)
            {
                this.recoveryEnabled = recoveryEnabled;
            }
            protected override bool IsPackIndexDetectionEnabled() => true;
            protected override bool IsPackfileRecoveryEnabled() => this.recoveryEnabled;
        }

        private sealed class DetectionPrefetchStep : PrefetchStep
        {
            private readonly bool enabled;
            public DetectionPrefetchStep(GVFSContext context, GitObjects objects, bool enabled = true)
                : base(context, objects, requireCacheLock: false) { this.enabled = enabled; }
            protected override bool IsPackIndexDetectionEnabled() => this.enabled;
        }

        private sealed class TestTimeProvider : TimeProvider
        {
            private TimerCallback callback;
            private object state;
            public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
            {
                this.callback = callback;
                this.state = state;
                return new TestTimer();
            }
            public void Expire() => this.callback(this.state);
            private sealed class TestTimer : ITimer
            {
                public bool Change(TimeSpan dueTime, TimeSpan period) => true;
                public void Dispose() { }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }

        private sealed class SparseEnvelopeStream : Stream
        {
            private readonly byte[] prefix;
            private readonly byte[] suffix;
            public SparseEnvelopeStream(byte[] prefix, byte[] suffix, long length)
            {
                this.prefix = prefix;
                this.suffix = suffix;
                this.Length = length;
            }
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length { get; }
            public override long Position { get; set; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                count = (int)Math.Min(count, this.Length - this.Position);
                for (int i = 0; i < count; i++)
                {
                    long position = this.Position + i;
                    buffer[offset + i] = position < this.prefix.Length ? this.prefix[(int)position]
                        : position >= this.Length - this.suffix.Length ? this.suffix[(int)(position - this.Length + this.suffix.Length)] : (byte)0;
                }
                this.Position += count;
                return count;
            }
            public override long Seek(long offset, SeekOrigin origin) => this.Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => this.Position + offset,
                SeekOrigin.End => this.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
