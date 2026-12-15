using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System.IO;
using System.Linq;
using System.Text;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    /// <summary>
    /// Functional tests for <c>git sparse-checkout</c> and for changes to the cone file that the
    /// mount did not make, while <c>gvfs.auto-sparse-index</c> is true and the index is sparse.
    /// </summary>
    [TestFixture]
    public class AutoSparseIndexSparseCheckoutTests : AutoSparseIndexTestsBase
    {
        private const string StoppedMessage = "VFS for Git stopped 'git sparse-checkout ";
        private const string ConeFileChangedEvent = "ConeFileChangedOutsideGVFS";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        [TestCase("sparse-checkout set GVFS", "set")]
        [TestCase("sparse-checkout add GVFS", "add")]
        [TestCase("sparse-checkout init --cone", "init")]
        [TestCase("sparse-checkout reapply", "reapply")]
        [TestCase("sparse-checkout disable", "disable")]
        public void SubcommandsThatChangeTheConeStopAndChangeNothing(string command, string subcommand)
        {
            this.ApplyTheMountsCone();
            string coneBefore = this.ReadConeFile();
            string configBefore = this.SparseConfig();
            int indexEntriesBefore = this.IndexHeaderEntryCount();

            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command);

            result.ExitCode.ShouldNotEqual(0, $"git {command} was not stopped");
            (result.Output + result.Errors).ShouldContain(StoppedMessage + subcommand + "'");
            this.ReadConeFile().ShouldEqual(coneBefore, "The stopped command changed the cone file");
            this.SparseConfig().ShouldEqual(configBefore, "The stopped command changed the sparse-checkout config");
            this.IndexHeaderEntryCount().ShouldEqual(indexEntriesBefore, "The stopped command changed the index");
        }

        [TestCase]
        public void ListShowsTheCone()
        {
            this.ApplyTheMountsCone();

            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "sparse-checkout list");

            result.ExitCode.ShouldEqual(0, result.Errors);
            (result.Output + result.Errors).ShouldNotContain(ignoreCase: false, StoppedMessage);
        }

        [TestCase]
        public void HandEditInConeFormIsReplacedWithTheMountsCone()
        {
            this.ApplyTheMountsCone();
            string mountCone = this.ReadConeFile();
            int sparseEntries = this.IndexHeaderEntryCount();
            string directory = this.GroupByTwoLevelDirectory().First().Key.Split('/')[0];
            int eventsBefore = this.MountLogEventCount();

            File.WriteAllText(this.SparseCheckoutPath, mountCone + "/" + directory + "/\n", Utf8NoBom);
            ProcessResult status = this.GitWithTrace("status --porcelain", out string trace2File, takeOptionalLocks: true);

            status.ExitCode.ShouldEqual(0, status.Errors);
            this.ReadConeFile().ShouldEqual(mountCone, "The mount did not write its cone again");
            CountFullIndexExpansions(trace2File).ShouldEqual(0, "git status expanded the index");
            this.IndexHeaderEntryCount().ShouldEqual(sparseEntries, "The index on disk is not sparse");
            this.MountLogEventCount().ShouldBeAtLeast(eventsBefore + 1, "The mount did not report the change");
        }

        [TestCase]
        public void HandEditNotInConeModeIsReplacedBeforeGitReadsTheIndex()
        {
            this.ApplyTheMountsCone();
            string mountCone = this.ReadConeFile();
            int sparseEntries = this.IndexHeaderEntryCount();
            int eventsBefore = this.MountLogEventCount();

            // Git does not use a sparse index with a file that is not in cone mode.
            File.WriteAllText(this.SparseCheckoutPath, "*\n", Utf8NoBom);
            ProcessResult status = this.GitWithTrace("status --porcelain", out string trace2File, takeOptionalLocks: true);

            status.ExitCode.ShouldEqual(0, status.Errors);
            this.ReadConeFile().ShouldEqual(mountCone, "The mount did not write its cone again");
            CountFullIndexExpansions(trace2File).ShouldEqual(0, "git status expanded the index");
            this.IndexHeaderEntryCount().ShouldEqual(sparseEntries, "The index on disk is not sparse");
            this.MountLogEventCount().ShouldBeAtLeast(eventsBefore + 1, "The mount did not report the change");
        }

        /// <summary>
        /// Run a Git command that holds the GVFS lock, so that the mount applies any pending cone
        /// change and the cone file is the mount's own.
        /// </summary>
        private void ApplyTheMountsCone()
        {
            ProcessResult status = this.GitWithTrace("status --porcelain", out _, takeOptionalLocks: true);
            status.ExitCode.ShouldEqual(0, status.Errors);
        }

        private int IndexHeaderEntryCount()
        {
            return GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);
        }

        private string SparseConfig()
        {
            return GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "config --local --get-regexp ^(core\\.sparsecheckout|index\\.sparse|gvfs\\.auto-sparse-index)").Output;
        }

        private int MountLogEventCount()
        {
            // Count the warning events, not the metadata of other events that name the change.
            return Directory.GetFiles(this.Enlistment.GVFSLogsRoot, "gvfs_mount_process_*.log")
                .Select(GVFSHelpers.ReadAllTextFromWriteLockedFile)
                .Sum(log => log.Split('\n').Count(line => line.Contains("] " + ConeFileChangedEvent + " {")));
        }
    }
}
