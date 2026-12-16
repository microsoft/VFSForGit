using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ProcessResult = GVFS.FunctionalTests.Tools.ProcessResult;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    /// <summary>
    /// Functional tests for linked worktrees of an enlistment that uses the sparse index. A linked
    /// worktree never uses the sparse index: it keeps a full index, and <c>gvfs sparse-index</c>
    /// changes only the primary enlistment. The tests share one enlistment and run in order.
    /// </summary>
    /// <remarks>
    /// <see cref="WorktreeTests"/> covers a linked worktree with a Git that does not support the
    /// sparse index.
    /// </remarks>
    [TestFixture]
    public class AutoSparseIndexWorktreeTests : TestsWithEnlistmentPerFixture
    {
        private const string SparseIndexFeature = "feature: vfs-sparse-index";
        private const string CommitIdentity = "-c user.name=Test -c user.email=test@example.com";
        private const string ConeManagementPrefix = "gvfs cone-management: ";

        private static readonly string[] SparseIndexSettings =
        {
            "gvfs.auto-sparse-index",
            "core.sparseCheckoutCone",
            "index.sparse",
        };

        private readonly List<string> worktreePaths = new List<string>();

        // Files three or more levels deep, each in a different top-level directory
        private List<string> deepFiles;
        private int headEntryCount;

        private string SparseCheckoutPath => this.Enlistment.GetDotGitPath("info", "sparse-checkout");

        [OneTimeSetUp]
        public void SelectFiles()
        {
            string buildOptions = GitProcess.Invoke(this.Enlistment.RepoRoot, "version --build-options");
            if (!buildOptions.Contains(SparseIndexFeature))
            {
                Assert.Ignore("This git does not report 'feature: vfs-sparse-index'. WorktreeTests cover a worktree with that git.");
            }

            List<string> headFiles = this.GitShouldSucceed(this.Enlistment.RepoRoot, "-c core.quotepath=false ls-tree -r --name-only HEAD")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(path => path.Trim())
                .ToList();
            this.headEntryCount = headFiles.Count;
            this.deepFiles = headFiles
                .Where(path => path.Count(character => character == '/') >= 2 && !path.Contains(' '))
                .GroupBy(path => path.Substring(0, path.IndexOf('/')), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            this.deepFiles.Count.ShouldBeAtLeast(3, "HEAD has too few top-level directories with deep files");
        }

        [OneTimeTearDown]
        public void RemoveWorktrees()
        {
            // Best effort, so that a failed test does not leave a mounted worktree.
            foreach (string worktreePath in this.worktreePaths)
            {
                GitHelpers.InvokeGitAgainstGVFSRepo(this.Enlistment.RepoRoot, $"worktree remove --force \"{worktreePath}\"");
            }
        }

        [TestCase]
        [Order(1)]
        public void EnableWithALinkedWorktreeTurnsOnTheSparseIndexOnlyInThePrimary()
        {
            Worktree worktree = this.AddWorktree("before-enable");

            this.Enlistment.SparseIndex("--enable").ShouldContain("The sparse index is on.");

            File.ReadAllText(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).Trim().ShouldEqual("on");
            (GVFSHelpers.IndexHeaderEntryCount(this.Enlistment) < this.headEntryCount).ShouldBeTrue("The primary index is not sparse");
            this.WorktreeShouldBeMounted(worktree);
            this.WorktreeShouldUseAFullIndex(worktree);
            this.WorkInTheWorktree(worktree, this.deepFiles[0]);
            this.RemoveWorktree(worktree);
        }

        [TestCase]
        [Order(2)]
        public void AWorktreeThatIsAddedWhileTheSparseIndexIsOnUsesAFullIndex()
        {
            string primaryCone = File.ReadAllText(this.SparseCheckoutPath);
            int primaryEntryCount = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);
            string primaryStatus = this.GitShouldSucceed(this.Enlistment.RepoRoot, "status --porcelain");

            // 'git worktree add' copies the cone file of the primary, and the GVFS hook copies the
            // sparse index of the primary.
            Worktree worktree = this.AddWorktree("while-on");

            this.WorktreeShouldUseAFullIndex(worktree);
            this.WorkInTheWorktree(worktree, this.deepFiles[1]);
            this.RemoveWorktree(worktree);

            File.ReadAllText(this.SparseCheckoutPath).ShouldEqual(primaryCone, "The worktree changed the cone of the primary");
            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldEqual(primaryEntryCount, "The worktree changed the index of the primary");
            File.ReadAllText(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).Trim().ShouldEqual("on");
            this.GitShouldSucceed(this.Enlistment.RepoRoot, "status --porcelain").ShouldEqual(primaryStatus);
        }

        [TestCase]
        [Order(3)]
        public void DisableWithALinkedWorktreeDoesNotChangeTheWorktree()
        {
            Worktree worktree = this.AddWorktree("before-disable");

            this.Enlistment.SparseIndex("--disable").ShouldContain("The sparse index is off.");

            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("Disable did not delete the state file");
            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldEqual(this.headEntryCount, "Disable did not make the primary index full");
            this.WorktreeShouldBeMounted(worktree);
            this.WorkInTheWorktree(worktree, this.deepFiles[2]);

            // The worktree also mounts again after the change of the primary.
            GVFSProcess worktreeGVFS = this.CreateWorktreeGVFSProcess(worktree);
            worktreeGVFS.Unmount();
            worktreeGVFS.Mount();
            this.WorktreeShouldUseAFullIndex(worktree);
            this.RemoveWorktree(worktree);
        }

        private static int CountFullIndexExpansions(string trace2EventFile)
        {
            File.Exists(trace2EventFile).ShouldBeTrue("git did not write the trace2 file " + trace2EventFile);
            return File.ReadLines(trace2EventFile)
                .Count(line => line.Contains("\"event\":\"region_enter\"") && line.Contains("\"label\":\"ensure_full_index\""));
        }

        private Worktree AddWorktree(string name)
        {
            string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
            Worktree worktree = new Worktree
            {
                Path = Path.Combine(this.Enlistment.EnlistmentRoot, $"wt-{name}-{suffix}"),
                Branch = $"sparse-index-{name}-{suffix}",
            };
            this.worktreePaths.Add(worktree.Path);

            this.GitShouldSucceed(this.Enlistment.RepoRoot, $"worktree add -b {worktree.Branch} \"{worktree.Path}\"");
            this.WorktreeShouldBeMounted(worktree);
            worktree.GitDir = Path.GetFullPath(this.GitShouldSucceed(worktree.Path, "rev-parse --absolute-git-dir").Trim());
            return worktree;
        }

        private void RemoveWorktree(Worktree worktree)
        {
            this.GitShouldSucceed(this.Enlistment.RepoRoot, $"worktree remove \"{worktree.Path}\"");
            Directory.Exists(worktree.Path).ShouldBeFalse("git worktree remove did not delete the worktree");
            this.worktreePaths.Remove(worktree.Path);
        }

        private void WorktreeShouldUseAFullIndex(Worktree worktree)
        {
            GVFSHelpers.IndexHeaderEntryCount(Path.Combine(worktree.GitDir, "index")).ShouldEqual(this.headEntryCount, "The worktree index is not full");
            File.Exists(Path.Combine(worktree.GitDir, "info", "sparse-checkout")).ShouldBeFalse("The worktree has a sparse-checkout file");
            foreach (string setting in SparseIndexSettings)
            {
                this.GitShouldSucceed(worktree.Path, "config --get " + setting).Trim().ShouldEqual("false", setting);
            }

            GVFSProcess worktreeGVFS = this.CreateWorktreeGVFSProcess(worktree);
            worktreeGVFS.Status().ShouldNotContain(ignoreCase: false, "Sparse index");
            worktreeGVFS.SparseIndex("--status", shouldSucceed: false).ShouldContain("A linked worktree does not use the sparse index");
        }

        /// <summary>
        /// Edit, add, and commit a file in the worktree. The commands must succeed without a cone
        /// request, a stop of the hooks, or an expansion of the index.
        /// </summary>
        private void WorkInTheWorktree(Worktree worktree, string file)
        {
            File.AppendAllText(Path.Combine(worktree.Path, file.Replace('/', Path.DirectorySeparatorChar)), Environment.NewLine + "changed in the worktree");

            string trace2EventFile = Path.Combine(this.Enlistment.EnlistmentRoot, $"trace2-{Path.GetFileName(worktree.Path)}.json");
            ProcessResult add = GitProcess.InvokeProcess(worktree.Path, $"add -- {file}", new Dictionary<string, string> { { "GIT_TRACE2_EVENT", trace2EventFile } });
            add.ExitCode.ShouldEqual(0, add.Errors);
            add.Errors.ShouldNotContain(ignoreCase: false, ConeManagementPrefix, "VFS for Git stopped");
            CountFullIndexExpansions(trace2EventFile).ShouldEqual(0, "git expanded the index of the worktree");
            this.GitShouldSucceed(worktree.Path, "diff --cached --name-only").Trim().ShouldEqual(file);

            this.GitShouldSucceed(worktree.Path, $"{CommitIdentity} commit -m \"Change {file}\"");
            this.GitShouldSucceed(worktree.Path, "status --porcelain").Trim().ShouldEqual(string.Empty, "The worktree is not clean after the commit");
            this.GitShouldSucceed(worktree.Path, "log -1 --name-only --format=").Trim().ShouldEqual(file);
            GVFSHelpers.IndexHeaderEntryCount(Path.Combine(worktree.GitDir, "index")).ShouldEqual(this.headEntryCount, "The worktree index is not full after the commit");
        }

        private void WorktreeShouldBeMounted(Worktree worktree)
        {
            string pipeName = GVFSPlatform.Instance.GetNamedPipeName(this.Enlistment.EnlistmentRoot) + GVFSEnlistment.GetWorktreePipeSuffix(worktree.Path);
            using (NamedPipeClient client = new NamedPipeClient(pipeName))
            {
                client.Connect(10000).ShouldBeTrue($"The worktree {worktree.Path} is not mounted");
            }
        }

        private GVFSProcess CreateWorktreeGVFSProcess(Worktree worktree)
        {
            return new GVFSProcess(
                GVFSTestConfig.PathToGVFS,
                worktree.Path,
                Path.Combine(worktree.Path, GVFSTestConfig.DotGVFSRoot),
                this.Enlistment.ServiceName);
        }

        private string GitShouldSucceed(string workingDirectory, string command)
        {
            ProcessResult result = GitHelpers.InvokeGitAgainstGVFSRepo(workingDirectory, command);
            result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}");
            return result.Output;
        }

        private class Worktree
        {
            public string Path { get; set; }

            public string Branch { get; set; }

            public string GitDir { get; set; }
        }
    }
}
