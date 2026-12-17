using GVFS.Common;
using GVFS.Common.Database;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Sparse;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.FileSystem;
using GVFS.UnitTests.Mock.Git;
using GVFS.Virtualization.Background;
using GVFS.Virtualization.Projection;
using Moq;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using static GVFS.Virtualization.Projection.GitIndexProjection;
using static GVFS.Virtualization.Projection.GitIndexProjection.GitIndexParser;
using Entry = GVFS.UnitTests.Mock.Git.GitIndexV4Writer.Entry;

namespace GVFS.UnitTests.Virtualization.Projection
{
    /// <summary>
    /// Tests for the expansion of the sparse-directory entries of a sparse index (git index.sparse),
    /// when the sparse-index state file records "on". Each test builds a repository of trees in memory, and
    /// writes the full index and a sparse index for the same files. The projection of the sparse
    /// index must be the same as the projection of the full index: every folder, every file, every
    /// SHA, and every file mode.
    /// </summary>
    [TestFixture]
    public class SparseIndexExpansionTests
    {
        private const uint RegularMode = 0x81A4;    // 100644
        private const uint ExecutableMode = 0x81ED; // 100755
        private const uint SymLinkMode = 0xA000;    // 120000
        private const uint GitLinkMode = 0xE000;    // 160000
        private const uint TreeMode = 0x4000;       // 040000

        private string testRoot;
        private List<IDisposable> disposables;

        public static IEnumerable<TestCaseData> EquivalentRepositories()
        {
            foreach (bool supportsFileMode in new[] { true, false })
            {
                yield return new TestCaseData(
                    supportsFileMode,
                    new[] { "a/x/b.txt", "a/x/deep/er/c.txt", "a/x/deep/d.txt", "a/y.txt", "b.txt", "z/1.txt" },
                    new string[0],
                    new[] { "a/x", "z" })
                    .SetName($"NestedSparseDirectoryNextToInConeFiles(supportsFileMode={supportsFileMode})");

                yield return new TestCaseData(
                    supportsFileMode,
                    new[] { "big/a/1.txt", "big/a/b/2.txt", "big/a/b/c/3.txt", "big/a/b/c/d/4.txt", "big/e/5.txt", "big/6.txt" },
                    new string[0],
                    new[] { "big" })
                    .SetName($"DeeplyNestedTrees(supportsFileMode={supportsFileMode})");

                yield return new TestCaseData(
                    supportsFileMode,
                    new[] { "p/a.b", "p/a/1.txt", "p/a-", "p/a0", "p/A/2.txt", "q/a.b", "q/a/1.txt", "q/a-", "q/a0", "r.txt" },
                    new string[0],
                    new[] { "p" })
                    .SetName($"TreeOrderDiffersFromProjectionOrder(supportsFileMode={supportsFileMode})");

                yield return new TestCaseData(
                    supportsFileMode,
                    new[] { "c/Foo/Sub/1.txt", "c/foo/sub/2.txt", "c/foo/3.txt", "c/FOO.txt", "d.txt" },
                    new string[0],
                    new[] { "c" })
                    .SetName($"FolderNamesThatDifferOnlyInCase(supportsFileMode={supportsFileMode})");

                yield return new TestCaseData(
                    supportsFileMode,
                    new[] { "e/file.txt", "e/inner/f.txt" },
                    new[] { "e/empty", "e/inner/empty", "onlyempty/a", "onlyempty/b/c" },
                    new[] { "e", "onlyempty" })
                    .SetName($"EmptyTrees(supportsFileMode={supportsFileMode})");

                yield return new TestCaseData(
                    supportsFileMode,
                    new[] { "m/1.txt", "n/2.txt", "o/3.txt", "o/p/4.txt" },
                    new string[0],
                    new[] { "m", "n", "o/p" })
                    .SetName($"AdjacentSparseDirectories(supportsFileMode={supportsFileMode})");
            }
        }

        [SetUp]
        public void SetUp()
        {
            if (GVFSPlatform.Instance == null)
            {
                GVFSPlatform.Register(new MockPlatform());
            }

            RepoMetadata.Shutdown();
            this.disposables = new List<IDisposable>();
            this.testRoot = Path.Combine(Path.GetTempPath(), "SparseIndexExpansionTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.testRoot);
        }

        [TearDown]
        public void TearDown()
        {
            // GVFSPlatform.Instance is shared by every fixture, so restore its default.
            SetSupportsFileMode(true);
            RepoMetadata.Shutdown();
            this.disposables.ForEach(disposable => disposable.Dispose());

            if (Directory.Exists(this.testRoot))
            {
                Directory.Delete(this.testRoot, recursive: true);
            }
        }

        [TestCaseSource(nameof(EquivalentRepositories))]
        public void SparseIndexProjectsTheSameAsFullIndex(bool supportsFileMode, string[] files, string[] emptyTrees, string[] sparseDirectories)
        {
            SetSupportsFileMode(supportsFileMode);
            TestRepository repository = new TestRepository();
            foreach (string file in files)
            {
                repository.AddFile(file);
            }

            foreach (string emptyTree in emptyTrees)
            {
                repository.AddEmptyTree(emptyTree);
            }

            this.ShouldProjectTheSame(repository, sparseDirectories);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SparseIndexProjectsFileModesTheSameAsFullIndex(bool supportsFileMode)
        {
            SetSupportsFileMode(supportsFileMode);
            TestRepository repository = new TestRepository();
            repository.AddFile("tools/run.sh", ExecutableMode);
            repository.AddFile("tools/link", SymLinkMode);
            repository.AddFile("tools/module", GitLinkMode);
            repository.AddFile("tools/plain.txt", RegularMode);
            repository.AddFile("tools/nested/run2.sh", ExecutableMode);
            repository.AddFile("top.txt", RegularMode);

            List<string> projection = this.ShouldProjectTheSame(repository, "tools");

            if (supportsFileMode)
            {
                projection.ShouldContain(line => line.StartsWith("tools/run.sh=") && line.EndsWith(" Regular 755"));
                projection.ShouldContain(line => line.StartsWith("tools/link=") && line.EndsWith(" SymLink 0"));
                projection.ShouldContain(line => line.StartsWith("tools/module=") && line.EndsWith(" GitLink 0"));
                projection.ShouldContain(line => line.StartsWith("tools/nested/run2.sh=") && line.EndsWith(" Regular 755"));
            }
        }

        [TestCase]
        public void SparseIndexIncludesFoldersTheSameAsFullIndex()
        {
            // The gvfs sparse folders (ISparseCollection) mark folders as included or excluded
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            foreach (string file in new[] { "a/b/c/1.txt", "a/b/c/d/e/7.txt", "a/b/d/2.txt", "a/e/3.txt", "a/4.txt", "f/g/5.txt", "h/6.txt", "h/i/8.txt" })
            {
                repository.AddFile(file);
            }

            // "a/b/c" is a recursive sparse folder with folders under it. "h" is a recursive sparse
            // folder above the sparse directory "h/i".
            Mock<ISparseCollection> sparseCollection = new Mock<ISparseCollection>(MockBehavior.Strict);
            sparseCollection
                .Setup(x => x.GetAll())
                .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine("a", "b", "c"), "h" });

            this.ShouldProjectTheSame(repository, new[] { "a", "f" }, sparseCollection: sparseCollection.Object);
            this.ShouldProjectTheSame(repository, new[] { "a/b", "a/e", "f/g", "h/i" }, sparseCollection: sparseCollection.Object);
        }

        [TestCase]
        public void ModifiedPathsUnderSparseDirectoryAreProjectedAsInFullIndex()
        {
            // For a full index, the virtual file system hook reports the modified paths, and git
            // clears the skip-worktree bit of each index entry that they match. The full index does
            // not project those entries. Matches ignore case.
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            foreach (string file in new[] { "s/keep.txt", "s/edited.txt", "s/dir/1.txt", "s/dir/sub/2.txt", "s/only/3.txt", "s/other/4.txt", "t/5.txt", "u/6.txt", "p/x/7.txt", "p/y.txt" })
            {
                repository.AddFile(file);
            }

            // "p/" is a modified folder above the sparse directory "p/x"
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths(
                "S/EDITED.txt",
                "s/dir/",
                "s/only/3.txt",
                "t/",
                "p/",
                "new-folder/",
                "s/other/not-in-tree.txt");

            string[] nonSkipWorktree = { "s/edited.txt", "s/dir/1.txt", "s/dir/sub/2.txt", "s/only/3.txt", "t/5.txt", "p/x/7.txt", "p/y.txt" };
            List<string> full = this.BuildProjection(repository.CreateFullIndex(nonSkipWorktree), repository, modifiedPaths: null);
            List<string> sparse = this.BuildProjection(repository.CreateSparseIndex(new[] { "s", "t", "u", "p/x" }, "p/y.txt"), repository, modifiedPaths);

            sparse.ShouldMatchInOrder(full);
            sparse.ShouldContain(line => line.StartsWith("s/keep.txt="));
            sparse.ShouldNotContain(line => line.StartsWith("s/edited.txt=") || line.StartsWith("s/dir/") || line.StartsWith("s/only/") || line.StartsWith("t/") || line.StartsWith("p/"));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void StateFileEnablesExpansionAndTheFlagDoesNot()
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("a/b/c.txt");
            repository.AddFile("d.txt");
            string indexPath = Path.Combine(this.testRoot, "index");
            File.WriteAllBytes(indexPath, repository.CreateSparseIndex("a"));

            MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(this.testRoot, "mock://repoUrl", Path.Combine("mock:", "git"), gitProcess: null);
            ConfiguredGitRepo gitRepo = new ConfiguredGitRepo(tracer, enlistment, repository.Store);
            GVFSContext context = new GVFSContext(tracer, new PhysicalFileSystem(), gitRepo, enlistment);
            string recordPath = SparseIndexState.GetRecordPath(enlistment.PrimaryDotGVFSRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(recordPath));
            File.WriteAllText(recordPath, SparseIndexState.OnContent);

            using (GitIndexProjection projection = new GitIndexProjection(context, null, null, null, null, null, null, null))
            {
                projection.BuildProjectionFromPath(tracer, indexPath);
                DumpProjection(projection).ShouldMatchInOrder(
                    "a/",
                    "a/b/",
                    "a/b/c.txt=" + TestRepository.HashOf("blob a/b/c.txt"),
                    "d.txt=" + TestRepository.HashOf("blob d.txt"));
            }

            // The hooks follow the state file, so the projection does too. A flag in the Git
            // config without the state file does not turn the expansion on.
            File.Delete(recordPath);
            gitRepo.Config[GVFSConstants.GitConfig.AutoSparseIndex] = true;
            using (GitIndexProjection projection = new GitIndexProjection(context, null, null, null, null, null, null, null))
            {
                Assert.Throws<SparseIndexNotSupportedException>(() => projection.BuildProjectionFromPath(tracer, indexPath));
            }
        }

