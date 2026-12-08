using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.FunctionalTests.Properties;
using GVFS.Platform.Windows;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using IsolatedTestProcess = GVFS.FunctionalTests.Tools.IsolatedTestProcess;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    [TestFixture]
    public class LogRetentionTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void LiveByteQuotasMatchGitIntegersThroughBothBackends(bool useGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using RetryConfigTestRepository repo = new RetryConfigTestRepository("[gvfs]\nlog-max-bytes = 1g\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", useGit ? "1" : null);
                using MockTracer tracer = new MockTracer();
                using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                    tracer, new ConfigEnlistment(repo.WorkingDirectory), Timeout.InfiniteTimeSpan);
                provider.GetLogRetentionOptions().CurrentValue.MaximumBytes.ShouldEqual(1073741824L);
                string[] values =
                {
                    "0", "16", "1k", "2M", "1G", "+0x10", "010", "2147483648", "9223372036854775807",
                    "0x7fffffffffffffff", "8589934591g", "-0", "-1", "9223372036854775808", "8589934592g",
                    "1gb", "true", "", " 2", "2 ", "0x", "09",
                };
                long previous = 1073741824;
                string config = Path.Combine(repo.WorkingDirectory, ".git", "config");
                foreach (string value in values)
                {
                    File.WriteAllText(config, "[gvfs]\nlog-max-bytes = \"" + value + "\"\n");
                    Tools.ProcessResult expected = Tools.GitProcess.InvokeProcess(
                        repo.WorkingDirectory, "config --type=int --get gvfs.log-max-bytes");
                    provider.Refresh();
                    if (expected.ExitCode == 0 && long.TryParse(expected.Output.Trim(), out long bytes) && bytes >= 0)
                    {
                        previous = bytes;
                    }

                    provider.GetLogRetentionOptions().CurrentValue.MaximumBytes.ShouldEqual(previous, "Input: " + value);
                }

                File.WriteAllText(config, "[gvfs]\nlog-max-bytes\n");
                provider.Refresh();
                provider.GetLogRetentionOptions().CurrentValue.MaximumBytes.ShouldEqual(previous);
                File.WriteAllText(config, string.Empty);
                provider.Refresh();
                provider.GetLogRetentionOptions().CurrentValue.MaximumBytes.ShouldEqual(0L);
            });
        }

        [TestCase("2k", "1g", 2048L)]
        [TestCase("0", "1g", 0L)]
        [TestCase("invalid", "1g", 0L)]
        [TestCase(null, "1g", 1073741824L)]
        [TestCase("2k", null, 2048L)]
        public void RepositoryConfigurationOverridesThePreRepositoryValue(string local, string global, long expected)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
                string globalPath = Path.Combine(environment.RootDirectory, "global.config");
                File.WriteAllText(globalPath, global == null ? string.Empty : "[gvfs]\nlog-max-bytes = " + global + "\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", globalPath);

                string repository = Path.Combine(environment.RootDirectory, "repo");
                string dotGit = Path.Combine(repository, ".git");
                Directory.CreateDirectory(Path.Combine(dotGit, "objects"));
                Directory.CreateDirectory(Path.Combine(dotGit, "refs", "heads"));
                File.WriteAllText(Path.Combine(dotGit, "HEAD"), "ref: refs/heads/main\n");
                File.WriteAllText(
                    Path.Combine(dotGit, "config"),
                    "[core]\nrepositoryformatversion = 0\nbare = false\n" +
                    (local == null ? string.Empty : "[gvfs]\nlog-max-bytes = " + local + "\n"));

                using MockTracer tracer = new MockTracer();
                LogRetentionConfiguration.ReadMaximumBytes(
                    tracer, new GitProcess(Settings.Default.PathToGit, repository)).ShouldEqual(expected);
                tracer.RelatedWarningEvents.Count.ShouldEqual(local == "invalid" ? 1 : 0);
                LogRetentionConfiguration.ReadMaximumBytes(
                    tracer, new GitProcess(Settings.Default.PathToGit, workingDirectoryRoot: null)).ShouldEqual(global == null ? 0L : 1073741824L);
            });
        }

        [TestCase]
        public void MissingRepositoryMetadataDoesNotApplyTheGlobalQuota()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
                string global = Path.Combine(environment.RootDirectory, "global.config");
                File.WriteAllText(global, "[gvfs]\nlog-max-bytes = 1g\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", global);
                using MockTracer tracer = new MockTracer();
                LogRetentionConfiguration.ReadMaximumBytes(
                    tracer, new GitProcess(Settings.Default.PathToGit, Path.Combine(environment.RootDirectory, "missing"))).ShouldEqual(0L);
                tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            });
        }

        [TestCase("open")]
        [TestCase("append")]
        [TestCase("replace")]
        public void DeletionRechecksIdentityContentsAndWriterState(string change)
        {
            using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
            string logs = Path.Combine(environment.RootDirectory, "logs");
            Directory.CreateDirectory(logs);
            string path = Path.Combine(logs, "gvfs_clone_20000101_000000.log");
            File.WriteAllText(path, "old");
            using WindowsLogRetentionDirectory directory = new WindowsLogRetentionDirectory(logs);
            LogRetentionFile snapshot = directory.ReadFiles(out int inaccessible).Single();
            inaccessible.ShouldEqual(0);

            if (change == "open")
            {
                using FileStream writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                directory.TryDelete(snapshot, out int error).ShouldEqual(false);
                error.ShouldEqual(32);
                writer.WriteByte(42);
                writer.Flush();
            }
            else
            {
                if (change == "append")
                {
                    File.AppendAllText(path, "changed");
                }
                else
                {
                    File.Move(path, Path.Combine(environment.RootDirectory, "original.log"));
                    File.WriteAllText(path, "new");
                    File.SetLastWriteTimeUtc(path, snapshot.LastWriteTimeUtc);
                }

                directory.TryDelete(snapshot, out int error).ShouldEqual(false);
                error.ShouldEqual(1237);
            }

            File.Exists(path).ShouldEqual(true);
            LogRetentionFile closed = directory.ReadFiles(out inaccessible).Single();
            directory.TryDelete(closed, out int finalError).ShouldEqual(true, "Delete failed: " + finalError);
            File.Exists(path).ShouldEqual(false);
        }

        [TestCase]
        public void AnActivePreparedPartCannotReplaceTheLastUsableProtectedLog()
        {
            using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
            string logs = Path.Combine(environment.RootDirectory, "logs");
            Directory.CreateDirectory(logs);
            string previous = Path.Combine(logs, "gvfs_clone_20000101_000000.log");
            File.WriteAllText(previous, "startup");
            File.SetLastWriteTimeUtc(previous, DateTime.UtcNow.AddDays(-31));
            string part = Path.Combine(logs, "gvfs_clone_20261021_120000_part000001.log");
            using WindowsLogRetentionDirectory directory = new WindowsLogRetentionDirectory(logs);
            using (FileStream stream = new FileStream(part, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
            using (StreamWriter writer = new StreamWriter(stream))
            {
                writer.WriteLine("[test] LogSegmentContext {}");
                writer.Flush();
                EventMetadata summary = new LogRetentionPolicy(1).Clean(directory);
                File.Exists(previous).ShouldEqual(true);
                File.Exists(part).ShouldEqual(true);
                Convert.ToInt32(summary["IncompleteSegmentCount"]).ShouldEqual(1);
                writer.WriteLine("complete record");
                writer.Flush();
            }

            new LogRetentionPolicy(1).Clean(directory);
            File.Exists(previous).ShouldEqual(false);
            File.Exists(part).ShouldEqual(true);
        }

        [TestCase]
        public void CleanupPassesSerializeWithoutTruncatingTheCoordinationFile()
        {
            using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
            string logs = Path.Combine(environment.RootDirectory, "logs");
            Directory.CreateDirectory(logs);
            string lockPath = Path.Combine(logs, LogRetentionDirectory.CleanupLockFileName);
            File.WriteAllText(lockPath, "preserve existing contents");
            string first = Path.Combine(logs, "gvfs_clone_20000101_000000.log");
            string second = Path.Combine(logs, "gvfs_clone_20000102_000000.log");
            File.WriteAllText(first, "old");
            File.WriteAllText(second, "new");
            using WindowsLogRetentionDirectory owner = new WindowsLogRetentionDirectory(logs);
            using WindowsLogRetentionDirectory contender = new WindowsLogRetentionDirectory(logs);
            new LogRetentionPolicy(3).Clean(owner);
            string copy = Path.Combine(environment.RootDirectory, "copied-lock");
            File.Copy(lockPath, copy);
            File.ReadAllText(copy).ShouldEqual("preserve existing contents");
            EventMetadata skipped = new LogRetentionPolicy(3).Clean(contender);
            ((bool)skipped["SkippedConcurrentCleanup"]).ShouldEqual(true);
            File.Exists(second).ShouldEqual(true);
            owner.Dispose();
            Assert.Throws<ObjectDisposedException>(() => owner.TryAcquireCleanupLock());
            EventMetadata resumed = new LogRetentionPolicy(3).Clean(contender);
            resumed.ContainsKey("SkippedConcurrentCleanup").ShouldEqual(false);
            Convert.ToInt32(resumed["RetainedFileCount"]).ShouldEqual(1);
        }

        [TestCase]
        public void CleanupCoordinationDoesNotFollowReparsePoints()
        {
            using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
            string logs = Path.Combine(environment.RootDirectory, "logs");
            Directory.CreateDirectory(logs);
            string target = Path.Combine(environment.RootDirectory, "outside.txt");
            File.WriteAllText(target, "outside");
            string link = Path.Combine(logs, LogRetentionDirectory.CleanupLockFileName);
            File.CreateSymbolicLink(link, target);
            try
            {
                using WindowsLogRetentionDirectory directory = new WindowsLogRetentionDirectory(logs);
                Assert.Throws<IOException>(() => new LogRetentionPolicy(1).Clean(directory));
                File.ReadAllText(target).ShouldEqual("outside");
            }
            finally
            {
                File.Delete(link);
            }
        }

        [TestCase]
        public void CleanupPreservesLockedReadonlyUnrelatedAndReparseFiles()
        {
            using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
            string logs = Path.Combine(environment.RootDirectory, "logs");
            Directory.CreateDirectory(logs);
            string active = Path.Combine(logs, "gvfs_clone_20000101_000000.log");
            string readOnly = Path.Combine(logs, "gvfs_clone_20000102_000000.log");
            string eligible = Path.Combine(logs, "gvfs_clone_20000103_000000.log");
            string newest = Path.Combine(logs, "gvfs_clone_20000104_000000.log");
            string unrelated = Path.Combine(logs, "notes.log");
            string link = Path.Combine(logs, "gvfs_clone_20000105_000000.log");
            foreach (string path in new[] { active, readOnly, eligible, newest, unrelated })
            {
                File.WriteAllText(path, "\u00e9", new UTF8Encoding(false));
            }

            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            File.CreateSymbolicLink(link, unrelated);
            try
            {
                using FileStream writer = new FileStream(active, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                using WindowsLogRetentionDirectory directory = new WindowsLogRetentionDirectory(logs);
                EventMetadata summary = new LogRetentionPolicy(1).Clean(directory);
                File.Exists(active).ShouldEqual(true);
                File.Exists(readOnly).ShouldEqual(true);
                File.Exists(newest).ShouldEqual(true);
                File.Exists(eligible).ShouldEqual(false);
                File.Exists(link).ShouldEqual(true);
                File.ReadAllText(unrelated).ShouldEqual("\u00e9");
                Convert.ToInt64(summary["DeletedBytes"]).ShouldEqual(2L);
                Convert.ToInt64(summary["ExcessBytes"]).ShouldBeAtLeast(5L);
                writer.WriteByte(42);
                writer.Flush();
            }
            finally
            {
                File.Delete(link);
                File.SetAttributes(readOnly, FileAttributes.Normal);
            }
        }

        [TestCase]
        public void InaccessibleMetadataRemainsIntactAndMarksQuotaTotalsIncomplete()
        {
            using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
            string path = Path.Combine(environment.RootDirectory, "gvfs_clone_20000101_000000.log");
            File.WriteAllText(path, "old");
            File.WriteAllText(Path.Combine(environment.RootDirectory, "gvfs_clone_20000102_000000.log"), "new");
            FileInfo file = new FileInfo(path);
            byte[] original = file.GetAccessControl().GetSecurityDescriptorBinaryForm();
            FileSecurity restricted = file.GetAccessControl();
            restricted.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User, FileSystemRights.ReadData | FileSystemRights.ReadAttributes, AccessControlType.Deny));
            file.SetAccessControl(restricted);
            try
            {
                using WindowsLogRetentionDirectory directory = new WindowsLogRetentionDirectory(environment.RootDirectory);
                EventMetadata summary = new LogRetentionPolicy(1).Clean(directory);
                Convert.ToInt32(summary["InaccessibleFileCount"]).ShouldEqual(1);
                Convert.ToInt32(summary["RetainedFileCount"]).ShouldEqual(2);
                ((bool)summary["RetainedSizeSummaryComplete"]).ShouldEqual(false);
            }
            finally
            {
                FileSecurity restored = new FileSecurity();
                restored.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
                file.SetAccessControl(restored);
            }

            File.ReadAllText(path).ShouldEqual("old");
        }

        [TestCase]
        public void DirectoryReparsePointsRejectTheCleanupBoundary()
        {
            using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
            string outside = Path.Combine(environment.RootDirectory, "outside");
            Directory.CreateDirectory(outside);
            string file = Path.Combine(outside, "gvfs_clone_20000101_000000.log");
            File.WriteAllText(file, "outside");
            string link = Path.Combine(environment.RootDirectory, "logs");
            Directory.CreateSymbolicLink(link, outside);
            try
            {
                Assert.Throws<IOException>(() =>
                {
                    using WindowsLogRetentionDirectory directory = new WindowsLogRetentionDirectory(link);
                    new LogRetentionPolicy(1).Clean(directory);
                });
                File.ReadAllText(file).ShouldEqual("outside");
            }
            finally
            {
                Directory.Delete(link);
            }
        }

        [TestCase]
        public void ZeroQuotaHasNoMaintenanceSideEffects()
        {
            using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
            using JsonTracer tracer = new JsonTracer(11416, "test", "NoLogQuota", disableTelemetry: true);
            string logs = Path.Combine(environment.RootDirectory, "logs");
            tracer.StartLogRetention(logs, maximumBytes: 0);
            Directory.Exists(logs).ShouldEqual(false);
        }

        private sealed class ConfigEnlistment : Enlistment
        {
            public ConfigEnlistment(string root)
                : base(root, root, root, "https://example.com/repo", Settings.Default.PathToGit, false, authentication: null)
            {
                this.GitObjectsRoot = Path.Combine(root, ".git", "objects");
                this.LocalObjectsRoot = this.GitObjectsRoot;
                this.GitPackRoot = Path.Combine(this.GitObjectsRoot, "pack");
            }

            public override string GitObjectsRoot { get; protected set; }
            public override string LocalObjectsRoot { get; protected set; }
            public override string GitPackRoot { get; protected set; }
        }
    }
}
