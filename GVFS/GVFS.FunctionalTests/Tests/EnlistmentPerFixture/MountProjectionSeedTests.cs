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
    /// Functional tests for the projection seed: the full index that the mount writes while it
    /// starts, so that the projection does not read the trees of the sparse-directory entries.
    /// Each test clones its own enlistment.
    /// </summary>
    /// <remarks>
    /// A seed that the mount keeps as derived state can be correct on the first mount and wrong on
    /// every later mount. So these tests mount the same enlistment again and again, and check the
    /// whole working tree each time. The tests with the sparse index need a Git that reports
    /// <c>feature: vfs-sparse-index</c>.
    /// </remarks>
    [TestFixture]
    [NonParallelizable]
    public class MountProjectionSeedTests
    {
        private const string SparseIndexFeature = "feature: vfs-sparse-index";
        private const string CommitIdentity = "-c user.name=Test -c user.email=test@example.com";
        private const string ModifiedText = "modified by the test";
        private const string MountLogPattern = "gvfs_mount_process_*.log";
        private const string SeedFilePattern = "GVFS_projection_seed*";
        private const string ProjectionBackupName = "GVFS_projection";

        private bool gitSupportsSparseIndex;

        [OneTimeSetUp]
        public void ReadTheGitFeatures()
        {
            this.gitSupportsSparseIndex = GitProcess.Invoke(Environment.CurrentDirectory, "version --build-options").Contains(SparseIndexFeature);
        }

        [TestCase]
        public void EveryMountProjectsHeadFromTheSeed()
        {
            if (!this.gitSupportsSparseIndex)
            {
                Assert.Ignore("This git does not report 'feature: vfs-sparse-index'.");
            }

            GVFSFunctionalTestEnlistment enlistment = GVFSFunctionalTestEnlistment.ForNewClone(GVFSTestConfig.PathToGVFS);
            try
            {
                enlistment.Clone(skipPrefetch: true, options: "--sparse-index");
                this.TheMountShouldProjectHeadFromTheSeed(enlistment, NewestMountLog(enlistment), "mount of the clone");

                this.Remount(enlistment, out string mountLog);
                this.TheMountShouldProjectHeadFromTheSeed(enlistment, mountLog, "second mount");

                // A commit outside the cone changes HEAD, the index, and a tree of a sparse directory.
                string deepFile = HeadFiles(enlistment).First(path => path.Count(character => character == '/') >= 2 && !path.Contains(' '));
                File.AppendAllText(enlistment.GetVirtualPathTo(deepFile), Environment.NewLine + ModifiedText);
                GitShouldSucceed(enlistment, $"add -- {deepFile}");
                GitShouldSucceed(enlistment, $"{CommitIdentity} commit -m \"Change a file outside the cone\"");
                this.Remount(enlistment, out mountLog);
                this.TheMountShouldProjectHeadFromTheSeed(enlistment, mountLog, "mount after a commit");
                File.ReadAllText(enlistment.GetVirtualPathTo(deepFile)).ShouldContain(ModifiedText);

                // gvfs repair replaces a corrupt index with a full index of HEAD. The mount then
                // makes the seed from the projection backup.
                enlistment.UnmountGVFS();
                File.WriteAllText(enlistment.GetDotGitPath("index"), "BAD_INDEX");
                enlistment.Repair(confirm: true);
                HashSet<string> logsBefore = MountLogs(enlistment);
                enlistment.MountGVFS();
                this.TheMountShouldProjectHeadFromTheSeed(enlistment, NewMountLog(enlistment, logsBefore), "mount after gvfs repair");
            }
            finally
            {
                enlistment.UnmountAndDeleteAll();
            }
        }

        [TestCase]
        public void AMountWithTheSparseIndexOffStartsNoSeed()
        {
            GVFSFunctionalTestEnlistment enlistment = GVFSFunctionalTestEnlistment.ForNewClone(GVFSTestConfig.PathToGVFS);
            try
            {
                enlistment.Clone(skipPrefetch: true, options: null);
                this.TheMountShouldNotWriteASeed(enlistment, NewestMountLog(enlistment));

                this.Remount(enlistment, out string mountLog);
                this.TheMountShouldNotWriteASeed(enlistment, mountLog);
            }
            finally
            {
                enlistment.UnmountAndDeleteAll();
            }
        }

        private static HashSet<string> HeadFiles(GVFSFunctionalTestEnlistment enlistment)
        {
            return new HashSet<string>(
                GitProcess.Invoke(enlistment.RepoRoot, "-c core.quotepath=false ls-tree -r --name-only HEAD")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(path => path.Trim()),
                StringComparer.Ordinal);
        }

        private static string GitShouldSucceed(GVFSFunctionalTestEnlistment enlistment, string command)
        {
            ProcessResult result = GitProcess.InvokeProcess(enlistment.RepoRoot, command);
            result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}");
            return result.Output;
        }

        private static HashSet<string> MountLogs(GVFSFunctionalTestEnlistment enlistment)
        {
            return Directory.Exists(enlistment.GVFSLogsRoot)
                ? new HashSet<string>(Directory.GetFiles(enlistment.GVFSLogsRoot, MountLogPattern), StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static string NewMountLog(GVFSFunctionalTestEnlistment enlistment, HashSet<string> logsBefore)
        {
            string[] newLogs = MountLogs(enlistment).Except(logsBefore).ToArray();
            newLogs.Length.ShouldEqual(1, "The mount did not write one new mount log");
            return GVFSHelpers.ReadAllTextFromWriteLockedFile(newLogs[0]);
        }

        private static string NewestMountLog(GVFSFunctionalTestEnlistment enlistment)
        {
            return GVFSHelpers.ReadAllTextFromWriteLockedFile(MountLogs(enlistment).OrderBy(File.GetCreationTimeUtc).Last());
        }

        /// <summary>Write the seed and parse times of the mount to the test output, for comparisons by hand.</summary>
        private static void ReportTimings(string mountLog, string label)
        {
            foreach (string line in mountLog.Split('\n').Where(line =>
                line.Contains("\"ProjectionSeedCollected\"") || line.Contains("ParseGitIndex") || line.Contains("Virtual repo is ready")))
            {
                TestContext.Progress.WriteLine($"{label}: {line.Trim()}");
            }
        }

        private void Remount(GVFSFunctionalTestEnlistment enlistment, out string mountLog)
        {
            enlistment.UnmountGVFS();
            HashSet<string> logsBefore = MountLogs(enlistment);
            enlistment.MountGVFS();
            mountLog = NewMountLog(enlistment, logsBefore);
        }

        private void TheMountShouldProjectHeadFromTheSeed(GVFSFunctionalTestEnlistment enlistment, string mountLog, string label)
        {
            ReportTimings(mountLog, label);
            mountLog.ShouldContain("ProjectionSeed_Written", "ProjectionSeed_Used");
            mountLog.ShouldNotContain(ignoreCase: false, "ProjectionSeed_Failed", "ProjectionSeed_Discarded");
            Directory.GetFiles(enlistment.DotGVFSRoot, SeedFilePattern).ShouldBeEmpty($"The {label} left a seed file");

            // The backup is a copy of the sparse index, never the full seed. It can be older than
            // the index, because a change of the index does not always rebuild the projection.
            int headFileCount = HeadFiles(enlistment).Count;
            int backupEntries = GVFSHelpers.IndexHeaderEntryCount(Path.Combine(enlistment.DotGVFSRoot, ProjectionBackupName));
            (backupEntries < headFileCount).ShouldBeTrue($"After the {label}, the projection backup has {backupEntries} entries, HEAD has {headFileCount} files");

            this.TheWorkingTreeShouldBeHead(enlistment, label);

            // Names alone do not show a seed with old content. Compare the blobs of some files
            // outside the cone, which the projection took from the seed.
            foreach (string path in HeadFiles(enlistment).Where(path => path.Count(character => character == '/') >= 2 && !path.Contains(' ')).OrderBy(path => path, StringComparer.Ordinal).Take(3))
            {
                GitShouldSucceed(enlistment, $"hash-object --no-filters -- {path}").Trim()
                    .ShouldEqual(GitShouldSucceed(enlistment, $"rev-parse HEAD:{path}").Trim(), $"After the {label}, the content of {path} is not the content of HEAD");
            }
        }

        private void TheMountShouldNotWriteASeed(GVFSFunctionalTestEnlistment enlistment, string mountLog)
        {
            ReportTimings(mountLog, "mount with the sparse index off");
            mountLog.ShouldNotContain(ignoreCase: false, "ProjectionSeed");
            Directory.GetFiles(enlistment.DotGVFSRoot, SeedFilePattern).ShouldBeEmpty("A mount with the sparse index off wrote a seed");
            this.TheWorkingTreeShouldBeHead(enlistment, "mount with the sparse index off");
        }

        private void TheWorkingTreeShouldBeHead(GVFSFunctionalTestEnlistment enlistment, string label)
        {
            HashSet<string> headFiles = HeadFiles(enlistment);
            string dotGit = Path.Combine(enlistment.RepoRoot, ".git") + Path.DirectorySeparatorChar;
            HashSet<string> workingTreeFiles = new HashSet<string>(
                Directory.EnumerateFiles(enlistment.RepoRoot, "*", SearchOption.AllDirectories)
                    .Where(path => !path.StartsWith(dotGit, StringComparison.OrdinalIgnoreCase))
                    .Select(path => path.Substring(enlistment.RepoRoot.Length + 1).Replace(Path.DirectorySeparatorChar, '/')),
                StringComparer.Ordinal);
            headFiles.Except(workingTreeFiles).ShouldBeEmpty($"Files of HEAD that are not in the working tree after the {label}");
            workingTreeFiles.Except(headFiles).ShouldBeEmpty($"Files in the working tree that are not in HEAD after the {label}");

            GitShouldSucceed(enlistment, "status --porcelain").Trim().ShouldEqual(string.Empty, $"git status is not clean after the {label}");
        }
    }
}
