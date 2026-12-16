using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System.IO;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    /// <summary>
    /// Functional tests for the pre-command hook check of <c>git sparse-checkout</c>. They do not
    /// need a Git with the sparse-index feature. The enlistment has no sparse-index state file, so
    /// the tests set <c>gvfs.auto-sparse-index</c> by hand: the settings then do not agree, and
    /// the hook stops the subcommands that change the cone. The tests run in order, because the
    /// last one lets Git change the sparse-checkout state of the enlistment.
    /// </summary>
    [TestFixture]
    public class SparseCheckoutGuardTests : TestsWithEnlistmentPerFixture
    {
        private const string AutoSparseIndexConfig = "gvfs.auto-sparse-index";
        private const string StoppedMessage = "VFS for Git stopped 'git sparse-checkout ";

        private string SparseCheckoutPath => Path.Combine(this.Enlistment.RepoRoot, ".git", "info", "sparse-checkout");

        [TestCase("sparse-checkout set GVFS", "set")]
        [TestCase("sparse-checkout add GVFS", "add")]
        [TestCase("sparse-checkout init --cone", "init")]
        [TestCase("sparse-checkout reapply", "reapply")]
        [TestCase("sparse-checkout disable", "disable")]
        [TestCase("-C GVFS sparse-checkout set GVFS", "set")]
        [TestCase("-c alias.sc=sparse-checkout sc set GVFS", "set")]
        [Order(1)]
        public void SubcommandsThatChangeTheConeStopWhenTheFeatureIsOn(string command, string subcommand)
        {
            string sparseCheckoutBefore = this.ReadSparseCheckoutFile();
            string sparseConfigBefore = this.SparseConfig();
            int indexEntriesBefore = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);

            this.SetFeatureFlag(true);
            try
            {
                ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command);

                result.ExitCode.ShouldNotEqual(0, $"git {command} was not stopped");
                (result.Output + result.Errors).ShouldContain(StoppedMessage + subcommand + "'", "'gvfs sparse-index --disable'");
            }
            finally
            {
                this.SetFeatureFlag(false);
            }

            this.ReadSparseCheckoutFile().ShouldEqual(sparseCheckoutBefore, "The stopped command changed the sparse-checkout file");
            this.SparseConfig().ShouldEqual(sparseConfigBefore, "The stopped command changed the sparse-checkout config");
            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldEqual(indexEntriesBefore, "The stopped command changed the index");
        }

        [TestCase]
        [Order(2)]
        public void ListIsNotStoppedWhenTheFeatureIsOn()
        {
            this.SetFeatureFlag(true);
            try
            {
                ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "sparse-checkout list");

                // Git itself can report that the worktree is not sparse.
                (result.Output + result.Errors).ShouldNotContain(ignoreCase: false, StoppedMessage);
            }
            finally
            {
                this.SetFeatureFlag(false);
            }
        }

        [TestCase]
        [Order(3)]
        public void SetRunsWhenTheFeatureIsOff()
        {
            string sparseCheckoutBefore = this.ReadSparseCheckoutFile();

            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "sparse-checkout set GVFS");

            result.ExitCode.ShouldEqual(0, result.Errors);
            (result.Output + result.Errors).ShouldNotContain(ignoreCase: false, StoppedMessage);

            // The enlistment is not in cone mode, so Git writes the directory as a pattern.
            string sparseCheckoutAfter = this.ReadSparseCheckoutFile();
            sparseCheckoutAfter.ShouldNotEqual(sparseCheckoutBefore, "git sparse-checkout set did not write the sparse-checkout file");
            sparseCheckoutAfter.Split('\n').ShouldContain(line => line.Trim() == "GVFS");
        }

        private void SetFeatureFlag(bool enabled)
        {
            string command = enabled ? $"config --local {AutoSparseIndexConfig} true" : $"config --local --unset {AutoSparseIndexConfig}";
            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command);
            result.ExitCode.ShouldEqual(0, result.Errors);
        }

        private string ReadSparseCheckoutFile()
        {
            return File.Exists(this.SparseCheckoutPath) ? File.ReadAllText(this.SparseCheckoutPath) : null;
        }

        private string SparseConfig()
        {
            return GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "config --local --get-regexp ^(core\\.sparsecheckout|index\\.sparse)").Output;
        }
    }
}
