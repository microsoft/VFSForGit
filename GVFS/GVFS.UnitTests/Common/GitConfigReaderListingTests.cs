#nullable enable

using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GitConfigReaderListingTests
    {
        private const string OpenFailureError =
            "Error while listing the local config: Couldn't open repo at mock:\\repo: repository path 'mock:/repo/' is not owned by current user";
        private const string TransientError =
            "Error while listing the local config: could not open 'mock:/repo/.git/config': " +
            "The process cannot access the file because it is being used by another process.";

        private static readonly string ConfigWorktreePath = Path.Combine("mock:", "user name", "config.worktree");

        [TestCase(GitConfigScope.Local)]
        [TestCase(GitConfigScope.Worktree)]
        public void AnEnvironmentThatChangesGitConfigDoesNotChangeALevelListing(GitConfigScope scope)
        {
            using MockTracer tracer = new MockTracer();
            FakeListing libGit2 = FakeListing.Returning("core.bare", "false");
            FakeListing git = FakeListing.Failing("git must not run");
            GitConfigReader reader = TestGitConfigReader.Listing(tracer, libGit2.List, git.List, new Hashtable { { "GIT_CONFIG_COUNT", "1" } });

            reader.TryList(scope, out GitConfigSnapshot snapshot, out string? error).ShouldBeTrue(error);

            snapshot.GetValues("core.bare").ShouldMatchInOrder("false");
            libGit2.Calls.ShouldMatchInOrder(((GitConfigScope?)scope, (string?)null));
            git.Calls.ShouldBeEmpty();
            tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldBeFalse();
        }

        [TestCase]
        public void ALibGit2ListingFailureIsListedWithGitAndTraced()
        {
            using MockTracer tracer = new MockTracer();
            FakeListing git = FakeListing.Returning("core.bare", "false");
            GitConfigReader reader = TestGitConfigReader.Listing(tracer, FakeListing.Failing(OpenFailureError).List, git.List);

            reader.TryList(GitConfigScope.Local, out GitConfigSnapshot snapshot, out string? error).ShouldBeTrue(error);

            snapshot.GetValues("core.bare").ShouldMatchInOrder("false");
            git.Calls.ShouldMatchInOrder(((GitConfigScope?)GitConfigScope.Local, (string?)null));
            int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
            EventMetadata metadata = tracer.RelatedEventMetadata[fallback];
            metadata["ConfigName"].ShouldEqual("--local");
            metadata["Reason"].ShouldEqual("LibGit2Failure");
            metadata["LibGit2Error"].ShouldEqual(OpenFailureError);
        }

        [TestCase]
        public void ATransientLibGit2ListingFailureIsListedWithGit()
        {
            using MockTracer tracer = new MockTracer();
            FakeListing git = FakeListing.Returning("core.bare", "false");
            GitConfigReader reader = TestGitConfigReader.Listing(tracer, FakeListing.Failing(TransientError).List, git.List);

            reader.TryList(GitConfigScope.Local, out GitConfigSnapshot snapshot, out string? error).ShouldBeTrue(error);

            snapshot.GetValues("core.bare").ShouldMatchInOrder("false");
            git.Calls.ShouldMatchInOrder(((GitConfigScope?)GitConfigScope.Local, (string?)null));
            int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
            tracer.RelatedEventMetadata[fallback]["LibGit2Error"].ShouldEqual(TransientError);
        }

        [TestCase]
        public void AGitListingFailureIsReturned()
        {
            using MockTracer tracer = new MockTracer();
            GitConfigReader reader = TestGitConfigReader.Listing(
                tracer, FakeListing.Failing(OpenFailureError).List, FakeListing.Failing("fatal: bad config line 1").List);

            reader.TryList(GitConfigScope.Local, out GitConfigSnapshot _, out string? error).ShouldBeFalse();

            error.ShouldEqual("fatal: bad config line 1");
        }

        [TestCase]
        public void AFileListingTracesOnlyTheFileName()
        {
            using MockTracer tracer = new MockTracer();
            FakeListing git = FakeListing.Returning("core.bare", "false");
            GitConfigReader reader = TestGitConfigReader.Listing(tracer, FakeListing.Failing(OpenFailureError).List, git.List);

            reader.TryListFile(ConfigWorktreePath, out GitConfigSnapshot _, out string? error).ShouldBeTrue(error);

            git.Calls.ShouldMatchInOrder(((GitConfigScope?)null, (string?)ConfigWorktreePath));
            int fallback = tracer.RelatedEventNames.IndexOf("GitConfigReader_ReadWithGit");
            tracer.RelatedEventMetadata[fallback]["ConfigName"].ShouldEqual("--file config.worktree");
        }

        [TestCase]
        public void AnExceptionFromGitIsAListingError()
        {
            using MockTracer tracer = new MockTracer();
            FakeListing git = FakeListing.Throwing(new GitConfigProcessException(new System.ComponentModel.Win32Exception(5, "Access is denied")));
            GitConfigReader reader = TestGitConfigReader.Listing(tracer, FakeListing.Failing(OpenFailureError).List, git.List);

            reader.TryList(GitConfigScope.Worktree, out GitConfigSnapshot _, out string? error).ShouldBeFalse();

            error.ShouldContain("--worktree", "Access is denied");
        }

        [TestCase]
        public void AListedNameThatIsNotAValidKeyDoesNotFailTheListing()
        {
            Dictionary<string, List<string>> entries = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                { ".foo.z", new List<string> { "a" } },
                { "core.bare", new List<string> { "false" } },
            };
            GitConfigReader reader = TestGitConfigReader.Listing(
                NullTracer.Instance, FakeListing.Returning(entries).List, FakeListing.Failing("git must not run").List);

            reader.TryList(GitConfigScope.Local, out GitConfigSnapshot snapshot, out string? error).ShouldBeTrue(error);

            snapshot.Names.ShouldMatchInOrder(".foo.z", "core.bare");
            snapshot.GetValues("core.bare").ShouldMatchInOrder("false");
        }

        [TestCase]
        public void AScopedReadReturnsTheLastValueOfTheLevel()
        {
            Dictionary<string, List<string>> entries = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                { "remote.origin.url", new List<string> { "mock://first", "mock://last" } },
                { "gvfs.flag", new List<string> { null! } },
                { "probe.Sub.key", new List<string> { "sub" } },
            };
            FakeListing libGit2 = FakeListing.Returning(entries);
            GitConfigReader reader = TestGitConfigReader.Listing(NullTracer.Instance, libGit2.List, FakeListing.Failing("git must not run").List);

            reader.TryGetString(GitConfigScope.Local, "Remote.origin.URL", out string? url, out string? error).ShouldBeTrue(error);
            reader.TryGetString(GitConfigScope.Local, "gvfs.flag", out string? flag, out error).ShouldBeTrue(error);
            reader.TryGetString(GitConfigScope.Worktree, "probe.Sub.KEY", out string? sub, out error).ShouldBeTrue(error);
            reader.TryGetString(GitConfigScope.Worktree, "probe.sub.key", out string? otherSubsection, out error).ShouldBeTrue(error);

            url.ShouldEqual("mock://last");
            flag.ShouldEqual(string.Empty);
            sub.ShouldEqual("sub");
            otherSubsection.ShouldBeNull();
            libGit2.Calls.Select(call => call.Scope).ShouldMatchInOrder(
                GitConfigScope.Local, GitConfigScope.Local, GitConfigScope.Worktree, GitConfigScope.Worktree);
        }

        [TestCase]
        public void AScopedReadReturnsTheListingError()
        {
            GitConfigReader reader = TestGitConfigReader.Listing(
                NullTracer.Instance, FakeListing.Failing(OpenFailureError).List, FakeListing.Failing("fatal: bad config line 1").List);

            reader.TryGetString(GitConfigScope.Local, "remote.origin.url", out string? value, out string? error).ShouldBeFalse();

            value.ShouldBeNull();
            error.ShouldEqual("fatal: bad config line 1");
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void AScopedReadOfAnInvalidNameThrowsBeforeListing()
        {
            FakeListing libGit2 = FakeListing.Returning("core.bare", "false");
            GitConfigReader reader = TestGitConfigReader.Listing(NullTracer.Instance, libGit2.List, FakeListing.Failing("git must not run").List);

            Assert.Throws<ArgumentException>(() => reader.TryGetString(GitConfigScope.Local, "nodot", out _, out _));

            libGit2.Calls.ShouldBeEmpty();
        }

        private sealed class FakeListing
        {
            private readonly Dictionary<string, List<string>>? entries;
            private readonly string? error;
            private readonly Exception? exception;

            private FakeListing(Dictionary<string, List<string>>? entries, string? error, Exception? exception)
            {
                this.entries = entries;
                this.error = error;
                this.exception = exception;
            }

            public List<(GitConfigScope? Scope, string? File)> Calls { get; } = new List<(GitConfigScope? Scope, string? File)>();

            public static FakeListing Returning(string name, string value)
            {
                return Returning(new Dictionary<string, List<string>>(StringComparer.Ordinal) { { name, new List<string> { value } } });
            }

            public static FakeListing Returning(Dictionary<string, List<string>> entries)
            {
                return new FakeListing(entries, null, null);
            }

            public static FakeListing Failing(string error)
            {
                return new FakeListing(null, error, null);
            }

            public static FakeListing Throwing(Exception exception)
            {
                return new FakeListing(null, null, exception);
            }

            public bool List(GitConfigScope? scope, string? configFile, out Dictionary<string, List<string>>? entries, out string? error)
            {
                this.Calls.Add((scope, configFile));
                if (this.exception != null)
                {
                    throw this.exception;
                }

                entries = this.entries;
                error = this.error;
                return this.entries != null;
            }
        }
    }
}
