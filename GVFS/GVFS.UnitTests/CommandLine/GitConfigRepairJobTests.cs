using GVFS.Common.Git;
using GVFS.RepairJobs;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System.Collections.Generic;

namespace GVFS.UnitTests.CommandLine
{
    [TestFixture]
    public class GitConfigRepairJobTests
    {
        private const string OriginUrlName = "remote.origin.url";
        private const string ListLocalCommand = "config --list --local -z";
        private const string ReaderError = "The local config 'mock:\\path\\src\\.git\\config' does not exist.";

        [TestCase]
        public void ASetOriginUrlIsNotAnIssue()
        {
            List<string> messages = new List<string>();
            MockGitProcess git = new MockGitProcess();

            GitConfigRepairJob.CheckOriginUrl(CreateReader("mock://repo"), git, messages, out string originUrl)
                .ShouldEqual(RepairJob.IssueType.None);

            originUrl.ShouldEqual("mock://repo");
            messages.ShouldBeEmpty();
            git.CommandsRun.ShouldBeEmpty();
        }

        [TestCase]
        public void AValuelessOriginUrlIsNotAnIssue()
        {
            List<string> messages = new List<string>();

            GitConfigRepairJob.CheckOriginUrl(CreateReader(null), new MockGitProcess(), messages, out string originUrl)
                .ShouldEqual(RepairJob.IssueType.None);

            originUrl.ShouldEqual(string.Empty);
            messages.ShouldBeEmpty();
        }

        [TestCase]
        public void AnUnsetOriginUrlCannotBeFixed()
        {
            List<string> messages = new List<string>();

            GitConfigRepairJob.CheckOriginUrl(
                TestGitConfigReader.FromLocalValues(null, new Dictionary<string, string>()), new MockGitProcess(), messages, out string _)
                .ShouldEqual(RepairJob.IssueType.CantFix);

            messages.ShouldMatchInOrder("Remote 'origin' is not configured for this repo. You can fix this by running 'git remote add origin <repourl>'");
        }

        [TestCase]
        public void AReaderFailureUsesTheValueThatGitReads()
        {
            List<string> messages = new List<string>();
            MockGitProcess git = CreateGit("remote.origin.url\nmock://first\0remote.origin.url\nmock://repo\0", string.Empty, GitProcess.Result.SuccessCode);

            GitConfigRepairJob.CheckOriginUrl(CreateFailingReader(), git, messages, out string originUrl)
                .ShouldEqual(RepairJob.IssueType.None);

            originUrl.ShouldEqual("mock://repo");
            messages.ShouldBeEmpty();
            git.CommandsRun.ShouldMatchInOrder(ListLocalCommand);
        }

        [TestCase]
        public void AReaderFailureWithoutTheKeyInGitCannotBeFixed()
        {
            List<string> messages = new List<string>();
            MockGitProcess git = CreateGit("core.bare\nfalse\0", string.Empty, GitProcess.Result.SuccessCode);

            GitConfigRepairJob.CheckOriginUrl(CreateFailingReader(), git, messages, out string _)
                .ShouldEqual(RepairJob.IssueType.CantFix);

            messages.ShouldMatchInOrder("Remote 'origin' is not configured for this repo. You can fix this by running 'git remote add origin <repourl>'");
        }

        [TestCase]
        public void AGitFailureOutsideARepositoryCannotBeFixed()
        {
            List<string> messages = new List<string>();
            MockGitProcess git = CreateGit(string.Empty, "fatal: --local can only be used inside a git repository\n", 128);

            GitConfigRepairJob.CheckOriginUrl(CreateFailingReader(), git, messages, out string _)
                .ShouldEqual(RepairJob.IssueType.CantFix);

            messages.ShouldMatchInOrder("An issue was found that may be a side-effect of other issues. Fix them with 'gvfs repair --confirm' then 'gvfs repair' again.");
        }

        [TestCase]
        public void AnotherGitFailureIsFixable()
        {
            List<string> messages = new List<string>();
            MockGitProcess git = CreateGit(string.Empty, "fatal: bad config line 1 in file .git/config\n", 128);

            GitConfigRepairJob.CheckOriginUrl(CreateFailingReader(), git, messages, out string _)
                .ShouldEqual(RepairJob.IssueType.Fixable);

            messages.Count.ShouldEqual(1);
            messages[0].ShouldContain("Could not read origin url: ", "bad config line 1");
        }

        private static GitConfigReader CreateReader(string originUrl)
        {
            return TestGitConfigReader.FromLocalValues(null, new Dictionary<string, string> { { OriginUrlName, originUrl } });
        }

        private static GitConfigReader CreateFailingReader()
        {
            return TestGitConfigReader.FromLocalValues(null, new Dictionary<string, string>(), ReaderError);
        }

        private static MockGitProcess CreateGit(string output, string errors, int exitCode)
        {
            MockGitProcess git = new MockGitProcess(new MockTracer(), delay => { });
            git.SetExpectedCommandResult(ListLocalCommand, () => new GitProcess.Result(output, errors, exitCode));
            return git;
        }
    }
}
