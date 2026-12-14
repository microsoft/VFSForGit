using GVFS.FunctionalTests.Properties;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    [TestFixture]
    [NonParallelizable]
    public class LiveLogRetentionTests : TestsWithEnlistmentPerFixture
    {
        private string testRoot;

        public LiveLogRetentionTests()
            : base(forcePerRepoObjectCache: true, skipPrefetchDuringClone: true)
        {
        }

        [OneTimeSetUp]
        public override void CreateEnlistment()
        {
            string originalRoot = Settings.Default.EnlistmentRoot;
            this.testRoot = Path.Combine(
                Environment.GetEnvironmentVariable("GVFS_TEST_DATA") ?? Path.GetTempPath(),
                "live-log-retention-" + Guid.NewGuid().ToString("N"));
            try
            {
                Settings.Default.EnlistmentRoot = this.testRoot;
                base.CreateEnlistment();
            }
            finally
            {
                Settings.Default.EnlistmentRoot = originalRoot;
            }
        }

        [OneTimeTearDown]
        public override void DeleteEnlistment()
        {
            base.DeleteEnlistment();
            if (this.Enlistment != null && Directory.Exists(this.testRoot))
            {
                Directory.Delete(this.testRoot, recursive: true);
            }
        }

        [TestCase]
        public void PositiveQuotaStartsAtMountAndUnmountedCommandsLeaveHistoryIntact()
        {
            this.Enlistment.UnmountGVFS();
            this.SetQuota("1");
            string oldLog = Path.Combine(this.Enlistment.GVFSLogsRoot, "gvfs_clone_20000101_000000.log");
            this.CreateOldLog(oldLog);
            this.Enlistment.Health(statusOnly: true);
            File.Exists(oldLog).ShouldEqual(true);
            this.Enlistment.MountGVFS();
            WaitFor(() => !File.Exists(oldLog), "The positive startup quota did not clean eligible history.");
            Directory.GetFiles(this.Enlistment.GVFSLogsRoot).All(path => path.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                .ShouldEqual(true, "Cleanup created a coordination file.");
        }

        [TestCase]
        public void QuotaChangesReevaluateCleanupWithoutChangingTheMountId()
        {
            this.Enlistment.UnmountGVFS();
            this.SetQuota("-1");
            this.Enlistment.MountGVFS();
            string mountId = GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim();
            string mountLog = Directory.GetFiles(this.Enlistment.GVFSLogsRoot, "gvfs_mount_process_*.log")
                .OrderByDescending(File.GetCreationTimeUtc).First();
            string oldLog = Path.Combine(this.Enlistment.GVFSLogsRoot, "gvfs_clone_20000101_000000.log");
            this.CreateOldLog(oldLog);
            int offset = GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog).Length;
            this.SetQuota("2g");
            WaitFor(() => HasAcceptedQuotaChange(mountLog, offset), "The mount did not accept the large quota.");
            File.Exists(oldLog).ShouldEqual(true, "Old history within the quota must stay intact.");
            offset = GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog).Length;
            this.SetQuota("1");
            WaitFor(
                () => !File.Exists(oldLog) && HasAcceptedQuotaChange(mountLog, offset),
                "The smaller live quota did not clean eligible history.");

            offset = GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog).Length;
            this.SetQuota("-1g");
            WaitFor(
                () => HasAcceptedQuotaChange(mountLog, offset),
                "The mount did not disable cleanup for a negative quota.");
            this.CreateOldLog(oldLog);
            File.Exists(oldLog).ShouldEqual(true);
            this.SetQuota("1");
            WaitFor(() => !File.Exists(oldLog), "The positive quota did not restart cleanup.");
            GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim().ShouldEqual(mountId);
            File.Exists(Path.Combine(this.Enlistment.GVFSLogsRoot, ".gvfs-log-retention.lock")).ShouldEqual(false);
        }

        private static bool HasAcceptedQuotaChange(string mountLog, int offset)
        {
            return GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog).Substring(offset).Split('\n')
                .Any(line => line.Contains("GitConfigOptionsReloaded") && line.Contains("\"OptionsType\":\"LogRetentionOptions\""));
        }

        private static void WaitFor(Func<bool> condition, string message)
        {
            SpinWait.SpinUntil(
                () =>
                {
                    if (condition())
                    {
                        return true;
                    }

                    Thread.Sleep(100);
                    return false;
                },
                TimeSpan.FromSeconds(30)).ShouldEqual(true, message);
        }

        private void SetQuota(string value)
        {
            GitProcess.InvokeProcess(
                this.Enlistment.RepoRoot,
                "config --local gvfs.log-max-bytes " + value).ExitCode.ShouldEqual(0);
        }

        private void CreateOldLog(string path)
        {
            File.WriteAllText(path, "old log");
            DateTime oldTime = DateTime.UtcNow.AddDays(-31);
            File.SetCreationTimeUtc(path, oldTime);
            File.SetLastWriteTimeUtc(path, oldTime);
        }
    }
}
