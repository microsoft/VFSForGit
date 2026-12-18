using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GVFS.UnitTests.Git
{
    [TestFixture]
    public class RequiredGitConfigTests
    {
        private const string SetCommandPrefix = "config --file ";
        private const string ConfigLockError = "error: could not lock config file .git/config: File exists";
        private const int ConfigLockFailureCode = 255;

        [TestCase]
        public void AcceptsFailedSharedWriteWhenTheValueIsPresent()
        {
            ConfigListing listing = new ConfigListing(Entries(), Entries("core.autocrlf", "false"));
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult(SetCommandPrefix, () => new GitProcess.Result(string.Empty, ConfigLockError, ConfigLockFailureCode), matchPrefix: true);
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(git);

            string error;
            RequiredGitConfig.TrySetRequiredSettings(enlistment, listing.Reader, CreateAutoCrlfSettings(), out error).ShouldBeTrue(error);

            CountSetCommands(git).ShouldEqual(1);
            git.CommandsRun.Single().ShouldContain("config --file \"" + Path.Combine(enlistment.DotGitRoot, "config") + "\" --replace-all");
        }

        [TestCase]
        public void RetriesFailedSharedWriteUntilItSucceeds()
        {
            int setAttempts = 0;
            ConfigListing listing = new ConfigListing(Entries());
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult(
                SetCommandPrefix,
                () => ++setAttempts == 1
                    ? new GitProcess.Result(string.Empty, ConfigLockError, ConfigLockFailureCode)
                    : new GitProcess.Result(string.Empty, string.Empty, GitProcess.Result.SuccessCode),
                matchPrefix: true);

            string error;
            RequiredGitConfig.TrySetRequiredSettings(new MockGVFSEnlistment(git), listing.Reader, CreateAutoCrlfSettings(), out error).ShouldBeTrue(error);

            CountSetCommands(git).ShouldEqual(2);
        }

        [TestCase]
        public void FailsWhenSharedWriteFailsAndTheValueStaysMissing()
        {
            ConfigListing listing = new ConfigListing(Entries());
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult(SetCommandPrefix, () => new GitProcess.Result(string.Empty, ConfigLockError, ConfigLockFailureCode), matchPrefix: true);

            string error;
            RequiredGitConfig.TrySetRequiredSettings(new MockGVFSEnlistment(git), listing.Reader, CreateAutoCrlfSettings(), out error).ShouldBeFalse();

            error.ShouldContain("core.autocrlf", "could not lock config file");
            CountSetCommands(git).ShouldEqual(RequiredGitConfig.SharedWriteAttempts);
        }

        [TestCase]
        public void RetriesFailedSharedWriteWhenAnotherValueIsAlsoPresent()
        {
            ConfigListing listing = new ConfigListing(Entries("core.autocrlf", "false", "true"));
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult(SetCommandPrefix, () => new GitProcess.Result(string.Empty, ConfigLockError, ConfigLockFailureCode), matchPrefix: true);

            string error;
            RequiredGitConfig.TrySetRequiredSettings(new MockGVFSEnlistment(git), listing.Reader, CreateAutoCrlfSettings(), out error).ShouldBeFalse();

            CountSetCommands(git).ShouldEqual(RequiredGitConfig.SharedWriteAttempts);
        }

        [TestCase]
        public void DoesNotRewriteAPresentSettingWithQuotedSubsection()
        {
            ConfigListing listing = new ConfigListing(Entries("credential.https://dev.azure.com.usehttppath", "true"));
            MockGitProcess git = new MockGitProcess();

            string error;
            RequiredGitConfig.TrySetRequiredSettings(
                new MockGVFSEnlistment(git),
                listing.Reader,
                new Dictionary<string, string> { { "credential.\"https://dev.azure.com\".useHttpPath", "true" } },
                out error).ShouldBeTrue(error);

            git.CommandsRun.ShouldBeEmpty();
            listing.LocalListCount.ShouldEqual(1);
        }

        [TestCase]
        public void RewritesASettingWhoseSubsectionDiffersInCase()
        {
            ConfigListing listing = new ConfigListing(Entries("credential.https://DEV.azure.com.usehttppath", "true"));
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult(SetCommandPrefix, () => new GitProcess.Result(string.Empty, string.Empty, GitProcess.Result.SuccessCode), matchPrefix: true);

            string error;
            RequiredGitConfig.TrySetRequiredSettings(
                new MockGVFSEnlistment(git),
                listing.Reader,
                new Dictionary<string, string> { { "credential.\"https://dev.azure.com\".useHttpPath", "true" } },
                out error).ShouldBeTrue(error);

            git.CommandsRun.Count(command => command.StartsWith(SetCommandPrefix) && command.Contains("--replace-all")).ShouldEqual(1);
        }

        [TestCase]
        public void RewritesASettingWithSeveralValues()
        {
            ConfigListing listing = new ConfigListing(Entries("core.autocrlf", "false", "true"));
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult(SetCommandPrefix, () => new GitProcess.Result(string.Empty, string.Empty, GitProcess.Result.SuccessCode), matchPrefix: true);

            string error;
            RequiredGitConfig.TrySetRequiredSettings(new MockGVFSEnlistment(git), listing.Reader, CreateAutoCrlfSettings(), out error).ShouldBeTrue(error);

            CountSetCommands(git).ShouldEqual(1);
        }

        [TestCase]
        public void RewritesASettingWithoutAValue()
        {
            ConfigListing listing = new ConfigListing(Entries("core.autocrlf", new string[] { null }));
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult(SetCommandPrefix, () => new GitProcess.Result(string.Empty, string.Empty, GitProcess.Result.SuccessCode), matchPrefix: true);

            string error;
            RequiredGitConfig.TrySetRequiredSettings(new MockGVFSEnlistment(git), listing.Reader, CreateAutoCrlfSettings(), out error).ShouldBeTrue(error);

            CountSetCommands(git).ShouldEqual(1);
        }

        [TestCase]
        public void FailsWhenTheLocalConfigCannotBeRead()
        {
            ConfigListing listing = new ConfigListing(localError: "fatal: bad config line 1 in file .git/config");
            MockGitProcess git = new MockGitProcess();

            string error;
            RequiredGitConfig.TrySetRequiredSettings(new MockGVFSEnlistment(git), listing.Reader, CreateAutoCrlfSettings(), out error).ShouldBeFalse();

            error.ShouldContain("Could not read the local git config", "bad config line 1");
            git.CommandsRun.ShouldBeEmpty();
        }

        [TestCase]
        public void RemovesASharedSettingFromTheWorktreeConfigFile()
        {
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(new MockGitProcess());
            ConfigListing listing = new ConfigListing(Entries("core.autocrlf", "false"))
            {
                WorktreeConfigFile = enlistment.WorktreeConfigPath,
                WorktreeConfigEntries = Entries("core.autocrlf", "true"),
            };
            MockGitProcess git = (MockGitProcess)enlistment.CreateGitProcess();
            string unsetCommand = $"config --file \"{enlistment.WorktreeConfigPath}\" --unset-all core.autocrlf";
            git.SetExpectedCommandResult(unsetCommand, () => new GitProcess.Result(string.Empty, string.Empty, GitProcess.Result.SuccessCode));

            string error;
            RequiredGitConfig.TrySetRequiredSettings(enlistment, listing.Reader, CreateAutoCrlfSettings(), out error).ShouldBeTrue(error);

            git.CommandsRun.ShouldMatchInOrder(unsetCommand);
            listing.ListedFiles.ShouldMatchInOrder(enlistment.WorktreeConfigPath);
        }

        [TestCase]
        public void FailsWhenTheWorktreeConfigFileCannotBeRead()
        {
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(new MockGitProcess());
            ConfigListing listing = new ConfigListing(Entries("core.autocrlf", "false"))
            {
                WorktreeConfigFile = enlistment.WorktreeConfigPath,
                WorktreeConfigError = "fatal: bad config line 2",
            };
            MockGitProcess git = (MockGitProcess)enlistment.CreateGitProcess();

            string error;
            RequiredGitConfig.TrySetRequiredSettings(enlistment, listing.Reader, CreateAutoCrlfSettings(), out error).ShouldBeFalse();

            error.ShouldContain(enlistment.WorktreeConfigPath, "bad config line 2");
            git.CommandsRun.ShouldBeEmpty();
        }

        private static Dictionary<string, List<string>> Entries()
        {
            return new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }

        private static Dictionary<string, List<string>> Entries(string name, params string[] values)
        {
            return new Dictionary<string, List<string>>(StringComparer.Ordinal) { { name, values.ToList() } };
        }

        private static Dictionary<string, string> CreateAutoCrlfSettings()
        {
            return new Dictionary<string, string> { { "core.autocrlf", "false" } };
        }

        private static int CountSetCommands(MockGitProcess git)
        {
            return git.CommandsRun.Count(command => command.StartsWith(SetCommandPrefix) && command.Contains("--replace-all \"core.autocrlf\" \"false\""));
        }

        /// <summary>
        /// Lists the local config as <c>localListings</c> in order, and then the last listing again.
        /// A config file lists as empty unless it is <see cref="WorktreeConfigFile"/>.
        /// </summary>
        private sealed class ConfigListing
        {
            private readonly Dictionary<string, List<string>>[] localListings;
            private readonly string localError;
            private int localCount;

            public ConfigListing(params Dictionary<string, List<string>>[] localListings)
            {
                this.localListings = localListings;
            }

            public ConfigListing(string localError)
            {
                this.localError = localError;
            }

            public string WorktreeConfigFile { get; set; }

            public Dictionary<string, List<string>> WorktreeConfigEntries { get; set; }

            public string WorktreeConfigError { get; set; }

            public int LocalListCount => this.localCount;

            public List<string> ListedFiles { get; } = new List<string>();

            public GitConfigReader Reader => TestGitConfigReader.Listing(NullTracer.Instance, this.List, this.List);

            private bool List(GitConfigScope? scope, string configFile, out Dictionary<string, List<string>> entries, out string error)
            {
                error = null;
                if (configFile != null)
                {
                    this.ListedFiles.Add(configFile);
                    if (configFile == this.WorktreeConfigFile && this.WorktreeConfigError != null)
                    {
                        entries = null;
                        error = this.WorktreeConfigError;
                        return false;
                    }

                    entries = configFile == this.WorktreeConfigFile ? this.WorktreeConfigEntries : Entries();
                    return true;
                }

                scope.ShouldEqual(GitConfigScope.Local);
                if (this.localError != null)
                {
                    entries = null;
                    error = this.localError;
                    return false;
                }

                entries = this.localListings[Math.Min(this.localCount++, this.localListings.Length - 1)];
                return true;
            }
        }
    }
}
