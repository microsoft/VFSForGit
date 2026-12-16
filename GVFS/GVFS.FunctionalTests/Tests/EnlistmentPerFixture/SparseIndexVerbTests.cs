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
        private const string ModifiedText = "modified by the test";
        private const string CreatedText = "created by the test";
        private const string FaultFileEnvironmentVariable = "GVFS_TEST_CONE_REQUEST_FAULT_FILE";

        private static readonly string[] Settings =
        {
            "gvfs.auto-sparse-index",
            "core.sparseCheckout",
            "core.sparseCheckoutCone",
            "index.sparse",
        };

        // Files three or more levels deep, each in a different top-level directory
        private string stagedFile;
        private string deletedFile;
        private string createdFile;
        private string committedFile;
        private string unstagedFile;
        private int headEntryCount;

        private string SparseCheckoutPath => this.Enlistment.GetDotGitPath("info", "sparse-checkout");

        [OneTimeSetUp]
        public void SelectFiles()
        {
            string buildOptions = GitProcess.Invoke(this.Enlistment.RepoRoot, "version --build-options");
            if (!buildOptions.Contains(SparseIndexFeature))
            {
                Assert.Ignore("This git does not report 'feature: vfs-sparse-index'. AutoSparseIndexWithoutGitSupportTests cover that git.");
            }

            List<string> headFiles = this.HeadBlobs().Keys.ToList();
            this.headEntryCount = headFiles.Count;
            List<string> deepFiles = headFiles
                .Where(path => path.Count(character => character == '/') >= 2 && !path.Contains(' '))
                .GroupBy(path => path.Substring(0, path.IndexOf('/')), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            deepFiles.Count.ShouldBeAtLeast(5, "HEAD has too few top-level directories with deep files");
            this.stagedFile = deepFiles[0];
            this.deletedFile = deepFiles[1];
            this.createdFile = ParentDirectory(deepFiles[2]) + "/created-by-the-test.txt";
            this.committedFile = deepFiles[3];
            this.unstagedFile = deepFiles[4];
        }

        [TestCase]
        [Order(1)]
        public void ANewEnlistmentHasNoSparseIndex()
        {
            this.SettingsShouldBeUnset();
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
            File.AppendAllText(this.Enlistment.GetVirtualPathTo(this.stagedFile), Environment.NewLine + ModifiedText);
            this.GitShouldSucceed($"add -- {this.stagedFile}");
            File.Delete(this.Enlistment.GetVirtualPathTo(this.deletedFile));
            File.WriteAllText(this.Enlistment.GetVirtualPathTo(this.createdFile), CreatedText);
            string statusBefore = this.Status();
            statusBefore.ShouldContain("M  " + this.stagedFile, " D " + this.deletedFile, "?? " + this.createdFile);

            Stopwatch stopwatch = Stopwatch.StartNew();
            string output = this.Enlistment.SparseIndex("--enable");
            stopwatch.Stop();

            output.ShouldContain("The sparse index is on.");
            File.ReadAllText(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).Trim().ShouldEqual("on");
            int entryCount = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);
            TestContext.Progress.WriteLine($"gvfs sparse-index --enable: {stopwatch.ElapsedMilliseconds} ms, index entries {this.headEntryCount} -> {entryCount}");
            (entryCount < this.headEntryCount).ShouldBeTrue($"The index on disk is not sparse: {entryCount} of {this.headEntryCount} entries");
            foreach (string setting in Settings)
            {
                this.GitShouldSucceed("config --get " + setting).Trim().ShouldEqual("true", setting);
            }

            // The cone has the directories of the changed files, in the format of the mount.
            string cone = File.ReadAllText(this.SparseCheckoutPath);
            cone.ShouldContain("/*\n!/*/\n", "/" + ParentDirectory(this.stagedFile) + "/\n", "/" + ParentDirectory(this.deletedFile) + "/\n", "/" + ParentDirectory(this.createdFile) + "/\n");

            // The mount wrote the cone, so it did not see a change outside the mount.
            string mountLog = this.ReadNewestMountLog();
            mountLog.ShouldContain("ConeApply");
            this.MountLogsShouldNotReportAConeFileChange();

            this.Status().ShouldEqual(statusBefore);
            this.FilesShouldHaveTheirContent(this.stagedFile);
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
        public void DisableAfterEditAndCommitMakesTheIndexFullAndTheEnlistmentMounts()
        {
            // Edit and commit while the sparse index is on, and leave one more change unstaged.
            File.AppendAllText(this.Enlistment.GetVirtualPathTo(this.committedFile), Environment.NewLine + ModifiedText);
            this.GitShouldSucceed($"add -- {this.committedFile}");
            this.GitShouldSucceed($"{CommitIdentity} commit -m \"Change {this.stagedFile} and {this.committedFile}\"");
            this.GitShouldSucceed("log -1 --name-only --format=").ShouldContain(this.stagedFile, this.committedFile);
            File.AppendAllText(this.Enlistment.GetVirtualPathTo(this.unstagedFile), Environment.NewLine + ModifiedText);
            string statusBefore = this.Status();
            statusBefore.ShouldContain(" M " + this.unstagedFile, " D " + this.deletedFile, "?? " + this.createdFile);

            Stopwatch stopwatch = Stopwatch.StartNew();
            string output = this.Enlistment.SparseIndex("--disable");
            stopwatch.Stop();

            output.ShouldContain("Adding all", "The sparse index is off.", "0 sparse-directory entries");
            output.ShouldNotContain(ignoreCase: false, "Run 'gvfs mount'", "Expanding the");
            TestContext.Progress.WriteLine($"gvfs sparse-index --disable: {stopwatch.ElapsedMilliseconds} ms, index entries -> {GVFSHelpers.IndexHeaderEntryCount(this.Enlistment)}");

            // The mount that widened the cone to every top-level directory wrote the cone file itself.
            int topLevelDirectories = this.HeadBlobs().Keys.Where(path => path.Contains('/')).Select(path => path.Substring(0, path.IndexOf('/'))).Distinct(StringComparer.Ordinal).Count();
            this.AllMountLogs().Split('\n').ShouldContain(line => line.Contains("ConeWiden {") && line.Contains("\"PathCount\":" + topLevelDirectories + ",") && line.Contains("\"Result\":\"Applied\""));
            this.MountLogsShouldNotReportAConeFileChange();
            this.SparseIndexShouldBeOffAndTheEnlistmentShouldWork(statusBefore);
        }

        [TestCase]
        [Order(5)]
        public void DisableWorksWhileTheEnlistmentIsNotMounted()
        {
            this.GitShouldSucceed($"add -- {this.unstagedFile}");
            string statusBefore = this.Status();
            statusBefore.ShouldContain("M  " + this.unstagedFile);
            this.Enlistment.SparseIndex("--enable").ShouldContain("The sparse index is on.");
            (GVFSHelpers.IndexHeaderEntryCount(this.Enlistment) < this.headEntryCount).ShouldBeTrue("The index on disk is not sparse");
            this.Enlistment.UnmountGVFS();

            string output = this.Enlistment.SparseIndex("--disable");

            output.ShouldContain("Expanding the", "The sparse index is off.", "Run 'gvfs mount'");
            this.Enlistment.IsMounted().ShouldBeFalse("The verb mounted an enlistment that was not mounted");
            this.Enlistment.MountGVFS();
            this.SparseIndexShouldBeOffAndTheEnlistmentShouldWork(statusBefore);
        }

        [TestCase]
        [Order(6)]
        public void EnableReportsAnApplyThatTheMountRefuses()
        {
            string faultFile = Path.Combine(this.Enlistment.EnlistmentRoot, "cone-request-faults.txt");
            File.WriteAllText(faultFile, "ConeApply F\n");
            Environment.SetEnvironmentVariable(FaultFileEnvironmentVariable, faultFile);
            try
            {
                string output = this.Enlistment.SparseIndex("--enable", shouldSucceed: false);

                output.ShouldContain(
                    "Error: The sparse index is on, but the mount did not collapse the index. The mount replied 'F'.",
                    "To turn the sparse index off again, run 'gvfs sparse-index --disable'.");
                this.GitShouldSucceed("config --get gvfs.auto-sparse-index").Trim().ShouldEqual("true");
                File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeTrue("Enable did not write the state file before the mount");
                GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldEqual(this.headEntryCount, "The refused apply changed the index");

                // A refused widen stops disable before it turns anything off.
                File.WriteAllText(faultFile, "ConeWiden F\n");
                this.Enlistment.SparseIndex("--disable", shouldSucceed: false).ShouldContain(
                    "Error: The mount did not make the index full. The mount replied 'F'.",
                    "Nothing was turned off.");
                this.GitShouldSucceed("config --get gvfs.auto-sparse-index").Trim().ShouldEqual("true");
                this.Enlistment.IsMounted().ShouldBeTrue("The refused widen unmounted the enlistment");
                File.Delete(faultFile);

                // A config file that Git cannot change stops disable after the index is full, with
                // the flag still on. A second run finishes it.
                string configLock = this.Enlistment.GetDotGitPath("config.lock");
                File.WriteAllText(configLock, string.Empty);
                try
                {
                    this.Enlistment.SparseIndex("--disable", shouldSucceed: false).ShouldContain(
                        "Error: Cannot remove index.sparse",
                        "Run 'gvfs sparse-index --disable' again.");
                }
                finally
                {
                    File.Delete(configLock);
                }

                this.GitShouldSucceed("config --get gvfs.auto-sparse-index").Trim().ShouldEqual("true");
                File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeTrue("The stopped disable deleted the state file before the settings");
                this.Enlistment.SparseIndex("--status").ShouldContain("gvfs.auto-sparse-index: true", "not mounted", "Sparse index (recorded by 'gvfs sparse-index'): on");
                this.Enlistment.SparseIndex("--disable").ShouldContain("The sparse index is off.", "Run 'gvfs mount'");
                File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("The second disable did not delete the state file");
                this.Enlistment.MountGVFS();
            }
            finally
            {
                Environment.SetEnvironmentVariable(FaultFileEnvironmentVariable, null);
                File.Delete(faultFile);
            }

            this.SettingsShouldBeUnset();
        }

        private static string ParentDirectory(string path)
        {
            return path.Substring(0, path.LastIndexOf('/'));
        }

        private void SettingsShouldBeUnset()
        {
            foreach (string setting in Settings)
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "config --get " + setting).Output.Trim().ShouldEqual(string.Empty, setting + " is set");
            }
        }

        private void SparseIndexShouldBeOffAndTheEnlistmentShouldWork(string expectedStatus)
        {
            this.SettingsShouldBeUnset();
            File.Exists(this.SparseCheckoutPath).ShouldBeFalse("The verb did not delete the cone file");
            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("The verb did not delete the state file");
            this.Enlistment.IsMounted().ShouldBeTrue();

            // Each sparse-directory entry stands for the files of its directory, so a full index
            // has one entry for each file of HEAD. The test changed files, but added none to the index.
            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldEqual(this.headEntryCount, "The index on disk is not full");
            this.Status().ShouldEqual(expectedStatus);
            this.FilesShouldHaveTheirContent(this.unstagedFile);
            this.GitShouldSucceed("show HEAD:" + this.committedFile).ShouldContain(ModifiedText);
            this.Enlistment.SparseIndex("--status").ShouldContain("gvfs.auto-sparse-index: false", "full: no sparse-directory entries", "does not manage the sparse-index cone");
        }

        /// <summary>
        /// Check that every file of HEAD, other than the deleted file and
        /// <paramref name="changedFiles"/>, has its content in HEAD, that each changed file has the
        /// text that the test added, and that the created and deleted files are as the test left them.
        /// </summary>
        private void FilesShouldHaveTheirContent(params string[] changedFiles)
        {
            HashSet<string> notInHead = new HashSet<string>(changedFiles.Concat(new[] { this.deletedFile }), StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> headBlobs = this.HeadBlobs();
            List<string> unchanged = headBlobs.Keys.Where(path => !notInHead.Contains(path)).ToList();
            for (int start = 0; start < unchanged.Count; start += 50)
            {
                List<string> chunk = unchanged.Skip(start).Take(50).ToList();
                string[] hashes = this.GitShouldSucceed("hash-object -- " + string.Join(" ", chunk.Select(path => "\"" + path + "\"")))
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Trim())
                    .ToArray();
                hashes.Length.ShouldEqual(chunk.Count);
                for (int i = 0; i < chunk.Count; i++)
                {
                    hashes[i].ShouldEqual(headBlobs[chunk[i]], $"{chunk[i]} does not have its content in HEAD");
                }
            }

            foreach (string path in changedFiles)
            {
                File.ReadAllText(this.Enlistment.GetVirtualPathTo(path)).ShouldContain(ModifiedText);
            }

            File.ReadAllText(this.Enlistment.GetVirtualPathTo(this.createdFile)).ShouldEqual(CreatedText);
            File.Exists(this.Enlistment.GetVirtualPathTo(this.deletedFile)).ShouldBeFalse("The deleted file came back");
        }

        // The blobs of HEAD by path. A gitlink is not a blob, and the repository has none.
        private Dictionary<string, string> HeadBlobs()
        {
            return this.GitShouldSucceed("-c core.quotepath=false ls-tree -r HEAD")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('\t'))
                .ToDictionary(parts => parts[1].Trim(), parts => parts[0].Split(' ')[2], StringComparer.Ordinal);
        }

        private string Status()
        {
            return this.GitShouldSucceed("-c core.quotepath=false status --porcelain --untracked-files=all");
        }

        private IEnumerable<string> MountLogFiles()
        {
            return Directory.GetFiles(this.Enlistment.GVFSLogsRoot, "gvfs_mount_process_*.log").OrderByDescending(File.GetLastWriteTimeUtc);
        }

        private string ReadNewestMountLog()
        {
            return GVFSHelpers.ReadAllTextFromWriteLockedFile(this.MountLogFiles().First());
        }

        private string AllMountLogs()
        {
            return string.Join(Environment.NewLine, this.MountLogFiles().Select(GVFSHelpers.ReadAllTextFromWriteLockedFile));
        }

        private void MountLogsShouldNotReportAConeFileChange()
        {
            this.AllMountLogs().ShouldNotContain(ignoreCase: false, "ConeFileChangedOutsideGVFS");
        }

        private string GitShouldSucceed(string command)
        {
            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command);
            result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}");
            return result.Output;
        }
    }
}
