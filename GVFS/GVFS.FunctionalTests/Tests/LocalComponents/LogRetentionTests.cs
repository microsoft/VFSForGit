using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.FunctionalTests.Properties;
using GVFS.Platform.Windows;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using IsolatedTestProcess = GVFS.FunctionalTests.Tools.IsolatedTestProcess;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    [TestFixture]
    public class LogRetentionTests
    {
        [TestCase("true", "false", true)]
        [TestCase("false", "true", false)]
        [TestCase("invalid", "true", false)]
        public void RepositoryConfigurationOverridesThePreRepositoryValue(string local, string global, bool expected)
        {
            IsolatedTestProcess.Run(() =>
            {
                using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
                string globalPath = Path.Combine(environment.RootDirectory, "global.config");
                File.WriteAllText(globalPath, "[gvfs]\nlog-retention = " + global + "\n");
                Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", globalPath);

                string repository = Path.Combine(environment.RootDirectory, "repo");
                string dotGit = Path.Combine(repository, ".git");
                Directory.CreateDirectory(Path.Combine(dotGit, "objects"));
                Directory.CreateDirectory(Path.Combine(dotGit, "refs", "heads"));
                File.WriteAllText(Path.Combine(dotGit, "HEAD"), "ref: refs/heads/main\n");
                File.WriteAllText(
                    Path.Combine(dotGit, "config"),
                    "[core]\nrepositoryformatversion = 0\nbare = false\n[gvfs]\nlog-retention = " + local + "\n");

                using MockTracer tracer = new MockTracer();
                LogRetentionConfiguration.IsEnabled(
                    tracer, new GitProcess(Settings.Default.PathToGit, repository)).ShouldEqual(expected);
                tracer.RelatedWarningEvents.Count.ShouldEqual(local == "invalid" ? 1 : 0);
                LogRetentionConfiguration.IsEnabled(
                    tracer, new GitProcess(Settings.Default.PathToGit, workingDirectoryRoot: null)).ShouldEqual(global == "true");
            });
        }

        [TestCase("open")]
        [TestCase("append")]
        [TestCase("replace")]
        public void DeletionRechecksIdentityContentsAndWriterState(string change)
        {
            using IsolatedGitEnvironment environment = new IsolatedGitEnvironment();
            string logs = Path.Combine(environment.RootDirectory, "logs");
            Directory.CreateDirectory(logs);
            string path = Path.Combine(logs, "gvfs_clone_20000101_000000.log");
            File.WriteAllText(path, "old");
            using WindowsLogRetentionDirectory directory = new WindowsLogRetentionDirectory(logs);
            LogRetentionFile snapshot = directory.ReadFiles(out int inaccessible).Single();
            inaccessible.ShouldEqual(0);

            if (change == "open")
            {
                using FileStream writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                directory.TryDelete(snapshot, out int error).ShouldEqual(false);
                error.ShouldEqual(32);
                writer.WriteByte(42);
                writer.Flush();
            }
            else
            {
                if (change == "append")
                {
                    File.AppendAllText(path, "changed");
                }
                else
                {
                    File.Move(path, Path.Combine(environment.RootDirectory, "original.log"));
                    File.WriteAllText(path, "new");
                    File.SetLastWriteTimeUtc(path, snapshot.LastWriteTimeUtc);
                }

                directory.TryDelete(snapshot, out int error).ShouldEqual(false);
                error.ShouldEqual(1237);
            }

            File.Exists(path).ShouldEqual(true);
            LogRetentionFile closed = directory.ReadFiles(out inaccessible).Single();
            directory.TryDelete(closed, out int finalError).ShouldEqual(true, "Delete failed: " + finalError);
            File.Exists(path).ShouldEqual(false);
        }
    }
}
