using GVFS.FunctionalTests.FileSystemRunners;
using GVFS.FunctionalTests.Should;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    /// <summary>
    /// Functional tests for the projection builds of a mount with the sparse index on: after each
    /// command that moves HEAD, and after a dehydrate that needs a projection build, every file of
    /// HEAD is in the working tree, and git status is clean. The tests write the projection builds
    /// of each command to the test output.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class ProjectionRebuildTests : AutoSparseIndexTestsBase
    {
        private const string CommitIdentity = "-c user.name=Test -c user.email=test@example.com";
        private const string ParseEvent = "] ParseGitIndex (Stop) ";

        private static readonly TimeSpan WaitTime = TimeSpan.FromSeconds(30);

        private readonly FileSystemRunner fileSystem = new SystemIORunner();

        private string baseCommit;

        // Commits on top of the base commit that each change one file outside the cone
        private string otherCommit;
        private string sideCommit;
        private string otherFile;

        [OneTimeSetUp]
        public void CreateCommitsOutsideTheCone()
        {
            this.baseCommit = this.GitShouldSucceed("rev-parse HEAD").Trim();
            List<IGrouping<string, string>> groups = this.GroupByTwoLevelDirectory();
            groups.Count.ShouldBeAtLeast(3, "HEAD has too few directories outside the cone");
            this.otherFile = groups[0].First();
            this.otherCommit = this.CommitBesideTheWorkingTree(this.baseCommit, this.otherFile, "other");
            this.sideCommit = this.CommitBesideTheWorkingTree(this.baseCommit, groups[groups.Count - 1].First(), "side");
        }

        [TearDown]
        public void ReturnToTheBaseCommit()
        {
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "rebase --abort");
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "merge --abort");
            this.GitShouldSucceed("checkout -f --detach " + this.baseCommit);
        }

        [TestCase]
        [Order(1)]
        public void CheckoutToAnotherCommitAndBack()
        {
            this.RunAndCheck("checkout --detach " + this.otherCommit);
            this.TheBuildShouldReadOnlyTheChangedTrees(this.RunAndCheck("checkout --detach " + this.baseCommit));
            this.TheBuildShouldReadOnlyTheChangedTrees(this.RunAndCheck("checkout --detach " + this.otherCommit));
        }

        [TestCase]
        [Order(2)]
        public void ResetHardToAnotherCommitAndBack()
        {
            this.RunAndCheck("reset --hard " + this.otherCommit);
            this.TheBuildShouldReadOnlyTheChangedTrees(this.RunAndCheck("reset --hard " + this.baseCommit));
        }

        [TestCase]
        [Order(3)]
        public void MergeAndRebase()
        {
            this.RunAndCheck("checkout --detach " + this.otherCommit);
            this.RunAndCheck($"{CommitIdentity} merge --no-ff --no-edit {this.sideCommit}");
            this.RunAndCheck("checkout --detach " + this.otherCommit);
            this.RunAndCheck($"{CommitIdentity} rebase {this.sideCommit}");
        }

        [TestCase]
        [Order(4)]
        public void DehydrateThatNeedsAProjectionBuild()
        {
            // The hard reset builds the projection while the file is a modified path, so the
            // projection does not have the file. The dehydrate of the clean file then needs a
            // projection build when the next command releases the GVFS lock.
            string file = this.GroupByTwoLevelDirectory()[1].First();
            File.AppendAllText(this.Enlistment.GetVirtualPathTo(file), Environment.NewLine + "edited outside the cone" + Environment.NewLine);
            this.GitShouldSucceed("add -- " + file);
            DateTimeOffset reset = DateTimeOffset.Now;
            this.RunAndCheck("reset --hard");

            DateTime end = DateTime.UtcNow + WaitTime;
            while (true)
            {
                this.GitShouldSucceed("status --porcelain");
                bool isModifiedPath = GVFSHelpers.GetCurrentModifiedPaths(this.Enlistment, this.fileSystem).Contains(file);
                bool isPlaceholder = ((int)File.GetAttributes(this.Enlistment.GetVirtualPathTo(file)) & FileSystemShouldExtensions.FileAttributeRecallOnDataAccess) != 0;
                bool rebuilt = this.MountLogLines(line => line.Contains("] ConeApply ") && line.Contains("\"ProjectionInvalidatedAtRelease\":true"))
                    .Any(line => EventTime(line) >= reset);
                if (!isModifiedPath && isPlaceholder && rebuilt)
                {
                    break;
                }

                if (DateTime.UtcNow > end)
                {
                    Assert.Fail($"{file} was not dehydrated with a projection build: modified path {isModifiedPath}, placeholder {isPlaceholder}, build at release {rebuilt}");
                }

                Thread.Sleep(250);
            }

            this.ReportBuilds("dehydrate", reset);
            this.TheWorkingTreeShouldBeHead("dehydrate");
        }

        [TestCase]
        [Order(5)]
        public void MountTwice()
        {
            this.RunAndCheck("checkout --detach " + this.otherCommit);
            for (int mount = 1; mount <= 2; mount++)
            {
                DateTimeOffset start = DateTimeOffset.Now;
                this.Enlistment.UnmountGVFS();
                this.Enlistment.MountGVFS();
                this.ReportBuilds($"mount {mount}", start);
                this.TheWorkingTreeShouldBeHead($"mount {mount}");
                this.RunAndCheck("checkout --detach " + this.baseCommit);
                this.RunAndCheck("checkout --detach " + this.otherCommit);
            }
        }

        private static string Field(string line, string name)
        {
            Match match = Regex.Match(line, "\"" + name + "\":(\"[^\"]*\"|[^,}]*)");
            return match.Success ? match.Groups[1].Value.Trim('"') : "-";
        }

        /// <summary>
        /// The command moved HEAD between the base commit and the other commit, which differ in
        /// one file outside the cone. The build must read only the trees above that file, and
        /// reuse the folders of every other tree.
        /// </summary>
        private void TheBuildShouldReadOnlyTheChangedTrees(List<string> builds)
        {
            builds.Count.ShouldEqual(1, "Projection builds of the command");
            int changedTrees = this.otherFile.Count(character => character == '/');
            Field(builds[0], "SparseTreesRead").ShouldEqual(changedTrees.ToString(), builds[0]);
            int.Parse(Field(builds[0], "SparseSubtreesReused")).ShouldBeAtLeast(1, builds[0]);
        }

        private static DateTimeOffset EventTime(string line)
        {
            // "[2026-11-17 14:25:56.6848 -08:00] ParseGitIndex (Stop) {...}"
            int close = line.IndexOf(']');
            return line.StartsWith("[") && close > 0 &&
                DateTimeOffset.TryParse(line.Substring(1, close - 1), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTimeOffset time)
                ? time
                : DateTimeOffset.MinValue;
        }

        private List<string> RunAndCheck(string command)
        {
            DateTimeOffset start = DateTimeOffset.Now;
            Stopwatch stopwatch = Stopwatch.StartNew();
            this.GitShouldSucceed(command);
            stopwatch.Stop();
            TestContext.Progress.WriteLine($"git {command}: {stopwatch.ElapsedMilliseconds} ms");
            List<string> builds = this.ReportBuilds("git " + command, start);
            this.TheWorkingTreeShouldBeHead("git " + command);
            return builds;
        }

        private List<string> ReportBuilds(string label, DateTimeOffset since)
        {
            List<string> builds = this.MountLogLines(line => line.Contains(ParseEvent)).Where(line => EventTime(line) >= since).ToList();
            TestContext.Progress.WriteLine($"  {label}: {builds.Count} projection build(s)");
            foreach (string line in builds)
            {
                TestContext.Progress.WriteLine(
                    $"    duration {Field(line, "DurationMs")} ms, sparse directories {Field(line, "SparseDirectoryCount")}, " +
                    $"trees read {Field(line, "SparseTreesRead")}, subtrees reused {Field(line, "SparseSubtreesReused")}, files added {Field(line, "SparseFilesAdded")}, " +
                    $"expansion {Field(line, "SparseExpansionMilliseconds")} ms");
            }

            return builds;
        }

        private void TheWorkingTreeShouldBeHead(string label)
        {
            HashSet<string> headFiles = new HashSet<string>(
                this.GitShouldSucceed("-c core.quotepath=false ls-tree -r --name-only HEAD")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(path => path.Trim()),
                StringComparer.Ordinal);
            string dotGit = Path.Combine(this.Enlistment.RepoRoot, ".git") + Path.DirectorySeparatorChar;
            HashSet<string> workingTreeFiles = new HashSet<string>(
                Directory.EnumerateFiles(this.Enlistment.RepoRoot, "*", SearchOption.AllDirectories)
                    .Where(path => !path.StartsWith(dotGit, StringComparison.OrdinalIgnoreCase))
                    .Select(path => path.Substring(this.Enlistment.RepoRoot.Length + 1).Replace(Path.DirectorySeparatorChar, '/')),
                StringComparer.Ordinal);
            headFiles.Except(workingTreeFiles).ShouldBeEmpty($"Files of HEAD that are not in the working tree after the {label}");
            workingTreeFiles.Except(headFiles).ShouldBeEmpty($"Files in the working tree that are not in HEAD after the {label}");
            this.GitShouldSucceed("status --porcelain").Trim().ShouldEqual(string.Empty, $"git status is not clean after the {label}");
        }

        /// <summary>
        /// Commit new content for <paramref name="path"/> on top of <paramref name="parent"/> with
        /// a separate index and without the virtual file system, so that the working tree, the
        /// index, and the cone do not change.
        /// </summary>
        private string CommitBesideTheWorkingTree(string parent, string path, string content)
        {
            string indexFile = Path.Combine(this.Enlistment.EnlistmentRoot, "commit-" + Guid.NewGuid().ToString("N") + ".index");
            string plainGit = BypassGVFS + " -c core.sparseCheckout=false -c index.sparse=false";
            Dictionary<string, string> environment = new Dictionary<string, string> { { "GIT_INDEX_FILE", indexFile } };
            try
            {
                this.PlainGitShouldSucceed($"{plainGit} read-tree {parent}", environment);
                string blob;
                using (MemoryStream input = new MemoryStream(Encoding.UTF8.GetBytes(content + "\n")))
                {
                    blob = this.PlainGitShouldSucceed("hash-object -w --no-filters --stdin", environment, input).Trim();
                }

                this.PlainGitShouldSucceed($"{plainGit} update-index --cacheinfo 100644,{blob},{path}", environment);
                string tree = this.PlainGitShouldSucceed($"{plainGit} write-tree", environment).Trim();
                return this.PlainGitShouldSucceed($"{CommitIdentity} {plainGit} commit-tree {tree} -p {parent} -m \"Change {path}\"", environment).Trim();
            }
            finally
            {
                File.Delete(indexFile);
            }
        }

        private string PlainGitShouldSucceed(string command, Dictionary<string, string> environment, Stream input = null)
        {
            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command, environment, input);
            result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}");
            return result.Output;
        }

        private List<string> MountLogLines(Func<string, bool> keep)
        {
            string logs = Path.Combine(this.Enlistment.DotGVFSRoot, "logs");
            string log = Directory.Exists(logs)
                ? Directory.GetFiles(logs, "*mount_process*").OrderBy(File.GetLastWriteTimeUtc).LastOrDefault()
                : null;
            List<string> lines = new List<string>();
            if (log == null)
            {
                return lines;
            }

            using (StreamReader reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (keep(line))
                    {
                        lines.Add(line);
                    }
                }
            }

            return lines;
        }
    }
}
