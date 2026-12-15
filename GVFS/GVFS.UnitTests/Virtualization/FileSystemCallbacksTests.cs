using GVFS.Common;
using GVFS.Common.Database;
using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.NamedPipes;
using GVFS.Common.Sparse;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.FileSystem;
using GVFS.UnitTests.Mock.Git;
using GVFS.UnitTests.Mock.Virtualization.Background;
using GVFS.UnitTests.Mock.Virtualization.BlobSize;
using GVFS.UnitTests.Mock.Virtualization.FileSystem;
using GVFS.UnitTests.Mock.Virtualization.Projection;
using GVFS.UnitTests.Virtual;
using GVFS.Virtualization;
using GVFS.Virtualization.Background;
using GVFS.Virtualization.FileSystem;
using Moq;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.UnitTests.Virtualization
{
    [TestFixture]
    public class FileSystemCallbacksTests : TestsWithCommonRepo
    {
        [TestCase]
        public void EmptyStringIsNotInsideDotGitPath()
        {
            FileSystemCallbacks.IsPathInsideDotGit(string.Empty).ShouldEqual(false);
        }

        [TestCase]
        public void IsPathInsideDotGitIsTrueForDotGitPath()
        {
            FileSystemCallbacks.IsPathInsideDotGit(@".git" + Path.DirectorySeparatorChar).ShouldEqual(true);
            FileSystemCallbacks.IsPathInsideDotGit(Path.Combine(".git", "test_file.txt")).ShouldEqual(true);
            FileSystemCallbacks.IsPathInsideDotGit(Path.Combine(".git", "test_folder", "test_file.txt")).ShouldEqual(true);
        }

        [TestCase]
        [Category(CategoryConstants.CaseInsensitiveFileSystemOnly)]
        public void IsPathInsideDotGitIsTrueForDifferentCaseDotGitPath()
        {
            FileSystemCallbacks.IsPathInsideDotGit(@".GIT" + Path.DirectorySeparatorChar).ShouldEqual(true);
            FileSystemCallbacks.IsPathInsideDotGit(Path.Combine(".GIT", "test_file.txt")).ShouldEqual(true);
            FileSystemCallbacks.IsPathInsideDotGit(Path.Combine(".GIT", "test_folder", "test_file.txt")).ShouldEqual(true);
        }

        [TestCase]
        public void IsPathInsideDotGitIsFalseForNonDotGitPath()
        {
            FileSystemCallbacks.IsPathInsideDotGit(@".git").ShouldEqual(false);
            FileSystemCallbacks.IsPathInsideDotGit(@".GIT").ShouldEqual(false);
            FileSystemCallbacks.IsPathInsideDotGit(@".gitattributes").ShouldEqual(false);
            FileSystemCallbacks.IsPathInsideDotGit(@".gitignore").ShouldEqual(false);
            FileSystemCallbacks.IsPathInsideDotGit(@".gitsubfolder\").ShouldEqual(false);
            FileSystemCallbacks.IsPathInsideDotGit(@".gitsubfolder\test_file.txt").ShouldEqual(false);
            FileSystemCallbacks.IsPathInsideDotGit(@"test_file.txt").ShouldEqual(false);
            FileSystemCallbacks.IsPathInsideDotGit(@"test_folder\test_file.txt").ShouldEqual(false);
        }

        [TestCase]
        public void BackgroundOperationCountMatchesBackgroundFileSystemTaskRunner()
        {
            Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            mockPlaceholderDb.Setup(x => x.GetCount()).Returns(1);
            Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
            mockSparseDb.Setup(x => x.GetAll()).Returns(new HashSet<string>());
            using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
            using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                this.Repo.Context,
                this.Repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                gitIndexProjection: null,
                backgroundFileSystemTaskRunner: backgroundTaskRunner,
                fileSystemVirtualizer: null,
                placeholderDatabase: mockPlaceholderDb.Object,
                sparseCollection: mockSparseDb.Object))
            {
                fileSystemCallbacks.BackgroundOperationCount.ShouldEqual(backgroundTaskRunner.Count);

                fileSystemCallbacks.OnFileConvertedToFull("Path1.txt");
                fileSystemCallbacks.OnFileConvertedToFull("Path2.txt");
                backgroundTaskRunner.Count.ShouldEqual(2);
                fileSystemCallbacks.BackgroundOperationCount.ShouldEqual(backgroundTaskRunner.Count);
            }

            mockPlaceholderDb.VerifyAll();
            mockSparseDb.VerifyAll();
        }

        [TestCase]
        public void GetMetadataForHeartBeatDoesNotChangeEventLevelWhenNoPlaceholderHaveBeenCreated()
        {
            Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            mockPlaceholderDb.Setup(x => x.GetCount()).Returns(0);
            mockPlaceholderDb.Setup(x => x.GetFilePlaceholdersCount()).Returns(() => 0);
            mockPlaceholderDb.Setup(x => x.GetFolderPlaceholdersCount()).Returns(() => 0);
            Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
            mockSparseDb.Setup(x => x.GetAll()).Returns(new HashSet<string>());
            using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
            using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                this.Repo.Context,
                this.Repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                gitIndexProjection: null,
                backgroundFileSystemTaskRunner: backgroundTaskRunner,
                fileSystemVirtualizer: null,
                placeholderDatabase: mockPlaceholderDb.Object,
                sparseCollection: mockSparseDb.Object))
            {
                EventMetadata metadata = fileSystemCallbacks.GetAndResetHeartBeatMetadata(out bool writeToLogFile);
                EventLevel eventLevel = writeToLogFile ? EventLevel.Informational : EventLevel.Verbose;
                eventLevel.ShouldEqual(EventLevel.Verbose);

                // "ModifiedPathsCount" should be 1 because ".gitattributes" is always present
                metadata.ShouldContain("ModifiedPathsCount", 1);
                metadata.ShouldContain("FilePlaceholderCount", 0);
                metadata.ShouldContain("FilePlaceholderCreationBlockedForGit", 0L);
                metadata.ShouldContain(nameof(RepoMetadata.Instance.EnlistmentId), RepoMetadata.Instance.EnlistmentId);
                metadata.ShouldContain("IsSendingAnonymousRequests", true);
            }

            mockPlaceholderDb.VerifyAll();
            mockSparseDb.VerifyAll();
        }

        [TestCase]
        public void GetMetadataForHeartBeatDoesSetsEventLevelToInformationalWhenPlaceholdersHaveBeenCreated()
        {
            Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            int filePlaceholderCount = 0;
            int folderPlaceholderCount = 0;
            mockPlaceholderDb.Setup(x => x.GetCount()).Returns(() => filePlaceholderCount + folderPlaceholderCount);
            mockPlaceholderDb.Setup(x => x.AddFile("test.txt", "1111122222333334444455555666667777788888")).Callback(() => ++filePlaceholderCount);
            mockPlaceholderDb.Setup(x => x.AddFile("test.txt", "2222233333444445555566666777778888899999")).Callback(() => ++filePlaceholderCount);
            mockPlaceholderDb.Setup(x => x.AddFile("test.txt", "3333344444555556666677777888889999900000")).Callback(() => ++filePlaceholderCount);
            mockPlaceholderDb.Setup(x => x.AddPartialFolder("foo", null)).Callback(() => ++folderPlaceholderCount);
            mockPlaceholderDb.Setup(x => x.GetFilePlaceholdersCount()).Returns(() => filePlaceholderCount);
            mockPlaceholderDb.Setup(x => x.GetFolderPlaceholdersCount()).Returns(() => folderPlaceholderCount);
            Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
            mockSparseDb.Setup(x => x.GetAll()).Returns(new HashSet<string>());
            using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
            using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                this.Repo.Context,
                this.Repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                gitIndexProjection: null,
                backgroundFileSystemTaskRunner: backgroundTaskRunner,
                fileSystemVirtualizer: null,
                placeholderDatabase: mockPlaceholderDb.Object,
                sparseCollection: mockSparseDb.Object))
            {
                fileSystemCallbacks.OnPlaceholderFileCreated("test.txt", "1111122222333334444455555666667777788888", "GVFS.UnitTests.exe");

                EventMetadata metadata = fileSystemCallbacks.GetAndResetHeartBeatMetadata(out bool writeToLogFile);
                EventLevel eventLevel = writeToLogFile ? EventLevel.Informational : EventLevel.Verbose;
                eventLevel.ShouldEqual(EventLevel.Informational);

                // "ModifiedPathsCount" should be 1 because ".gitattributes" is always present
                metadata.Count.ShouldEqual(10);
                metadata.ContainsKey("FilePlaceholderCreation").ShouldBeTrue();
                metadata.TryGetValue("FilePlaceholderCreation", out object fileNestedMetadata);
                GVFSJsonOptions.Serialize(fileNestedMetadata).ShouldContain("\"ProcessName1\":\"GVFS.UnitTests.exe\"");
                GVFSJsonOptions.Serialize(fileNestedMetadata).ShouldContain("\"ProcessCount1\":1");
                metadata.ShouldContain("ModifiedPathsCount", 1);
                metadata.ShouldContain("FilePlaceholderCount", 1);
                metadata.ShouldContain("FolderPlaceholderCount", 0);
                metadata.ShouldContain("FilePlaceholderCreationBlockedForGit", 0L);
                metadata.ShouldContain(nameof(RepoMetadata.Instance.EnlistmentId), RepoMetadata.Instance.EnlistmentId);
                metadata.ContainsKey("PhysicalDiskInfo").ShouldBeTrue();
                metadata.ShouldContain("IsSendingAnonymousRequests", true);

                // Create more placeholders
                fileSystemCallbacks.OnPlaceholderFileCreated("test.txt", "2222233333444445555566666777778888899999", "GVFS.UnitTests.exe2");
                fileSystemCallbacks.OnPlaceholderFileCreated("test.txt", "3333344444555556666677777888889999900000", "GVFS.UnitTests.exe2");
                fileSystemCallbacks.OnPlaceholderFolderCreated("foo", "GVFS.UnitTests.exe2");

                // Hydrate a file
                fileSystemCallbacks.OnPlaceholderFileHydrated("GVFS.UnitTests.exe2");

                metadata = fileSystemCallbacks.GetAndResetHeartBeatMetadata(out bool writeToLogFile2);
                eventLevel = writeToLogFile2 ? EventLevel.Informational : EventLevel.Verbose;
                eventLevel.ShouldEqual(EventLevel.Informational);

                metadata.Count.ShouldEqual(10);

                // Only processes that have created placeholders since the last heartbeat should be named
                metadata.ContainsKey("FilePlaceholderCreation").ShouldBeTrue();
                metadata.TryGetValue("FilePlaceholderCreation", out object fileNestedMetadata2);
                GVFSJsonOptions.Serialize(fileNestedMetadata2).ShouldContain("\"ProcessName1\":\"GVFS.UnitTests.exe2\"");
                GVFSJsonOptions.Serialize(fileNestedMetadata2).ShouldContain("\"ProcessCount1\":2");
                metadata.ContainsKey("FolderPlaceholderCreation").ShouldBeTrue();
                metadata.TryGetValue("FolderPlaceholderCreation", out object folderNestedMetadata2);
                GVFSJsonOptions.Serialize(folderNestedMetadata2).ShouldContain("\"ProcessName1\":\"GVFS.UnitTests.exe2\"");
                GVFSJsonOptions.Serialize(folderNestedMetadata2).ShouldContain("\"ProcessCount1\":1");
                metadata.ContainsKey("FilePlaceholdersHydrated").ShouldBeTrue();
                metadata.TryGetValue("FilePlaceholdersHydrated", out object hydrationNestedMetadata2);
                GVFSJsonOptions.Serialize(hydrationNestedMetadata2).ShouldContain("\"ProcessName1\":\"GVFS.UnitTests.exe2\"");
                GVFSJsonOptions.Serialize(hydrationNestedMetadata2).ShouldContain("\"ProcessCount1\":1");
                metadata.ShouldContain("ModifiedPathsCount", 1);
                metadata.ShouldContain("FilePlaceholderCount", 3);
                metadata.ShouldContain("FolderPlaceholderCount", 1);
                metadata.ShouldContain("FilePlaceholderCreationBlockedForGit", 0L);
                metadata.ShouldContain(nameof(RepoMetadata.Instance.EnlistmentId), RepoMetadata.Instance.EnlistmentId);
                metadata.ContainsKey("PhysicalDiskInfo").ShouldBeTrue();
                metadata.ShouldContain("IsSendingAnonymousRequests", true);
            }

            mockPlaceholderDb.VerifyAll();
            mockSparseDb.VerifyAll();
        }

        [TestCase]
        public void IsReadyForExternalAcquireLockRequests()
        {
            Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            mockPlaceholderDb.Setup(x => x.GetCount()).Returns(1);
            Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
            using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
            using (MockFileSystemVirtualizer fileSystemVirtualizer = new MockFileSystemVirtualizer(this.Repo.Context, this.Repo.GitObjects))
            using (MockGitIndexProjection gitIndexProjection = new MockGitIndexProjection(new[] { "test.txt" }))
            using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                this.Repo.Context,
                this.Repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                gitIndexProjection: gitIndexProjection,
                backgroundFileSystemTaskRunner: backgroundTaskRunner,
                fileSystemVirtualizer: fileSystemVirtualizer,
                placeholderDatabase: mockPlaceholderDb.Object,
                sparseCollection: mockSparseDb.Object))
            {
                string denyMessage;
                fileSystemCallbacks.IsReadyForExternalAcquireLockRequests(
                    new NamedPipeMessages.LockData(
                        pid: 0,
                        isElevated: false,
                        checkAvailabilityOnly: false,
                        parsedCommand: "git dummy-command",
                        gitCommandSessionId: "123"),
                    out denyMessage).ShouldBeFalse();
                denyMessage.ShouldEqual("Waiting for GVFS to parse index and update placeholder files");

                string error;
                fileSystemCallbacks.TryStart(out error).ShouldBeTrue();
                gitIndexProjection.ProjectionParseComplete = false;
                fileSystemCallbacks.IsReadyForExternalAcquireLockRequests(
                    new NamedPipeMessages.LockData(
                        pid: 0,
                        isElevated: false,
                        checkAvailabilityOnly: false,
                        parsedCommand: "git dummy-command",
                        gitCommandSessionId: "123"),
                    out denyMessage).ShouldBeFalse();
                denyMessage.ShouldEqual("Waiting for GVFS to parse index and update placeholder files");

                // Put something on the background queue
                fileSystemCallbacks.OnFileCreated("NewFilePath.txt");
                backgroundTaskRunner.Count.ShouldEqual(1);
                fileSystemCallbacks.IsReadyForExternalAcquireLockRequests(
                    new NamedPipeMessages.LockData(
                        pid: 0,
                        isElevated: false,
                        checkAvailabilityOnly: false,
                        parsedCommand: "git dummy-command",
                        gitCommandSessionId: "123"),
                    out denyMessage).ShouldBeFalse();
                denyMessage.ShouldEqual("Waiting for GVFS to release the lock");

                backgroundTaskRunner.BackgroundTasks.Clear();
                gitIndexProjection.ProjectionParseComplete = true;
                fileSystemCallbacks.IsReadyForExternalAcquireLockRequests(
                    new NamedPipeMessages.LockData(
                        pid: 0,
                        isElevated: false,
                        checkAvailabilityOnly: false,
                        parsedCommand: "git dummy-command",
                        gitCommandSessionId: "123"),
                    out denyMessage).ShouldBeTrue();
                denyMessage.ShouldEqual("Waiting for GVFS to release the lock");

                fileSystemCallbacks.Stop();
            }

            mockPlaceholderDb.VerifyAll();
            mockSparseDb.VerifyAll();
        }

        [TestCase]
        public void LogsHeadChangeRefreshesLogsHeadProperties()
        {
            string logsHeadPath = Path.Combine(this.Repo.GitParentPath, GVFSConstants.DotGit.Logs.Head);
            DateTime initialWriteTime = new DateTime(2026, 1, 1, 1, 2, 3, DateTimeKind.Utc);
            DateTime updatedWriteTime = initialWriteTime.AddMinutes(1);
            this.Repo.FileSystem.RootDirectory.FindFile(logsHeadPath).FileProperties =
                new FileProperties(FileAttributes.Normal, initialWriteTime, initialWriteTime, initialWriteTime, length: 0);

            Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            mockPlaceholderDb.Setup(x => x.GetCount()).Returns(1);
            Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);

            using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
            using (MockGitIndexProjection gitIndexProjection = new MockGitIndexProjection(new[] { "test.txt" }))
            using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                this.Repo.Context,
                this.Repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                gitIndexProjection: gitIndexProjection,
                backgroundFileSystemTaskRunner: backgroundTaskRunner,
                fileSystemVirtualizer: null,
                placeholderDatabase: mockPlaceholderDb.Object,
                sparseCollection: mockSparseDb.Object))
            {
                fileSystemCallbacks.GetLogsHeadFileProperties().LastWriteTimeUTC.ShouldEqual(initialWriteTime);

                this.Repo.FileSystem.RootDirectory.FindFile(logsHeadPath).FileProperties =
                    new FileProperties(FileAttributes.Normal, updatedWriteTime, updatedWriteTime, updatedWriteTime, length: 0);
                fileSystemCallbacks.GetLogsHeadFileProperties().LastWriteTimeUTC.ShouldEqual(initialWriteTime);

                fileSystemCallbacks.OnLogsHeadChange();
                fileSystemCallbacks.GetLogsHeadFileProperties().LastWriteTimeUTC.ShouldEqual(updatedWriteTime);
            }

            mockPlaceholderDb.VerifyAll();
            mockSparseDb.VerifyAll();
        }

        [TestCase]
        public void WorktreeLogsHeadWatcherRefreshesWorktreeProperties()
        {
            string testRoot = Path.Combine(Path.GetTempPath(), "GVFSLogsHeadTests_" + Path.GetRandomFileName());
            string primaryRoot = Path.Combine(testRoot, "enlistment");
            string sharedGitDir = Path.Combine(primaryRoot, "src", ".git");
            string worktreePath = Path.Combine(testRoot, "worktree");
            string worktreeGitDir = Path.Combine(sharedGitDir, "worktrees", "worktree");
            string sharedLogsHeadPath = Path.Combine(sharedGitDir, GVFSConstants.DotGit.Logs.HeadRelativePath);
            string worktreeLogsHeadPath = Path.Combine(worktreeGitDir, GVFSConstants.DotGit.Logs.HeadRelativePath);

            Directory.CreateDirectory(Path.GetDirectoryName(worktreeLogsHeadPath));
            File.WriteAllText(worktreeLogsHeadPath, "initial");

            try
            {
                GVFSEnlistment.WorktreeInfo worktreeInfo = new GVFSEnlistment.WorktreeInfo
                {
                    Name = "worktree",
                    WorktreePath = worktreePath,
                    WorktreeGitDir = worktreeGitDir,
                    SharedGitDir = sharedGitDir,
                    PipeSuffix = "_WT_WORKTREE",
                };
                GVFSEnlistment enlistment = GVFSEnlistment.CreateForWorktree(
                    primaryRoot,
                    "fake://gitBinPath",
                    authentication: null,
                    worktreeInfo,
                    repoUrl: "fake://repoUrl");
                enlistment.InitializeCachePathsFromKey("mock:\\cache", "key");

                MockDirectory rootDirectory = new MockDirectory(testRoot, folders: null, files: null);
                MockFile sharedLogsHead = rootDirectory.CreateFile(sharedLogsHeadPath, "shared", createDirectories: true);
                MockFile worktreeLogsHead = rootDirectory.CreateFile(worktreeLogsHeadPath, "worktree", createDirectories: true);
                MockFileSystem fileSystem = new MockFileSystem(rootDirectory);

                DateTime sharedWriteTime = new DateTime(2026, 1, 1, 1, 2, 3, DateTimeKind.Utc);
                DateTime worktreeWriteTime = sharedWriteTime.AddMinutes(1);
                DateTime updatedWriteTime = worktreeWriteTime.AddMinutes(1);
                sharedLogsHead.FileProperties =
                    new FileProperties(FileAttributes.Normal, sharedWriteTime, sharedWriteTime, sharedWriteTime, length: 0);
                worktreeLogsHead.FileProperties =
                    new FileProperties(FileAttributes.Normal, worktreeWriteTime, worktreeWriteTime, worktreeWriteTime, length: 0);

                MockTracer tracer = new MockTracer();
                MockGitRepo repository = new MockGitRepo(tracer, enlistment, fileSystem);
                using (GVFSContext context = new GVFSContext(tracer, fileSystem, repository, enlistment))
                using (MockHttpGitObjects httpObjects = new MockHttpGitObjects(tracer, enlistment))
                using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
                using (MockGitIndexProjection gitIndexProjection = new MockGitIndexProjection(new[] { "test.txt" }))
                {
                    MockGVFSGitObjects gitObjects = new MockGVFSGitObjects(context, httpObjects);
                    Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
                    mockPlaceholderDb.Setup(x => x.GetCount()).Returns(1);
                    Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);

                    using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                        context,
                        gitObjects,
                        RepoMetadata.Instance,
                        new MockBlobSizes(),
                        gitIndexProjection,
                        backgroundTaskRunner,
                        fileSystemVirtualizer: null,
                        placeholderDatabase: mockPlaceholderDb.Object,
                        sparseCollection: mockSparseDb.Object))
                    {
                        fileSystemCallbacks.GetLogsHeadFileProperties().LastWriteTimeUTC.ShouldEqual(worktreeWriteTime);

                        worktreeLogsHead.FileProperties =
                            new FileProperties(FileAttributes.Normal, updatedWriteTime, updatedWriteTime, updatedWriteTime, length: 0);
                        File.AppendAllText(worktreeLogsHeadPath, "updated");

                        SpinWait.SpinUntil(
                            () => fileSystemCallbacks.GetLogsHeadFileProperties().LastWriteTimeUTC == updatedWriteTime,
                            TimeSpan.FromSeconds(5)).ShouldBeTrue();
                    }

                    mockPlaceholderDb.VerifyAll();
                    mockSparseDb.VerifyAll();
                }
            }
            finally
            {
                if (Directory.Exists(testRoot))
                {
                    Directory.Delete(testRoot, recursive: true);
                }
            }
        }

        [TestCase]
        public void WorkingDirectoryChangesReachTheObserver()
        {
            Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            mockPlaceholderDb.Setup(x => x.GetCount()).Returns(1);
            Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
            mockSparseDb.Setup(x => x.GetAll()).Returns(new HashSet<string>());
            using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
            using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                this.Repo.Context,
                this.Repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                gitIndexProjection: null,
                backgroundFileSystemTaskRunner: backgroundTaskRunner,
                fileSystemVirtualizer: null,
                placeholderDatabase: mockPlaceholderDb.Object,
                sparseCollection: mockSparseDb.Object))
            {
                RecordingObserver observer = new RecordingObserver();
                fileSystemCallbacks.SetWorkingDirectoryChangeObserver(observer);

                fileSystemCallbacks.OnFileModified(@"A\modified.txt");
                fileSystemCallbacks.OnFileConvertedToFull(@"A\full.txt");
                fileSystemCallbacks.OnFileCreated(@"A\created.txt");
                fileSystemCallbacks.OnFileDeleted(@"A\deleted.txt");
                fileSystemCallbacks.OnFileRenamed(@"A\old.txt", @"B\new.txt");
                fileSystemCallbacks.OnFolderRenamed(@"A\OldFolder", @"B\NewFolder");
                fileSystemCallbacks.OnFolderDeleted(@"A\DeletedFolder");
                fileSystemCallbacks.OnFileModified(@".git\config");

                observer.Changes.ShouldMatchInOrder(
                    @"A\modified.txt",
                    @"A\full.txt",
                    @"A\created.txt",
                    @"A\deleted.txt",
                    @"A\old.txt",
                    @"B\new.txt",
                    @"A\OldFolder\",
                    @"B\NewFolder\",
                    @"A\DeletedFolder\");

                fileSystemCallbacks.SetWorkingDirectoryChangeObserver(null);
                fileSystemCallbacks.OnFileModified(@"A\after.txt");
                observer.Changes.Count.ShouldEqual(9);
            }
        }

        [TestCase]
        public void StagedFilesReachModifiedPathsAndTheObserver()
        {
            // "git reset --soft" stages files without a file system write, so no callback reports
            // them. The unstage preparation must report them, so that the cone includes them.
            Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            mockPlaceholderDb.Setup(x => x.GetCount()).Returns(1);
            Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
            mockSparseDb.Setup(x => x.GetAll()).Returns(new HashSet<string>());
            using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
            using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                this.Repo.Context,
                this.Repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                gitIndexProjection: null,
                backgroundFileSystemTaskRunner: backgroundTaskRunner,
                fileSystemVirtualizer: null,
                placeholderDatabase: mockPlaceholderDb.Object,
                sparseCollection: mockSparseDb.Object))
            {
                RecordingObserver observer = new RecordingObserver();
                fileSystemCallbacks.SetWorkingDirectoryChangeObserver(observer);

                fileSystemCallbacks.TryAddStagedFileToModifiedPaths("Out/Inc/staged.h", out bool wasModifiedPath).ShouldBeTrue();
                wasModifiedPath.ShouldBeFalse();
                fileSystemCallbacks.TryAddStagedFileToModifiedPaths(string.Empty, out _).ShouldBeFalse();

                fileSystemCallbacks.GetAllModifiedPaths().ShouldContain(path => path == "Out/Inc/staged.h");
                observer.Changes.ShouldMatchInOrder(@"Out\Inc\staged.h");

                // A path that already is a modified path is reported again, so that a staged file
                // that left the cone comes back into it. The caller must not overwrite it.
                fileSystemCallbacks.TryAddStagedFileToModifiedPaths("Out/Inc/staged.h", out wasModifiedPath).ShouldBeTrue();
                wasModifiedPath.ShouldBeTrue();
                observer.Changes.ShouldMatchInOrder(@"Out\Inc\staged.h", @"Out\Inc\staged.h");
            }
        }

        [TestCase]
        public void DehydrateCleanFileConvertsTheFileThenAddsThePlaceholderThenRemovesTheModifiedPath()
        {
            List<string> steps = new List<string>();
            using (CleanFileFixture fixture = new CleanFileFixture(this.Repo, steps, "hello\n"))
            {
                fixture.Virtualizer.OnUpdate = (path, sha, size, flags) =>
                {
                    path.ShouldEqual(@"Out\clean.txt");
                    sha.ShouldEqual(CleanFileFixture.HelloSha);
                    size.ShouldEqual(6);
                    flags.HasFlag(UpdatePlaceholderType.AllowDirtyData).ShouldBeTrue();
                    fixture.IsModifiedPath().ShouldBeTrue("The file must stay a modified path until it is a placeholder");
                    steps.Add("convert");
                    return FSResult.Ok;
                };
                fixture.PlaceholderDb
                    .Setup(x => x.AddFile(@"Out\clean.txt", CleanFileFixture.HelloSha))
                    .Callback(() =>
                    {
                        fixture.IsModifiedPath().ShouldBeTrue("The placeholder must be added before the modified path is removed");
                        steps.Add("placeholder");
                    });

                fixture.Callbacks.TryDehydrateCleanFile("Out/clean.txt", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.Dehydrated);

                steps.ShouldMatchInOrder("convert", "placeholder");
                fixture.IsModifiedPath().ShouldBeFalse();
            }
        }

        [TestCase]
        public void DehydrateCleanFileKeepsTheTimesAndTheReadOnlyAttribute()
        {
            using (CleanFileFixture fixture = new CleanFileFixture(this.Repo, new List<string>(), "hello\n"))
            {
                DateTime written = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                fixture.CleanFile.FileProperties = new FileProperties(FileAttributes.ReadOnly, written.AddDays(-1), written, written, 6);
                fixture.Virtualizer.OnUpdate = (path, sha, size, flags) => FSResult.Ok;
                fixture.PlaceholderDb.Setup(x => x.AddFile(@"Out\clean.txt", CleanFileFixture.HelloSha));

                fixture.Callbacks.TryDehydrateCleanFile("Out/clean.txt", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.Dehydrated);

                fixture.Virtualizer.LastAttributes.ShouldEqual(FileAttributes.ReadOnly);
                fixture.Virtualizer.LastCreationTime.ShouldEqual(written.AddDays(-1));
                fixture.Virtualizer.LastWriteTime.ShouldEqual(written);
            }
        }

        [TestCase]
        public void DehydrateCleanFileDoesNotConvertAFileThatThePathNoLongerNames()
        {
            using (CleanFileFixture fixture = new CleanFileFixture(this.Repo, new List<string>(), "hello\n"))
            {
                // For example, a process renamed another file over the path after the hash.
                this.Repo.FileSystem.OpenFileIsAtPath = false;

                fixture.Callbacks.TryDehydrateCleanFile("Out/clean.txt", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.Replaced);

                fixture.Virtualizer.UpdateCount.ShouldEqual(0);
                fixture.IsModifiedPath().ShouldBeTrue();
                fixture.Callbacks.IsDehydratedPlaceholder(@"Out\clean.txt").ShouldBeFalse();
            }
        }

        [TestCase]
        public void DehydratedFileIsReportedOnceAsADehydratedPlaceholder()
        {
            using (CleanFileFixture fixture = new CleanFileFixture(this.Repo, new List<string>(), "hello\n"))
            {
                fixture.Virtualizer.OnUpdate = (path, sha, size, flags) =>
                {
                    // A write right after the conversion must find the path.
                    fixture.Callbacks.IsDehydratedPlaceholder(@"Out\clean.txt").ShouldBeTrue();
                    return FSResult.Ok;
                };
                fixture.PlaceholderDb.Setup(x => x.AddFile(@"Out\clean.txt", CleanFileFixture.HelloSha));
                fixture.Callbacks.TryDehydrateCleanFile("Out/clean.txt", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.Dehydrated);
                fixture.Callbacks.IsDehydratedPlaceholder(@"Out\clean.txt").ShouldBeFalse("The check above took the path");

                fixture.Virtualizer.OnUpdate = (path, sha, size, flags) => FSResult.Ok;
                fixture.Callbacks.TryRestoreModifiedPath("Out/clean.txt").ShouldBeTrue();
                fixture.Callbacks.TryDehydrateCleanFile("Out/clean.txt", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.Dehydrated);
                fixture.Callbacks.IsDehydratedPlaceholder(@"Out\clean.txt").ShouldBeTrue();
                fixture.Callbacks.IsDehydratedPlaceholder(@"Out\clean.txt").ShouldBeFalse();
            }
        }

        [TestCase("hellO\n")]
        [TestCase("hello\n\n")]
        [TestCase("hell\n")]
        public void DehydrateCleanFileDoesNotConvertAFileWithOtherBytes(string content)
        {
            using (CleanFileFixture fixture = new CleanFileFixture(this.Repo, new List<string>(), content))
            {
                fixture.Callbacks.TryDehydrateCleanFile("Out/clean.txt", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.ContentDiffers);

                fixture.Virtualizer.UpdateCount.ShouldEqual(0);
                fixture.IsModifiedPath().ShouldBeTrue();
            }
        }

        [TestCase]
        public void DehydrateCleanFileKeepsTheModifiedPathWhenTheFileIsNotConverted()
        {
            using (CleanFileFixture fixture = new CleanFileFixture(this.Repo, new List<string>(), "hello\n"))
            {
                // For example, the file became dirty, or a process holds it open.
                fixture.Virtualizer.OnUpdate = (path, sha, size, flags) => FSResult.VirtualizationInvalidOperation;

                fixture.Callbacks.TryDehydrateCleanFile("Out/clean.txt", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.PlaceholderUpdateFailed);

                fixture.IsModifiedPath().ShouldBeTrue();
                fixture.Callbacks.IsDehydratedPlaceholder(@"Out\clean.txt").ShouldBeFalse();
                fixture.PlaceholderDb.Verify(x => x.AddFile(It.IsAny<string>(), It.IsAny<string>()), Times.Never());
            }
        }

        [TestCase]
        public void DehydrateCleanFileDoesNothingForAPathThatIsNotAModifiedPath()
        {
            using (CleanFileFixture fixture = new CleanFileFixture(this.Repo, new List<string>(), "hello\n"))
            {
                fixture.Callbacks.TryDehydrateCleanFile("Out/other.txt", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.NotModifiedPath);

                fixture.Virtualizer.UpdateCount.ShouldEqual(0);
            }
        }

        [TestCase]
        public void RestoreModifiedPathAddsTheFileBack()
        {
            using (CleanFileFixture fixture = new CleanFileFixture(this.Repo, new List<string>(), "hello\n"))
            {
                fixture.Virtualizer.OnUpdate = (path, sha, size, flags) => FSResult.Ok;
                fixture.PlaceholderDb.Setup(x => x.AddFile(@"Out\clean.txt", CleanFileFixture.HelloSha));
                fixture.Callbacks.TryDehydrateCleanFile("Out/clean.txt", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.Dehydrated);
                fixture.PlaceholderDb.Invocations.Clear();

                fixture.Callbacks.TryRestoreModifiedPath("Out/clean.txt").ShouldBeTrue();

                fixture.IsModifiedPath().ShouldBeTrue();

                // A projection build deletes a placeholder of the list that the projection does
                // not have, and the projection does not have a modified path.
                fixture.PlaceholderDb.Verify(x => x.Remove(@"Out\clean.txt"), Times.Once());
            }
        }

        [TestCase]
        public void DehydrateCleanFileDoesNothingForAFileThatGVFSAlwaysKeepsModified()
        {
            using (CleanFileFixture fixture = new CleanFileFixture(this.Repo, new List<string>(), "hello\n"))
            {
                // The modified paths database adds .gitattributes again when it is empty, so a
                // placeholder of it would be a modified path that the projection does not have.
                fixture.Callbacks.TryDehydrateCleanFile(".gitattributes", new HeadBlob(CleanFileFixture.HelloSha, 6))
                    .ShouldEqual(CleanFileDehydrateResult.AlwaysModifiedPath);

                fixture.Virtualizer.UpdateCount.ShouldEqual(0);
            }
        }

        [TestCase]
        public void FileAndFolderCallbacksScheduleBackgroundTasks()
        {
            Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            mockPlaceholderDb.Setup(x => x.GetCount()).Returns(1);
            Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
            mockSparseDb.Setup(x => x.GetAll()).Returns(new HashSet<string>());
            using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
            using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                this.Repo.Context,
                this.Repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                gitIndexProjection: null,
                backgroundFileSystemTaskRunner: backgroundTaskRunner,
                fileSystemVirtualizer: null,
                placeholderDatabase: mockPlaceholderDb.Object,
                sparseCollection: mockSparseDb.Object))
            {
                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (path) => fileSystemCallbacks.OnFileConvertedToFull(path),
                    "OnFileConvertedToFull.txt",
                    FileSystemTask.OperationType.OnFileConvertedToFull);

                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (path) => fileSystemCallbacks.OnFileCreated(path),
                    "OnFileCreated.txt",
                    FileSystemTask.OperationType.OnFileCreated);

                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (path) => fileSystemCallbacks.OnFileDeleted(path),
                    "OnFileDeleted.txt",
                    FileSystemTask.OperationType.OnFileDeleted);

                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (path) => fileSystemCallbacks.OnFileOverwritten(path),
                    "OnFileOverwritten.txt",
                    FileSystemTask.OperationType.OnFileOverwritten);

                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (oldPath, newPath) => fileSystemCallbacks.OnFileRenamed(oldPath, newPath),
                    "OnFileRenamed.txt",
                    "OnFileRenamed2.txt",
                    FileSystemTask.OperationType.OnFileRenamed);

                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (existingPath, newLink) => fileSystemCallbacks.OnFileHardLinkCreated(newLink, existingPath),
                    string.Empty,
                    "OnFileHardLinkCreated.txt",
                    FileSystemTask.OperationType.OnFileHardLinkCreated);

                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (path) => fileSystemCallbacks.OnFileSuperseded(path),
                    "OnFileSuperseded.txt",
                    FileSystemTask.OperationType.OnFileSuperseded);

                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (path) => fileSystemCallbacks.OnFolderCreated(path, out _),
                    "OnFolderCreated.txt",
                    FileSystemTask.OperationType.OnFolderCreated);

                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (path) => fileSystemCallbacks.OnFolderDeleted(path),
                    "OnFolderDeleted.txt",
                    FileSystemTask.OperationType.OnFolderDeleted);

                this.CallbackSchedulesBackgroundTask(
                    backgroundTaskRunner,
                    (oldPath, newPath) => fileSystemCallbacks.OnFolderRenamed(oldPath, newPath),
                    "OnFolderRenamed.txt",
                    "OnFolderRenamed2.txt",
                    FileSystemTask.OperationType.OnFolderRenamed);
            }

            mockPlaceholderDb.VerifyAll();
            mockSparseDb.VerifyAll();
        }

        [TestCase]
        public void TestFileSystemOperationsInvalidateStatusCache()
        {
            Mock<IPlaceholderCollection> mockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            mockPlaceholderDb.Setup(x => x.GetCount()).Returns(1);
            Mock<ISparseCollection> mockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
            using (MockBackgroundFileSystemTaskRunner backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner())
            using (MockFileSystemVirtualizer fileSystemVirtualizer = new MockFileSystemVirtualizer(this.Repo.Context, this.Repo.GitObjects))
            using (MockGitIndexProjection gitIndexProjection = new MockGitIndexProjection(new[] { "test.txt" }))
            using (MockGitStatusCache gitStatusCache = new MockGitStatusCache(this.Repo.Context, TimeSpan.Zero))
            using (FileSystemCallbacks fileSystemCallbacks = new FileSystemCallbacks(
                this.Repo.Context,
                this.Repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                gitIndexProjection: gitIndexProjection,
                backgroundFileSystemTaskRunner: backgroundTaskRunner,
                fileSystemVirtualizer: fileSystemVirtualizer,
                placeholderDatabase: mockPlaceholderDb.Object,
                sparseCollection: mockSparseDb.Object,
                gitStatusCache: gitStatusCache))
            {
                this.ValidateActionInvalidatesStatusCache(backgroundTaskRunner, gitStatusCache, fileSystemCallbacks.OnFileConvertedToFull, "OnFileConvertedToFull.txt", FileSystemTask.OperationType.OnFileConvertedToFull);
                this.ValidateActionInvalidatesStatusCache(backgroundTaskRunner, gitStatusCache, fileSystemCallbacks.OnFileCreated, "OnFileCreated.txt", FileSystemTask.OperationType.OnFileCreated);
                this.ValidateActionInvalidatesStatusCache(backgroundTaskRunner, gitStatusCache, fileSystemCallbacks.OnFileDeleted, "OnFileDeleted.txt", FileSystemTask.OperationType.OnFileDeleted);
                this.ValidateActionInvalidatesStatusCache(backgroundTaskRunner, gitStatusCache, fileSystemCallbacks.OnFileOverwritten, "OnFileDeleted.txt", FileSystemTask.OperationType.OnFileOverwritten);
                this.ValidateActionInvalidatesStatusCache(backgroundTaskRunner, gitStatusCache, fileSystemCallbacks.OnFileSuperseded, "OnFileSuperseded.txt", FileSystemTask.OperationType.OnFileSuperseded);
                this.ValidateActionInvalidatesStatusCache(backgroundTaskRunner, gitStatusCache, x => fileSystemCallbacks.OnFolderCreated(x, out _), "OnFileSuperseded.txt", FileSystemTask.OperationType.OnFolderCreated);
                this.ValidateActionInvalidatesStatusCache(backgroundTaskRunner, gitStatusCache, fileSystemCallbacks.OnFolderDeleted, "OnFileSuperseded.txt", FileSystemTask.OperationType.OnFolderDeleted);
                this.ValidateActionInvalidatesStatusCache(backgroundTaskRunner, gitStatusCache, fileSystemCallbacks.OnFileConvertedToFull, "OnFileConvertedToFull.txt", FileSystemTask.OperationType.OnFileConvertedToFull);
            }

            mockPlaceholderDb.VerifyAll();
            mockSparseDb.VerifyAll();
        }

        private void ValidateActionInvalidatesStatusCache(
            MockBackgroundFileSystemTaskRunner backgroundTaskRunner,
            MockGitStatusCache gitStatusCache,
            Action<string> action,
            string path,
            FileSystemTask.OperationType operationType)
        {
            action(path);

            backgroundTaskRunner.Count.ShouldEqual(1);
            backgroundTaskRunner.BackgroundTasks[0].Operation.ShouldEqual(operationType);
            backgroundTaskRunner.BackgroundTasks[0].VirtualPath.ShouldEqual(path);

            backgroundTaskRunner.ProcessTasks();

            gitStatusCache.InvalidateCallCount.ShouldEqual(1);

            gitStatusCache.ResetCalls();
            backgroundTaskRunner.BackgroundTasks.Clear();
        }

        private void CallbackSchedulesBackgroundTask(
            MockBackgroundFileSystemTaskRunner backgroundTaskRunner,
            Action<string> callback,
            string path,
            FileSystemTask.OperationType operationType)
        {
            callback(path);
            backgroundTaskRunner.Count.ShouldEqual(1);
            backgroundTaskRunner.BackgroundTasks[0].Operation.ShouldEqual(operationType);
            backgroundTaskRunner.BackgroundTasks[0].VirtualPath.ShouldEqual(path);
            backgroundTaskRunner.BackgroundTasks.Clear();
        }

        private void CallbackSchedulesBackgroundTask(
            MockBackgroundFileSystemTaskRunner backgroundTaskRunner,
            Action<string, string> callback,
            string oldPath,
            string newPath,
            FileSystemTask.OperationType operationType)
        {
            callback(oldPath, newPath);
            backgroundTaskRunner.Count.ShouldEqual(1);
            backgroundTaskRunner.BackgroundTasks[0].Operation.ShouldEqual(operationType);
            backgroundTaskRunner.BackgroundTasks[0].OldVirtualPath.ShouldEqual(oldPath);
            backgroundTaskRunner.BackgroundTasks[0].VirtualPath.ShouldEqual(newPath);
            backgroundTaskRunner.BackgroundTasks.Clear();
        }

        private sealed class RecordingObserver : IWorkingDirectoryChangeObserver
        {
            public List<string> Changes { get; } = new List<string>();

            public void OnWorkingDirectoryPathChanged(string relativePath, bool isFolder)
            {
                this.Changes.Add(isFolder ? relativePath + Path.DirectorySeparatorChar : relativePath);
            }

            public void OnSparseCheckoutFileChanged()
            {
            }
        }

        /// <summary>
        /// File system callbacks with one modified file, "Out\clean.txt", and a virtualizer that
        /// records placeholder updates.
        /// </summary>
        private sealed class CleanFileFixture : IDisposable
        {
            // The object id of the blob "hello\n".
            public const string HelloSha = "ce013625030ba8dba906f756967f9e9ca394464a";

            private readonly MockBackgroundFileSystemTaskRunner backgroundTaskRunner;
            private readonly Mock<ISparseCollection> sparseDb;

            public CleanFileFixture(CommonRepoSetup repo, List<string> steps, string content)
            {
                this.PlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
                this.PlaceholderDb.Setup(x => x.GetCount()).Returns(0);
                this.PlaceholderDb.Setup(x => x.Remove(It.IsAny<string>()));
                this.sparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
                this.sparseDb.Setup(x => x.GetAll()).Returns(new HashSet<string>());
                this.backgroundTaskRunner = new MockBackgroundFileSystemTaskRunner();
                this.Virtualizer = new RecordingVirtualizer(repo.Context, repo.GitObjects);

                string folder = Path.Combine(repo.Context.Enlistment.WorkingDirectoryBackingRoot, "Out");
                repo.Context.FileSystem.CreateDirectory(folder);
                repo.Context.FileSystem.WriteAllText(Path.Combine(folder, "clean.txt"), content);
                this.CleanFile = ((MockFileSystem)repo.Context.FileSystem).RootDirectory.FindFile(Path.Combine(folder, "clean.txt"));

                this.Callbacks = new FileSystemCallbacks(
                    repo.Context,
                    repo.GitObjects,
                    RepoMetadata.Instance,
                    new MockBlobSizes(),
                    gitIndexProjection: null,
                    backgroundFileSystemTaskRunner: this.backgroundTaskRunner,
                    fileSystemVirtualizer: this.Virtualizer,
                    placeholderDatabase: this.PlaceholderDb.Object,
                    sparseCollection: this.sparseDb.Object);
                this.Callbacks.TryRestoreModifiedPath("Out/clean.txt").ShouldBeTrue();
            }

            public Mock<IPlaceholderCollection> PlaceholderDb { get; }

            public MockFile CleanFile { get; }

            public RecordingVirtualizer Virtualizer { get; }

            public FileSystemCallbacks Callbacks { get; }

            public bool IsModifiedPath()
            {
                return this.Callbacks.GetAllModifiedPaths().Contains("Out/clean.txt");
            }

            public void Dispose()
            {
                this.Callbacks.Dispose();
                this.Virtualizer.Dispose();
                this.backgroundTaskRunner.Dispose();
            }
        }

        private sealed class RecordingVirtualizer : MockFileSystemVirtualizer
        {
            public RecordingVirtualizer(GVFSContext context, GVFSGitObjects gitObjects)
                : base(context, gitObjects)
            {
            }

            public Func<string, string, long, UpdatePlaceholderType, FSResult> OnUpdate { get; set; }

            public int UpdateCount { get; private set; }

            public FileAttributes LastAttributes { get; private set; }

            public DateTime LastCreationTime { get; private set; }

            public DateTime LastWriteTime { get; private set; }

            public override FileSystemResult UpdatePlaceholderIfNeeded(string relativePath, DateTime creationTime, DateTime lastAccessTime, DateTime lastWriteTime, DateTime changeTime, FileAttributes fileAttributes, long endOfFile, string shaContentId, UpdatePlaceholderType updateFlags, out UpdateFailureReason failureReason)
            {
                this.UpdateCount++;
                this.LastAttributes = fileAttributes;
                this.LastCreationTime = creationTime;
                this.LastWriteTime = lastWriteTime;
                failureReason = UpdateFailureReason.NoFailure;
                FSResult result = this.OnUpdate(relativePath, shaContentId, endOfFile, updateFlags);
                return new FileSystemResult(result, rawResult: result == FSResult.Ok ? 0 : -1);
            }
        }
    }
}
