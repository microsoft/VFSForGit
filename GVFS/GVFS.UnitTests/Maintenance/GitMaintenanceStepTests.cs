using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Maintenance;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.FileSystem;
using GVFS.UnitTests.Mock.Git;
using GVFS.UnitTests.Prefetch;
using Moq;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.UnitTests.Maintenance
{
    [TestFixture]
    public class GitMaintenanceStepTests
    {
        private GVFSContext context;

        public enum WhenToStop
        {
            Never,
            BeforeGitCommand,
            DuringGitCommand
        }

        [TestCase(null, true)]
        [TestCase(null, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true, true)]
        [TestCase(false, false, true)]
        [TestCase(false, true, null)]
        [TestCase(null, null)]
        [TestCase(false, null)]
        [TestCase(true, null)]
        public void PrefetchForwardsTheConfiguredContentGate(bool? enabled, bool? trustIndexes, bool? detectIndexes = false)
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess process = new MockGitProcess();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(process);
            Mock<PhysicalFileSystem> fileSystem = new Mock<PhysicalFileSystem>();
            fileSystem.Setup(value => value.EnumerateFiles(enlistment.GitPackRoot)).Returns(Array.Empty<string>());
            Dictionary<string, string> values = new Dictionary<string, string>();
            if (enabled.HasValue) values.Add(GVFSConstants.GitConfig.ValidatePrefetchPacks, enabled.Value.ToString());
            if (trustIndexes.HasValue) values.Add(GVFSConstants.GitConfig.TrustPackIndexes, trustIndexes.Value.ToString());
            if (detectIndexes.HasValue) values.Add(GVFSConstants.GitConfig.DetectInvalidPackIndexes, detectIndexes.Value.ToString());
            values.Add(GVFSConstants.GitConfig.EnablePackfileRecovery, "true");
            using GitRepo repository = new GitRepo(tracer, TestGitConfigReader.FromValues(tracer, values));
            bool expectedTrust = trustIndexes ?? GVFSConstants.GitConfig.TrustPackIndexesDefault;
            Mock<GitObjects> objects = new Mock<GitObjects>(tracer, enlistment, null, fileSystem.Object);
            objects.Setup(value => value.ReadPackFileNames(It.IsAny<string>(), It.IsAny<string>())).Returns(Array.Empty<string>());
            List<string> indexes = new List<string>();
            objects.Setup(value => value.TryDownloadPrefetchPacks(
                process, -1, expectedTrust, out indexes, enabled ?? false)).Returns(false);
            GVFSContext context = new GVFSContext(tracer, fileSystem.Object, repository, enlistment);
            PrefetchStep step = new PrefetchStep(context, objects.Object, requireCacheLock: false);

            Assert.That(step.TryPrefetchCommitsAndTrees(out string _, process), Is.False);
            objects.Verify(value => value.TryDownloadPrefetchPacks(
                process, -1, expectedTrust, out indexes, enabled ?? false), Times.Once);
            fileSystem.Verify(value => value.EnumerateFiles(enlistment.GitPackRoot), detectIndexes == true ? Times.Once() : Times.Never());
        }

        [Test]
        public void HealthyEnabledCheckpointForwardsTimestampAndRunsStagingCleanup()
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess process = new MockGitProcess();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(process);
            Mock<PhysicalFileSystem> fileSystem = new Mock<PhysicalFileSystem>();
            string index = Path.Combine(enlistment.GitPackRoot, "prefetch-1000-aaa.idx");
            string pack = Path.ChangeExtension(index, ".pack");
            PackTestData data = PackTestData.Create();
            fileSystem.Setup(fs => fs.EnumerateFiles(enlistment.GitPackRoot)).Returns(new[] { pack, index });
            fileSystem.Setup(fs => fs.GetAttributes(It.IsAny<string>())).Throws(new FileNotFoundException());
            fileSystem.Setup(fs => fs.OpenFileStream(index, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Returns(() => new MemoryStream(data.Index));
            fileSystem.Setup(fs => fs.OpenFileStream(pack, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None, false))
                .Returns(() => new MemoryStream(data.Pack));
            Dictionary<string, string> values = new Dictionary<string, string>
            {
                { GVFSConstants.GitConfig.TrustPackIndexes, "true" },
                { GVFSConstants.GitConfig.ValidatePrefetchPacks, "false" },
                { GVFSConstants.GitConfig.DetectInvalidPackIndexes, "true" },
                { GVFSConstants.GitConfig.EnablePackfileRecovery, "true" },
            };
            using GitRepo repository = new GitRepo(tracer, TestGitConfigReader.FromValues(tracer, values));
            Mock<GitObjects> objects = new Mock<GitObjects>(tracer, enlistment, null, fileSystem.Object);
            List<string> indexes = new List<string>();
            objects.Setup(value => value.TryDownloadPrefetchPacks(process, 1000, true, out indexes, false)).Returns(false);
            PrefetchStep step = new PrefetchStep(new GVFSContext(tracer, fileSystem.Object, repository, enlistment), objects.Object, requireCacheLock: false);

            Assert.That(step.TryPrefetchCommitsAndTrees(out string _, process), Is.False);
            objects.Verify(value => value.TryDownloadPrefetchPacks(process, 1000, true, out indexes, false), Times.Once);
            objects.Verify(value => value.DeleteStaleTempPrefetchPackAndIdxs(), Times.Once);
            objects.Verify(value => value.DeleteTemporaryFiles(), Times.Once);
        }

        [TestCase(GVFSConstants.GitConfig.TrustPackIndexes)]
        [TestCase(GVFSConstants.GitConfig.ValidatePrefetchPacks)]
        [TestCase(GVFSConstants.GitConfig.DetectInvalidPackIndexes)]
        [TestCase(GVFSConstants.GitConfig.EnablePackfileRecovery)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void PrefetchRejectsInvalidConfigurationInsteadOfUsingDefaults(string key)
        {
            using MockTracer tracer = new MockTracer();
            MockGitProcess process = new MockGitProcess();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(process);
            Mock<PhysicalFileSystem> fileSystem = new Mock<PhysicalFileSystem>();
            Dictionary<string, string> values = new Dictionary<string, string>
            {
                { GVFSConstants.GitConfig.TrustPackIndexes, "true" },
                { GVFSConstants.GitConfig.ValidatePrefetchPacks, "false" },
                { GVFSConstants.GitConfig.DetectInvalidPackIndexes, "false" },
                { GVFSConstants.GitConfig.EnablePackfileRecovery, "true" },
            };
            if (key == GVFSConstants.GitConfig.EnablePackfileRecovery)
            {
                values[GVFSConstants.GitConfig.DetectInvalidPackIndexes] = "true";
            }
            values[key] = "invalid";
            using GitRepo repository = new GitRepo(tracer, TestGitConfigReader.FromValues(tracer, values));
            Mock<GitObjects> objects = new Mock<GitObjects>(tracer, enlistment, null, fileSystem.Object);
            objects.Setup(value => value.ReadPackFileNames(It.IsAny<string>(), It.IsAny<string>())).Returns(Array.Empty<string>());
            PrefetchStep step = new PrefetchStep(
                new GVFSContext(tracer, fileSystem.Object, repository, enlistment), objects.Object, requireCacheLock: false);
            List<string> indexes = null;

            Assert.Throws<InvalidDataException>(() => step.TryPrefetchCommitsAndTrees(out string _, process));
            objects.Verify(value => value.TryDownloadPrefetchPacks(
                It.IsAny<GitProcess>(), It.IsAny<long>(), It.IsAny<bool>(), out indexes, It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void MaintenanceCadenceSupportsTheMaximumAcceptedTimestamp()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            Mock<PhysicalFileSystem> fileSystem = new Mock<PhysicalFileSystem>();
            string pack = Path.Combine(enlistment.GitPackRoot, "prefetch-253402300799-bbbb.pack");
            fileSystem.Setup(value => value.FileExists(Path.ChangeExtension(pack, ".idx"))).Returns(true);
            Mock<GitObjects> objects = new Mock<GitObjects>(tracer, enlistment, null, fileSystem.Object);
            objects.Setup(value => value.ReadPackFileNames(enlistment.GitPackRoot, "prefetch")).Returns(new[] { pack });
            TestPrefetchStep step = new TestPrefetchStep(new GVFSContext(tracer, fileSystem.Object, null, enlistment), objects.Object);
            Assert.DoesNotThrow(() => step.RunMaintenance());
        }

        private sealed class TestPrefetchStep : PrefetchStep
        {
            public TestPrefetchStep(GVFSContext context, GitObjects objects) : base(context, objects, requireCacheLock: false) { }
            public void RunMaintenance() => base.PerformMaintenance();
        }

        [TestCase]
        public void GitMaintenanceStepRunsGitAction()
        {
            this.TestSetup();

            CheckMethodStep step = new CheckMethodStep(this.context, WhenToStop.Never);
            step.Execute();

            step.SawWorkInvoked.ShouldBeTrue();
            step.SawEndOfMethod.ShouldBeTrue();
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void GitMaintenanceStepSkipsGitActionAfterStop()
        {
            this.TestSetup();

            CheckMethodStep step = new CheckMethodStep(this.context, WhenToStop.Never);

            step.Stop();
            step.Execute();

            step.SawWorkInvoked.ShouldBeFalse();
            step.SawEndOfMethod.ShouldBeFalse();
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void GitMaintenanceStepSkipsRunGitCommandAfterStop()
        {
            this.TestSetup();

            CheckMethodStep step = new CheckMethodStep(this.context, WhenToStop.BeforeGitCommand);

            step.Execute();

            step.SawWorkInvoked.ShouldBeFalse();
            step.SawEndOfMethod.ShouldBeFalse();
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void GitMaintenanceStepThrowsIfStoppedDuringGitCommand()
        {
            this.TestSetup();
            CheckMethodStep step = new CheckMethodStep(this.context, WhenToStop.DuringGitCommand);

            step.Execute();

            step.SawWorkInvoked.ShouldBeTrue();
            step.SawEndOfMethod.ShouldBeFalse();
        }

        [TestCase]
        public void OffloadedPrefetchDeclinesIfTheBaselineDisappearsBeforeDownload()
        {
            using (MockTracer tracer = new MockTracer())
            {
                MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
                Mock<PhysicalFileSystem> fileSystem = new Mock<PhysicalFileSystem>();
                string pack = Path.Combine(enlistment.GitPackRoot, "prefetch-1000-aabb.pack");
                fileSystem.Setup(fs => fs.DirectoryExists(enlistment.GitPackRoot)).Returns(true);
                fileSystem.Setup(fs => fs.GetFiles(enlistment.GitPackRoot, "prefetch-*.pack")).Returns(new[] { pack });
                fileSystem.Setup(fs => fs.FileExists(Path.ChangeExtension(pack, ".idx"))).Returns(true);
                fileSystem.Setup(fs => fs.GetAttributes(Path.ChangeExtension(pack, ".incomplete")))
                    .Throws(new FileNotFoundException());
                Mock<GitObjects> gitObjects = new Mock<GitObjects>(tracer, enlistment, null, fileSystem.Object);
                gitObjects.Setup(objects => objects.ReadPackFileNames(enlistment.GitPackRoot, "prefetch"))
                    .Returns(Array.Empty<string>());
                GVFSContext context = new GVFSContext(tracer, fileSystem.Object, null, enlistment);
                PrefetchStep step = new PrefetchStep(context, gitObjects.Object, requireCacheLock: false);

                Assert.That(step.TryPrefetchCommitsAndTreesForOffload(out string error, out bool declined), Is.False);
                Assert.That(declined, Is.True);
                Assert.That(error, Is.Null);
                List<string> indexes = null;
                gitObjects.Verify(objects => objects.TryDownloadPrefetchPacks(
                    It.IsAny<GitProcess>(), It.IsAny<long>(), It.IsAny<bool>(), out indexes, It.IsAny<bool>()), Times.Never);
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void LocalIndexCompletionFailurePreservesTheHealthyCache(bool offloaded, bool multipleCauses)
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            Mock<PhysicalFileSystem> fileSystem = new Mock<PhysicalFileSystem>();
            string olderPack = Path.Combine(enlistment.GitPackRoot, "prefetch-1000-aabb.pack");
            string missingIndexPack = Path.Combine(enlistment.GitPackRoot, "prefetch-2000-ccdd.pack");
            string laterPack = Path.Combine(enlistment.GitPackRoot, "prefetch-3000-eeff.pack");
            string missingIndex = Path.ChangeExtension(missingIndexPack, ".idx");
            string midxPath = Path.Combine(enlistment.GitPackRoot, "multi-pack-index");
            string[] packs = new[] { laterPack, missingIndexPack, olderPack };
            string[] originalPaths = new[]
            {
                olderPack, missingIndexPack, laterPack,
                Path.ChangeExtension(olderPack, ".idx"), Path.ChangeExtension(laterPack, ".idx"), midxPath,
            };
            HashSet<string> existingPaths = new HashSet<string>(originalPaths);
            fileSystem.Setup(fs => fs.DirectoryExists(enlistment.GitPackRoot)).Returns(true);
            fileSystem.Setup(fs => fs.GetFiles(enlistment.GitPackRoot, "prefetch-*.pack")).Returns(packs);
            fileSystem.Setup(fs => fs.FileExists(It.IsAny<string>())).Returns((string path) => existingPaths.Contains(path));
            fileSystem.Setup(fs => fs.DeleteFile(It.IsAny<string>())).Callback((string path) => existingPaths.Remove(path));
            fileSystem.Setup(fs => fs.GetAttributes(It.Is<string>(path => path.EndsWith(".incomplete", StringComparison.Ordinal))))
                .Throws(new FileNotFoundException());
            Mock<GitObjects> gitObjects = new Mock<GitObjects>(tracer, enlistment, null, fileSystem.Object);
            gitObjects.Setup(objects => objects.ReadPackFileNames(enlistment.GitPackRoot, "prefetch")).Returns(packs);
            Exception nativeFailure;
            try
            {
                throw new System.ComponentModel.Win32Exception(112, "native flush failed");
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                nativeFailure = ex;
            }
            Exception failure = new FileWriteException("Failed to complete the file.", nativeFailure);
            if (multipleCauses)
            {
                failure = new AggregateException(failure,
                    new FileWriteException("Failed to close the file.", new System.ComponentModel.Win32Exception(5)),
                    new FileWriteException("Failed to delete the file.", new IOException("cleanup device unavailable")));
            }
            gitObjects.Setup(objects => objects.IndexPackFile(missingIndexPack, It.IsAny<GitProcess>()))
                .Returns(new GitProcess.Result("", "native flush failed", 1, failure));
            bool postFetch = false;
            GVFSContext context = new GVFSContext(tracer, fileSystem.Object, null, enlistment);
            PrefetchStep step = new PrefetchStep(context, gitObjects.Object, requireCacheLock: false, _ => postFetch = true);
            bool declined = false;
            string error;

            bool succeeded = offloaded
                ? step.TryPrefetchCommitsAndTreesForOffload(out error, out declined)
                : step.TryPrefetchCommitsAndTrees(out error);

            Assert.That(succeeded, Is.False);
            Assert.That(declined, Is.False);
            Assert.That(error, Does.Contain(missingIndex).And.Contain("native flush failed"));
            Assert.That(error, Does.Contain("Win32 error 112"));
            Assert.That(error, Does.Not.Contain(nameof(FileWriteException)).And.Not.Contain("   at "));
            Assert.That(failure.ToString(), Does.Contain(nameof(this.LocalIndexCompletionFailurePreservesTheHealthyCache)));
            if (multipleCauses)
            {
                Assert.That(error, Does.Contain("Win32 error 5").And.Contain("cleanup device unavailable"));
                Assert.That(error, Does.Contain("Failed to close the file.").And.Contain("Failed to delete the file."));
            }
            Assert.That(postFetch, Is.False);
            Assert.That(existingPaths.SetEquals(originalPaths), Is.True);
            fileSystem.Verify(fs => fs.DeleteFile(It.IsAny<string>()), Times.Never);
            fileSystem.Verify(fs => fs.MoveAndOverwriteFile(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            List<string> indexes = null;
            gitObjects.Verify(objects => objects.TryDownloadPrefetchPacks(
                It.IsAny<GitProcess>(), It.IsAny<long>(), It.IsAny<bool>(), out indexes, It.IsAny<bool>()), Times.Never);
        }

        private void TestSetup()
        {
            ITracer tracer = new MockTracer();
            GVFSEnlistment enlistment = new MockGVFSEnlistment();
            PhysicalFileSystem fileSystem = new MockFileSystem(new MockDirectory(enlistment.PrimaryEnlistmentRoot, null, null));

            this.context = new GVFSContext(tracer, fileSystem, null, enlistment);
        }

        public class CheckMethodStep : GitMaintenanceStep
        {
            private WhenToStop when;

            public CheckMethodStep(GVFSContext context, WhenToStop when)
                : base(context, requireObjectCacheLock: true)
            {
                this.when = when;
            }

            public bool SawWorkInvoked { get; set; }
            public bool SawEndOfMethod { get; set; }

            public override string Area => "CheckMethodStep";

            protected override void PerformMaintenance()
            {
                if (this.when == WhenToStop.BeforeGitCommand)
                {
                    this.Stop();
                }

                this.RunGitCommand(
                    process =>
                    {
                        this.SawWorkInvoked = true;

                        if (this.when == WhenToStop.DuringGitCommand)
                        {
                            this.Stop();
                        }

                        return null;
                    },
                    nameof(this.SawWorkInvoked));

                this.SawEndOfMethod = true;
            }
        }
    }
}
