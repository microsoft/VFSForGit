using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    /// <summary>
    /// Compares local-only reads of <see cref="GitConfigReader"/> and of enlistments with
    /// <c>git config --local &lt;name&gt;</c> on a repository that has a linked worktree. The repository
    /// path and the values are non-ASCII, so the libgit2 cases also check the UTF-8 marshalling of
    /// the real git2.dll.
    /// </summary>
    [TestFixture]
    public class GitConfigLocalReadsTests
    {
        private const string NonAsciiDirectory = "caf\u00e9_\u65e5\u672c";
        private const string OriginUrl = "https://example.com/caf\u00e9/\u65e5\u672c";
        private const string IncludedOriginUrl = "https://example.com/included";
        private const string EnlistmentId = "enlistment-\u00fc";
        private const string PrimaryMountId = "primary-mount-\u00fc";
        private const string WorktreeMountId = "worktree-mount-\u65e5\u672c";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        [TestCase(false)]
        [TestCase(true)]
        public void ScopedReadsInALinkedWorktreeMatchGit(bool listWithGit)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using Repository repository = Repository.Create(configuration);
                using MockTracer tracer = new MockTracer();
                GitConfigReader reader = CreateReader(tracer, repository.Worktree, listWithGit);

                foreach (string name in new[] { "remote.origin.url", GVFSConstants.GitConfig.EnlistmentId, GVFSConstants.GitConfig.MountId })
                {
                    reader.TryGetString(GitConfigScope.Local, name, out string value, out string error).ShouldBeTrue(error);
                    value.ShouldEqual(GitValue(repository.WorktreeRoot, "--local", name), name);
                }

                reader.TryGetString(GitConfigScope.Worktree, GVFSConstants.GitConfig.MountId, out string mountId, out string worktreeError)
                    .ShouldBeTrue(worktreeError);
                mountId.ShouldEqual(GitValue(repository.WorktreeRoot, "--worktree", GVFSConstants.GitConfig.MountId));

                // The expected values, so that a git change cannot make both sides wrong.
                GitValue(repository.WorktreeRoot, "--local", "remote.origin.url").ShouldEqual(OriginUrl);
                GitValue(repository.WorktreeRoot, "--local", GVFSConstants.GitConfig.MountId).ShouldEqual(PrimaryMountId);
                mountId.ShouldEqual(WorktreeMountId);
                tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldEqual(listWithGit);
            });
        }

        [TestCase]
        public void EnlistmentsReadTheSharedOriginUrlAndEnlistmentId()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using Repository repository = Repository.Create(configuration);

                GVFSEnlistment primary = new GVFSEnlistment(repository.EnlistmentRoot, repoUrl: null, repository.GitPath, authentication: null);
                GVFSEnlistment worktree = GVFSEnlistment.CreateForWorktree(
                    repository.EnlistmentRoot, repository.GitPath, authentication: null, repository.WorktreeInfo);

                primary.RepoUrl.ShouldEqual(GitValue(repository.PrimaryRoot, "--local", "remote.origin.url"));
                worktree.RepoUrl.ShouldEqual(GitValue(repository.WorktreeRoot, "--local", "remote.origin.url"));
                worktree.RepoUrl.ShouldEqual(OriginUrl);
                primary.GetEnlistmentId().ShouldEqual(GitValue(repository.PrimaryRoot, "--local", GVFSConstants.GitConfig.EnlistmentId));
                primary.GetEnlistmentId().ShouldEqual(EnlistmentId);
            });
        }

        [TestCase]
        public void EnlistmentConstructorsReadWithGitWhenLibGit2CannotOpenTheRepository()
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedLibGit2Config configuration = new IsolatedLibGit2Config();
                using Repository repository = Repository.Create(configuration);

                // Git supports this repository extension, and libgit2 does not.
                RunGit(repository.PrimaryRoot, "config", "--local", "core.repositoryformatversion", "1").ExitCode.ShouldEqual(0);
                RunGit(repository.PrimaryRoot, "config", "--local", "extensions.partialClone", "origin").ExitCode.ShouldEqual(0);
                LibGit2Repo.TryListLocalConfig(NullTracer.Instance, repository.PrimaryRoot, out _, out string libGit2Error)
                    .ShouldBeFalse("libgit2 must fail to open the repository for this test");
                LibGit2Repo.TryListLocalConfig(NullTracer.Instance, repository.WorktreeRoot, out _, out _)
                    .ShouldBeFalse("libgit2 must fail to open the worktree for this test");

                GVFSEnlistment primary = new GVFSEnlistment(repository.EnlistmentRoot, repoUrl: null, repository.GitPath, authentication: null);
                GVFSEnlistment worktree = GVFSEnlistment.CreateFromDirectory(repository.WorktreeRoot, repository.GitPath, authentication: null);

                primary.RepoUrl.ShouldEqual(OriginUrl, libGit2Error);
                worktree.IsWorktree.ShouldBeTrue();
                worktree.RepoUrl.ShouldEqual(OriginUrl, libGit2Error);
            });
        }

        private static GitConfigReader CreateReader(ITracer tracer, GVFSEnlistment enlistment, bool listWithGit)
        {
            GitConfigReader.TryListConfigEntries failingLibGit2 =
                (GitConfigScope? scope, string configFile, out Dictionary<string, List<string>> entries, out string error) =>
                {
                    entries = null;
                    error = "The test lists with git.exe.";
                    return false;
                };
            return new GitConfigReader(
                tracer,
                GitConfigReader.CreateLibGit2Backend(tracer, enlistment.WorkingDirectoryBackingRoot, requiresRepository: true),
                GitConfigReader.CreateGitBackend(tracer, enlistment, requiresRepository: true),
                listWithGit ? failingLibGit2 : GitConfigReader.CreateLibGit2ListBackend(tracer, enlistment),
                GitConfigReader.CreateGitListBackend(tracer, enlistment),
                new Hashtable());
        }

        /// <summary>
        /// Returns the value that <c>git config &lt;scope&gt; &lt;name&gt;</c> prints, or null when git
        /// reports that the key is unset.
        /// </summary>
        private static string GitValue(string workingDirectory, string scope, string name)
        {
            GitResult result = RunGit(workingDirectory, "config", scope, name);
            if (result.ExitCode == 1 && result.Errors.Length == 0)
            {
                return null;
            }

            result.ExitCode.ShouldEqual(0, result.Errors);
            return result.Output.TrimEnd('\n');
        }

        private static GitResult RunGit(string workingDirectory, params string[] arguments)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(GVFS.FunctionalTests.Properties.Settings.Default.PathToGit)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom,
            };
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using Process process = Process.Start(startInfo);
            string output = process.StandardOutput.ReadToEnd();
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return new GitResult(process.ExitCode, output, errors);
        }

        private sealed record GitResult(int ExitCode, string Output, string Errors);

        /// <summary>
        /// A repository under a non-ASCII path, with a linked worktree. The shared config has a non-ASCII
        /// origin URL, an enlistment ID, a mount ID, and an include that sets another origin URL, which
        /// <c>git config --local</c> ignores. The worktree has its own mount ID in config.worktree.
        /// </summary>
        private sealed class Repository : System.IDisposable
        {
            private string root;

            public string EnlistmentRoot { get; private set; }

            public string PrimaryRoot { get; private set; }

            public string WorktreeRoot { get; private set; }

            public string GitPath { get; private set; }

            public GVFSEnlistment.WorktreeInfo WorktreeInfo { get; private set; }

            public GVFSEnlistment Worktree { get; private set; }

            public static Repository Create(IsolatedLibGit2Config configuration)
            {
                string root = Path.Combine(configuration.Directory, NonAsciiDirectory);
                string enlistmentRoot = Path.Combine(root, "enlistment");
                string primaryRoot = Path.Combine(enlistmentRoot, "src");
                string worktreeRoot = Path.Combine(root, "wt");
                Directory.CreateDirectory(primaryRoot);
                RunGit(primaryRoot, "init", "-q").ExitCode.ShouldEqual(0);
                RunGit(primaryRoot, "-c", "user.name=test", "-c", "user.email=test@example.com", "commit", "-q", "--allow-empty", "-m", "initial")
                    .ExitCode.ShouldEqual(0);
                RunGit(primaryRoot, "worktree", "add", "-q", "--detach", worktreeRoot).ExitCode.ShouldEqual(0);

                string dotGit = Path.Combine(primaryRoot, ".git");
                File.AppendAllText(
                    Path.Combine(dotGit, "config"),
                    "[extensions]\n\tworktreeConfig = true\n" +
                    "[remote \"origin\"]\n\turl = " + OriginUrl + "\n" +
                    "[gvfs]\n\tenlistment-id = " + EnlistmentId + "\n\tmount-id = " + PrimaryMountId + "\n" +
                    "[include]\n\tpath = inc.cfg\n",
                    Utf8NoBom);
                File.WriteAllText(Path.Combine(dotGit, "inc.cfg"), "[remote \"origin\"]\n\turl = " + IncludedOriginUrl + "\n", Utf8NoBom);

                GVFSEnlistment.WorktreeInfo worktreeInfo = GVFSEnlistment.TryGetWorktreeInfo(worktreeRoot);
                worktreeInfo.ShouldNotBeNull();
                File.WriteAllText(
                    Path.Combine(worktreeInfo.WorktreeGitDir, GVFSConstants.DotGit.WorktreeConfigName),
                    "[gvfs]\n\tmount-id = " + WorktreeMountId + "\n",
                    Utf8NoBom);

                string gitPath = GVFS.FunctionalTests.Properties.Settings.Default.PathToGit;
                return new Repository
                {
                    root = root,
                    EnlistmentRoot = enlistmentRoot,
                    PrimaryRoot = primaryRoot,
                    WorktreeRoot = worktreeRoot,
                    GitPath = gitPath,
                    WorktreeInfo = worktreeInfo,
                    Worktree = GVFSEnlistment.CreateForWorktree(enlistmentRoot, gitPath, authentication: null, worktreeInfo, repoUrl: "https://example.com/repo"),
                };
            }

            /// <summary>
            /// Git writes object files as read-only, so the isolated directory cannot be deleted until
            /// the attribute is removed.
            /// </summary>
            public void Dispose()
            {
                foreach (string file in Directory.EnumerateFiles(this.root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
            }
        }
    }
}
