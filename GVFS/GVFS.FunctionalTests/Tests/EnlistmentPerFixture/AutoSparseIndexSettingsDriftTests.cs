using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    /// <summary>
    /// Functional tests for a change of the sparse-index settings outside
    /// <c>gvfs sparse-index</c> while the sparse index is on. They need a Git that reports
    /// <c>feature: vfs-sparse-index</c>. The tests share one enlistment and run in order.
    /// </summary>
    /// <remarks>
    /// <see cref="SparseIndexSettingsDriftTests"/> covers an enlistment without the sparse index.
    /// </remarks>
    [TestFixture]
    public class AutoSparseIndexSettingsDriftTests : TestsWithEnlistmentPerFixture
    {
        private const string SparseIndexFeature = "feature: vfs-sparse-index";
        private const string AutoSparseIndexConfig = "gvfs.auto-sparse-index";
        private const string CommitIdentity = "-c user.name=Test -c user.email=test@example.com";
        private const string ModifiedText = "modified by the test";
        private const string DoNotAgree = "The sparse-index settings do not agree.";
        private const string RemovedFlag = "The sparse index is on for this enlistment, but these Git settings are not true: gvfs.auto-sparse-index.";

        private static readonly Dictionary<string, string> OptionalLocks = new Dictionary<string, string>
        {
            // The test runner turns optional locks off, so "git status" does not take the GVFS
            // lock unless the test turns them on again.
            { "GIT_OPTIONAL_LOCKS", "1" },
        };

        private string[] deepFiles;
        private int headEntryCount;

        [OneTimeSetUp]
        public void EnableTheSparseIndex()
        {
            string buildOptions = GitProcess.Invoke(this.Enlistment.RepoRoot, "version --build-options");
            if (!buildOptions.Contains(SparseIndexFeature))
            {
                Assert.Ignore("This git does not report 'feature: vfs-sparse-index'. SparseIndexSettingsDriftTests cover that git.");
            }

            string[] headFiles = this.GitShouldSucceed("-c core.quotepath=false ls-tree -r --name-only HEAD")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(path => path.Trim())
                .ToArray();
            this.headEntryCount = headFiles.Length;
            this.deepFiles = headFiles
                .Where(path => path.Count(character => character == '/') >= 2 && !path.Contains(' '))
                .GroupBy(path => path.Substring(0, path.IndexOf('/')), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .Take(2)
                .ToArray();
            this.deepFiles.Length.ShouldEqual(2, "HEAD has too few top-level directories with deep files");

            this.Enlistment.SparseIndex("--enable").ShouldContain("The sparse index is on.");
            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeTrue("Enable did not write the state file");
            this.IndexShouldBeSparse();
        }

        [TestCase]
        [Order(1)]
        public void ARemovedFlagStopsIndexWritersKeepsTheChangeAndStopsTheMountUntilEnable()
        {
            // A change outside the cone, before the flag is removed.
            string file = this.deepFiles[0];
            File.AppendAllText(this.Enlistment.GetVirtualPathTo(file), Environment.NewLine + ModifiedText);
            this.GitShouldSucceed($"config --local --unset {AutoSparseIndexConfig}");

            // The first command after the change writes the index: the mount finds the change at its
            // lock request. Commands that write the index stop before Git runs, and the change stays.
            foreach (string command in new[] { "add -- " + file, $"{CommitIdentity} commit -a -m \"Change {file}\"" })
            {
                ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command);
                result.ExitCode.ShouldNotEqual(0, $"git {command} was not stopped");
                (result.Output + result.Errors).ShouldContain("because the sparse-index settings do not agree. Git did not run the command.", RemovedFlag, "'gvfs sparse-index --enable'", "'gvfs sparse-index --disable'");
            }

            // A read-only command runs, warns, and shows the change: the mount still manages the cone.
            ProcessResult status = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "status --porcelain", OptionalLocks);
            status.ExitCode.ShouldEqual(0, status.Errors);
            status.Output.ShouldContain(" M " + file);
            status.Errors.ShouldContain("Warning: " + DoNotAgree, RemovedFlag);

            this.GitShouldSucceed("diff --cached --name-only").Trim().ShouldEqual(string.Empty, "A stopped command staged a file");
            this.GitShouldSucceed("log -1 --format=%s").ShouldNotContain(ignoreCase: false, "Change " + file);
            File.ReadAllText(this.Enlistment.GetVirtualPathTo(file)).ShouldContain(ModifiedText);
            this.IndexShouldBeSparse();

            this.Enlistment.Status().ShouldContain("Sparse index: on", "Sparse-index settings: do not agree. " + RemovedFlag);
            this.Enlistment.SparseIndex("--status").ShouldContain(
                "Sparse index (recorded by 'gvfs sparse-index'): on",
                "gvfs.auto-sparse-index: false",
                "Settings: do not agree with the record. " + RemovedFlag);

            // The mount does not start with settings that do not agree.
            this.Enlistment.UnmountGVFS();
            this.Enlistment.TryMountGVFS(out string mountOutput).ShouldBeFalse("The mount started without the flag: " + mountOutput);
            mountOutput.ShouldContain(RemovedFlag, "To keep the sparse index on, run 'gvfs sparse-index --enable'.");

            // The correction that the error names makes the settings agree, and the change is still there.
            this.Enlistment.SparseIndex("--enable").ShouldContain("The sparse index is on.");
            this.Enlistment.IsMounted().ShouldBeTrue();
            this.GitShouldSucceed("add -- " + file);
            this.GitShouldSucceed("diff --cached --name-only").ShouldContain(file);
            ProcessResult statusAfter = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "status --porcelain", OptionalLocks);
            statusAfter.ExitCode.ShouldEqual(0, statusAfter.Errors);
            statusAfter.Output.ShouldContain("M  " + file);
            statusAfter.Errors.ShouldNotContain(ignoreCase: false, DoNotAgree);
            string gvfsStatus = this.Enlistment.Status();
            gvfsStatus.ShouldContain("Sparse index: on");
            gvfsStatus.ShouldNotContain(ignoreCase: false, "do not agree");
            this.IndexShouldBeSparse();
        }

        [TestCase]
        [Order(2)]
        public void DisableAfterARemovedFlagTurnsTheSparseIndexOff()
        {
            string statusBefore = this.GitShouldSucceed("-c core.quotepath=false status --porcelain");
            this.GitShouldSucceed($"config --local --unset {AutoSparseIndexConfig}");
            this.Enlistment.UnmountGVFS();
            this.Enlistment.TryMountGVFS(out string mountOutput).ShouldBeFalse("The mount started without the flag: " + mountOutput);
            mountOutput.ShouldContain(RemovedFlag, "To turn it off, run 'gvfs sparse-index --disable'.");

            this.Enlistment.SparseIndex("--disable").ShouldContain("The sparse index is off.");

            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("Disable did not delete the state file");
            this.Enlistment.MountGVFS();
            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldEqual(this.headEntryCount, "The index on disk is not full");
            this.GitShouldSucceed("-c core.quotepath=false status --porcelain").ShouldEqual(statusBefore);
            this.GitShouldSucceed($"{CommitIdentity} commit -m \"Change {this.deepFiles[0]}\"");
            this.GitShouldSucceed("log -1 --name-only --format=").ShouldContain(this.deepFiles[0]);
            this.Enlistment.Status().ShouldNotContain(ignoreCase: false, "Sparse index");
            this.Enlistment.SparseIndex("--status").ShouldContain("Sparse index (recorded by 'gvfs sparse-index'): off", "Settings: agree with the record");
        }

        private void IndexShouldBeSparse()
        {
            int entries = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);
            (entries < this.headEntryCount).ShouldBeTrue($"The index on disk is not sparse: {entries} of {this.headEntryCount} entries");
        }

        private string GitShouldSucceed(string command)
        {
            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command);
            result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}");
            return result.Output;
        }
    }
}
