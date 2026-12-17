using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Sparse;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using GVFS.Virtualization.Projection;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Entry = GVFS.UnitTests.Mock.Git.GitIndexV4Writer.Entry;

namespace GVFS.UnitTests.Virtualization.Projection
{
    /// <summary>
    /// Tests for when the mount writes a projection seed, what the seed is made from, and when
    /// the mount does not use it. A fake replaces Git. The tests of
    /// <see cref="SparseIndexExpansionTests"/> check the projection that a seed gives.
    /// </summary>
    [TestFixture]
    public class ProjectionSeedTests
    {
        private static readonly byte[] SparseIndex = GitIndexV4Writer.CreateWithChecksum(new Entry("a.txt"), new Entry("src/", GitIndexV4Writer.SparseDirectoryMode));
        private static readonly byte[] FullIndex = GitIndexV4Writer.CreateWithChecksum(new Entry("a.txt"), new Entry("src/1.txt"), new Entry("src/2.txt"));

        private string testRoot;

        [SetUp]
        public void SetUp()
        {
            if (GVFSPlatform.Instance == null)
            {
                GVFSPlatform.Register(new MockPlatform());
            }

            RepoMetadata.Shutdown();
            this.testRoot = Path.Combine(Path.GetTempPath(), "ProjectionSeedTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.testRoot);
        }

        [TearDown]
        public void TearDown()
        {
            RepoMetadata.Shutdown();
            if (Directory.Exists(this.testRoot))
            {
                Directory.Delete(this.testRoot, recursive: true);
            }
        }

        [TestCase]
        public void NoSeedWhenTheStateFileIsNotOn()
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: false);
            FakeGit git = new FakeGit(FullIndex);

            ProjectionSeed.TryStart(new MockTracer(), enlistment, RepoMetadata.Instance, git.WriteSeed).ShouldBeNull();

            // The Git config does not turn the seed on.
            File.WriteAllText(Path.Combine(enlistment.DotGitRoot, "config"), "[gvfs]\n\tauto-sparse-index = true\n[index]\n\tsparse = true\n");
            ProjectionSeed.TryStart(new MockTracer(), enlistment, RepoMetadata.Instance, git.WriteSeed).ShouldBeNull();
            git.Calls.ShouldEqual(0);
        }

        [TestCase]
        public void NoSeedForAWorktree()
        {
            MockGVFSEnlistment primary = this.CreateEnlistment(sparseIndexOn: true);
            string worktreePath = Path.Combine(this.testRoot, "worktree");
            string worktreeGitDir = Path.Combine(primary.DotGitRoot, "worktrees", "worktree");
            Directory.CreateDirectory(worktreePath);
            Directory.CreateDirectory(worktreeGitDir);
            File.WriteAllText(Path.Combine(primary.DotGitRoot, "HEAD"), "ref: refs/heads/main\n");
            File.WriteAllText(Path.Combine(worktreePath, ".git"), "gitdir: " + worktreeGitDir);
            File.WriteAllText(Path.Combine(worktreeGitDir, "commondir"), "../..");
            File.WriteAllText(Path.Combine(worktreeGitDir, "HEAD"), "ref: refs/heads/worktree\n");
            File.WriteAllText(Path.Combine(worktreeGitDir, "gitdir"), Path.Combine(worktreePath, ".git"));
            GVFSEnlistment worktree = GVFSEnlistment.CreateForWorktree(
                this.testRoot, Path.Combine("mock:", "git"), authentication: null, GVFSEnlistment.TryGetWorktreeInfo(worktreePath), repoUrl: "mock://repoUrl");
            worktree.IsWorktree.ShouldBeTrue();
            FakeGit git = new FakeGit(FullIndex);

            ProjectionSeed.TryStart(new MockTracer(), worktree, RepoMetadata.Instance, git.WriteSeed).ShouldBeNull();
            git.Calls.ShouldEqual(0);
        }