        [TestCase(null, false, 0)]
        [TestCase(true, false, 0)]
        [TestCase(false, false, 2)]
        [TestCase(null, true, 2)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void TheGitConfigControlsSubtreeReuse(bool? reuseSetting, bool settingIsUnreadable, int treesReadByTheSecondBuild)
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("a/b/c.txt");
            repository.AddFile("d.txt");
            string indexPath = Path.Combine(this.testRoot, "index");
            File.WriteAllBytes(indexPath, repository.CreateSparseIndex("a"));

            MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(this.testRoot, "mock://repoUrl", Path.Combine("mock:", "git"), gitProcess: null);
            ConfiguredGitRepo gitRepo = new ConfiguredGitRepo(tracer, enlistment, repository.Store);
            if (reuseSetting.HasValue)
            {
                gitRepo.Config[GVFSConstants.GitConfig.SparseIndexSubtreeReuse] = reuseSetting.Value;
            }

            // A setting that cannot be read turns the reuse off, and does not stop the mount
            gitRepo.UnreadableSetting = settingIsUnreadable ? GVFSConstants.GitConfig.SparseIndexSubtreeReuse : null;

            GVFSContext context = new GVFSContext(tracer, new PhysicalFileSystem(), gitRepo, enlistment);
            string recordPath = SparseIndexState.GetRecordPath(enlistment.PrimaryDotGVFSRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(recordPath));
            File.WriteAllText(recordPath, SparseIndexState.OnContent);

            using (GitIndexProjection projection = new GitIndexProjection(context, null, null, null, null, null, null, null))
            {
                projection.BuildProjectionFromPath(tracer, indexPath);
                repository.Store.ReadCount.ShouldEqual(2);
                projection.BuildProjectionFromPath(tracer, indexPath);
                repository.Store.ReadCount.ShouldEqual(2 + treesReadByTheSecondBuild);

                // Each build reads the setting, so turning it off applies to the next build
                gitRepo.UnreadableSetting = null;
                gitRepo.Config[GVFSConstants.GitConfig.SparseIndexSubtreeReuse] = false;
                projection.BuildProjectionFromPath(tracer, indexPath);
                repository.Store.ReadCount.ShouldEqual(4 + treesReadByTheSecondBuild);
            }
        }

        [TestCase]
        public void FullIndexWithExpansionEnabledReadsNoTrees()
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("a/b.txt");
            repository.AddFile("c.txt");

            List<string> withoutExpansion = this.BuildProjection(repository.CreateFullIndex(), treeReader: null);
            List<string> withExpansion = this.BuildProjection(repository.CreateFullIndex(), repository);

            withExpansion.ShouldMatchInOrder(withoutExpansion);
            repository.Store.ReadCount.ShouldEqual(0);
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void SparseIndexWithExpansionDisabledStillFails()
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("a/b.txt");

            SparseIndexNotSupportedException error = Assert.Throws<SparseIndexNotSupportedException>(
                () => this.BuildProjection(repository.CreateSparseIndex("a"), treeReader: null));
            error.Message.ShouldContain("sparse-directory entry 'a/'", "run 'gvfs sparse-index --disable', and then run 'gvfs mount'.");
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void FileNamesThatDifferOnlyInCaseFailAsInFullIndex()
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("c/A.txt");
            repository.AddFile("c/a.txt");

            Exception fullError = Assert.Catch<Exception>(() => this.BuildProjection(repository.CreateFullIndex(), repository));
            Exception sparseError = Assert.Catch<Exception>(() => this.BuildProjection(repository.CreateSparseIndex("c"), repository));
            sparseError.GetType().ShouldEqual(fullError.GetType());
            sparseError.Message.ShouldEqual(fullError.Message);
        }

        [TestCase]
        public void MissingTreeIsDownloadedOnce()
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("a/b/c.txt");
            repository.AddFile("a/d.txt");
            string subtree = repository.GetTreeSha("a/b");
            repository.Store.MissingTrees.Add(subtree);
            repository.Store.DownloadableTrees.Add(subtree);

            List<string> full = this.BuildProjection(repository.CreateFullIndex(), treeReader: null);
            List<string> sparse = this.BuildProjection(repository.CreateSparseIndex("a"), repository);

