using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ProcessResult = GVFS.FunctionalTests.Tools.ProcessResult;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    /// <summary>
    /// Functional tests for linked worktrees and the sparse index, for a Git that reports
    /// <c>feature: vfs-sparse-index</c>. The sparse index does not support linked worktrees yet:
    /// <c>gvfs sparse-index --enable</c> refuses while they exist, and the hooks stop
    /// <c>git worktree add</c> while the sparse index is on. The tests share one enlistment and
    /// run in order.
    /// </summary>
    /// <remarks>
    /// <see cref="WorktreeTests"/> covers the stop of <c>git worktree add</c> with a Git that does
    /// not support the sparse index.
    /// </remarks>
    [TestFixture]
    public class AutoSparseIndexWorktreeTests : TestsWithEnlistmentPerFixture
    {
        private const string SparseIndexFeature = "feature: vfs-sparse-index";
        private const string CommitIdentity = "-c user.name=Test -c user.email=test@example.com";
        private const string BypassGVFS = "-c core.virtualfilesystem= -c core.hookspath=";
        private const string RootOnlyCone = "/*\n!/*/\n";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private static readonly string[] EnableSettings =
        {
            "gvfs.auto-sparse-index",
            "core.sparseCheckout",
            "core.sparseCheckoutCone",
            "index.sparse",
        };

        private readonly List<string> worktreePaths = new List<string>();

        // Files three or more levels deep, each in a different top-level directory
        private List<string> deepFiles;
        private int headEntryCount;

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
            this.deepFiles.Count.ShouldBeAtLeast(1, "HEAD has no deep files");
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
        [Order(2)]
        public void EnableRefusesWhileALinkedWorktreeExists()
        {
            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("The sparse index is on before the test");
            Worktree worktree = this.AddWorktree("before-enable");

            string refusal = this.Enlistment.SparseIndex("--enable", shouldSucceed: false);

            refusal.ShouldContain("has linked worktrees (1)", "remove the linked worktrees first, or wait for worktree support", "Nothing was changed.");
            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("Enable wrote the state file");
            this.GitShouldSucceed(this.Enlistment.RepoRoot, "config --get gvfs.auto-sparse-index", allowExitCode1: true).Trim().ShouldEqual(string.Empty);
            this.WorktreeShouldBeMounted(worktree);

            this.RemoveWorktree(worktree);
            this.Enlistment.SparseIndex("--enable").ShouldContain("The sparse index is on.");
            this.PrimarySparseIndexShouldBeOn();
        }

        [TestCase]
        [Order(3)]
        public void WorktreeAddStopsWhileTheSparseIndexIsOn()
        {
            this.PrimarySparseIndexShouldBeOn();
            string path = Path.Combine(this.Enlistment.EnlistmentRoot, "wt-while-on");

            ProcessResult add = GitHelpers.InvokeGitAgainstGVFSRepo(this.Enlistment.RepoRoot, $"worktree add -b sparse-index-while-on \"{path}\"");

            add.ExitCode.ShouldNotEqual(0, "git worktree add ran while the sparse index is on");
            add.Errors.ShouldContain("stopped 'git worktree add', because the sparse index is on", "run 'gvfs sparse-index --disable' in the primary enlistment first");
            Directory.Exists(path).ShouldBeFalse("git worktree add created the worktree");
            this.GitShouldSucceed(this.Enlistment.RepoRoot, "branch --list sparse-index-while-on").Trim().ShouldEqual(string.Empty);
            this.LinkedWorktreeCount().ShouldEqual(0);
            this.GitShouldSucceed(this.Enlistment.RepoRoot, "worktree prune");
        }

        /// <summary>
        /// Git can add a worktree while the sparse index is on when the hooks do not run, for
        /// example with a VFS for Git version that did not stop the add. Such a worktree has a copy
        /// of the cone file and a sparse index. The test creates that state by hand. It runs first,
        /// because the by-hand collapse needs the skip-worktree bits of a new clone.
        /// </summary>
        [TestCase]
        [Order(1)]
        public void AWorktreeWithASparseIndexIsMadeFullByDisableInTheWorktree()
        {
            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("The sparse index is on before the test");
            Worktree removed = this.AddWorktree("removed-while-on");
            Worktree worktree = this.AddWorktree("sparse-from-before");
            GVFSProcess removedGVFS = this.CreateWorktreeGVFSProcess(removed);
            GVFSProcess worktreeGVFS = this.CreateWorktreeGVFSProcess(worktree);
            removedGVFS.Unmount();
            worktreeGVFS.Unmount();
            this.Enlistment.UnmountGVFS();

            this.TurnOnTheSparseIndexByHand();
            string worktreeIndex = Path.Combine(worktree.GitDir, "index");
            string worktreeProjection = Path.Combine(worktree.GitDir, GVFSTestConfig.DotGVFSRoot, "GVFS_projection");
            string sparseIndexCopy = Path.Combine(this.Enlistment.EnlistmentRoot, "sparse-worktree-index-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(worktree.GitDir, "info"));
            File.Copy(this.Enlistment.GetDotGitPath("info", "sparse-checkout"), Path.Combine(worktree.GitDir, "info", "sparse-checkout"), overwrite: true);
            this.GitShouldSucceed(worktree.Path, $"{BypassGVFS} -c sparse.expectFilesOutsideOfPatterns=true update-index --force-write-index");
            (GVFSHelpers.IndexHeaderEntryCount(worktreeIndex) < this.headEntryCount).ShouldBeTrue("The worktree index is not sparse");
            File.Copy(worktreeIndex, worktreeProjection, overwrite: true);
            File.Copy(worktreeIndex, sparseIndexCopy);

            this.Enlistment.MountGVFS();
            removedGVFS.Mount();
            worktreeGVFS.Mount();

            // The sparse index is on in the primary, but only the primary writes a projection seed.
            string[] worktreeMountLogs = Directory.GetFiles(Path.Combine(worktree.GitDir, GVFSTestConfig.DotGVFSRoot, "logs"), "gvfs_mount_process_*.log");
            worktreeMountLogs.Length.ShouldBeAtLeast(1, "The worktree mount wrote no mount log");
            worktreeMountLogs.Select(GVFSHelpers.ReadAllTextFromWriteLockedFile).ShouldNotContain(log => log.Contains("ProjectionSeed"));

            // While the sparse index is on, the other worktree subcommands run, and the add also
            // stops in a linked worktree.
            this.LinkedWorktreeCount().ShouldEqual(2);
            this.RemoveWorktree(removed);
            string nestedPath = Path.Combine(this.Enlistment.EnlistmentRoot, "wt-from-worktree");
            ProcessResult nestedAdd = GitHelpers.InvokeGitAgainstGVFSRepo(worktree.Path, $"worktree add --detach \"{nestedPath}\"");
            nestedAdd.ExitCode.ShouldNotEqual(0, "git worktree add ran in a linked worktree while the sparse index is on");
            nestedAdd.Errors.ShouldContain("stopped 'git worktree add', because the sparse index is on");
            Directory.Exists(nestedPath).ShouldBeFalse("git worktree add created the worktree");
            worktreeGVFS.SparseIndex("--disable", shouldSucceed: false).ShouldContain("The sparse index is on in the primary enlistment", "Nothing was changed.");

            this.Enlistment.SparseIndex("--disable").ShouldContain("The sparse index is off.", $"'{worktree.Path}' still has a sparse index");
            this.Enlistment.SparseIndex("--disable").ShouldContain("The sparse index is already off.", $"'{worktree.Path}' still has a sparse index");

            string pendingPath = Path.Combine(worktree.GitDir, GVFSTestConfig.DotGVFSRoot, "ConeChangePending");
            File.WriteAllText(pendingPath, string.Empty);
            worktreeGVFS.SparseIndex("--disable", shouldSucceed: true).ShouldContain("Deleting the cone-mode sparse-checkout file", "The index of the linked worktree is full.");
            GVFSHelpers.IndexHeaderEntryCount(worktreeIndex).ShouldEqual(this.headEntryCount, "The worktree index is not full");
            File.Exists(Path.Combine(worktree.GitDir, "info", "sparse-checkout")).ShouldBeFalse("The worktree has a cone file");
            File.Exists(pendingPath).ShouldBeFalse("The worktree has a pending file");
            File.Exists(Path.Combine(worktree.GitDir, GVFSTestConfig.DotGVFSRoot, "SparseIndexMismatch")).ShouldBeFalse("The worktree has a mismatch file");
            this.WorktreeShouldBeMounted(worktree);
            this.WorkInTheWorktree(worktree, this.deepFiles[0]);

            worktreeGVFS.Unmount();
            worktreeGVFS.Mount();
            this.GitShouldSucceed(worktree.Path, "status --porcelain").Trim().ShouldEqual(string.Empty);
            worktreeGVFS.SparseIndex("--disable", shouldSucceed: true).ShouldContain("already full");

            // A sparse persisted projection with a full index is not "already full": the next
            // mount would use it.
            worktreeGVFS.Unmount();
            File.Copy(sparseIndexCopy, worktreeProjection, overwrite: true);
            File.Delete(sparseIndexCopy);
            worktreeGVFS.SparseIndex("--disable", shouldSucceed: true).ShouldContain("The index of the linked worktree is full. Run 'gvfs mount'");
            File.Exists(worktreeProjection).ShouldBeFalse("The worktree has a sparse persisted projection");
            worktreeGVFS.Mount();
            this.GitShouldSucceed(worktree.Path, "status --porcelain").Trim().ShouldEqual(string.Empty);

            this.Enlistment.SparseIndex("--disable").ShouldNotContain(ignoreCase: false, "still has a sparse index");
            this.RemoveWorktree(worktree);

            this.Enlistment.SparseIndex("--status").ShouldContain("Settings: agree with the record");
        }

        /// <summary>
        /// Turn on the sparse index of the unmounted primary as <c>gvfs sparse-index --enable</c>
        /// does, which refuses while linked worktrees exist: the settings, the state file, a
        /// root-only cone, and a collapsed index, also as the persisted projection.
        /// </summary>
        private void TurnOnTheSparseIndexByHand()
        {
            foreach (string setting in EnableSettings)
            {
                this.GitShouldSucceed(this.Enlistment.RepoRoot, $"-c core.hookspath= config {setting} true");
            }

            GVFSHelpers.WriteSparseIndexStateFile(this.Enlistment);
            File.WriteAllText(this.Enlistment.GetDotGitPath("info", "sparse-checkout"), RootOnlyCone, Utf8NoBom);
            this.GitShouldSucceed(this.Enlistment.RepoRoot, $"{BypassGVFS} -c sparse.expectFilesOutsideOfPatterns=true update-index --force-write-index");
            this.PrimarySparseIndexShouldBeOn();
            File.Copy(this.Enlistment.GetDotGitPath("index"), Path.Combine(this.Enlistment.DotGVFSRoot, "GVFS_projection"), overwrite: true);
        }

        private void PrimarySparseIndexShouldBeOn()
        {
            File.ReadAllText(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).Trim().ShouldEqual("on", "The sparse index is not on");
            int entryCount = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);
            (entryCount < this.headEntryCount).ShouldBeTrue($"The primary index is not sparse: {entryCount} of {this.headEntryCount} entries");
        }

        private int LinkedWorktreeCount()
        {
            return this.GitShouldSucceed(this.Enlistment.RepoRoot, "worktree list --porcelain")
                .Split('\n')
                .Count(line => line.StartsWith("worktree ", StringComparison.Ordinal)) - 1;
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
            GVFSHelpers.IndexHeaderEntryCount(Path.Combine(worktree.GitDir, "index")).ShouldEqual(this.headEntryCount, "The new worktree index is not full");
            return worktree;
        }

        private void RemoveWorktree(Worktree worktree)
        {
            this.GitShouldSucceed(this.Enlistment.RepoRoot, $"worktree remove \"{worktree.Path}\"");
            Directory.Exists(worktree.Path).ShouldBeFalse("git worktree remove did not delete the worktree");
            this.worktreePaths.Remove(worktree.Path);
        }

        /// <summary>
        /// Edit, add, and commit a file in the worktree. The commands must succeed without a stop
        /// of the hooks.
        /// </summary>
        private void WorkInTheWorktree(Worktree worktree, string file)
        {
            File.AppendAllText(Path.Combine(worktree.Path, file.Replace('/', Path.DirectorySeparatorChar)), Environment.NewLine + "changed in the worktree");

            ProcessResult add = GitHelpers.InvokeGitAgainstGVFSRepo(worktree.Path, $"add -- {file}");
            add.ExitCode.ShouldEqual(0, add.Errors);
            add.Errors.ShouldNotContain(ignoreCase: false, "VFS for Git stopped", "do not agree");
            this.GitShouldSucceed(worktree.Path, "diff --cached --name-only").Trim().ShouldEqual(file);

            this.GitShouldSucceed(worktree.Path, $"{CommitIdentity} commit -m \"Change {file}\"");
            this.GitShouldSucceed(worktree.Path, "status --porcelain").Trim().ShouldEqual(string.Empty, "The worktree is not clean after the commit");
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

        private string GitShouldSucceed(string workingDirectory, string command, bool allowExitCode1 = false)
        {
            ProcessResult result = GitHelpers.InvokeGitAgainstGVFSRepo(workingDirectory, command);
            if (!(allowExitCode1 && result.ExitCode == 1))
            {
                result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}");
            }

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
