using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.NamedPipes;
using GVFS.Common.Sparse;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GVFS.UnitTests.Common.Sparse
{
    [TestFixture]
    public class SparseIndexOptInTests
    {
        private const string GitPath = @"mock:\git\cmd\git.exe";
        private const string RecordPath = @"mock:\repo\.gvfs\SparseIndexState";
        private const SparseIndexOptIn.ConeFileKind Missing = SparseIndexOptIn.ConeFileKind.Missing;
        private const SparseIndexOptIn.ConeFileKind Cone = SparseIndexOptIn.ConeFileKind.Cone;

        [TestCase]
        public void EnableSetsTheFlagFirstAndEveryGitSettingToTrue()
        {
            SparseIndexOptIn.EnableSettings.Select(setting => setting.Key).ShouldMatchInOrder(
                "gvfs.auto-sparse-index",
                "core.sparsecheckout",
                "core.sparsecheckoutcone",
                "index.sparse");
            SparseIndexOptIn.EnableSettings.ShouldNotContain(setting => setting.Value != "true");
        }

        [TestCase]
        public void DisableRemovesEveryGitSettingOfEnableButNotTheFlag()
        {
            // The verb removes the flag in a separate, last step.
            SparseIndexOptIn.DisableGitSettings.ShouldMatchInOrder("index.sparse", "core.sparsecheckoutcone", "core.sparsecheckout");
            SparseIndexOptIn.DisableGitSettings.Concat(new[] { "gvfs.auto-sparse-index" }).OrderBy(name => name, StringComparer.Ordinal)
                .ShouldMatchInOrder(SparseIndexOptIn.EnableSettings.Select(setting => setting.Key).OrderBy(name => name, StringComparer.Ordinal));
        }

        [TestCase]
        public void ExpandWithoutMountTurnsOffEverythingThatCanChangeTheIndexOrTheWorkingTree()
        {
            SparseIndexOptIn.ExpandIndexWithoutMountArguments.ShouldEqual(
                "-c core.virtualfilesystem= -c core.hookspath= -c index.sparse=false -c core.sparseCheckout=false " +
                "-c sparse.expectFilesOutsideOfPatterns=true update-index --force-write-index");
        }

        [TestCase]
        public void EnableRefusesAGitWithoutTheFeatureBeforeAnyOtherCheck()
        {
            string refusal = SparseIndexOptIn.GetEnableRefusal(
                gitSupportsSparseIndex: false,
                GitPath,
                "2.56.1.vfs.0.1",
                indexError: "no index",
                countLinkedWorktrees: () => throw new InvalidOperationException("The worktrees were read."),
                countSparseFolders: () => throw new InvalidOperationException("The sparse folders were read."));

            refusal.ShouldContain($"'{GitPath}', version 2.56.1.vfs.0.1", "'feature: vfs-sparse-index'", "Nothing was changed.");
            SparseIndexOptIn.GetEnableRefusal(false, GitPath, gitVersion: null, null, () => 0, () => 0).ShouldContain("version unknown");
        }

        [TestCase("no index", 0, 0, "The index cannot be read: no index")]
        [TestCase(null, -1, 0, "cannot read the linked worktrees of this enlistment")]
        [TestCase(null, 2, 0, "has linked worktrees (2)")]
        [TestCase(null, 0, 3, "'gvfs sparse' (3 folders)")]
        public void EnableRefusesWhatTheSparseIndexDoesNotSupport(string indexError, int worktrees, int sparseFolders, string expected)
        {
            SparseIndexOptIn.GetEnableRefusal(true, GitPath, "2.56.1", indexError, () => worktrees, () => sparseFolders)
                .ShouldContain(expected, "Nothing was changed.");
        }

        [TestCase]
        public void TheWorktreeRefusalNamesTheWayToTurnTheSparseIndexOn()
        {
            SparseIndexOptIn.GetLinkedWorktreeRefusal(0).ShouldBeNull();
            SparseIndexOptIn.GetLinkedWorktreeRefusal(1).ShouldContain(
                "does not support linked worktrees yet",
                "remove the linked worktrees first, or wait for worktree support",
                "'git worktree list'",
                "back up any work in it that you need to keep",
                "'git worktree remove <path>'");
            SparseIndexOptIn.GetLinkedWorktreeRefusal(-1).ShouldContain("'git worktree list'", "Nothing was changed.");
        }

        [TestCase]
        public void DisableNamesEachLinkedWorktreeThatStillHasASparseIndex()
        {
            SparseIndexOptIn.GetSparseLinkedWorktreeLines(Array.Empty<string>(), Array.Empty<string>()).ShouldBeEmpty();

            List<string> lines = SparseIndexOptIn.GetSparseLinkedWorktreeLines(new[] { @"mock:\wt1", @"mock:\wt2" }, new[] { @"mock:\wt3" }, "Access is denied.");

            lines.Count.ShouldEqual(4);
            lines[0].ShouldContain("cannot read the linked worktrees of this enlistment: Access is denied.", "'git worktree list'");
            lines[1].ShouldContain(@"'mock:\wt1' still has a sparse index", "run 'gvfs sparse-index --disable' in that worktree");
            lines[2].ShouldContain(@"'mock:\wt2'");
            lines[3].ShouldContain(@"cannot read the index of the linked worktree 'mock:\wt3'", "'gvfs sparse-index --disable'");
        }

        [TestCase]
        public void EnableRunsWithAGitWithTheFeature()
        {
            SparseIndexOptIn.GetEnableRefusal(true, GitPath, "2.56.1", null, () => 0, () => 0).ShouldBeNull();
        }

        [TestCase]
        public void CloneRefusesAGitWithoutTheFeatureWithTheMessageOfEnable()
        {
            string refusal = SparseIndexOptIn.GetCloneRefusal(() => new GitProcess.Result("git version 2.56.1.vfs.0.1\n", string.Empty, 0), GitPath, () => "2.56.1.vfs.0.1");

            refusal.ShouldContain(
                $"Error: The Git that VFS for Git runs ('{GitPath}', version 2.56.1.vfs.0.1) does not report 'feature: vfs-sparse-index'",
                "The sparse index needs a Git with this feature.",
                "To clone without the sparse index, run the command without '--sparse-index'. Nothing was cloned.");
            refusal.ShouldNotContain(ignoreCase: false, "Nothing was changed.");
            SparseIndexOptIn.GetEnableRefusal(false, GitPath, "2.56.1.vfs.0.1", null, () => 0, () => 0).ShouldContain(
                $"Error: The Git that VFS for Git runs ('{GitPath}', version 2.56.1.vfs.0.1) does not report 'feature: vfs-sparse-index'",
                "The sparse index needs a Git with this feature. Nothing was changed.");
            SparseIndexOptIn.GetCloneRefusal(() => new GitProcess.Result(string.Empty, string.Empty, 0), GitPath, () => null).ShouldContain("version unknown");
        }

        [TestCase]
        public void CloneNamesAFailedBuildOptionsProbe()
        {
            string refusal = SparseIndexOptIn.GetCloneRefusal(
                () => new GitProcess.Result(string.Empty, "fatal: cannot run\n", 128),
                GitPath,
                () => throw new InvalidOperationException("The version was read."));

            refusal.ShouldContain($"'git version --build-options' failed with the Git that VFS for Git runs ('{GitPath}'), exit code 128: fatal: cannot run", "Nothing was cloned.");
            refusal.ShouldNotContain(ignoreCase: false, "does not report");
        }

        [TestCase]
        public void CloneRunsWithAGitWithTheFeatureWithoutReadingItsVersion()
        {
            SparseIndexOptIn.GetCloneRefusal(
                () => new GitProcess.Result("git version 2.56.1\nfeature: vfs-sparse-index\n", string.Empty, 0),
                GitPath,
                () => throw new InvalidOperationException("The version was read.")).ShouldBeNull();
        }

        [TestCase(31u, 25, 25, "The sparse index is on. The index has 31 entries, 25 sparse-directory entries.")]
        [TestCase(3u, 0, 0, "The sparse index is on. The index has 3 entries, 0 sparse-directory entries. The branch has no directories, so the index has nothing to collapse.")]
        [TestCase(864u, 0, 25, "The sparse index is on. The index has 864 entries, 0 sparse-directory entries. Warning: Git did not collapse the 25 directories outside the cone. To collapse them, run 'gvfs sparse-index --enable'.")]
        public void CloneReportsTheIndexAndANextStepOnlyWhenOneHelps(uint entries, int sparseDirectories, int topLevelDirectories, string expected)
        {
            SparseIndexOptIn.FormatCloneResult(entries, sparseDirectories, topLevelDirectories).ShouldEqual(expected);
        }

        [TestCase(false, false, false, Missing, false, false, true)]
        [TestCase(false, false, false, SparseIndexOptIn.ConeFileKind.NotCone, false, false, true)]
        [TestCase(true, false, false, Missing, false, false, false)]
        [TestCase(false, true, false, Missing, false, false, false)]
        [TestCase(false, false, true, Missing, false, false, false)]
        [TestCase(false, false, false, Cone, false, false, false)]
        [TestCase(false, false, false, SparseIndexOptIn.ConeFileKind.Unreadable, false, false, false)]
        [TestCase(false, false, false, Missing, true, false, false)]
        [TestCase(false, false, false, Missing, false, true, false)]
        public void IsOffOnlyWhenNothingOfTheSparseIndexIsLeft(bool flag, bool coneMode, bool indexSparse, SparseIndexOptIn.ConeFileKind coneFile, bool indexIsSparse, bool projectionIsSparse, bool expected)
        {
            SparseIndexOptIn.IsOff(SparseIndexMode.Off, flag, coneMode, indexSparse, coneFile, indexIsSparse, projectionIsSparse).ShouldEqual(expected);
        }

        [TestCase]
        public void AFlagThatCannotBeReadIsNotOff()
        {
            SparseIndexOptIn.IsOff(SparseIndexMode.Off, autoSparseIndex: null, false, false, Missing, false, false).ShouldBeFalse();
        }

        [TestCase(SparseIndexMode.On)]
        [TestCase(SparseIndexMode.Unreadable)]
        public void AStateFileThatIsOnOrCannotBeReadIsNotOff(SparseIndexMode record)
        {
            // An interrupted disable removed every setting, but not the state file. A second
            // disable must finish it.
            SparseIndexOptIn.IsOff(record, false, false, false, Missing, false, false).ShouldBeFalse();
        }

        [TestCase(SparseIndexOptIn.ConeManagerState.Active, SparseIndexOptIn.DisableMethod.WidenThroughMount)]
        [TestCase(SparseIndexOptIn.ConeManagerState.NotMounted, SparseIndexOptIn.DisableMethod.ExpandWithoutMount)]
        [TestCase(SparseIndexOptIn.ConeManagerState.NotActive, SparseIndexOptIn.DisableMethod.ExpandWithoutMount)]
        [TestCase(SparseIndexOptIn.ConeManagerState.MountNotReady, SparseIndexOptIn.DisableMethod.ExpandWithoutMount)]
        [TestCase(SparseIndexOptIn.ConeManagerState.Unknown, SparseIndexOptIn.DisableMethod.ExpandWithoutMount)]
        public void DisableWidensThroughTheMountOnlyWhenTheMountManagesTheCone(SparseIndexOptIn.ConeManagerState coneManager, SparseIndexOptIn.DisableMethod expected)
        {
            SparseIndexOptIn.ChooseDisableMethod(isOff: false, coneManager).ShouldEqual(expected);
            SparseIndexOptIn.ChooseDisableMethod(isOff: true, coneManager).ShouldEqual(SparseIndexOptIn.DisableMethod.AlreadyOff);
        }

        [TestCase(NamedPipeMessages.ConeManagement.SuccessResult, SparseIndexOptIn.ConeManagerState.Active)]
        [TestCase(NamedPipeMessages.ConeManagement.NotEnabledResult, SparseIndexOptIn.ConeManagerState.NotActive)]
        [TestCase(NamedPipeMessages.MountNotReadyResult, SparseIndexOptIn.ConeManagerState.MountNotReady)]
        [TestCase(NamedPipeMessages.UnknownRequest, SparseIndexOptIn.ConeManagerState.Unknown)]
        [TestCase(null, SparseIndexOptIn.ConeManagerState.Unknown)]
        public void ParsesTheConeStatusReply(string reply, SparseIndexOptIn.ConeManagerState expected)
        {
            SparseIndexOptIn.ParseConeStatusReply(reply).ShouldEqual(expected);
        }

        [TestCase(0, true)]
        [TestCase(5, true)]
        [TestCase(1, false)]
        [TestCase(255, false)]
        public void AnUnsetSucceedsOnlyWhenGitRemovedTheKeyOrTheKeyWasNotSet(int exitCode, bool expected)
        {
            SparseIndexOptIn.IsUnsetSuccess(exitCode).ShouldEqual(expected);
        }

        [TestCase]
        public void TheFullIndexReplacesEachSparseDirectoryEntryWithTheEntriesOfItsTree()
        {
            SparseIndexOptIn.GetFullIndexEntryCount(sparseIndexEntryCount: 71, sparseDirectoryCount: 53, treeEntryCount: 846).ShouldEqual(864L);
            SparseIndexOptIn.GetFullIndexEntryCount(864, 0, 0).ShouldEqual(864L);
        }

        [TestCase]
        public void WidenAllRequestsCoverEveryTopLevelDirectoryInLimitedRequests()
        {
            List<string> directories = Enumerable.Range(0, AutoSparseIndexConeManager.MaxWidenPaths + 1).Select(i => "D" + i).ToList();

            List<List<string>> requests = SparseIndexOptIn.GetWidenAllRequests(directories);

            requests.Count.ShouldEqual(2);
            requests[0].Count.ShouldEqual(AutoSparseIndexConeManager.MaxWidenPaths);
            requests[1].ShouldMatchInOrder("D" + AutoSparseIndexConeManager.MaxWidenPaths + "/");
            requests.SelectMany(paths => paths).ShouldMatchInOrder(directories.Select(directory => directory + "/"));
            SparseIndexOptIn.GetWidenAllRequests(new List<string>()).ShouldBeEmpty();
        }

        [TestCase("*")]
        [TestCase("a:b")]
        [TestCase("bad\uFFFDname")]
        [Category(CategoryConstants.ExceptionExpected)]
        public void WidenAllRequestsRefuseADirectoryThatCannotBeInTheCone(string directory)
        {
            Assert.Throws<ArgumentException>(() => SparseIndexOptIn.GetWidenAllRequests(new[] { "A", directory }));
        }

        [TestCase]
        public void StatusShowsEveryPart()
        {
            ConePatternSet cone = new ConePatternSet(new[] { "A" }, new[] { "B", "C" }, ignoreCase: true);
            GitIndexSummary index = ReadIndex(GitIndexSummaryTests.BuildIndex(2, ("A/", GitIndexSummaryTests.DirectoryMode, false)));

            List<string> lines = SparseIndexOptIn.FormatStatus(
                record: SparseIndexMode.On,
                recordPath: RecordPath,
                autoSparseIndex: true,
                coreSparseCheckout: true,
                coreSparseCheckoutCone: true,
                indexSparse: true,
                gitSupportsSparseIndex: true,
                gitBinPath: GitPath,
                gitVersion: "2.56.1",
                coneFile: Cone,
                cone: cone,
                index: index,
                indexError: null,
                coneManager: SparseIndexOptIn.ConeManagerState.Active);

            string status = string.Join("\n", lines);
            status.ShouldContain(
                "Sparse index (recorded by 'gvfs sparse-index'): on",
                "Settings: agree with the record",
                "gvfs.auto-sparse-index: true",
                "core.sparsecheckout=true, core.sparsecheckoutcone=true, index.sparse=true",
                $"'{GitPath}', version 2.56.1, supports the sparse index",
                "3 directories (1 with only their files, 2 with their subtrees)",
                "1 entries (version 2), sparse: 1 sparse-directory entries",
                "manages the sparse-index cone");
        }

        [TestCase]
        public void StatusShowsWhatCannotBeRead()
        {
            string status = string.Join(
                "\n",
                SparseIndexOptIn.FormatStatus(SparseIndexMode.Unreadable, RecordPath, null, null, false, null, false, GitPath, null, SparseIndexOptIn.ConeFileKind.Unreadable, null, null, "no index", SparseIndexOptIn.ConeManagerState.NotMounted));

            status.ShouldContain(
                "Sparse index (recorded by 'gvfs sparse-index'): the state file cannot be read",
                "Settings: do not agree with the record. VFS for Git cannot read the sparse-index state file '" + RecordPath + "'.",
                "gvfs.auto-sparse-index: not readable",
                "core.sparsecheckout=not readable, core.sparsecheckoutcone=false, index.sparse=not readable",
                "version unknown, does not support the sparse index",
                "the sparse-checkout file cannot be read",
                "Index: cannot be read: no index",
                "Mount: not mounted");
        }

        [TestCase]
        public void StatusShowsAFlagThatWasSetByHand()
        {
            string status = string.Join(
                "\n",
                SparseIndexOptIn.FormatStatus(SparseIndexMode.Off, RecordPath, true, false, false, false, true, GitPath, "2.56.1", Missing, null, null, "no index", SparseIndexOptIn.ConeManagerState.NotActive));

            status.ShouldContain(
                "Sparse index (recorded by 'gvfs sparse-index'): off",
                "Settings: do not agree with the record. gvfs.auto-sparse-index is true, but the sparse index is off for this enlistment.");
        }

        private static GitIndexSummary ReadIndex(byte[] index)
        {
            using (MemoryStream stream = new MemoryStream(index))
            {
                GitIndexSummary.TryRead(stream, collectTopLevelDirectories: false, out GitIndexSummary summary, out string error).ShouldBeTrue(error);
                return summary;
            }
        }
    }
}
