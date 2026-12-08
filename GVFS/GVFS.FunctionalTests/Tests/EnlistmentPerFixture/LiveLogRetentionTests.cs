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
        public void GateChangesStartAndStopCleanupWithoutChangingTheMountId()
        {
            this.Enlistment.UnmountGVFS();
            this.SetGate(false);
            this.Enlistment.MountGVFS();
            string mountId = GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim();
            string mountLog = Directory.GetFiles(this.Enlistment.GVFSLogsRoot, "gvfs_mount_process_*.log")
                .OrderByDescending(File.GetCreationTimeUtc).First();
            string oldLog = Path.Combine(this.Enlistment.GVFSLogsRoot, "gvfs_clone_20000101_000000.log");
            this.CreateExpiredLog(oldLog);
            int offset = GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog).Length;
            this.SetGate(true);
            WaitFor(
                () => !File.Exists(oldLog) && HasAcceptedGateChange(mountLog, offset),
                "The live gate did not start retention.");

            offset = GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog).Length;
            this.SetGate(false);
            WaitFor(
                () => HasAcceptedGateChange(mountLog, offset),
                "The mount did not accept the disabled retention gate.");
            this.CreateExpiredLog(oldLog);
            File.Exists(oldLog).ShouldEqual(true);
            this.SetGate(true);
            WaitFor(() => !File.Exists(oldLog), "The live gate did not restart retention.");
            GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim().ShouldEqual(mountId);
        }

        private static bool HasAcceptedGateChange(string mountLog, int offset)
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

        private void SetGate(bool enabled)
        {
            GitProcess.InvokeProcess(
                this.Enlistment.RepoRoot,
                "config --local gvfs.enable-log-retention " + (enabled ? "true" : "false")).ExitCode.ShouldEqual(0);
        }

        private void CreateExpiredLog(string path)
        {
            File.WriteAllText(path, "old log");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-31));
        }
    }
}
