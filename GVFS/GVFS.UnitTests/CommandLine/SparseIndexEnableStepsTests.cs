using GVFS.CommandLine;
using GVFS.Common.Git;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System.Linq;

namespace GVFS.UnitTests.CommandLine
{
    [TestFixture]
    public class SparseIndexEnableStepsTests
    {
        // The command of GitProcess.SetInLocalConfig for one setting.
        private const string SetConeModeCommand = "config --local  \"core.sparsecheckoutcone\" \"true\"";

        [TestCase]
        public void SetSettingsSetsTheFlagFirstAndEveryGitSettingToTrue()
        {
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult("config --local", () => new GitProcess.Result(string.Empty, string.Empty, 0), matchPrefix: true);

            using (MockTracer tracer = new MockTracer())
            {
                SparseIndexEnableSteps.SetSettings(tracer, git).ShouldBeNull();
            }

            git.CommandsRun.ShouldMatchInOrder(
                "config --local  \"gvfs.auto-sparse-index\" \"true\"",
                "config --local  \"core.sparsecheckout\" \"true\"",
                SetConeModeCommand,
                "config --local  \"index.sparse\" \"true\"");
        }

        [TestCase]
        public void SetSettingsStopsAtTheFirstSettingThatFailsAndNamesIt()
        {
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult("config --local", () => new GitProcess.Result(string.Empty, string.Empty, 0), matchPrefix: true);
            git.SetExpectedCommandResult(SetConeModeCommand, () => new GitProcess.Result(string.Empty, "error: could not lock config file", 255));

            using (MockTracer tracer = new MockTracer())
            {
                SparseIndexEnableSteps.SetSettings(tracer, git).ShouldEqual("Cannot set core.sparsecheckoutcone: error: could not lock config file");
                tracer.RelatedErrorEvents.Count.ShouldEqual(1);
            }

            git.CommandsRun.Count.ShouldEqual(3);
            git.CommandsRun.Last().ShouldEqual(SetConeModeCommand);
        }
    }
}