        [TestCase]
        public void NoSeedWhileAGitCommandLocksTheIndex()
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: true);
            File.WriteAllBytes(enlistment.GitIndexPath + ".lock", FullIndex);
            FakeGit git = new FakeGit(FullIndex);
            MockTracer tracer = new MockTracer();

            ProjectionSeed.TryStart(tracer, enlistment, RepoMetadata.Instance, git.WriteSeed).ShouldBeNull();

            git.Calls.ShouldEqual(0);
            tracer.RelatedEventNames.ShouldContain(name => name == "ProjectionSeed_NotStarted");
        }

        [TestCase(true, false, "backup")]
        [TestCase(false, false, "index")]
        [TestCase(true, true, "index")]
        public void TheSeedIsMadeFromTheFileThatInitializeParses(bool backupExists, bool projectionInvalid, string expectedSource)
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: true);
            byte[] backup = GitIndexV4Writer.CreateWithChecksum(new Entry("backup.txt"), new Entry("src/", GitIndexV4Writer.SparseDirectoryMode));
            if (backupExists)
            {
                File.WriteAllBytes(this.BackupPath(enlistment), backup);
            }

            RepoMetadata.Instance.SetProjectionInvalid(projectionInvalid);
            FakeGit git = new FakeGit(FullIndex);

            ProjectionSeed seed = ProjectionSeed.TryStart(new MockTracer(), enlistment, RepoMetadata.Instance, git.WriteSeed);
            seed.ShouldNotBeNull();
            seed.WaitUntilWritten().ShouldBeTrue();

            seed.Source.ShouldEqual(expectedSource);
            git.CopiedSources.Single().SequenceEqual(expectedSource == "backup" ? backup : SparseIndex).ShouldBeTrue("The seed was not copied from the " + expectedSource);
            git.TimeoutsMs.Single().ShouldEqual((int)ProjectionSeed.GitTimeout.TotalMilliseconds);
            seed.SourceSparseDirectories.ShouldMatchInOrder("src");
            Path.GetDirectoryName(seed.SeedPath).ShouldEqual(enlistment.DotGVFSRoot);
            File.ReadAllBytes(seed.SeedPath).SequenceEqual(FullIndex).ShouldBeTrue();

            // Until the projection parses the seed, nothing else can change it.
            Assert.Throws<IOException>(() => File.WriteAllBytes(seed.SeedPath, SparseIndex));

            seed.Delete();
            File.Exists(seed.SeedPath).ShouldBeFalse();
        }

        [TestCase]
        public void AStartDeletesTheSeedsOfEarlierMountsAndNoOtherFile()
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: false);
            string leftover = Path.Combine(enlistment.DotGVFSRoot, ProjectionSeed.FileNamePrefix + "." + Guid.NewGuid().ToString("N"));
            string other = Path.Combine(enlistment.DotGVFSRoot, ProjectionSeed.FileNamePrefix + ".notes");
            File.WriteAllBytes(leftover, FullIndex);
            File.WriteAllBytes(leftover + ".lock", FullIndex);
            File.WriteAllBytes(other, FullIndex);
            File.WriteAllBytes(this.BackupPath(enlistment), SparseIndex);

            // Also when the sparse index is off now.
            ProjectionSeed.TryStart(new MockTracer(), enlistment, RepoMetadata.Instance, new FakeGit(FullIndex).WriteSeed).ShouldBeNull();

            File.Exists(leftover).ShouldBeFalse();
            File.Exists(leftover + ".lock").ShouldBeFalse();
            File.Exists(other).ShouldBeTrue("A file that is not a seed was deleted");
            File.Exists(this.BackupPath(enlistment)).ShouldBeTrue("The projection backup was deleted with the seeds");
        }

        [TestCase(1, "", false, "Git failed with exit code 1")]
        [TestCase(-1, "", true, "Git failed with exit code -1")]
        [TestCase(0, "error: Could not read 0123456789012345678901234567890123456789", false, "Git wrote an error")]
        [TestCase(0, "", true, "Git did not rename")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void AFailedGitDeletesTheSeed(int exitCode, string errors, bool leaveLockFile, string expectedReason)
        {
            // Exit code -1 is a stopped Git. With a missing tree, Git exits with 0 and drops the files.
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: true);
            FakeGit git = new FakeGit(FullIndex) { ExitCode = exitCode, Errors = errors, LeaveLockFile = leaveLockFile };
            MockTracer tracer = new MockTracer();

            ProjectionSeed seed = ProjectionSeed.TryStart(tracer, enlistment, RepoMetadata.Instance, git.WriteSeed);
            seed.WaitUntilWritten().ShouldBeFalse();

            this.ShouldHaveFailed(tracer, expectedReason);
            File.Exists(seed.SeedPath).ShouldBeFalse();
            File.Exists(seed.SeedPath + ".lock").ShouldBeFalse();
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void AFullSourceStartsNoGit()
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: true);
            File.WriteAllBytes(enlistment.GitIndexPath, FullIndex);
            FakeGit git = new FakeGit(FullIndex);
            MockTracer tracer = new MockTracer();

            ProjectionSeed seed = ProjectionSeed.TryStart(tracer, enlistment, RepoMetadata.Instance, git.WriteSeed);
            seed.WaitUntilWritten().ShouldBeFalse();

            // Not a failure: the projection parses a full index.
            int index = tracer.RelatedEventNames.IndexOf("ProjectionSeed_NotNeeded");
            index.ShouldBeAtLeast(0, "No ProjectionSeed_NotNeeded event");
            tracer.RelatedEventLevels[index].ShouldEqual(EventLevel.Informational);
            tracer.RelatedEventMetadata[index]["Reason"].ToString().ShouldContain("The source of the seed has no sparse-directory entries");
            tracer.RelatedEventNames.ShouldNotContain(name => name == "ProjectionSeed_Failed");
            git.Calls.ShouldEqual(0);
            File.Exists(seed.SeedPath).ShouldBeFalse();
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ASourceThatIsNotAnIndexStartsNoGit()
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: true);
            File.WriteAllText(enlistment.GitIndexPath, "BAD_INDEX");
            FakeGit git = new FakeGit(FullIndex);
            MockTracer tracer = new MockTracer();

            ProjectionSeed seed = ProjectionSeed.TryStart(tracer, enlistment, RepoMetadata.Instance, git.WriteSeed);
            seed.WaitUntilWritten().ShouldBeFalse();

            this.ShouldHaveFailed(tracer, "Cannot read the source of the seed");
            git.Calls.ShouldEqual(0);
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ASeedThatIsNotLargerThanItsSourceIsNotUsed()
        {
            // For example, every sparse directory has one file.
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: true);
            MockTracer tracer = new MockTracer();

            ProjectionSeed seed = ProjectionSeed.TryStart(tracer, enlistment, RepoMetadata.Instance, new FakeGit(SparseIndex).WriteSeed);
            seed.WaitUntilWritten().ShouldBeFalse();

            this.ShouldHaveFailed(tracer, "so the seed is not larger");
            File.Exists(seed.SeedPath).ShouldBeFalse();
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ASeedThatGitDoesNotFinishInTimeIsAbandonedAndDeleted()
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: true);
            using (ManualResetEventSlim release = new ManualResetEventSlim())
            {
                FakeGit git = new FakeGit(FullIndex) { Release = release };
                MockTracer tracer = new MockTracer();

                ProjectionSeed seed = ProjectionSeed.TryStart(tracer, enlistment, RepoMetadata.Instance, git.WriteSeed);
                seed.WaitUntilWritten(TimeSpan.FromMilliseconds(100)).ShouldBeFalse();
                this.ShouldHaveFailed(tracer, "The seed was not written in");

                // Git finishes after the mount gave up. The writer then deletes the seed.
                release.Set();
                seed.WaitUntilWritten(TimeSpan.FromSeconds(30)).ShouldBeFalse("A deleted seed can be used");
                File.Exists(seed.SeedPath).ShouldBeFalse("The writer did not delete the abandoned seed");
            }
        }

        [TestCase]
        public void TheSourceMustBeUnchanged()
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistment(sparseIndexOn: true);
            ProjectionSeed seed = ProjectionSeed.TryStart(new MockTracer(), enlistment, RepoMetadata.Instance, new FakeGit(FullIndex).WriteSeed);
            seed.WaitUntilWritten().ShouldBeTrue();

            seed.SourceMatches(enlistment.GitIndexPath, out string reason).ShouldBeTrue(reason);

            // A change of the same length.
            byte[] changed = GitIndexV4Writer.CreateWithChecksum(new Entry("b.txt"), new Entry("src/", GitIndexV4Writer.SparseDirectoryMode));
            changed.Length.ShouldEqual(SparseIndex.Length);
            File.WriteAllBytes(enlistment.GitIndexPath, changed);
            seed.SourceMatches(enlistment.GitIndexPath, out reason).ShouldBeFalse();
            reason.ShouldContain("changed after the seed was made");

            File.Delete(enlistment.GitIndexPath);
            seed.SourceMatches(enlistment.GitIndexPath, out reason).ShouldBeFalse();
            seed.Delete();
        }

        private void ShouldHaveFailed(MockTracer tracer, string expectedReason)
        {
            int index = tracer.RelatedEventNames.IndexOf("ProjectionSeed_Failed");
            index.ShouldBeAtLeast(0, "No ProjectionSeed_Failed event");
            tracer.RelatedEventMetadata[index]["Reason"].ToString().ShouldContain(expectedReason);
        }

        private string BackupPath(GVFSEnlistment enlistment)
        {
            return Path.Combine(enlistment.DotGVFSRoot, GitIndexProjection.ProjectionIndexBackupName);
        }

        private MockGVFSEnlistment CreateEnlistment(bool sparseIndexOn)
        {
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(this.testRoot, "mock://repoUrl", Path.Combine("mock:", "git"), gitProcess: null);
            Directory.CreateDirectory(enlistment.DotGitRoot);
            Directory.CreateDirectory(enlistment.DotGVFSRoot);
            File.WriteAllBytes(enlistment.GitIndexPath, SparseIndex);
            RepoMetadata.TryInitialize(new MockTracer(), new OverwritingFileSystem(), enlistment.DotGVFSRoot, out string error).ShouldBeTrue(error);
            RepoMetadata.Instance.SetProjectionInvalid(false);
            if (sparseIndexOn)
            {
                File.WriteAllText(SparseIndexState.GetRecordPath(enlistment.PrimaryDotGVFSRoot), SparseIndexState.OnContent);
            }

            return enlistment;
        }

        /// <summary>Stands in for the seed Git command: records the copy that it gets, and writes a full index in its place.</summary>
        private class FakeGit
        {
            private readonly byte[] seed;

            public FakeGit(byte[] seed)
            {
                this.seed = seed;
            }

            public int ExitCode { get; set; }
            public string Errors { get; set; } = string.Empty;
            public bool LeaveLockFile { get; set; }
            public ManualResetEventSlim Release { get; set; }
            public List<byte[]> CopiedSources { get; } = new List<byte[]>();
            public List<int> TimeoutsMs { get; } = new List<int>();
            public int Calls => this.CopiedSources.Count;

            public GitProcess.Result WriteSeed(string indexFile, int timeoutMs)
            {
                this.CopiedSources.Add(File.ReadAllBytes(indexFile));
                this.TimeoutsMs.Add(timeoutMs);
                this.Release?.Wait();
                if (this.LeaveLockFile)
                {
                    File.WriteAllBytes(indexFile + ".lock", this.seed.Take(this.seed.Length / 2).ToArray());
                }
                else
                {
                    File.WriteAllBytes(indexFile, this.seed);
                }

                return new GitProcess.Result(string.Empty, this.Errors, this.ExitCode);
            }
        }

        private class OverwritingFileSystem : PhysicalFileSystem
        {
            // RepoMetadata flushes through MoveAndOverwriteFile, which MockPlatform does not support.
            public override void MoveAndOverwriteFile(string sourceFileName, string destinationFilename)
            {
                File.Move(sourceFileName, destinationFilename, overwrite: true);
            }
        }
    }
}
