using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    /// <summary>
    /// Functional tests for <c>gvfs sparse-index</c> with a Git that reports
    /// <c>feature: vfs-sparse-index</c>. The tests share one enlistment and run in order.
    /// </summary>
    /// <remarks>
    /// <see cref="AutoSparseIndexWithoutGitSupportTests"/> covers a Git without the feature: the
    /// verb refuses to enable, and it turns the sparse index off while the mount refuses to start.
    /// </remarks>
    [TestFixture]
    public class SparseIndexVerbTests : TestsWithEnlistmentPerFixture
    {
        private const string SparseIndexFeature = "feature: vfs-sparse-index";
        private const string CommitIdentity = "-c user.name=Test -c user.email=test@example.com";

        private static readonly string[] Settings =
        {
            "gvfs.auto-sparse-index",
            "core.sparseCheckout",
            "core.sparseCheckoutCone",
            "index.sparse",
        };

        // Files three or more levels deep, each in a different top-level directory
        private string modifiedFile;
        private string deletedFile;
        private string createdFile;
        private string laterModifiedFile;
        private List<string> sampleFiles;
        private int headEntryCount;
        private string statusAfterEdits;

        private string SparseCheckoutPath => this.Enlistment.GetDotGitPath("info", "sparse-checkout");

        [OneTimeSetUp]
        public void SelectFiles()
        {
            string buildOptions = GitProcess.Invoke(this.Enlistment.RepoRoot, "version --build-options");
            if (!buildOptions.Contains(SparseIndexFeature))
            {
                Assert.Ignore("This git does not report 'feature: vfs-sparse-index'. AutoSparseIndexWithoutGitSupportTests cover that git.");
            }

            List<string> headFiles = this.HeadFiles();
            this.headEntryCount = headFiles.Count;
            List<string> deepFiles = headFiles
                .Where(path => path.Count(character => character == '/') >= 2 && !path.Contains(' '))
                .GroupBy(path => path.Substring(0, path.IndexOf('/')), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            deepFiles.Count.ShouldBeAtLeast(4, "HEAD has too few top-level directories with deep files");
            this.modifiedFile = deepFiles[0];
            this.deletedFile = deepFiles[1];
            this.createdFile = deepFiles[2].Substring(0, deepFiles[2].LastIndexOf('/')) + "/created-by-the-test.txt";
            this.laterModifiedFile = deepFiles[3];

            // Files from many directories, to check that each one reads with its content in HEAD.
            this.sampleFiles = headFiles
                .Where(path => !path.Contains(' ') && !path.Equals(this.deletedFile, StringComparison.OrdinalIgnoreCase))
                .GroupBy(path => path.Contains('/') ? path.Substring(0, path.LastIndexOf('/')) : string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .Take(100)
                .ToList();
        }

        [TestCase]
        [Order(1)]
        public void ANewEnlistmentHasNoSparseIndex()
        {
            foreach (string setting in Settings)
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "config --get " + setting).Output.Trim().ShouldEqual(string.Empty, setting + " is set in a new clone");
            }

            File.Exists(this.SparseCheckoutPath).ShouldBeFalse("A new clone has a sparse-checkout file");
            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldEqual(this.headEntryCount, "A new clone does not have a full index");
            this.Enlistment.SparseIndex("--status").ShouldContain(
                "gvfs.auto-sparse-index: false",
                "supports the sparse index",
                "no sparse-checkout file",
                "full: no sparse-directory entries",
                "mounted, does not manage the sparse-index cone");
            this.Enlistment.SparseIndex("--disable").ShouldContain("The sparse index is already off.");
        }

        [TestCase]
        [Order(2)]
        public void EnableCollapsesTheIndexAndKeepsTheChanges()
        {
            File.AppendAllText(this.Enlistment.GetVirtualPathTo(this.modifiedFile), Environment.NewLine + "modified by the test");
            this.GitShouldSucceed($"add -- {this.modifiedFile}");
            File.Delete(this.Enlistment.GetVirtualPathTo(this.deletedFile));
            File.WriteAllText(this.Enlistment.GetVirtualPathTo(this.createdFile), "created by the test");
            this.statusAfterEdits = this.Status();
            this.statusAfterEdits.ShouldContain(this.modifiedFile, this.deletedFile, this.createdFile);

            Stopwatch stopwatch = Stopwatch.StartNew();
            string output = this.Enlistment.SparseIndex("--enable");
            stopwatch.Stop();

            output.ShouldContain("The sparse index is on.");
            int entryCount = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);
            TestContext.Progress.WriteLine($"gvfs sparse-index --enable: {stopwatch.ElapsedMilliseconds} ms, index entries {this.headEntryCount} -> {entryCount}");
            (entryCount < this.headEntryCount).ShouldBeTrue($"The index on disk is not sparse: {entryCount} of {this.headEntryCount} entries");
            foreach (string setting in Settings)
            {
                this.GitShouldSucceed("config --get " + setting).Trim().ShouldEqual("true", setting);
            }

            // The cone has the directories of the changed files, in the format of the mount.
            string cone = File.ReadAllText(this.SparseCheckoutPath);
            cone.ShouldContain("/*\n!/*/\n", "/" + ParentDirectory(this.modifiedFile) + "/\n", "/" + ParentDirectory(this.deletedFile) + "/\n", "/" + ParentDirectory(this.createdFile) + "/\n");

            // The mount wrote the cone, so it did not see a change outside the mount.
            string mountLog = this.ReadMountLog();
            mountLog.ShouldContain("ConeApply");
            mountLog.ShouldNotContain(ignoreCase: false, "ConeFileChangedOutsideGVFS");

            this.Status().ShouldEqual(this.statusAfterEdits);
            this.FilesShouldHaveTheContentOfHead();
        }

        [TestCase]
        [Order(3)]
        public void StatusShowsTheSparseIndex()
        {
            this.Enlistment.SparseIndex("--status").ShouldContain(
                "gvfs.auto-sparse-index: true",
                "core.sparsecheckout=true, core.sparsecheckoutcone=true, index.sparse=true",
                "supports the sparse index",
                "directories (",
                "sparse: ",
                "mounted, manages the sparse-index cone");
        }

        [TestCase]
        [Order(4)]
        public void DisableMakesTheIndexFullAndTheEnlistmentMounts()
        {
            this.GitShouldSucceed($"{CommitIdentity} commit -m \"Change {this.modifiedFile}\"");
            File.AppendAllText(this.Enlistment.GetVirtualPathTo(this.laterModifiedFile), Environment.NewLine + "modified by the test");
            string statusBefore = this.Status();
            statusBefore.ShouldContain(this.laterModifiedFile, this.deletedFile, this.createdFile);

            Stopwatch stopwatch = Stopwatch.StartNew();
            string output = this.Enlistment.SparseIndex("--disable");
            stopwatch.Stop();

            output.ShouldContain("Adding all", "The sparse index is off.", "0 sparse-directory entries");
            output.ShouldNotContain(ignoreCase: false, "Run 'gvfs mount'");
            TestContext.Progress.WriteLine($"gvfs sparse-index --disable: {stopwatch.ElapsedMilliseconds} ms, index entries -> {GVFSHelpers.IndexHeaderEntryCount(this.Enlistment)}");
            this.SparseIndexShouldBeOffAndTheEnlistmentShouldWork(statusBefore);
        }

        [TestCase]
        [Order(5)]
        public void DisableWorksWhileTheEnlistmentIsNotMounted()
        {
            string statusBefore = this.Status();
            this.Enlistment.SparseIndex("--enable").ShouldContain("The sparse index is on.");
            (GVFSHelpers.IndexHeaderEntryCount(this.Enlistment) < this.headEntryCount).ShouldBeTrue("The index on disk is not sparse");
            this.Enlistment.UnmountGVFS();

            string output = this.Enlistment.SparseIndex("--disable");

            output.ShouldContain("Expanding the", "The sparse index is off.", "Run 'gvfs mount'");
            this.Enlistment.IsMounted().ShouldBeFalse("The verb mounted an enlistment that was not mounted");
            this.Enlistment.MountGVFS();
            this.SparseIndexShouldBeOffAndTheEnlistmentShouldWork(statusBefore);
        }

        private static string ParentDirectory(string path)
        {
            return path.Substring(0, path.LastIndexOf('/'));
        }

        private void SparseIndexShouldBeOffAndTheEnlistmentShouldWork(string expectedStatus)
        {
            foreach (string setting in Settings)
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "config --get " + setting).Output.Trim().ShouldEqual(string.Empty, setting + " is still set");
            }

            File.Exists(this.SparseCheckoutPath).ShouldBeFalse("The verb did not delete the cone file");
            this.Enlistment.IsMounted().ShouldBeTrue();

            // Each sparse-directory entry stands for the files of its directory, so a full index
            // has one entry for each file of HEAD. The test changed files, but added none to the index.
            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldEqual(this.headEntryCount, "The index on disk is not full");
            this.Status().ShouldEqual(expectedStatus);
            this.FilesShouldHaveTheContentOfHead();
            this.Enlistment.SparseIndex("--status").ShouldContain("gvfs.auto-sparse-index: false", "full: no sparse-directory entries", "does not manage the sparse-index cone");
        }

        private void FilesShouldHaveTheContentOfHead()
        {
            Dictionary<string, string> headBlobs = this.GitShouldSucceed("-c core.quotepath=false ls-tree -r HEAD")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('\t'))
                .ToDictionary(parts => parts[1].Trim(), parts => parts[0].Split(' ')[2], StringComparer.Ordinal);
            List<string> unchanged = this.sampleFiles
                .Where(path => !path.Equals(this.modifiedFile, StringComparison.OrdinalIgnoreCase) && !path.Equals(this.laterModifiedFile, StringComparison.OrdinalIgnoreCase))
                .ToList();

            string[] hashes = this.GitShouldSucceed("hash-object -- " + string.Join(" ", unchanged))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .ToArray();

            hashes.Length.ShouldEqual(unchanged.Count);
            for (int i = 0; i < unchanged.Count; i++)
            {
                hashes[i].ShouldEqual(headBlobs[unchanged[i]], $"{unchanged[i]} does not have its content in HEAD");
            }
        }

        private List<string> HeadFiles()
        {
            return this.GitShouldSucceed("-c core.quotepath=false ls-tree -r --name-only HEAD")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(path => path.Trim())
                .ToList();
        }

        private string Status()
        {
            return this.GitShouldSucceed("-c core.quotepath=false status --porcelain --untracked-files=all");
        }

        private string ReadMountLog()
        {
            return Directory.GetFiles(this.Enlistment.GVFSLogsRoot, "gvfs_mount_process_*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Select(GVFSHelpers.ReadAllTextFromWriteLockedFile)
                .First();
        }

        private string GitShouldSucceed(string command)
        {
            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command);
            result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}");
            return result.Output;
        }
    }
}
