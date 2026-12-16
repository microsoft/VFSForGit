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
    /// Functional tests for <c>gvfs clone --sparse-index</c>. Each test clones its own enlistment.
    /// </summary>
    /// <remarks>
    /// The tests with the sparse index need a Git that reports <c>feature: vfs-sparse-index</c>.
    /// With another Git, the refusal test runs instead.
    /// </remarks>
    [TestFixture]
    [NonParallelizable]
    public class CloneWithSparseIndexTests
    {
        private const string SparseIndexFeature = "feature: vfs-sparse-index";
        private const string RootOnlyCone = "/*\n!/*/\n";
        private const string CommitIdentity = "-c user.name=Test -c user.email=test@example.com";
        private const string ModifiedText = "modified by the test";
        private const int GVFSGenericError = 3;

        private static readonly string[] Settings =
        {
            "gvfs.auto-sparse-index",
            "core.sparseCheckout",
            "core.sparseCheckoutCone",
            "index.sparse",
        };

        private bool gitSupportsSparseIndex;

        [OneTimeSetUp]
        public void ReadTheGitFeatures()
        {
            this.gitSupportsSparseIndex = GitProcess.Invoke(Environment.CurrentDirectory, "version --build-options").Contains(SparseIndexFeature);
        }

        [TestCase]
        public void CloneWithoutTheOptionLeavesTheSparseIndexOff()
        {
            GVFSFunctionalTestEnlistment enlistment = GVFSFunctionalTestEnlistment.ForNewClone(GVFSTestConfig.PathToGVFS);
            try
            {
                Stopwatch stopwatch = Stopwatch.StartNew();
                string output = enlistment.Clone(skipPrefetch: true, options: null);
                stopwatch.Stop();

                output.ShouldNotContain(ignoreCase: true, "Sparse Index");
                File.Exists(GVFSHelpers.SparseIndexStateFilePath(enlistment)).ShouldBeFalse("A clone without the option wrote the sparse-index state file");
                File.Exists(enlistment.GetDotGitPath("info", "sparse-checkout")).ShouldBeFalse("A clone without the option wrote a sparse-checkout file");
                foreach (string setting in Settings)
                {
                    GitProcess.InvokeProcess(enlistment.RepoRoot, "config --get " + setting).ExitCode.ShouldEqual(1, setting + " is set");
                }

                int headFiles = HeadFiles(enlistment).Count;
                int entries = GVFSHelpers.IndexHeaderEntryCount(enlistment);
                TestContext.Progress.WriteLine($"gvfs clone: {stopwatch.ElapsedMilliseconds} ms, index entries {entries}, HEAD files {headFiles}");
                entries.ShouldEqual(headFiles, "A clone without the option does not have a full index");
            }
            finally
            {
                enlistment.UnmountAndDeleteAll();
            }
        }

        [TestCase]
        public void CloneWithTheOptionHasASparseIndexFromTheStart()
        {
            this.SkipWithoutGitSupport();

            GVFSFunctionalTestEnlistment enlistment = GVFSFunctionalTestEnlistment.ForNewClone(GVFSTestConfig.PathToGVFS);
            try
            {
                Stopwatch stopwatch = Stopwatch.StartNew();
                string output = enlistment.Clone(skipPrefetch: true, options: "--sparse-index");
                stopwatch.Stop();

                output.ShouldContain("Sparse Index: On", "The sparse index is on. The index has ");
                enlistment.IsMounted().ShouldBeTrue("The clone did not mount");
                int entries = this.TheSparseIndexShouldBeOnWithTheRootOnlyCone(enlistment);
                TestContext.Progress.WriteLine($"gvfs clone --sparse-index: {stopwatch.ElapsedMilliseconds} ms, index entries {entries}");

                this.TheEnlistmentShouldWorkWithTheSparseIndex(enlistment, editAndCommit: true);
            }
            finally
            {
                enlistment.UnmountAndDeleteAll();
            }
        }

        [TestCase]
        public void CloneWithTheOptionAndNoMountMountsWithTheSparseIndex()
        {
            this.SkipWithoutGitSupport();

            GVFSFunctionalTestEnlistment enlistment = GVFSFunctionalTestEnlistment.ForNewClone(GVFSTestConfig.PathToGVFS);
            try
            {
                string output = enlistment.Clone(skipPrefetch: true, options: "--sparse-index --no-mount");

                output.ShouldContain("The sparse index is on.", "gvfs mount");
                enlistment.IsMounted().ShouldBeFalse("The clone mounted with --no-mount");
                this.TheSparseIndexShouldBeOnWithTheRootOnlyCone(enlistment);

                enlistment.MountGVFS();
                this.TheEnlistmentShouldWorkWithTheSparseIndex(enlistment, editAndCommit: false);
            }
            finally
            {
                enlistment.UnmountAndDeleteAll();
            }
        }

        [TestCase]
        public void CloneWithTheOptionRefusesAGitWithoutTheFeatureBeforeItCreatesTheEnlistment()
        {
            if (this.gitSupportsSparseIndex)
            {
                Assert.Ignore("This git reports 'feature: vfs-sparse-index'. The other tests of this fixture cover that git.");
            }

            string enlistmentRoot = GVFSFunctionalTestEnlistment.GetUniqueEnlistmentRoot();
            try
            {
                ProcessStartInfo processInfo = new ProcessStartInfo(GVFSTestConfig.PathToGVFS);
                processInfo.Arguments =
                    $"clone \"{GVFSTestConfig.RepoToClone}\" \"{enlistmentRoot}\" --local-cache-path \"{Path.Combine(enlistmentRoot, ".gvfsCache")}\" " +
                    "--sparse-index --no-mount --no-prefetch";
                processInfo.WindowStyle = ProcessWindowStyle.Hidden;
                processInfo.CreateNoWindow = true;
                processInfo.UseShellExecute = false;
                processInfo.RedirectStandardOutput = true;
                processInfo.RedirectStandardError = true;

                ProcessResult result = ProcessHelper.Run(processInfo);

                result.ExitCode.ShouldEqual(GVFSGenericError, result.Output + result.Errors);
                (result.Output + result.Errors).ShouldContain(
                    "The Git that VFS for Git runs ('",
                    "', version ",
                    "does not report '" + SparseIndexFeature + "'",
                    "run the command without '--sparse-index'",
                    "Nothing was cloned.");
                Directory.Exists(enlistmentRoot).ShouldBeFalse("The refused clone created the enlistment folder");
            }
            finally
            {
                RepositoryHelpers.DeleteTestDirectory(enlistmentRoot);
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

        private void SkipWithoutGitSupport()
        {
            if (!this.gitSupportsSparseIndex)
            {
                Assert.Ignore("This git does not report 'feature: vfs-sparse-index'. CloneWithTheOptionRefusesAGitWithoutTheFeatureBeforeItCreatesTheEnlistment covers that git.");
            }
        }

        /// <summary>
        /// Check what a clone with the sparse index leaves before a Git command runs in it: the
        /// state file, the settings, the root-only cone file, an index with one entry for each
        /// entry of the root tree, and the branch and the cache of the clone options. Return the
        /// entry count of the index.
        /// </summary>
        private int TheSparseIndexShouldBeOnWithTheRootOnlyCone(GVFSFunctionalTestEnlistment enlistment)
        {
            File.ReadAllText(GVFSHelpers.SparseIndexStateFilePath(enlistment)).Trim().ShouldEqual("on");
            foreach (string setting in Settings)
            {
                GitProcess.Invoke(enlistment.RepoRoot, "-c core.hookspath= config --get " + setting).Trim().ShouldEqual("true", setting);
            }

            File.ReadAllText(enlistment.GetDotGitPath("info", "sparse-checkout")).ShouldEqual(RootOnlyCone);

            // The header, not 'git ls-files': Git collapses a full index in memory when it reads it.
            // With the root-only cone, the index has one entry for each entry of the root tree.
            int entries = GVFSHelpers.IndexHeaderEntryCount(enlistment);
            int rootTreeEntries = GitProcess.Invoke(enlistment.RepoRoot, "-c core.hookspath= ls-tree --name-only HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            entries.ShouldEqual(rootTreeEntries, $"The index on disk is not collapsed to the root-only cone: {entries} entries, the root tree has {rootTreeEntries}");

            // The other options of the clone still apply.
            GitProcess.Invoke(enlistment.RepoRoot, "-c core.hookspath= symbolic-ref --short HEAD").Trim().ShouldEqual(enlistment.Commitish);
            string persistedCacheRoot = GVFSHelpers.GetPersistedLocalCacheRoot(enlistment.DotGVFSRoot).ShouldNotBeNull();
            string expectedCacheRoot = Path.GetFullPath(enlistment.LocalCacheRoot).TrimEnd(Path.DirectorySeparatorChar);
            string.Equals(Path.GetFullPath(persistedCacheRoot).TrimEnd(Path.DirectorySeparatorChar), expectedCacheRoot, StringComparison.OrdinalIgnoreCase)
                .ShouldBeTrue($"The enlistment uses the cache '{persistedCacheRoot}', not the cache of --local-cache-path '{expectedCacheRoot}'");
            return entries;
        }

        private void TheEnlistmentShouldWorkWithTheSparseIndex(GVFSFunctionalTestEnlistment enlistment, bool editAndCommit)
        {
            enlistment.SparseIndex("--status").ShouldContain(
                "Sparse index (recorded by 'gvfs sparse-index'): on",
                "Settings: agree with the record",
                "supports the sparse index",
                "sparse: ",
                "mounted, manages the sparse-index cone");

            // The projection expands the sparse-directory entries, so the working tree has every file of HEAD.
            HashSet<string> headFiles = HeadFiles(enlistment);
            string dotGit = Path.Combine(enlistment.RepoRoot, ".git") + Path.DirectorySeparatorChar;
            HashSet<string> workingTreeFiles = new HashSet<string>(
                Directory.EnumerateFiles(enlistment.RepoRoot, "*", SearchOption.AllDirectories)
                    .Where(path => !path.StartsWith(dotGit, StringComparison.OrdinalIgnoreCase))
                    .Select(path => path.Substring(enlistment.RepoRoot.Length + 1).Replace(Path.DirectorySeparatorChar, '/')),
                StringComparer.Ordinal);
            headFiles.Except(workingTreeFiles).ShouldBeEmpty("Files of HEAD that are not in the working tree");
            workingTreeFiles.Except(headFiles).ShouldBeEmpty("Files in the working tree that are not in HEAD");

            GitShouldSucceed(enlistment, "status --porcelain").Trim().ShouldEqual(string.Empty, "git status is not clean");

            if (editAndCommit)
            {
                string deepFile = headFiles.First(path => path.Count(character => character == '/') >= 2 && !path.Contains(' '));
                File.AppendAllText(enlistment.GetVirtualPathTo(deepFile), Environment.NewLine + ModifiedText);
                GitShouldSucceed(enlistment, $"add -- {deepFile}");
                GitShouldSucceed(enlistment, $"{CommitIdentity} commit -m \"Change a file outside the cone\"");
                GitShouldSucceed(enlistment, "status --porcelain").Trim().ShouldEqual(string.Empty, "git status is not clean after the commit");
                GitShouldSucceed(enlistment, $"show HEAD:{deepFile}").ShouldContain(ModifiedText);
                int entries = GVFSHelpers.IndexHeaderEntryCount(enlistment);
                (entries < headFiles.Count).ShouldBeTrue($"The index on disk is not sparse after the commit: {entries} entries, HEAD has {headFiles.Count} files");
            }
        }
    }
}
