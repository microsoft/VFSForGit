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
    /// Functional tests for the sparse-index state file of an enlistment that does not use the
    /// sparse index. They do not need a Git with the sparse-index feature, so the PR validation
    /// build runs them. The tests share one enlistment and run in order.
    /// </summary>
    /// <remarks>
    /// <see cref="AutoSparseIndexSettingsDriftTests"/> covers an enlistment with the sparse index on.
    /// </remarks>
    [TestFixture]
    public class SparseIndexSettingsDriftTests : TestsWithEnlistmentPerFixture
    {
        private const string AutoSparseIndexConfig = "gvfs.auto-sparse-index";
        private const string CommitIdentity = "-c user.name=Test -c user.email=test@example.com";
        private const string ModifiedText = "modified by the test";
        private const string DoNotAgree = "The sparse-index settings do not agree.";
        private const string HandSetFlag = "gvfs.auto-sparse-index is true, but the sparse index is off for this enlistment.";

        private static readonly Dictionary<string, string> OptionalLocks = new Dictionary<string, string>
        {
            // The test runner turns optional locks off, so "git status" does not take the GVFS
            // lock unless the test turns them on again.
            { "GIT_OPTIONAL_LOCKS", "1" },
        };

        private string[] deepFiles;

        [OneTimeSetUp]
        public void SelectFiles()
        {
            this.deepFiles = this.GitShouldSucceed("-c core.quotepath=false ls-tree -r --name-only HEAD")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(path => path.Trim())
                .Where(path => path.Count(character => character == '/') >= 2 && !path.Contains(' '))
                .GroupBy(path => path.Substring(0, path.IndexOf('/')), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .Take(2)
                .ToArray();
            this.deepFiles.Length.ShouldEqual(2, "HEAD has too few top-level directories with deep files");
        }

        [TestCase]
        [Order(1)]
        public void AnEnlistmentWithoutTheSparseIndexWorksAsBefore()
        {
            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("A new clone has a sparse-index state file");
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "config --get " + AutoSparseIndexConfig).Output.Trim().ShouldEqual(string.Empty);

            File.AppendAllText(this.Enlistment.GetVirtualPathTo(this.deepFiles[0]), Environment.NewLine + ModifiedText);
            ProcessResult status = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "status --porcelain", OptionalLocks);
            ProcessResult add = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "add -- " + this.deepFiles[0]);
            ProcessResult commit = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"{CommitIdentity} commit -m \"Change {this.deepFiles[0]}\"");

            foreach (ProcessResult result in new[] { status, add, commit })
            {
                result.ExitCode.ShouldEqual(0, result.Errors);
                (result.Output + result.Errors).ShouldNotContain(ignoreCase: false, DoNotAgree, "VFS for Git stopped");
            }

            this.GitShouldSucceed("log -1 --name-only --format=").ShouldContain(this.deepFiles[0]);
            this.Enlistment.Status().ShouldNotContain(ignoreCase: false, "Sparse index");
            this.Enlistment.SparseIndex("--status").ShouldContain(
                "Sparse index (recorded by 'gvfs sparse-index'): off",
                "Settings: agree with the record");
        }

        [TestCase]
        [Order(2)]
        public void AFlagThatIsSetByHandStopsIndexWritersAndTheMountUntilItIsRemoved()
        {
            string file = this.deepFiles[1];
            File.AppendAllText(this.Enlistment.GetVirtualPathTo(file), Environment.NewLine + ModifiedText);
            this.GitShouldSucceed($"config --local {AutoSparseIndexConfig} true");

            // A read-only command runs, and it warns.
            ProcessResult status = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "status --porcelain", OptionalLocks);
            status.ExitCode.ShouldEqual(0, status.Errors);
            status.Output.ShouldContain(" M " + file);
            status.Errors.ShouldContain("Warning: " + DoNotAgree, HandSetFlag);

            // A command that writes the index stops before Git runs, and the change stays.
            ProcessResult add = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "add -- " + file);
            add.ExitCode.ShouldNotEqual(0, "git add was not stopped");
            (add.Output + add.Errors).ShouldContain($"Error: VFS for Git stopped 'git add', because the sparse-index settings do not agree.", HandSetFlag, "'git config --unset gvfs.auto-sparse-index'");
            this.GitShouldSucceed("diff --cached --name-only").Trim().ShouldEqual(string.Empty, "The stopped git add staged a file");
            File.ReadAllText(this.Enlistment.GetVirtualPathTo(file)).ShouldContain(ModifiedText);

            this.Enlistment.Status().ShouldContain("Sparse index: off", "Sparse-index settings: do not agree. " + HandSetFlag);
            this.Enlistment.SparseIndex("--status").ShouldContain("Settings: do not agree with the record. " + HandSetFlag);

            // The mount does not start with settings that do not agree. With a Git without the
            // feature, the Git check of the mount comes first, and its error names the same flag.
            this.Enlistment.UnmountGVFS();
            this.Enlistment.TryMountGVFS(out string mountOutput).ShouldBeFalse("The mount started with a flag that was set by hand: " + mountOutput);
            mountOutput.ShouldContain("gvfs.auto-sparse-index is true", "gvfs sparse-index --disable");
            if (GitProcess.Invoke(this.Enlistment.RepoRoot, "version --build-options").Contains("feature: vfs-sparse-index"))
            {
                mountOutput.ShouldContain(HandSetFlag, "'gvfs sparse-index --enable'", "'git config --unset gvfs.auto-sparse-index'");
            }

            // Remove the flag again, so that the settings agree.
            this.GitShouldSucceed($"config --local --unset {AutoSparseIndexConfig}");
            this.Enlistment.MountGVFS();

            this.GitShouldSucceed("add -- " + file);
            this.GitShouldSucceed("diff --cached --name-only").ShouldContain(file);
            ProcessResult statusAfter = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "status --porcelain", OptionalLocks);
            statusAfter.ExitCode.ShouldEqual(0, statusAfter.Errors);
            statusAfter.Errors.ShouldNotContain(ignoreCase: false, DoNotAgree);
            this.Enlistment.Status().ShouldNotContain(ignoreCase: false, "Sparse index");
            File.Exists(GVFSHelpers.SparseIndexStateFilePath(this.Enlistment)).ShouldBeFalse("Nothing turned the sparse index on");
        }

        private string GitShouldSucceed(string command)
        {
            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command);
            result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}");
            return result.Output;
        }
    }
}
