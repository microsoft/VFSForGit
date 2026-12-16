using GVFS.Common.Sparse;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;

namespace GVFS.UnitTests.Common.Sparse
{
    [TestFixture]
    public class SparseIndexGitSupportGuardTests
    {
        private const string ConeFile = "/*\n!/*/\n/A/\n";
        private const string SparseCheckoutPath = @"C:\repo\src\.git\info\sparse-checkout";

        [TestCase]
        public void NoSettingAndNoFileIsNotATrigger()
        {
            SparseIndexGitSupportGuard.GetTriggers(autoSparseIndex: false, coneFileStart: null)
                .ShouldEqual(SparseIndexGitSupportGuard.Triggers.None);
        }

        [TestCase]
        public void AutoSparseIndexIsATrigger()
        {
            SparseIndexGitSupportGuard.GetTriggers(autoSparseIndex: true, coneFileStart: null)
                .ShouldEqual(SparseIndexGitSupportGuard.Triggers.AutoSparseIndex);
        }

        [TestCase]
        public void AStateFileThatRecordsOnIsATrigger()
        {
            // The flag can be removed by hand, but the mount still uses the sparse index.
            SparseIndexGitSupportGuard.Triggers triggers = SparseIndexGitSupportGuard.GetTriggers(autoSparseIndex: false, coneFileStart: null, SparseIndexMode.On);

            triggers.ShouldEqual(SparseIndexGitSupportGuard.Triggers.StateFile);
            SparseIndexGitSupportGuard.GetRefusalMessage(triggers, "git", "1", SparseCheckoutPath)
                .ShouldContain("the sparse-index state file records that the sparse index is on", "run 'gvfs sparse-index --disable'");
            SparseIndexGitSupportGuard.GetTriggers(autoSparseIndex: false, coneFileStart: null, SparseIndexMode.Unreadable)
                .ShouldEqual(SparseIndexGitSupportGuard.Triggers.None, "The mismatch check reports a state file that cannot be read");
        }

        [TestCase(ConeFile)]
        [TestCase("/*\r\n!/*/\r\n")]
        [TestCase("/*\n!/*/")]
        public void ConeFileIsATrigger(string content)
        {
            SparseIndexGitSupportGuard.GetTriggers(autoSparseIndex: false, coneFileStart: content)
                .ShouldEqual(SparseIndexGitSupportGuard.Triggers.ConeFile);
        }

        [TestCase("/.gitattributes\r\n")]
        [TestCase("")]
        [TestCase("/*\n")]
        [TestCase("!/*/\n/*\n")]
        public void LegacyOrEmptySparseCheckoutFileIsNotATrigger(string content)
        {
            // Versions of VFS for Git before 2018 wrote "/.gitattributes" to this file.
            SparseIndexGitSupportGuard.GetTriggers(autoSparseIndex: false, coneFileStart: content)
                .ShouldEqual(SparseIndexGitSupportGuard.Triggers.None);
        }

        [TestCase]
        public void AllTriggersAreReported()
        {
            SparseIndexGitSupportGuard.Triggers triggers = SparseIndexGitSupportGuard.GetTriggers(autoSparseIndex: true, coneFileStart: ConeFile);

            triggers.ShouldEqual(
                SparseIndexGitSupportGuard.Triggers.AutoSparseIndex |
                SparseIndexGitSupportGuard.Triggers.ConeFile);
            string message = SparseIndexGitSupportGuard.GetRefusalMessage(triggers, @"C:\Program Files\Git\cmd\git.exe", "2.56.1.vfs.0.1", SparseCheckoutPath);
            message.ShouldContain(
                "gvfs.auto-sparse-index is true",
                $"'{SparseCheckoutPath}' is a cone-mode sparse-checkout file");
        }

        [TestCase]
        public void RefusalMessageNamesTheGitAndTheRecoverySteps()
        {
            string message = SparseIndexGitSupportGuard.GetRefusalMessage(
                SparseIndexGitSupportGuard.Triggers.ConeFile,
                @"C:\Program Files\Git\cmd\git.exe",
                "2.56.1.vfs.0.1",
                SparseCheckoutPath);

            message.ShouldContain(
                @"'C:\Program Files\Git\cmd\git.exe', version 2.56.1.vfs.0.1",
                "'feature: vfs-sparse-index'",
                "run 'gvfs sparse-index --disable', then run 'gvfs mount'",
                "works while the enlistment is not mounted");
            message.ShouldNotContain(ignoreCase: false, "gvfs.auto-sparse-index is true", "git -c core.hookspath= config", "del \"");
        }

        [TestCase]
        public void RefusalMessageNeedsATrigger()
        {
            Assert.Throws<ArgumentException>(() => SparseIndexGitSupportGuard.GetRefusalMessage(SparseIndexGitSupportGuard.Triggers.None, "git", "1", SparseCheckoutPath));
        }
    }
}
