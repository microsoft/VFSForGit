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
            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("The sparse index is on before the test");
            Worktree worktree = this.AddWorktree("before-enable");

            this.Enlistment.SparseIndex("--enable").ShouldContain("The sparse index is on.");

            this.PrimarySparseIndexShouldBeOn();
            this.WorktreeShouldBeMounted(worktree);
            this.WorktreeShouldUseAFullIndex(worktree);
            PrimaryState primary = this.ReadPrimaryState();
            this.WorkInTheWorktree(worktree, this.deepFiles[0]);
            this.RemoveWorktree(worktree);
            this.ReadPrimaryState().ShouldEqual(primary);
        }

        [TestCase]
        [Order(2)]
        public void AWorktreeThatIsAddedWhileTheSparseIndexIsOnUsesAFullIndex()
        {
            this.PrimarySparseIndexShouldBeOn();
            PrimaryState primary = this.ReadPrimaryState();

            // 'git worktree add' copies the cone file of the primary, and the GVFS hook copies the
            // sparse index of the primary.
            Worktree worktree = this.AddWorktree("while-on");

            this.WorktreeShouldUseAFullIndex(worktree);
            this.WorkInTheWorktree(worktree, this.deepFiles[1]);
            this.RemoveWorktree(worktree);
            this.ReadPrimaryState().ShouldEqual(primary);
        }

        [TestCase]
        [Order(3)]
        public void DisableInALinkedWorktreeMakesASparseWorktreeIndexFull()
        {
            this.PrimarySparseIndexShouldBeOn();
            PrimaryState primary = this.ReadPrimaryState();
            Worktree worktree = this.AddWorktree("sparse-copy");
            GVFSProcess worktreeGVFS = this.CreateWorktreeGVFSProcess(worktree);

            // The test gives the worktree the sparse index of the primary, also as the persisted
            // projection, as an earlier build or a hand change can leave it.
            worktreeGVFS.Unmount();
            File.Copy(this.Enlistment.GetDotGitPath("index"), Path.Combine(worktree.GitDir, "index"), overwrite: true);
            File.Copy(this.Enlistment.GetDotGitPath("index"), Path.Combine(worktree.GitDir, GVFSTestConfig.DotGVFSRoot, "GVFS_projection"), overwrite: true);
            worktreeGVFS.TryMount(out string mountOutput).ShouldBeFalse("The worktree mounted with a sparse index");
            mountOutput.ShouldContain("linked worktree contains the sparse-directory entry", "run 'gvfs sparse-index --disable' in the worktree");

            worktreeGVFS.SparseIndex("--disable", shouldSucceed: true).ShouldContain("The index of the linked worktree is full.");
            worktreeGVFS.Mount();

            this.WorktreeShouldUseAFullIndex(worktree);
            this.WorkInTheWorktree(worktree, this.deepFiles[2]);
            this.RemoveWorktree(worktree);
            this.ReadPrimaryState().ShouldEqual(primary);
        }

        [TestCase]
        [Order(4)]
        public void DisableWithALinkedWorktreeDoesNotChangeTheWorktree()
        {
            this.PrimarySparseIndexShouldBeOn();
            Worktree worktree = this.AddWorktree("before-disable");

            this.Enlistment.SparseIndex("--disable").ShouldContain("The sparse index is off.");

            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("Disable did not delete the state file");
            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldEqual(this.headEntryCount, "Disable did not make the primary index full");
            this.WorktreeShouldBeMounted(worktree);
            PrimaryState primary = this.ReadPrimaryState();
            this.WorkInTheWorktree(worktree, this.deepFiles[2]);

            // The worktree also mounts again after the change of the primary.
            GVFSProcess worktreeGVFS = this.CreateWorktreeGVFSProcess(worktree);
            worktreeGVFS.Unmount();
            worktreeGVFS.Mount();
            this.WorktreeShouldUseAFullIndex(worktree);
            this.RemoveWorktree(worktree);
            this.ReadPrimaryState().ShouldEqual(primary);
        }

        private void PrimarySparseIndexShouldBeOn()
        {
            File.ReadAllText(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).Trim().ShouldEqual("on", "The sparse index is not on");
            int entryCount = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);
            (entryCount < this.headEntryCount).ShouldBeTrue($"The primary index is not sparse: {entryCount} of {this.headEntryCount} entries");
        }

        private PrimaryState ReadPrimaryState()
        {
            string statePath = GVFSHelpers.SparseIndexStateFilePath(this.Enlistment);
            return new PrimaryState(
                File.Exists(this.SparseCheckoutPath) ? File.ReadAllText(this.SparseCheckoutPath) : null,
                GVFSHelpers.IndexHeaderEntryCount(this.Enlistment),
                File.Exists(statePath) ? File.ReadAllText(statePath) : null,
                this.GitShouldSucceed(this.Enlistment.RepoRoot, "status --porcelain"));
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
        /// Edit, add, and commit a file in the worktree. The commands must succeed without a stop
        /// of the hooks, and the worktree mount must not manage a cone.
        /// </summary>
        private void WorkInTheWorktree(Worktree worktree, string file)
        {
            File.AppendAllText(Path.Combine(worktree.Path, file.Replace('/', Path.DirectorySeparatorChar)), Environment.NewLine + "changed in the worktree");

            ProcessResult add = GitHelpers.InvokeGitAgainstGVFSRepo(worktree.Path, $"add -- {file}");
            add.ExitCode.ShouldEqual(0, add.Errors);
            add.Errors.ShouldNotContain(ignoreCase: false, ConeManagementPrefix, "VFS for Git stopped");
            this.GitShouldSucceed(worktree.Path, "diff --cached --name-only").Trim().ShouldEqual(file);

            this.GitShouldSucceed(worktree.Path, $"{CommitIdentity} commit -m \"Change {file}\"");
            this.GitShouldSucceed(worktree.Path, "status --porcelain").Trim().ShouldEqual(string.Empty, "The worktree is not clean after the commit");
            this.GitShouldSucceed(worktree.Path, "log -1 --name-only --format=").Trim().ShouldEqual(file);
            GVFSHelpers.IndexHeaderEntryCount(Path.Combine(worktree.GitDir, "index")).ShouldEqual(this.headEntryCount, "The worktree index is not full after the commit");
            this.WorktreeMountLogsShouldHaveNoConeEvents(worktree);
        }

        private void WorktreeMountLogsShouldHaveNoConeEvents(Worktree worktree)
        {
            string[] logs = Directory.GetFiles(Path.Combine(worktree.GitDir, GVFSTestConfig.DotGVFSRoot, "logs"), "gvfs_mount_process_*.log");
            logs.ShouldBeNonEmpty();
            foreach (string log in logs)
            {
                using (FileStream stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(stream))
                {
                    reader.ReadToEnd().ShouldNotContain(ignoreCase: false, "\"Area\":\"AutoSparseIndexConeManager\"");
                }
            }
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

        private sealed record PrimaryState(string Cone, int IndexEntryCount, string StateFile, string Status);
    }
}
