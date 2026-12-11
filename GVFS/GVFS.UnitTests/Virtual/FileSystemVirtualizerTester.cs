using GVFS.Common;
using GVFS.Common.Database;
using GVFS.Common.Git;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.FileSystem;
using GVFS.UnitTests.Mock.Virtualization.Background;
using GVFS.UnitTests.Mock.Virtualization.BlobSize;
using GVFS.UnitTests.Mock.Virtualization.Projection;
using GVFS.Virtualization.Background;
using GVFS.Virtualization.FileSystem;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Options;

namespace GVFS.UnitTests.Virtual
{
    public abstract class FileSystemVirtualizerTester : IDisposable
    {
        public const int NumberOfWorkThreads = 1;

        public FileSystemVirtualizerTester(CommonRepoSetup repo)
            : this(repo, new[] { "test.txt" })
        {
        }

        public FileSystemVirtualizerTester(CommonRepoSetup repo, string[] projectedFiles, IOptionsMonitor<BlockedProcessConfig> blockedProcessOptions = null)
        {
            this.Repo = repo;
            if (blockedProcessOptions == null)
            {
                this.BlockedProcessOptionsProvider = new GitConfigOptionsProvider(
                    repo.Context.Tracer,
                    new GitConfigOptionsRegistration[] { BlockedProcessConfig.CreateOptionsRegistration(repo.Context.Tracer) },
                    this.ReadConfigSnapshot,
                    Timeout.InfiniteTimeSpan,
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(2),
                    loadInitial: true);
                blockedProcessOptions = this.BlockedProcessOptionsProvider.GetBlockedProcessOptions();
            }

            this.MockPlaceholderDb = new Mock<IPlaceholderCollection>(MockBehavior.Strict);
            this.MockPlaceholderDb.Setup(x => x.GetCount()).Returns(1);
            this.MockSparseDb = new Mock<ISparseCollection>(MockBehavior.Strict);
            this.BackgroundTaskRunner = new MockBackgroundFileSystemTaskRunner();
            this.Virtualizer = this.CreateVirtualizer(repo);
            this.GitIndexProjection = new MockGitIndexProjection(projectedFiles, repo.Context, this.Virtualizer, this.BackgroundTaskRunner);
            this.FileSystemCallbacks = new MockFileSystemCallbacks(
                repo.Context,
                repo.GitObjects,
                RepoMetadata.Instance,
                new MockBlobSizes(),
                this.GitIndexProjection,
                this.BackgroundTaskRunner,
                this.Virtualizer,
                this.MockPlaceholderDb.Object,
                this.MockSparseDb.Object,
                blockedProcessOptions);

            this.FileSystemCallbacks.TryStart(out string error).ShouldEqual(true);
        }

        public CommonRepoSetup Repo { get; }
        public Mock<IPlaceholderCollection> MockPlaceholderDb { get; }
        public Mock<ISparseCollection> MockSparseDb { get; }

        public MockBackgroundFileSystemTaskRunner BackgroundTaskRunner { get; }
        public MockGitIndexProjection GitIndexProjection { get; }
        public FileSystemVirtualizer Virtualizer { get; }
        public MockFileSystemCallbacks FileSystemCallbacks { get; }
        public GitConfigOptionsProvider BlockedProcessOptionsProvider { get; }

        public virtual void Dispose()
        {
            this.FileSystemCallbacks?.Stop();
            this.MockPlaceholderDb.VerifyAll();
            this.MockSparseDb.VerifyAll();
            this.FileSystemCallbacks?.Dispose();
            this.Virtualizer?.Dispose();
            this.GitIndexProjection?.Dispose();
            this.BackgroundTaskRunner?.Dispose();
            this.BlockedProcessOptionsProvider?.Dispose();
        }

        public void BackgroundTaskShouldBeScheduled(string expectedPath, FileSystemTask.OperationType expectedOperationType)
        {
            this.BackgroundTaskRunner.Count.ShouldEqual(1);
            this.BackgroundTaskRunner.BackgroundTasks[0].Operation.ShouldEqual(expectedOperationType);
            this.BackgroundTaskRunner.BackgroundTasks[0].VirtualPath.ShouldEqual(expectedPath);
        }

        protected abstract FileSystemVirtualizer CreateVirtualizer(CommonRepoSetup repo);

        private bool ReadConfigSnapshot(string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string error)
        {
            if (this.Repo.Repository.ConfigReadException != null)
            {
                throw this.Repo.Repository.ConfigReadException;
            }

            error = this.Repo.Repository.ConfigAvailable ? null : "The mock configuration is unavailable.";
            snapshot = null;
            if (error != null)
            {
                return false;
            }

            Dictionary<string, List<string>> entries = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in names)
            {
                if (this.Repo.Repository.MultiValueConfig.TryGetValue(name, out string[] values))
                {
                    if (values.Length > 0)
                    {
                        entries.Add(name, new List<string>(values));
                    }
                }
                else if (this.Repo.Repository.ConfigValues.TryGetValue(name, out string value))
                {
                    entries.Add(name, new List<string> { value });
                }
            }

            snapshot = GitConfigSnapshot.FromEntries(entries);
            return true;
        }
    }
}
