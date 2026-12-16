using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.Common.Sparse;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;

namespace GVFS.UnitTests.Common.Sparse
{
    [TestFixture]
    public class SparseIndexOptInTests
    {
        private const string GitPath = @"C:\Program Files\Git\cmd\git.exe";
        private const SparseIndexOptIn.ConeFileKind Missing = SparseIndexOptIn.ConeFileKind.Missing;
        private const SparseIndexOptIn.ConeFileKind Cone = SparseIndexOptIn.ConeFileKind.Cone;

        [TestCase]
        public void EnableSetsTheFlagFirstAndEveryGitSettingToTrue()
        {
            SparseIndexOptIn.EnableSettings.Select(setting => setting.Key).ShouldMatchInOrder(
                GVFSConstants.GitConfig.AutoSparseIndex,
                "core.sparsecheckout",
                "core.sparsecheckoutcone",
                "index.sparse");
            SparseIndexOptIn.EnableSettings.ShouldNotContain(setting => setting.Value != "true");
        }

        [TestCase]
        public void DisableRemovesTheSettingsOfEnableAndTheFlagLast()
        {
            SparseIndexOptIn.DisableSettings.ShouldMatchInOrder("index.sparse", "core.sparsecheckoutcone", "core.sparsecheckout", GVFSConstants.GitConfig.AutoSparseIndex);
            SparseIndexOptIn.DisableSettings.OrderBy(name => name, StringComparer.Ordinal)
                .ShouldMatchInOrder(SparseIndexOptIn.EnableSettings.Select(setting => setting.Key).OrderBy(name => name, StringComparer.Ordinal));
        }

        [TestCase]
        public void ExpandWithoutMountTurnsOffEverythingThatCanChangeTheIndexOrTheWorkingTree()
        {
            SparseIndexOptIn.ExpandIndexWithoutMountArguments.ShouldContain(
                "-c core.virtualfilesystem= ",
                "-c core.hookspath= ",
                "-c index.sparse=false ",
                "-c core.sparseCheckout=false ",
                "-c sparse.expectFilesOutsideOfPatterns=true ",
                "update-index --force-write-index");
            SparseIndexOptIn.ExpandIndexWithoutMountArguments.ShouldNotContain(ignoreCase: true, "--worktree", "sparse-checkout", "read-tree");
        }

        [TestCase]
        public void EnableRefusesAGitWithoutTheFeatureAndNamesTheGit()
        {
            string refusal = SparseIndexOptIn.GetEnableRefusal(gitSupportsSparseIndex: false, GitPath, "2.56.1.vfs.0.1", isWorktree: false, hasLinkedWorktrees: false, sparseFolderCount: 0);

            refusal.ShouldContain($"'{GitPath}', version 2.56.1.vfs.0.1", "'feature: vfs-sparse-index'", "Nothing was changed.");
            SparseIndexOptIn.GetEnableRefusal(false, GitPath, gitVersion: null, false, false, 0).ShouldContain("version unknown");
        }

        [TestCase(true, false, 0, "linked worktree")]
        [TestCase(false, true, 0, "has linked worktrees")]
        [TestCase(false, false, 3, "'gvfs sparse' (3 folders)")]
        public void EnableRefusesWhatTheSparseIndexDoesNotSupport(bool isWorktree, bool hasLinkedWorktrees, int sparseFolderCount, string expected)
        {
            SparseIndexOptIn.GetEnableRefusal(true, GitPath, "2.56.1", isWorktree, hasLinkedWorktrees, sparseFolderCount).ShouldContain(expected);
        }

        [TestCase]
        public void EnableRunsWithAGitWithTheFeature()
        {
            SparseIndexOptIn.GetEnableRefusal(true, GitPath, "2.56.1", false, false, 0).ShouldBeNull();
        }

        [TestCase(false, false, false, Missing, false, true)]
        [TestCase(false, false, false, SparseIndexOptIn.ConeFileKind.NotCone, false, true)]
        [TestCase(true, false, false, Missing, false, false)]
        [TestCase(false, true, false, Missing, false, false)]
        [TestCase(false, false, true, Missing, false, false)]
        [TestCase(false, false, false, Cone, false, false)]
        [TestCase(false, false, false, SparseIndexOptIn.ConeFileKind.Unreadable, false, false)]
        [TestCase(false, false, false, Missing, true, false)]
        public void IsOffOnlyWhenNothingOfTheSparseIndexIsLeft(bool flag, bool coneMode, bool indexSparse, SparseIndexOptIn.ConeFileKind coneFile, bool indexIsSparse, bool expected)
        {
            SparseIndexOptIn.IsOff(flag, coneMode, indexSparse, coneFile, indexIsSparse).ShouldEqual(expected);
        }

        [TestCase]
        public void AFlagThatCannotBeReadIsNotOff()
        {
            SparseIndexOptIn.IsOff(autoSparseIndex: null, false, false, Missing, false).ShouldBeFalse();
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
        public void WidenAllRequestsRefuseADirectoryThatCannotBeInTheCone(string directory)
        {
            Assert.Throws<ArgumentException>(() => SparseIndexOptIn.GetWidenAllRequests(new[] { "A", directory }));
        }

        [TestCase]
        public void StatusShowsEveryPart()
        {
            ConePatternSet cone = new ConePatternSet(new[] { "A" }, new[] { "B", "C" }, ignoreCase: true);
            GitIndexSummary index = ReadSparseIndex();

            List<string> lines = SparseIndexOptIn.FormatStatus(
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
                SparseIndexOptIn.FormatStatus(null, false, false, false, false, GitPath, null, SparseIndexOptIn.ConeFileKind.Unreadable, null, null, "no index", SparseIndexOptIn.ConeManagerState.NotMounted));

            status.ShouldContain(
                "gvfs.auto-sparse-index: not readable",
                "version unknown, does not support the sparse index",
                "the sparse-checkout file cannot be read",
                "Index: cannot be read: no index",
                "Mount: not mounted");
        }

        private static GitIndexSummary ReadSparseIndex()
        {
            // A version 2 index with one sparse-directory entry "A/".
            byte[] index = new byte[12 + 72 + 20];
            System.Text.Encoding.ASCII.GetBytes("DIRC").CopyTo(index, 0);
            index[7] = 2;
            index[11] = 1;
            index[12 + 24 + 2] = 0x40;
            index[12 + 61] = 2;
            index[12 + 62] = (byte)'A';
            index[12 + 63] = (byte)'/';
            using (System.IO.MemoryStream stream = new System.IO.MemoryStream(index))
            {
                GitIndexSummary.TryRead(stream, collectTopLevelDirectories: false, out GitIndexSummary summary, out string error).ShouldBeTrue(error);
                return summary;
            }
        }
    }
}