            sparse.ShouldMatchInOrder(full);
            repository.Store.Downloads.ShouldMatchInOrder(subtree);
        }

        [TestCase(TreeEnumerationResult.MissingTree, false)]
        [TestCase(TreeEnumerationResult.MissingTree, true)]
        [TestCase(TreeEnumerationResult.CorruptTree, false)]
        [TestCase(TreeEnumerationResult.NotTree, false)]
        [TestCase(TreeEnumerationResult.RepositoryUnavailable, false)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void UnreadableTreeFailsTheBuild(TreeEnumerationResult readResult, bool downloadSucceedsButTreeStaysMissing)
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("a/b/c.txt");
            repository.AddFile("a/d.txt");
            string subtree = repository.GetTreeSha("a/b");
            repository.Store.FailingTrees[subtree] = readResult;
            if (downloadSucceedsButTreeStaysMissing)
            {
                repository.Store.DownloadSucceedsWithoutEffect.Add(subtree);
            }

            SparseIndexExpansionException error = Assert.Throws<SparseIndexExpansionException>(
                () => this.BuildProjection(repository.CreateSparseIndex("a"), repository));
            error.Message.ShouldContain(
                "Cannot read tree " + subtree + " for the folder 'a/b' in the sparse index (" + readResult + ")",
                "run 'gvfs sparse-index --disable', and then run 'gvfs mount'");

            // Only a missing tree can become readable after a download
            repository.Store.Downloads.Count.ShouldEqual(readResult == TreeEnumerationResult.MissingTree ? 1 : 0);
        }

        [TestCase("..")]
        [TestCase(".")]
        [TestCase(".GIT")]
        [TestCase(".git.")]
        [TestCase(".Git ")]
        [TestCase("GIT~1")]
        [TestCase("a\\b")]
        [TestCase("a/b")]
        [TestCase("a\0b")]
        [TestCase("")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void InvalidTreeEntryNameFailsTheBuild(string name)
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            string blob = TestRepository.HashOf("blob");
            string badTree = repository.Store.AddTree(new TreeEntry(name, RegularMode, blob));
            byte[] index = GitIndexV4Writer.Create(new Entry("bad/", GitIndexV4Writer.SparseDirectoryMode, badTree));

            SparseIndexExpansionException error = Assert.Throws<SparseIndexExpansionException>(() => this.BuildProjection(index, repository));
            error.Message.ShouldContain("The folder 'bad' in the sparse index has a tree entry with the name", "Git cannot add this name to an index.");
        }

        [TestCase("a{0}b")]
        [TestCase("{")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void TreeEntryNameWithBracesIsReportedLiterally(string folderName)
        {
            // The name reaches the message without string.Format, so braces do not throw FormatException
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            string badTree = repository.Store.AddTree(new TreeEntry("..", RegularMode, TestRepository.HashOf("blob")));
            string parent = repository.Store.AddTree(new TreeEntry(folderName, TreeMode, badTree));
            byte[] index = GitIndexV4Writer.Create(new Entry("top/", GitIndexV4Writer.SparseDirectoryMode, parent));

            SparseIndexExpansionException error = Assert.Throws<SparseIndexExpansionException>(() => this.BuildProjection(index, repository));
            error.Message.ShouldContain("The folder 'top/" + folderName + "' in the sparse index");
        }

        [TestCase(0x81B6u)] // 100666
        [TestCase(0xA1A4u)] // 120644
        [TestCase(0x6000u)] // unknown type
        [Category(CategoryConstants.ExceptionExpected)]
        public void InvalidFileModeFailsTheBuildWhenThePlatformRecordsModes(uint mode)
        {
            SetSupportsFileMode(true);
            TestRepository repository = new TestRepository();
            string badTree = repository.Store.AddTree(new TreeEntry("file", mode, TestRepository.HashOf("blob")));
            byte[] index = GitIndexV4Writer.Create(new Entry("bad/", GitIndexV4Writer.SparseDirectoryMode, badTree));

            SparseIndexExpansionException error = Assert.Throws<SparseIndexExpansionException>(() => this.BuildProjection(index, repository));
            error.Message.ShouldContain("The file 'bad/file' in the folder 'bad' of the sparse index has the invalid type");
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void PathLongerThanTheIndexLimitFailsTheBuild()
        {
            // Also a tree that is deeper than the projection can hold. The walk does not recurse,
            // so the depth cannot exhaust the stack.
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            string tree = repository.Store.AddTree(new TreeEntry("file.txt", RegularMode, TestRepository.HashOf("blob")));
            for (int i = 0; i < SparseDirectoryExpander.MaxPathLength; i++)
            {
                tree = repository.Store.AddTree(new TreeEntry("d", TreeMode, tree));
            }

            byte[] index = GitIndexV4Writer.Create(new Entry("deep/", GitIndexV4Writer.SparseDirectoryMode, tree));

            SparseIndexExpansionException error = Assert.Throws<SparseIndexExpansionException>(() => this.BuildProjection(index, repository));
            error.Message.ShouldContain("has a path that is longer than " + SparseDirectoryExpander.MaxPathLength + " bytes");
        }

        [TestCase]
        public void LongNamesAndWideTreesProjectTheSameAsFullIndexWithSmallPools()
        {
            // A sparse index has few entries, so the string pools start small. A name that is
            // longer than one pool expansion must not overrun the pool.
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            for (int i = 0; i < 150; i++)
            {
                repository.AddFile("wide/" + i.ToString("D3") + new string('x', 200) + ".txt");
            }

            repository.AddFile("top.txt");

            List<string> full = this.BuildProjection(repository.CreateFullIndex(), treeReader: null);
            ResetStringPools(indexEntryCount: 1);
            List<string> sparse = this.BuildProjection(repository.CreateSparseIndex("wide"), repository);

            sparse.ShouldMatchInOrder(full);
            sparse.Count.ShouldEqual(152);
        }

        [TestCase]
        public void RebuildUsesTheCurrentModifiedPaths()
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("s/a.txt");
            repository.AddFile("s/b.txt");
            string indexPath = Path.Combine(this.testRoot, "index");
            File.WriteAllBytes(indexPath, repository.CreateSparseIndex("s"));
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths();

            GitIndexProjection projection = this.CreateProjection(new Mock<IPlaceholderCollection>(MockBehavior.Strict).Object, modifiedPaths, sparseCollection: null);
            try
            {
                projection.EnableSparseIndexExpansionForTests(repository.Store);
                projection.BuildProjectionFromPath(new MockTracer(), indexPath);
                DumpProjection(projection).ShouldContain(line => line.StartsWith("s/a.txt="));

                modifiedPaths.TryAdd("s/a.txt", isFolder: false, out bool _).ShouldBeTrue();
                projection.BuildProjectionFromPath(new MockTracer(), indexPath);
                DumpProjection(projection).ShouldNotContain(line => line.StartsWith("s/a.txt="));
                DumpProjection(projection).ShouldContain(line => line.StartsWith("s/b.txt="));
            }
            finally
            {
                projection.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void EveryRebuildProjectsTheSameAsAFreshBuild(bool supportsFileMode)
        {
            // One projection is rebuilt through a sequence of changes, as a mount rebuilds it.
            // After each rebuild, its content must equal the content of a new projection that
            // builds the same index from nothing.
            SetSupportsFileMode(supportsFileMode);
            TestRepository repository = new TestRepository();
            foreach (string file in new[] { "in/a.txt", "in/b.txt", "big/4.txt", "big/x/1.txt", "big/x/deep/2.txt", "big/x/deep/er/3.txt", "big/y/5.txt", "other/6.txt", "other/z/7.txt", "top.txt" })
            {
                repository.AddFile(file);
            }

            repository.AddFile("big/x/run.sh", ExecutableMode);
            string[] sparseDirectories = { "big", "other" };

            HashSet<string> sparseFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool sparseAddFails = false;
            Mock<ISparseCollection> sparseCollection = new Mock<ISparseCollection>(MockBehavior.Strict);
            sparseCollection.Setup(x => x.GetAll()).Returns(() => new HashSet<string>(sparseFolders, StringComparer.OrdinalIgnoreCase));
            sparseCollection.Setup(x => x.Add(It.IsAny<string>())).Callback<string>(path =>
            {
                if (sparseAddFails)
                {
                    throw new GVFSDatabaseException("The test cannot add " + path, null);
                }

                sparseFolders.Add(path);
            });
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths();

            // A platform that records file modes reads every tree in every build
            int Reads(int withReuse, int withoutReuse) => supportsFileMode ? withoutReuse : withReuse;

            using (RebuildSequence sequence = new RebuildSequence(this, repository, modifiedPaths, sparseCollection.Object))
            {
                sequence.Rebuild("first build", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));
                sequence.Rebuild("same index", repository.CreateSparseIndex(sparseDirectories), Reads(0, 7));

                // HEAD moves: one file under a sparse directory changes, and back
                repository.SetContent("big/x/deep/2.txt", "second");
                sequence.Rebuild("HEAD move", repository.CreateSparseIndex(sparseDirectories), Reads(3, 7));
                repository.SetContent("big/x/deep/2.txt", "first");
                sequence.Rebuild("HEAD move back", repository.CreateSparseIndex(sparseDirectories), Reads(3, 7));

                // The cone changes: "big" expands into full entries and two sparse directories
                sequence.Rebuild("cone widen", repository.CreateSparseIndex("big/x", "big/y", "other"), Reads(0, 6));
                sequence.Rebuild("cone narrow", repository.CreateSparseIndex(sparseDirectories), Reads(1, 7));

                // A staged change outside the cone: Git expands "other" and the index has the new SHA
                repository.SetContent("other/6.txt", "staged");
                sequence.Rebuild("staged change", repository.CreateSparseIndex(new[] { "big" }, "other/6.txt"), Reads(0, 5));
                sequence.Rebuild("staged change committed", repository.CreateSparseIndex(sparseDirectories), Reads(2, 7));

                // Modified paths under a sparse directory, added and removed
                modifiedPaths.TryAdd("big/x/deep/2.txt", isFolder: false, out bool _).ShouldBeTrue();
                sequence.Rebuild("modified file", repository.CreateSparseIndex(sparseDirectories), Reads(3, 7));
                modifiedPaths.TryAdd("big/y", isFolder: true, out bool _).ShouldBeTrue();
                sequence.Rebuild("modified folder", repository.CreateSparseIndex(sparseDirectories), Reads(3, 6));
                modifiedPaths.TryRemove("big/x/deep/2.txt", isFolder: false, out bool _).ShouldBeTrue();
                modifiedPaths.TryRemove("big/y", isFolder: true, out bool _).ShouldBeTrue();
                sequence.Rebuild("no modified paths", repository.CreateSparseIndex(sparseDirectories), Reads(4, 7));

                // The gvfs sparse folders change, and a folder is included in place
                sparseFolders.Add("in");
                sparseFolders.Add(Path.Combine("big", "x"));
                sequence.Rebuild("sparse folders", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));
                sequence.Projection.TryAddSparseFolder("other").ShouldBeTrue();
                sequence.Rebuild("sparse folder included in place", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));
                sparseFolders.Clear();
                sparseFolders.Add("big");
                sparseFolders.Add("other");
                sequence.Rebuild("two sparse folders", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));

                // The sparse folders do not change when the database cannot add the folder, but
                // the folder is included in place
                sparseFolders.Remove("other");
                sequence.Rebuild("one sparse folder", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));
                sparseAddFails = true;
                sequence.Projection.TryAddSparseFolder("other").ShouldBeFalse();
                sparseAddFails = false;
                sequence.Rebuild("sparse folder included in place, not in the database", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));

                sparseFolders.Clear();
                sparseFolders.Add("big\nother");
                sequence.Rebuild("one sparse folder whose name joins the two", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));
                sparseFolders.Clear();
                sequence.Rebuild("no sparse folders", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));

                // Folder names that differ only in case merge into one folder
                repository.AddFile("big/X/case.txt");
                repository.AddFile("Other/first.txt");
                // The build still reuses the unchanged trees under the merged folders, but the next build reuses nothing
                sequence.Rebuild("case merge", repository.CreateSparseIndex(sparseDirectories), Reads(5, 8));
                sequence.Rebuild("case merge again", repository.CreateSparseIndex(sparseDirectories), Reads(8, 8));
                repository.RemoveFile("big/X/case.txt");
                repository.RemoveFile("Other/first.txt");
                sequence.Rebuild("no case merge", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));

                // A build that fails, and the next build
                repository.SetContent("other/z/7.txt", "unreadable");
                string unreadableTree = repository.GetTreeSha("other/z");
                repository.Store.FailingTrees[unreadableTree] = TreeEnumerationResult.CorruptTree;
                sequence.RebuildShouldFail(repository.CreateSparseIndex(sparseDirectories));
                repository.Store.FailingTrees.Remove(unreadableTree);
                sequence.Rebuild("after a failed build", repository.CreateSparseIndex(sparseDirectories), Reads(7, 7));
            }
        }

        [TestCase(1, false)]
        [TestCase(2, false)]
        [TestCase(3, false)]
        [TestCase(4, true)]
        [TestCase(5, true)]
        [TestCase(6, true)]
        public void RandomRebuildsProjectTheSameAsAFreshBuild(int seed, bool foldersDifferOnlyInCase)
        {
            // Random changes of files, sparse directories, staged entries, modified paths, and
            // sparse folders. With foldersDifferOnlyInCase, some folder names differ only in case, so folders merge.
            SetSupportsFileMode(false);
            Random random = new Random(seed);
            string[] folderNames = foldersDifferOnlyInCase ? new[] { "a", "A", "b", "c" } : new[] { "a", "b", "c", "d" };
            List<string> folders = new List<string>();
            foreach (string first in folderNames)
            {
                folders.Add(first);
                foreach (string second in folderNames)
                {
                    folders.Add(first + "/" + second);
                    folders.Add(first + "/" + second + "/" + folderNames[random.Next(folderNames.Length)]);
                }
            }

            folders = folders.Distinct(StringComparer.Ordinal).ToList();
            // File names are unique, also in folders that merge
            List<string> candidateFiles = folders.SelectMany((folder, i) => new[] { $"{folder}/{i}-1.txt", $"{folder}/{i}-2.txt" }).ToList();

            TestRepository repository = new TestRepository();
            repository.AddFile("top.txt");
            HashSet<string> files = new HashSet<string>(StringComparer.Ordinal);
            foreach (string file in candidateFiles.Where(_ => random.Next(2) == 0))
            {
                repository.AddFile(file);
                files.Add(file);
            }

            HashSet<string> sparseFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Mock<ISparseCollection> sparseCollection = new Mock<ISparseCollection>(MockBehavior.Strict);
            sparseCollection.Setup(x => x.GetAll()).Returns(() => new HashSet<string>(sparseFolders, StringComparer.OrdinalIgnoreCase));
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths();
            HashSet<string> modified = new HashSet<string>(StringComparer.Ordinal);

            string[] sparseDirectories = { "a", "b" };
            string[] staged = new string[0];
            int treesRead = 0;
            int freshTreesRead = 0;
            using (RebuildSequence sequence = new RebuildSequence(this, repository, modifiedPaths, sparseCollection.Object))
            {
                for (int step = 0; step < 200; step++)
                {
                    string label = $"seed {seed} step {step}";
                    switch (random.Next(8))
                    {
                        case 0:
                        case 1:
                        case 2:
                            if (files.Count > 0)
                            {
                                repository.SetContent(files.ElementAt(random.Next(files.Count)), label);
                            }

                            break;

                        case 3:
                            string file = candidateFiles[random.Next(candidateFiles.Count)];
                            if (files.Remove(file))
                            {
                                repository.RemoveFile(file);
                            }
                            else
                            {
                                files.Add(file);
                                repository.SetContent(file, label);
                            }

                            break;

                        case 4:
                            // Folders that do not nest, as git writes them
                            List<string> chosen = new List<string>();
                            foreach (string folder in folders.OrderBy(_ => random.Next()).Take(random.Next(1, 6)))
                            {
                                if (!chosen.Any(other => folder.StartsWith(other + "/", StringComparison.Ordinal) || other.StartsWith(folder + "/", StringComparison.Ordinal)))
                                {
                                    chosen.Add(folder);
                                }
                            }

                            sparseDirectories = chosen.ToArray();
                            staged = files.Where(path => random.Next(10) == 0).ToArray();
                            break;

                        case 5:
                            string modifiedPath = random.Next(3) == 0 ? folders[random.Next(folders.Count)] + "/" : candidateFiles[random.Next(candidateFiles.Count)];
                            bool isFolder = modifiedPath.EndsWith("/");
                            string databasePath = modifiedPath.TrimEnd('/');
                            if (modified.Remove(modifiedPath))
                            {
                                modifiedPaths.TryRemove(databasePath, isFolder, out bool _);
                            }
                            else if (modifiedPaths.TryAdd(databasePath, isFolder, out bool _))
                            {
                                modified.Add(modifiedPath);
                            }

                            break;

                        case 6:
                            sparseFolders.Clear();
                            if (random.Next(2) == 0)
                            {
                                sparseFolders.Add(folders[random.Next(folders.Count)].Replace('/', Path.DirectorySeparatorChar));
                            }

                            break;

                        default:
                            // No change: the build reuses every folder
                            break;
                    }

                    // A folder without files has no tree, so it cannot be a sparse directory
                    string[] withFiles = sparseDirectories.Where(folder => files.Any(path => path.StartsWith(folder + "/", StringComparison.Ordinal))).ToArray();
                    byte[] index = repository.CreateSparseIndex(withFiles, staged.Where(files.Contains).ToArray());
                    int freshReadsBefore = repository.Store.ReadCount;
                    sequence.Rebuild(label, index, expectedTreesRead: null);
                    treesRead += sequence.TreesRead;
                    freshTreesRead += repository.Store.ReadCount - freshReadsBefore - sequence.TreesRead;
                }
            }

            if (!foldersDifferOnlyInCase)
            {
                // A third of the steps change a file, and an eighth change the sparse folders, so
                // over these 200 steps reuse saves well over half of the reads
                treesRead.ShouldBeAtMost(freshTreesRead / 2, "The rebuilds reused too few folders");
            }
        }

        [TestCase]
        public void AFileThatMergesIntoAReusedFolderClearsItsSizes()
        {
            // A folder of the last build can have the sizes of its files. A file whose path
            // differs only in case adds a file without a size to it.
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("A/x.txt");
            repository.AddFile("top.txt");
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths();
            using (RebuildSequence sequence = new RebuildSequence(this, repository, modifiedPaths, sparseCollection: null))
            {
                sequence.Rebuild("first build", repository.CreateSparseIndex("A"), expectedTreesRead: 1);
                FolderData folder = GetProjectedFolder(sequence.Projection, "A");
                typeof(FolderData).GetProperty(nameof(FolderData.ChildrenHaveSizes)).SetValue(folder, true);

                repository.AddFile("a/new.txt");
                List<string> rebuilt = sequence.Rebuild("case merge", repository.CreateSparseIndex("A"), expectedTreesRead: 0);

                rebuilt.ShouldContain(line => line.StartsWith("A/new.txt="));
                GetProjectedFolder(sequence.Projection, "A").ShouldBeSameAs(folder);
                folder.ChildrenHaveSizes.ShouldBeFalse();

                // The merge changed the folder, so the next build must not reuse it
                repository.RemoveFile("a/new.txt");
                sequence.Rebuild("no case merge", repository.CreateSparseIndex("A"), expectedTreesRead: 1);
                sequence.Rebuild("same index", repository.CreateSparseIndex("A"), expectedTreesRead: 0);

                // A sparse directory whose parent differs only in case from an expanded folder
                repository.AddFile("a/b/z.txt");
                sequence.Rebuild("case merge of a parent", repository.CreateSparseIndex("A", "a/b"), expectedTreesRead: 1);
                repository.RemoveFile("a/b/z.txt");
                sequence.Rebuild("no case merge of a parent", repository.CreateSparseIndex("A"), expectedTreesRead: 1);
            }
        }

        [TestCase]
        public void NamesWithMoreThanOneByteAreReusedAsAFreshBuildProjectsThem()
        {
            // The names of reused folders and files are .NET strings, not bytes in the byte pool.
            // Names that differ only in case also merge for letters outside ASCII.
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("s/\u00e9t\u00e9/\u00fcber.txt");
            repository.AddFile("s/\u00c9T\u00c9/x.txt");
            repository.AddFile("s/\u65e5\u672c/\U0001F600.txt");
            repository.AddFile("s/plain/a.txt");
            repository.AddFile("top.txt");
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths();
            using (RebuildSequence sequence = new RebuildSequence(this, repository, modifiedPaths, sparseCollection: null))
            {
                sequence.Rebuild("first build", repository.CreateSparseIndex("s"), expectedTreesRead: 5);
                repository.SetContent("s/plain/a.txt", "second");
                sequence.Rebuild("HEAD move", repository.CreateSparseIndex("s"), expectedTreesRead: 5);
                repository.RemoveFile("s/\u00c9T\u00c9/x.txt");
                sequence.Rebuild("no case merge", repository.CreateSparseIndex("s"), expectedTreesRead: 4);
                repository.SetContent("s/plain/a.txt", "third");
                List<string> rebuilt = sequence.Rebuild("HEAD move without a case merge", repository.CreateSparseIndex("s"), expectedTreesRead: 2);
                rebuilt.ShouldContain(line => line.StartsWith("s/\u65e5\u672c/\U0001F600.txt="));
            }
        }

        [TestCase]
        public void SparseDirectoryWithoutSkipWorktreeIsNotProjected()
        {
            // As a full index does not project an entry without the skip-worktree bit
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("gone/a.txt");
            repository.AddFile("kept.txt");
            byte[] index = GitIndexV4Writer.Create(
                new Entry("gone/", GitIndexV4Writer.SparseDirectoryMode, repository.GetTreeSha("gone")) { SkipWorktree = false },
                new Entry("kept.txt", GitIndexV4Writer.RegularFileMode, TestRepository.HashOf("blob kept.txt")));

            this.BuildProjection(index, repository).ShouldMatchInOrder("kept.txt=" + TestRepository.HashOf("blob kept.txt"));
            repository.Store.ReadCount.ShouldEqual(0);
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void InitializeFailsAndInvalidatesProjectionWhenATreeCannotBeRead()
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("a/b.txt");
            MockGVFSEnlistment enlistment = this.CreateEnlistmentWithMetadata();
            File.WriteAllBytes(enlistment.GitIndexPath, repository.CreateSparseIndex("a"));
            repository.Store.FailingTrees[repository.GetTreeSha("a")] = TreeEnumerationResult.MissingTree;

            GitIndexProjection projection = this.CreateProjection(new Mock<IPlaceholderCollection>(MockBehavior.Strict).Object, modifiedPaths: null, sparseCollection: null, RepoMetadata.Instance);
            try
            {
                projection.EnableSparseIndexExpansionForTests(repository.Store);
                Assert.Throws<SparseIndexExpansionException>(() => projection.Initialize(backgroundFileSystemTaskRunner: null));
                RepoMetadata.Instance.GetProjectionInvalid().ShouldBeTrue();
            }
            finally
            {
                projection.Dispose();
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ProjectedFileCountIsReportedOnlyForASparseIndex(bool sparse)
        {
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("a/b.txt");
            repository.AddFile("a/c/d.txt");
            repository.AddFile("e.txt");
            string indexPath = Path.Combine(this.testRoot, "index");
            File.WriteAllBytes(indexPath, sparse ? repository.CreateSparseIndex("a") : repository.CreateFullIndex());

            GitIndexProjection projection = this.CreateProjection(new Mock<IPlaceholderCollection>(MockBehavior.Strict).Object, modifiedPaths: null, sparseCollection: null);
            try
            {
                projection.EnableSparseIndexExpansionForTests(repository.Store);
                projection.BuildProjectionFromPath(new MockTracer(), indexPath);
                projection.GetProjectedFileCountIfSparseIndex().ShouldEqual(sparse ? 3 : -1);
            }
            finally
            {
                projection.Dispose();
            }
        }

        [TestCase("src", true)]
        [TestCase("src//x/", false)]
        [TestCase("/src/", false)]
        [TestCase("src/", false, (int)MergeStage.Theirs)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void MalformedSparseDirectoryEntryFailsValidation(string path, bool supportsFileMode, int mergeStage = 0)
        {
            SetSupportsFileMode(supportsFileMode);
            byte[] index = GitIndexV4Writer.Create(new Entry(path, GitIndexV4Writer.SparseDirectoryMode) { MergeState = (MergeStage)mergeStage });

            using (MemoryStream stream = new MemoryStream(index))
            {
                InvalidDataException error = Assert.Throws<InvalidDataException>(
                    () => GitIndexParser.ValidateIndex(new MockTracer(), stream, GitIndexParser.SparseDirectoryHandling.Accept));
                error.Message.ShouldContain("The sparse-directory entry '" + path + "'");
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void SparseDirectoryPathWithFileModeFailsValidation()
        {
            SetSupportsFileMode(true);
            byte[] index = GitIndexV4Writer.Create(new Entry("src/", GitIndexV4Writer.RegularFileMode));

            using (MemoryStream stream = new MemoryStream(index))
            {
                InvalidDataException error = Assert.Throws<InvalidDataException>(
                    () => GitIndexParser.ValidateIndex(new MockTracer(), stream, GitIndexParser.SparseDirectoryHandling.Accept));
                error.Message.ShouldContain("does not have the directory mode");
            }
        }


        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void RepairValidationAcceptsSparseIndexWithoutReadingTrees()
        {
            SetSupportsFileMode(false);
            string indexPath = Path.Combine(this.testRoot, "index");
            File.WriteAllBytes(indexPath, GitIndexV4Writer.Create(new Entry("README.md"), new Entry("src/", GitIndexV4Writer.SparseDirectoryMode)));

            GitIndexProjection projection = this.CreateProjection(placeholders: null, modifiedPaths: null, sparseCollection: null);
            try
            {
                projection.BuildProjectionFromPath(new MockTracer(), indexPath, acceptSparseDirectories: true);

                // The setting applies to one call only
                Assert.Throws<SparseIndexNotSupportedException>(() => projection.BuildProjectionFromPath(new MockTracer(), indexPath));
            }
            finally
            {
                projection.Dispose();
            }
        }

        [TestCase]
        public void PlaceholderScanTreatsFilesInSparseDirectoryTreeAsInIndex()
        {
            // A full index has an entry, with the skip-worktree bit, for each file in the tree of a
            // collapsed folder. The placeholder scan must not move their placeholders to the
            // modified paths. A placeholder for a file that is not in the tree (for example after
            // 'git reset --mixed') is not in the index, so it moves to the modified paths and the
            // file stays on disk.
            SetSupportsFileMode(false);
            TestRepository repository = new TestRepository();
            repository.AddFile("src/deep/file.txt");
            repository.AddFile("src/Foo/1.txt");
            repository.AddFile("src/foo/2.txt");
            repository.AddFile("unreadable/x.txt");
            repository.Store.FailingTrees[repository.GetTreeSha("unreadable")] = TreeEnumerationResult.CorruptTree;
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths();

            string inTree = Path.Combine("src", "DEEP", "File.txt");
            string inSecondCaseFolder = Path.Combine("src", "FOO", "2.txt");
            string notInTree = Path.Combine("src", "deep", "stale.txt");
            string folderNotFile = Path.Combine("src", "deep");
            string underUnreadableTree = Path.Combine("unreadable", "x.txt");
            string underNotSkipWorktree = Path.Combine("gone", "file.txt");
            string notInIndex = Path.Combine("other", "file.txt");
            string similarPrefix = Path.Combine("src2", "file.txt");

            Mock<IPlaceholderCollection> placeholders = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            placeholders
                .Setup(x => x.GetAllFilePaths())
                .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    inTree, inSecondCaseFolder, notInTree, folderNotFile, underUnreadableTree, underNotSkipWorktree, notInIndex, similarPrefix, "README.md"
                });
            foreach (string removed in new[] { notInTree, folderNotFile, underUnreadableTree, underNotSkipWorktree, notInIndex, similarPrefix })
            {
                placeholders.Setup(x => x.Remove(removed));
            }

            byte[] index = GitIndexV4Writer.Create(
                new Entry("README.md"),
                new Entry("gone/", GitIndexV4Writer.SparseDirectoryMode) { SkipWorktree = false },
                new Entry("src/", GitIndexV4Writer.SparseDirectoryMode, repository.GetTreeSha("src")),
                new Entry("unreadable/", GitIndexV4Writer.SparseDirectoryMode, repository.GetTreeSha("unreadable")));

            GitIndexProjection projection = this.CreateProjection(placeholders.Object, modifiedPaths, sparseCollection: null);
            try
            {
                projection.EnableSparseIndexExpansionForTests(repository.Store);
                GitIndexParser parser = new GitIndexParser(projection);
                using (MemoryStream stream = new MemoryStream(index))
                {
                    parser.AddMissingModifiedFilesAndRemoveThemFromPlaceholderList(new MockTracer(), stream).ShouldEqual(FileSystemTaskResult.Success);
                }

                placeholders.VerifyAll();
                placeholders.Verify(x => x.Remove(It.IsAny<string>()), Times.Exactly(6));
                modifiedPaths.Contains("gone", isFolder: true).ShouldBeTrue();
                modifiedPaths.Contains("src/deep/stale.txt", isFolder: false).ShouldBeTrue();
                modifiedPaths.Contains("unreadable/x.txt", isFolder: false).ShouldBeTrue();
                modifiedPaths.Contains("other/file.txt", isFolder: false).ShouldBeTrue();
                modifiedPaths.Contains("src2/file.txt", isFolder: false).ShouldBeTrue();
                modifiedPaths.Contains("src/deep/file.txt", isFolder: false).ShouldBeFalse();
                modifiedPaths.Contains("src/foo/2.txt", isFolder: false).ShouldBeFalse();
            }
            finally
            {
                projection.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ASeedGivesTheProjectionOfTheExpansionOnEveryMount(bool supportsFileMode)
        {
            // Mount, mount again without a seed, and mount again with a seed made from the backup.
            // The seed must not become the backup: the backup stays a copy of the index.
            SetSupportsFileMode(supportsFileMode);
            TestRepository repository = CreateRepositoryWithModifiedPaths(out string[] sparseDirectories, out string[] notSkipWorktree, out string[] modified);
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths(modified);
            byte[] sparseIndex = WithChecksum(repository.CreateSparseIndex(sparseDirectories, notSkipWorktree));
            List<string> expected = this.BuildProjection(sparseIndex, repository, modifiedPaths);
            expected.ShouldContain(line => line.StartsWith("s/keep.txt="));
            expected.ShouldContain(line => line.StartsWith("s/item="));
            expected.ShouldContain(line => line.StartsWith("m/z.txt="));
            expected.ShouldNotContain(line => line.StartsWith("s/edited.txt=") || line.StartsWith("s/dir/") || line.StartsWith("t/") || line.StartsWith("p/"));

            MockGVFSEnlistment enlistment = this.CreateSparseIndexEnlistment(sparseIndex);
            string backupPath = Path.Combine(enlistment.DotGVFSRoot, ProjectionIndexBackupName);

            // Git sets the skip-worktree bit on every file of a sparse directory, also on a modified path.
            byte[] seedIndex = repository.CreateFullIndex(notSkipWorktree);
            ProjectionSeed firstSeed = this.WriteSeed(enlistment, seedIndex);
            firstSeed.Source.ShouldEqual("index");
            MockTracer tracer = new MockTracer();
            this.InitializeProjection(repository, modifiedPaths, firstSeed, tracer).ShouldMatchInOrder(expected);
            tracer.StartActivityTracer.RelatedEventNames.ShouldContain(name => name == "ProjectionSeed_Used");
            File.Exists(firstSeed.SeedPath).ShouldBeFalse("Initialize did not delete the seed");
            File.ReadAllBytes(backupPath).SequenceEqual(sparseIndex).ShouldBeTrue("The backup is not a copy of the index");

            this.InitializeProjection(repository, modifiedPaths, seed: null, new MockTracer()).ShouldMatchInOrder(expected);

            ProjectionSeed secondSeed = this.WriteSeed(enlistment, seedIndex);
            secondSeed.Source.ShouldEqual("backup");
            tracer = new MockTracer();
            this.InitializeProjection(repository, modifiedPaths, secondSeed, tracer).ShouldMatchInOrder(expected);
            tracer.StartActivityTracer.RelatedEventNames.ShouldContain(name => name == "ProjectionSeed_Used");
            File.ReadAllBytes(backupPath).SequenceEqual(sparseIndex).ShouldBeTrue("The backup is not a copy of the index");
        }

        [TestCase]
        public void ASeedIsDiscardedWhenTheIndexChangesBeforeTheProjectionUsesIt()
        {
            SetSupportsFileMode(false);
            TestRepository repository = CreateRepositoryWithModifiedPaths(out string[] sparseDirectories, out string[] notSkipWorktree, out string[] modified);
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths(modified);
            MockGVFSEnlistment enlistment = this.CreateSparseIndexEnlistment(WithChecksum(repository.CreateSparseIndex(sparseDirectories, notSkipWorktree)));
            ProjectionSeed seed = this.WriteSeed(enlistment, repository.CreateFullIndex(notSkipWorktree));

            repository.AddFile("s/new.txt");
            byte[] changedIndex = WithChecksum(repository.CreateSparseIndex(sparseDirectories, notSkipWorktree));
            File.WriteAllBytes(enlistment.GitIndexPath, changedIndex);

            MockTracer tracer = new MockTracer();
            List<string> projection = this.InitializeProjection(repository, modifiedPaths, seed, tracer);

            projection.ShouldMatchInOrder(this.BuildProjection(changedIndex, repository, modifiedPaths));
            projection.ShouldContain(line => line.StartsWith("s/new.txt="));
            tracer.StartActivityTracer.RelatedEventNames.ShouldContain(name => name == "ProjectionSeed_Discarded");
            File.Exists(seed.SeedPath).ShouldBeFalse("Initialize did not delete the seed");
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ACorruptSeedFallsBackToTheExpansion()
        {
            SetSupportsFileMode(false);
            TestRepository repository = CreateRepositoryWithModifiedPaths(out string[] sparseDirectories, out string[] notSkipWorktree, out string[] modified);
            ModifiedPathsDatabase modifiedPaths = this.CreateModifiedPaths(modified);
            byte[] sparseIndex = WithChecksum(repository.CreateSparseIndex(sparseDirectories, notSkipWorktree));
            MockGVFSEnlistment enlistment = this.CreateSparseIndexEnlistment(sparseIndex);

            // The header is valid and declares more entries than the source, but the file ends early.
            byte[] seedIndex = repository.CreateFullIndex(notSkipWorktree);
            ProjectionSeed seed = this.WriteSeed(enlistment, seedIndex.Take(seedIndex.Length - 10).ToArray());

            MockTracer tracer = new MockTracer();
            this.InitializeProjection(repository, modifiedPaths, seed, tracer).ShouldMatchInOrder(this.BuildProjection(sparseIndex, repository, modifiedPaths));

            int failed = tracer.StartActivityTracer.RelatedEventNames.IndexOf("ProjectionSeed_Failed");
            failed.ShouldBeAtLeast(0, "No ProjectionSeed_Failed event");
            tracer.StartActivityTracer.RelatedEventMetadata[failed]["Exception"].ToString().ShouldContain("The file is truncated");
            RepoMetadata.Instance.GetProjectionInvalid().ShouldBeFalse();
            File.Exists(seed.SeedPath).ShouldBeFalse("Initialize did not delete the seed");
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void AnOfferedSeedIsDeletedWhenAnotherReplacesItOrInitializeFails()
        {
            SetSupportsFileMode(false);
            TestRepository repository = CreateRepositoryWithModifiedPaths(out string[] sparseDirectories, out string[] notSkipWorktree, out string[] modified);
            MockGVFSEnlistment enlistment = this.CreateSparseIndexEnlistment(WithChecksum(repository.CreateSparseIndex(sparseDirectories, notSkipWorktree)));
            ProjectionSeed first = this.WriteSeed(enlistment, repository.CreateFullIndex(notSkipWorktree));
            ProjectionSeed second = this.WriteSeed(enlistment, repository.CreateFullIndex(notSkipWorktree));
            File.Exists(first.SeedPath).ShouldBeTrue("The start of the second seed deleted the open first seed");

            GitIndexProjection projection = this.CreateProjection(new Mock<IPlaceholderCollection>(MockBehavior.Strict).Object, this.CreateModifiedPaths(modified), sparseCollection: null, RepoMetadata.Instance);
            try
            {
                projection.OfferSeed(first);
                projection.OfferSeed(second);
                File.Exists(first.SeedPath).ShouldBeFalse("The replaced seed was not deleted");

                File.Delete(enlistment.GitIndexPath);
                Assert.Throws<FileNotFoundException>(() => projection.Initialize(backgroundFileSystemTaskRunner: null));
                File.Exists(second.SeedPath).ShouldBeFalse("A failed Initialize did not delete the seed");
            }
            finally
            {
                projection.Dispose();
            }
        }

        /// <summary>
        /// Files in four sparse directories, with modified paths under them, above them, and outside
        /// them. "a.txt" and "p/y.txt" are materialized, so they do not have the skip-worktree bit.
        /// "m/z.txt" has the bit and is under a modified folder, but it is not in a sparse directory,
        /// so the projection keeps it, as for a full index. "s/item" is a file at the path of a
        /// modified folder, for example after a folder became a file, so the expansion keeps it.
        /// </summary>
        private static TestRepository CreateRepositoryWithModifiedPaths(out string[] sparseDirectories, out string[] notSkipWorktree, out string[] modifiedPaths)
        {
            TestRepository repository = new TestRepository();
            foreach (string file in new[] { "a.txt", "m/z.txt", "s/item", "s/keep.txt", "s/edited.txt", "s/dir/1.txt", "s/dir/sub/2.txt", "t/5.txt", "u/6.txt", "p/x/7.txt", "p/y.txt" })
            {
                repository.AddFile(file);
            }

            repository.AddFile("s/run.sh", ExecutableMode);
            repository.AddFile("s/link", SymLinkMode);

            sparseDirectories = new[] { "p/x", "s", "t", "u" };
            notSkipWorktree = new[] { "a.txt", "p/y.txt" };

            // "S/EDITED.txt" differs in case. "p/" is a modified folder above the sparse directory "p/x".
            modifiedPaths = new[] { "a.txt", "m/", "S/EDITED.txt", "s/dir/", "s/item/", "t/", "p/" };
            return repository;
        }

        /// <summary>Add the 20 bytes of a checksum, which a real index has after its entries.</summary>
        private static byte[] WithChecksum(byte[] index)
        {
            return index.Concat(new byte[20]).ToArray();
        }

        private static void SetSupportsFileMode(bool value)
        {
            ((MockPlatformFileSystem)GVFSPlatform.Instance.FileSystem).SupportsFileMode = value;
        }

        private static void ResetStringPools(uint indexEntryCount)
        {
            LazyUTF8String.ResetPool(new MockTracer(), indexEntryCount);
        }

        private static FolderData GetProjectedFolder(GitIndexProjection projection, string name)
        {
            FieldInfo rootField = typeof(GitIndexProjection).GetField("rootFolderData", BindingFlags.Instance | BindingFlags.NonPublic);
            FolderData root = (FolderData)rootField.GetValue(projection);
            root.ChildEntries.TryGetValue(new LazyUTF8String(name), out FolderEntryData entry).ShouldBeTrue(name);
            return (FolderData)entry;
        }

        /// <summary>
        /// Lists every folder and file of the projection, depth first in projection order. A
        /// folder line shows whether the folder is included. A file line shows the SHA, and the
        /// file type and mode when the platform supports file modes.
        /// </summary>
        private static List<string> DumpProjection(GitIndexProjection projection)
        {
            FieldInfo rootField = typeof(GitIndexProjection).GetField("rootFolderData", BindingFlags.Instance | BindingFlags.NonPublic);
            FolderData root = (FolderData)rootField.GetValue(projection);
            List<string> lines = new List<string>();
            DumpFolder(projection, root, string.Empty, lines);
            return lines;
        }

        private static void DumpFolder(GitIndexProjection projection, FolderData folder, string folderPath, List<string> lines)
        {
            for (int i = 0; i < folder.ChildEntries.Count; i++)
            {
                FolderEntryData child = folder.ChildEntries[i];
                string childPath = folderPath + child.Name.GetString();
                if (child.IsFolder)
                {
                    FolderData childFolder = (FolderData)child;
                    lines.Add(childPath + "/" + (childFolder.IsIncluded ? string.Empty : " excluded"));
                    DumpFolder(projection, childFolder, childPath + "/", lines);
                }
                else
                {
                    string line = childPath + "=" + ((FileData)child).ConvertShaToString().ToLowerInvariant();
                    if (GVFSPlatform.Instance.FileSystem.SupportsFileMode)
                    {
                        projection.GetFileTypeAndMode(childPath, out FileType fileType, out ushort fileMode);
                        line += " " + fileType + " " + Convert.ToString(fileMode, 8);
                    }

                    lines.Add(line);
                }
            }
        }

        private List<string> ShouldProjectTheSame(TestRepository repository, params string[] sparseDirectories)
        {
            return this.ShouldProjectTheSame(repository, sparseDirectories, sparseCollection: null);
        }

        private List<string> ShouldProjectTheSame(TestRepository repository, string[] sparseDirectories, ISparseCollection sparseCollection)
        {
            List<string> full = this.BuildProjection(repository.CreateFullIndex(), treeReader: null, sparseCollection: sparseCollection);
            List<string> sparse = this.BuildProjection(repository.CreateSparseIndex(sparseDirectories), repository, sparseCollection: sparseCollection);

            full.Count.ShouldBeAtLeast(1);
            sparse.ShouldMatchInOrder(full);
            return sparse;
        }

        private List<string> BuildProjection(byte[] index, TestRepository treeReader, ModifiedPathsDatabase modifiedPaths = null, ISparseCollection sparseCollection = null, bool reuseSubtrees = true)
        {
            string indexPath = Path.Combine(this.testRoot, "index");
            File.WriteAllBytes(indexPath, index);

            GitIndexProjection projection = this.CreateProjection(new Mock<IPlaceholderCollection>(MockBehavior.Strict).Object, modifiedPaths, sparseCollection);
            try
            {
                if (treeReader != null)
                {
                    projection.EnableSparseIndexExpansionForTests(treeReader.Store, reuseSubtrees);
                }

                projection.BuildProjectionFromPath(new MockTracer(), indexPath);
                return DumpProjection(projection);
            }
            finally
            {
                projection.Dispose();
            }
        }

        private ModifiedPathsDatabase CreateModifiedPaths(params string[] paths)
        {
            string dataPath = Path.Combine(this.testRoot, "ModifiedPaths_" + Guid.NewGuid().ToString("N") + ".dat");
            ModifiedPathsDatabase.TryLoadOrCreate(new MockTracer(), dataPath, new PhysicalFileSystem(), out ModifiedPathsDatabase modifiedPaths, out string error).ShouldBeTrue(error);
            this.disposables.Add(modifiedPaths);
            foreach (string path in paths)
            {
                bool isFolder = path.EndsWith("/");
                modifiedPaths.TryAdd(isFolder ? path.TrimEnd('/') : path, isFolder, out bool _).ShouldBeTrue();
            }

            return modifiedPaths;
        }

        /// <summary>An enlistment with the sparse index on in the state file, and <paramref name="index"/> as the index.</summary>
        private MockGVFSEnlistment CreateSparseIndexEnlistment(byte[] index)
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistmentWithMetadata();
            File.WriteAllBytes(enlistment.GitIndexPath, index);
            File.WriteAllText(SparseIndexState.GetRecordPath(enlistment.PrimaryDotGVFSRoot), SparseIndexState.OnContent);
            return enlistment;
        }

        /// <summary>Write a projection seed with a fake for Git, which writes <paramref name="seedIndex"/>.</summary>
        private ProjectionSeed WriteSeed(MockGVFSEnlistment enlistment, byte[] seedIndex)
        {
            ProjectionSeed seed = ProjectionSeed.TryStart(
                new MockTracer(),
                enlistment,
                RepoMetadata.Instance,
                (indexFile, timeoutMs) =>
                {
                    File.WriteAllBytes(indexFile, seedIndex);
                    return new GitProcess.Result(string.Empty, string.Empty, GitProcess.Result.SuccessCode);
                });
            seed.ShouldNotBeNull();
            seed.WaitUntilWritten().ShouldBeTrue();
            return seed;
        }

        /// <summary>Initialize a projection as a mount does, and return its content.</summary>
        private List<string> InitializeProjection(TestRepository repository, ModifiedPathsDatabase modifiedPaths, ProjectionSeed seed, MockTracer tracer)
        {
            GitIndexProjection projection = this.CreateProjection(new Mock<IPlaceholderCollection>(MockBehavior.Strict).Object, modifiedPaths, sparseCollection: null, RepoMetadata.Instance, tracer);
            bool initialized = false;
            try
            {
                projection.EnableSparseIndexExpansionForTests(repository.Store);
                projection.OfferSeed(seed);
                projection.Initialize(backgroundFileSystemTaskRunner: null);
                initialized = true;
                projection.GetProjectedFileCountIfSparseIndex().ShouldBeAtLeast(1);
                return DumpProjection(projection);
            }
            finally
            {
                if (initialized)
                {
                    projection.Shutdown();
                }

                projection.Dispose();
            }
        }

        private GitIndexProjection CreateProjection(IPlaceholderCollection placeholders, ModifiedPathsDatabase modifiedPaths, ISparseCollection sparseCollection, RepoMetadata repoMetadata = null, MockTracer tracer = null)
        {
            tracer = tracer ?? new MockTracer();
            MockGVFSEnlistment enlistment = this.CreateEnlistment();
            GVFSContext context = new GVFSContext(tracer, new PhysicalFileSystem(), new MockGitRepo(tracer, enlistment, fileSystem: null), enlistment);
            return new GitIndexProjection(
                context,
                gitObjects: null,
                blobSizes: null,
                repoMetadata: repoMetadata,
                fileSystemVirtualizer: null,
                placeholderDatabase: placeholders,
                sparseCollection: sparseCollection,
                modifiedPaths: modifiedPaths);
        }

        private MockGVFSEnlistment CreateEnlistment()
        {
            return new MockGVFSEnlistment(this.testRoot, "mock://repoUrl", Path.Combine("mock:", "git"), gitProcess: null);
        }

        private MockGVFSEnlistment CreateEnlistmentWithMetadata()
        {
            MockGVFSEnlistment enlistment = this.CreateEnlistment();
            Directory.CreateDirectory(Path.GetDirectoryName(enlistment.GitIndexPath));
            Directory.CreateDirectory(enlistment.DotGVFSRoot);
            RepoMetadata.TryInitialize(new MockTracer(), new OverwritingFileSystem(), enlistment.DotGVFSRoot, out string error).ShouldBeTrue(error);
            RepoMetadata.Instance.SetProjectionInvalid(false);
            return enlistment;
        }

        private class OverwritingFileSystem : PhysicalFileSystem
        {
            // RepoMetadata flushes through MoveAndOverwriteFile, which MockPlatform does not support
            public override void MoveAndOverwriteFile(string sourceFileName, string destinationFilename)
            {
                File.Move(sourceFileName, destinationFilename, overwrite: true);
            }
        }

        /// <summary>
        /// One projection that a test rebuilds again and again, as a mount does. Each rebuild
        /// compares the projection with a new projection that builds the same index from nothing.
        /// </summary>
        /// <remarks>
        /// The new projection reuses the static pools of the projection under test. So a passing
        /// comparison also shows that the projection under test does not keep pooled data between
        /// builds.
        /// </remarks>
        private class RebuildSequence : IDisposable
        {
            private readonly SparseIndexExpansionTests tests;
            private readonly TestRepository repository;
            private readonly ModifiedPathsDatabase modifiedPaths;
            private readonly ISparseCollection sparseCollection;
            private readonly string indexPath;

            public RebuildSequence(SparseIndexExpansionTests tests, TestRepository repository, ModifiedPathsDatabase modifiedPaths, ISparseCollection sparseCollection)
            {
                this.tests = tests;
                this.repository = repository;
                this.modifiedPaths = modifiedPaths;
                this.sparseCollection = sparseCollection;
                this.indexPath = Path.Combine(tests.testRoot, "rebuilt-index");
                this.Projection = tests.CreateProjection(new Mock<IPlaceholderCollection>(MockBehavior.Strict).Object, modifiedPaths, sparseCollection);
                this.Projection.EnableSparseIndexExpansionForTests(repository.Store);
            }

            public GitIndexProjection Projection { get; }

            // The trees that the last rebuild of the projection under test read
            public int TreesRead { get; private set; }

            public List<string> Rebuild(string label, byte[] index, int? expectedTreesRead)
            {
                // As if every folder was enumerated: a reused folder keeps the sizes of its files
                SetAllSizes(this.Projection);

                File.WriteAllBytes(this.indexPath, index);
                int readsBefore = this.repository.Store.ReadCount;
                this.Projection.BuildProjectionFromPath(new MockTracer(), this.indexPath);
                this.TreesRead = this.repository.Store.ReadCount - readsBefore;
                List<string> rebuilt = DumpProjection(this.Projection);
                FoldersWithSizesShouldHaveTheSizeOfEachFile(this.Projection, label);

                List<string> fresh = this.tests.BuildProjection(index, this.repository, this.modifiedPaths, this.sparseCollection, reuseSubtrees: false);
                fresh.Count.ShouldBeAtLeast(1, label);
                rebuilt.ShouldMatchInOrder(fresh, (actual, expected) => actual == expected, $"After the step '{label}', the rebuilt projection differs from a new build");
                if (expectedTreesRead.HasValue)
                {
                    this.TreesRead.ShouldEqual(expectedTreesRead.Value, $"Trees read in the step '{label}'");
                }

                return rebuilt;
            }

            private static IEnumerable<FolderData> AllFolders(GitIndexProjection projection)
            {
                FieldInfo rootField = typeof(GitIndexProjection).GetField("rootFolderData", BindingFlags.Instance | BindingFlags.NonPublic);
                Stack<FolderData> folders = new Stack<FolderData>();
                folders.Push((FolderData)rootField.GetValue(projection));
                while (folders.Count > 0)
                {
                    FolderData folder = folders.Pop();
                    yield return folder;
                    for (int i = 0; i < folder.ChildEntries.Count; i++)
                    {
                        if (folder.ChildEntries[i] is FolderData child)
                        {
                            folders.Push(child);
                        }
                    }
                }
            }

            private static void SetAllSizes(GitIndexProjection projection)
            {
                PropertyInfo childrenHaveSizes = typeof(FolderData).GetProperty(nameof(FolderData.ChildrenHaveSizes));
                foreach (FolderData folder in AllFolders(projection))
                {
                    for (int i = 0; i < folder.ChildEntries.Count; i++)
                    {
                        if (folder.ChildEntries[i] is FileData file)
                        {
                            file.Size = 1;
                        }
                    }

                    childrenHaveSizes.SetValue(folder, true);
                }
            }

            private static void FoldersWithSizesShouldHaveTheSizeOfEachFile(GitIndexProjection projection, string label)
            {
                foreach (FolderData folder in AllFolders(projection).Where(folder => folder.ChildrenHaveSizes))
                {
                    for (int i = 0; i < folder.ChildEntries.Count; i++)
                    {
                        if (folder.ChildEntries[i] is FileData file)
                        {
                            file.IsSizeSet().ShouldBeTrue($"After the step '{label}', the folder {folder.Name.GetString()} reports sizes, but {file.Name.GetString()} has none");
                        }
                    }
                }
            }

            public void RebuildShouldFail(byte[] index)
            {
                File.WriteAllBytes(this.indexPath, index);
                Assert.Throws<SparseIndexExpansionException>(() => this.Projection.BuildProjectionFromPath(new MockTracer(), this.indexPath));
            }

            public void Dispose()
            {
                this.Projection.Dispose();
            }
        }

        private class ConfiguredGitRepo : MockGitRepo
        {
            private readonly IProjectionTreeReader trees;

            public ConfiguredGitRepo(ITracer tracer, Enlistment enlistment, IProjectionTreeReader trees)
                : base(tracer, enlistment, fileSystem: null)
            {
                this.trees = trees;
            }

            public Dictionary<string, bool> Config { get; } = new Dictionary<string, bool>();

            // A setting whose read throws, as for a value that is not a Boolean
            public string UnreadableSetting { get; set; }

            public override bool GetConfigBoolOrDefault(string name, bool defaultValue)
            {
                if (name == this.UnreadableSetting)
                {
                    throw new InvalidDataException("bad config value for " + name);
                }

                return this.Config.TryGetValue(name, out bool value) ? value : defaultValue;
            }

            public override TreeEnumerationResult TryEnumerateTree(byte[] treeId, TreeEntryVisitor visitor)
            {
                return this.trees.TryReadTree(treeId, visitor);
            }
        }

        private class TreeEntry
        {
            public TreeEntry(string name, uint mode, string sha)
            {
                this.Name = name;
                this.Mode = mode;
                this.Sha = sha;
            }

            public string Name { get; }
            public uint Mode { get; }
            public string Sha { get; }

            public bool IsTree => this.Mode == TreeMode;

            // Git sorts the entries of a tree as if the name of a tree ends in '/'
            public string SortKey => this.IsTree ? this.Name + "/" : this.Name;
        }

        /// <summary>
        /// An object store with trees only, that the expander reads through <see cref="IProjectionTreeReader"/>.
        /// </summary>
        private class FakeTreeStore : IProjectionTreeReader
        {
            private readonly Dictionary<string, List<TreeEntry>> trees = new Dictionary<string, List<TreeEntry>>(StringComparer.OrdinalIgnoreCase);

            public HashSet<string> MissingTrees { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> DownloadableTrees { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Trees whose read always gives this result
            public Dictionary<string, TreeEnumerationResult> FailingTrees { get; } = new Dictionary<string, TreeEnumerationResult>(StringComparer.OrdinalIgnoreCase);

            // Trees whose download reports success, but does not make the tree readable
            public HashSet<string> DownloadSucceedsWithoutEffect { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<string> Downloads { get; } = new List<string>();
            public int ReadCount { get; private set; }

            public string AddTree(params TreeEntry[] entries)
            {
                List<TreeEntry> sorted = entries.OrderBy(entry => entry.SortKey, StringComparer.Ordinal).ToList();
                string sha = TestRepository.HashOf("tree " + string.Join("|", sorted.Select(entry => $"{entry.Mode:X} {entry.Name} {entry.Sha}")));
                this.trees[sha] = sorted;
                return sha;
            }

            public TreeEnumerationResult TryReadTree(byte[] treeId, TreeEntryVisitor visitor)
            {
                this.ReadCount++;
                string sha = SHA1Util.HexStringFromBytes(treeId);
                if (this.FailingTrees.TryGetValue(sha, out TreeEnumerationResult failure))
                {
                    return failure;
                }

                if (this.MissingTrees.Contains(sha) || !this.trees.TryGetValue(sha, out List<TreeEntry> entries))
                {
                    return TreeEnumerationResult.MissingTree;
                }

                foreach (TreeEntry entry in entries)
                {
                    visitor(Encoding.UTF8.GetBytes(entry.Name), SHA1Util.BytesFromHexString(entry.Sha), entry.Mode);
                }

                return TreeEnumerationResult.Success;
            }

            public bool TryDownloadTree(string treeSha)
            {
                this.Downloads.Add(treeSha);
                if (this.DownloadSucceedsWithoutEffect.Contains(treeSha))
                {
                    return true;
                }

                if (this.DownloadableTrees.Remove(treeSha))
                {
                    this.MissingTrees.Remove(treeSha);
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// A set of files and empty trees. It builds the trees in a <see cref="FakeTreeStore"/>, and
        /// writes a full index or a sparse index for the files.
        /// </summary>
        private class TestRepository
        {
            private readonly SortedDictionary<string, TreeEntry> files = new SortedDictionary<string, TreeEntry>(StringComparer.Ordinal);
            private readonly HashSet<string> emptyTrees = new HashSet<string>(StringComparer.Ordinal);
            private Dictionary<string, string> treeShas;

            public FakeTreeStore Store { get; } = new FakeTreeStore();

            public static string HashOf(string value)
            {
                using (SHA1 sha1 = SHA1.Create())
                {
                    return SHA1Util.HexStringFromBytes(sha1.ComputeHash(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
                }
            }

            public void AddFile(string path, uint mode = RegularMode)
            {
                this.files.Add(path, new TreeEntry(path, mode, HashOf("blob " + path)));
                this.treeShas = null;
            }

            /// <summary>Sets the content of a file, which changes its SHA and the trees above it.</summary>
            public void SetContent(string path, string content, uint mode = RegularMode)
            {
                this.files[path] = new TreeEntry(path, mode, HashOf("blob " + path + " " + content));
                this.treeShas = null;
            }

            public void RemoveFile(string path)
            {
                this.files.Remove(path).ShouldBeTrue(path);
                this.treeShas = null;
            }

            public void AddEmptyTree(string path)
            {
                this.emptyTrees.Add(path);
                this.treeShas = null;
            }

            public string GetTreeSha(string folderPath)
            {
                return this.BuildTrees()[folderPath];
            }

            public byte[] CreateFullIndex(params string[] notSkipWorktree)
            {
                return GitIndexV4Writer.Create(this.files.Values
                    .Select(file => new Entry(file.Name, (ushort)file.Mode, file.Sha) { SkipWorktree = !notSkipWorktree.Contains(file.Name) })
                    .ToArray());
            }

            public byte[] CreateSparseIndex(params string[] sparseDirectories)
            {
                return this.CreateSparseIndex(sparseDirectories, new string[0]);
            }

            public byte[] CreateSparseIndex(string[] sparseDirectories, params string[] notSkipWorktree)
            {
                Dictionary<string, string> trees = this.BuildTrees();
                List<Entry> entries = this.files.Values
                    .Where(file => !sparseDirectories.Any(folder => file.Name.StartsWith(folder + "/", StringComparison.Ordinal)))
                    .Select(file => new Entry(file.Name, (ushort)file.Mode, file.Sha) { SkipWorktree = !notSkipWorktree.Contains(file.Name) })
                    .ToList();
                entries.AddRange(sparseDirectories.Select(folder => new Entry(folder + "/", GitIndexV4Writer.SparseDirectoryMode, trees[folder])));
                return GitIndexV4Writer.Create(entries.OrderBy(entry => entry.Path, StringComparer.Ordinal).ToArray());
            }

            /// <summary>
            /// Adds a tree for every folder to the store, and returns the tree SHA of each folder path.
            /// </summary>
            private Dictionary<string, string> BuildTrees()
            {
                if (this.treeShas != null)
                {
                    return this.treeShas;
                }

                Dictionary<string, List<TreeEntry>> folderEntries = new Dictionary<string, List<TreeEntry>>(StringComparer.Ordinal) { { string.Empty, new List<TreeEntry>() } };
                foreach (string folder in this.files.Keys.Select(GetParent).Concat(this.emptyTrees).ToList())
                {
                    for (string current = folder; current.Length > 0; current = GetParent(current))
                    {
                        if (!folderEntries.ContainsKey(current))
                        {
                            folderEntries.Add(current, new List<TreeEntry>());
                        }
                    }
                }

                foreach (TreeEntry file in this.files.Values)
                {
                    folderEntries[GetParent(file.Name)].Add(new TreeEntry(GetName(file.Name), file.Mode, file.Sha));
                }

                this.treeShas = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (string folder in folderEntries.Keys.OrderByDescending(path => path.Count(c => c == '/')).ThenByDescending(path => path.Length))
                {
                    if (folder.Length == 0)
                    {
                        continue;
                    }

                    string sha = this.Store.AddTree(folderEntries[folder].ToArray());
                    this.treeShas.Add(folder, sha);
                    folderEntries[GetParent(folder)].Add(new TreeEntry(GetName(folder), TreeMode, sha));
                }

                return this.treeShas;
            }

            private static string GetParent(string path)
            {
                int separator = path.LastIndexOf('/');
                return separator < 0 ? string.Empty : path.Substring(0, separator);
            }

            private static string GetName(string path)
            {
                return path.Substring(path.LastIndexOf('/') + 1);
            }
        }
    }
}
