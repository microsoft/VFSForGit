#nullable enable

using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GitConfigReaderTests
    {
        private const string UnsupportedIncludeError =
            "Error while reading Git configuration: Config has an include that libgit2 does not evaluate like git: " +
            "includeif.hasconfig:remote.*.url:https://example.com/**.path = C:/included.gitconfig";
        private const string OpenFailureError =
            "Error while reading Git configuration: Couldn't open repo at C:\\repo: repository path 'C:/repo/' is not owned by current user";
        private const string TransientError =
            "Error while reading Git configuration: could not open 'C:/repo/.git/config': " +
            "The process cannot access the file because it is being used by another process.";

        [TestCase("GIT_CONFIG", "C:\\config")]
        [TestCase("GIT_CONFIG_GLOBAL", "relative.gitconfig")]
        [TestCase("GIT_CONFIG_PARAMETERS", "'include.path=C:/team.gitconfig'")]
        [TestCase("GIT_CONFIG_PARAMETERS", "'includeIf.gitdir:C:/repo/.Path'='C:/team.gitconfig'")]
        public void AnEnvironmentThatLibGit2CannotSelectIsReadOnlyWithGit(string variable, string value)
        {
            using MockTracer tracer = new MockTracer();
            FakeBackend libGit2 = FakeBackend.Returning("gvfs.test", "libgit2");
            FakeBackend git = FakeBackend.Returning("gvfs.test", "git");
            GitConfigReader reader = new GitConfigReader(
                tracer,
                libGit2.Read,
                git.Read,
                new Hashtable { { variable, value }, { "GIT_CONFIG_COUNT", "1" }, { "GIT_CONFIG_KEY_0", "gvfs.test" }, { "GIT_CONFIG_VALUE_0", "environment" } });

            reader.TryGetString("gvfs.test", out string? result, out string? error).ShouldBeTrue(error);

            result.ShouldEqual("git");
            libGit2.Reads.ShouldEqual(0);
            git.Reads.ShouldEqual(1);
            EventMetadata metadata = SingleFallback(tracer);
            metadata["Reason"].ShouldEqual("Environment");
            metadata.ContainsKey("LibGit2Error").ShouldBeFalse();
        }

        [TestCase]
        public void EnvironmentConfigFollowsTheLibGit2ValuesInGitOrder()
        {
            using MockTracer tracer = new MockTracer();
            FakeBackend libGit2 = FakeBackend.Returning("gvfs.test", "file");
            GitConfigReader reader = new GitConfigReader(
                tracer,
                libGit2.Read,
                FakeBackend.Failing("git must not run").Read,
                new Hashtable
                {
                    { "GIT_CONFIG_PARAMETERS", "'GVFS.Test'='parameter' 'gvfs.other'='ignored' 'gvfs.test'" },
                    { "GIT_CONFIG_COUNT", "2" },
                    { "GIT_CONFIG_KEY_0", "gvfs.test" },
                    { "GIT_CONFIG_VALUE_0", "count" },
                    { "GIT_CONFIG_KEY_1", "gvfs.test" },
                    { "GIT_CONFIG_VALUE_1", string.Empty },
                    { "GIT_CONFIG_GLOBAL", "/dev/null" },
                    { "GIT_CONFIG_NOSYSTEM", "1" },
                });

            reader.TryRead(new[] { "gvfs.test" }, CancellationToken.None, out GitConfigSnapshot snapshot, out string? error).ShouldBeTrue(error);

            Assert.That(snapshot.GetValues("gvfs.test"), Is.EqualTo(new[] { "file", "count", string.Empty, "parameter", null }));
            Assert.That(snapshot.GetValues("gvfs.other"), Is.Empty);
            reader.TryGetBool("gvfs.test", out bool? flag, out error).ShouldBeTrue(error);
            flag.ShouldEqual(true);
            libGit2.Reads.ShouldEqual(2);
            tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldBeFalse();
        }

        [TestCase]
        public void EnvironmentConfigAddsAKeyThatNoFileSets()
        {
            GitConfigReader reader = new GitConfigReader(
                NullTracer.Instance,
                FakeBackend.Returning("gvfs.other", "file").Read,
                FakeBackend.Failing("git must not run").Read,
                new Hashtable { { "GIT_CONFIG_PARAMETERS", "'gvfs.test=old-style'" } });

            reader.TryGetString("gvfs.test", out string? value, out string? error).ShouldBeTrue(error);

            value.ShouldEqual("old-style");
        }

        [TestCase]
        public void EnvironmentConfigThatGitCannotParseFailsTheReadWithoutABackend()
        {
            using MockTracer tracer = new MockTracer();
            FakeBackend libGit2 = FakeBackend.Returning("gvfs.test", "libgit2");
            FakeBackend git = FakeBackend.Returning("gvfs.test", "git");
            GitConfigReader reader = new GitConfigReader(
                tracer, libGit2.Read, git.Read, new Hashtable { { "GIT_CONFIG_COUNT", "1" } });

            reader.TryGetString("gvfs.test", out string? value, out string? error).ShouldBeFalse();
            reader.GetBoolOrDefault("gvfs.test", true).ShouldBeTrue();

            value.ShouldBeNull();
            error.ShouldContain("missing config key GIT_CONFIG_KEY_0");
            libGit2.Reads.ShouldEqual(0);
            git.Reads.ShouldEqual(0);
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
        }

        [TestCase]
        public void EnvironmentConfigIsNotAddedToTheGitValues()
        {
            GitConfigReader reader = new GitConfigReader(
                NullTracer.Instance,
                FakeBackend.Failing(OpenFailureError).Read,
                FakeBackend.Returning("gvfs.test", "git").Read,
                new Hashtable { { "GIT_CONFIG_PARAMETERS", "'gvfs.test'='parameter'" } });

            reader.TryRead(new[] { "gvfs.test" }, CancellationToken.None, out GitConfigSnapshot snapshot, out string? error).ShouldBeTrue(error);

            Assert.That(snapshot.GetValues("gvfs.test"), Is.EqualTo(new[] { "git" }));
        }

        [TestCase(UnsupportedIncludeError)]
        [TestCase(OpenFailureError)]
        public void ALibGit2FailureIsReadWithGitAndTracedOnce(string libGit2Error)
        {
            using MockTracer tracer = new MockTracer();
            FakeBackend libGit2 = FakeBackend.Failing(libGit2Error);
            FakeBackend git = FakeBackend.Returning("gvfs.test", "git");
            GitConfigReader reader = new GitConfigReader(tracer, libGit2.Read, git.Read, new Hashtable());

            reader.TryGetString("gvfs.test", out string? first, out string? error).ShouldBeTrue(error);
            reader.TryGetString("gvfs.test", out string? second, out error).ShouldBeTrue(error);

            first.ShouldEqual("git");
            second.ShouldEqual("git");
            libGit2.Reads.ShouldEqual(2);
            git.Reads.ShouldEqual(2);
            EventMetadata metadata = SingleFallback(tracer);
            metadata["Area"].ShouldEqual(nameof(GitConfigReader));
            metadata["ConfigName"].ShouldEqual("gvfs.test");
            metadata["Reason"].ShouldEqual("LibGit2Failure");
            metadata["LibGit2Error"].ShouldEqual(libGit2Error);
            tracer.RelatedWarningEvents.Count.ShouldEqual(0);
        }

        [TestCase]
        public void ALibGit2ErrorDoesNotTraceAKeyThatContainsCredentials()
        {
            const string Key = "gvfs.user:token@example.com.repo.cache-server-url";
            using MockTracer tracer = new MockTracer();
            FakeBackend git = FakeBackend.Returning(Key, "https://cache");
            GitConfigReader reader = new GitConfigReader(
                tracer,
                FakeBackend.Failing($"Error while reading Git configuration: Failed to get multivar config for '{Key.ToUpperInvariant()}': invalid").Read,
                git.Read,
                new Hashtable());

            reader.TryGetString(Key, out string? value, out string? error).ShouldBeTrue(error);

            value.ShouldEqual("https://cache");
            EventMetadata metadata = SingleFallback(tracer);
            metadata["ConfigName"].ShouldEqual("<redacted>");
            metadata["LibGit2Error"].ShouldEqual(
                "Error while reading Git configuration: Failed to get multivar config for '<redacted>': invalid");
        }

        [TestCase]
        public void ALibGit2ErrorDoesNotTraceUserInformationOfAUrl()
        {
            using MockTracer tracer = new MockTracer();
            FakeBackend git = FakeBackend.Returning("gvfs.test", "git");
            GitConfigReader reader = new GitConfigReader(
                tracer,
                FakeBackend.Failing(
                    "Error while reading Git configuration: Config has an include that libgit2 does not evaluate like git: " +
                    "includeif.hasconfig:remote.*.url:https://user:token@example.com/**.path = C:/a.gitconfig").Read,
                git.Read,
                new Hashtable());

            reader.TryGetString("gvfs.test", out _, out string? error).ShouldBeTrue(error);

            ((string)SingleFallback(tracer)["LibGit2Error"]).ShouldEqual(
                "Error while reading Git configuration: Config has an include that libgit2 does not evaluate like git: " +
                "includeif.hasconfig:remote.*.url:https://<redacted>@example.com/**.path = C:/a.gitconfig");
        }

        [TestCase]
        public void ALibGit2ErrorRedactsALongerKeyThatContainsAShorterKey()
        {
            const string ShortKey = "gvfs.a@b.k";
            const string LongKey = "gvfs.a@b.k.user:token@c.k";
            using MockTracer tracer = new MockTracer();
            GitConfigReader reader = new GitConfigReader(
                tracer,
                FakeBackend.Failing($"Failed to get multivar config for '{LongKey}' and '{ShortKey}'").Read,
                FakeBackend.Returning(ShortKey, "git").Read,
                new Hashtable());

            reader.TryRead(new[] { ShortKey, LongKey }, CancellationToken.None, out _, out string? error).ShouldBeTrue(error);

            SingleFallback(tracer)["LibGit2Error"].ShouldEqual("Failed to get multivar config for '<redacted>' and '<redacted>'");
        }

        [TestCase]
        public void ATransientLibGit2FailureIsNotReadAgainWithGit()
        {
            using MockTracer tracer = new MockTracer();
            FakeBackend git = FakeBackend.Returning("gvfs.test", "git");
            GitConfigReader reader = new GitConfigReader(tracer, FakeBackend.Failing(TransientError).Read, git.Read, new Hashtable());

            reader.TryGetString("gvfs.test", out string? value, out string? error).ShouldBeFalse();

            value.ShouldBeNull();
            error.ShouldEqual(TransientError);
            git.Reads.ShouldEqual(0);
            tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldBeFalse();
        }

        [TestCase]
        public void ASuccessfulLibGit2ReadDoesNotStartGitAndReceivesNormalizedNames()
        {
            using MockTracer tracer = new MockTracer();
            FakeBackend libGit2 = FakeBackend.Returning("gvfs.Sub.key", "libgit2");
            FakeBackend git = FakeBackend.Failing("git must not run");
            GitConfigReader reader = new GitConfigReader(tracer, libGit2.Read, git.Read, new Hashtable { { "PATH", "C:\\bin" } });

            reader.TryRead(new[] { "GVFS.Sub.KEY", "gvfs.sub.key", "gvfs.Sub.key" }, CancellationToken.None,
                out GitConfigSnapshot snapshot, out string? error).ShouldBeTrue(error);

            Assert.That(libGit2.LastNames, Is.EqualTo(new[] { "gvfs.Sub.key", "gvfs.sub.key" }));
            snapshot.TryGetValue("GVFS.Sub.KEY", out string? value).ShouldBeTrue();
            value.ShouldEqual("libgit2");
            snapshot.TryGetValue("gvfs.sub.key", out _).ShouldBeFalse();
            git.Reads.ShouldEqual(0);
            tracer.RelatedEventNames.Contains("GitConfigReader_ReadWithGit").ShouldBeFalse();
        }

        [TestCase]
        public void WhenBothBackendsFailTheGitErrorIsReported()
        {
            using MockTracer tracer = new MockTracer();
            GitConfigReader reader = new GitConfigReader(
                tracer, FakeBackend.Failing(OpenFailureError).Read, FakeBackend.Failing("git error").Read, new Hashtable());

            reader.TryGetBool("gvfs.test", out bool? value, out string? error).ShouldBeFalse();

            value.HasValue.ShouldBeFalse();
            error.ShouldEqual("git error");
        }

        [TestCase(null, "", true, null)]
        [TestCase("", "", false, null)]
        [TestCase("12", "12", true, 12)]
        [TestCase("10k", "10k", true, null)]
        public void TypedReadsFollowGitValueRules(string? raw, string expectedString, bool? expectedBool, int? expectedInt)
        {
            GitConfigReader reader = CreateLibGit2Reader(FakeBackend.Returning("gvfs.test", raw));

            reader.TryGetString("gvfs.test", out string? text, out string? error).ShouldBeTrue(error);
            text.ShouldEqual(expectedString);
            reader.TryGetBool("gvfs.test", out bool? flag, out error).ShouldEqual(expectedBool.HasValue);
            flag.ShouldEqual(expectedBool);
            reader.TryGetInt("gvfs.test", out int? number, out error).ShouldEqual(expectedInt.HasValue);
            number.ShouldEqual(expectedInt);
        }

        [TestCase]
        public void TypedReadsReportAnUnsetKeyAsNull()
        {
            GitConfigReader reader = CreateLibGit2Reader(FakeBackend.Returning("gvfs.other", "1"));

            reader.TryGetString("gvfs.test", out string? text, out string? error).ShouldBeTrue(error);
            text.ShouldBeNull();
            reader.TryGetBool("gvfs.test", out bool? flag, out error).ShouldBeTrue(error);
            flag.HasValue.ShouldBeFalse();
            reader.TryGetInt("gvfs.test", out int? number, out error).ShouldBeTrue(error);
            number.HasValue.ShouldBeFalse();
            reader.GetBoolOrDefault("gvfs.test", true).ShouldBeTrue();
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void TypedReadsReportAGitProcessFailureAsAnError()
        {
            GitConfigReader reader = new GitConfigReader(
                NullTracer.Instance,
                FakeBackend.Failing(OpenFailureError).Read,
                FakeBackend.Throwing(new GitConfigProcessException(new System.ComponentModel.Win32Exception(2, "git was not found"))).Read,
                new Hashtable());

            reader.TryGetBool("gvfs.test", out bool? value, out string? error).ShouldBeFalse();

            value.HasValue.ShouldBeFalse();
            error.ShouldContain("gvfs.test", "git was not found");
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void GetBoolOrDefaultWarnsAndUsesTheDefaultWhenTheReadFails(bool throwUnexpectedException)
        {
            using MockTracer tracer = new MockTracer();
            FakeBackend git = throwUnexpectedException
                ? FakeBackend.Throwing(new InvalidOperationException("unexpected failure"))
                : FakeBackend.Returning("gvfs.test", "maybe");
            GitConfigReader reader = new GitConfigReader(
                tracer, FakeBackend.Failing(OpenFailureError).Read, git.Read, new Hashtable());

            reader.GetBoolOrDefault("gvfs.test", true).ShouldBeTrue();

            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            tracer.RelatedWarningEvents[0].ShouldContain(
                "Failed to read gvfs.test config, using default",
                throwUnexpectedException ? "unexpected failure" : "Invalid boolean value");
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void AFallbackTraceFailureIsReportedAndTheReadContinues()
        {
            using ThrowingFallbackTracer tracer = new ThrowingFallbackTracer();
            List<Exception> failures = new List<Exception>();
            GitConfigReader reader = new GitConfigReader(
                tracer,
                FakeBackend.Failing(OpenFailureError).Read,
                FakeBackend.Returning("gvfs.test", "git").Read,
                new Hashtable(),
                failures.Add);

            reader.TryGetString("gvfs.test", out string? value, out string? error).ShouldBeTrue(error);

            value.ShouldEqual("git");
            failures.Count.ShouldEqual(1);
            failures[0].Message.ShouldContain("fallback diagnostic sink");
        }

        [TestCase]
        public void EachDistinctFallbackIsTracedOnceUntilALibGit2ReadSucceeds()
        {
            using MockTracer tracer = new MockTracer();
            bool libGit2Fails = true;
            GitConfigReader reader = new GitConfigReader(
                tracer,
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                {
                    entries = libGit2Fails ? null : new Dictionary<string, List<string>>();
                    error = libGit2Fails ? OpenFailureError : null;
                    return !libGit2Fails;
                },
                FakeBackend.Returning("gvfs.test", "git").Read,
                new Hashtable());

            foreach (string name in new[] { "gvfs.a", "gvfs.b", "gvfs.a", "gvfs.b" })
            {
                reader.TryGetString(name, out _, out string? error).ShouldBeTrue(error);
            }

            CountFallbacks(tracer).ShouldEqual(2);

            libGit2Fails = false;
            reader.TryGetString("gvfs.a", out _, out _).ShouldBeTrue();
            libGit2Fails = true;
            reader.TryGetString("gvfs.a", out _, out _).ShouldBeTrue();

            CountFallbacks(tracer).ShouldEqual(3);
        }

        [TestCase]
        public void AGitReadThatDoesNotFinishWithinTheReadTimeoutIsAnError()
        {
            using MockTracer tracer = new MockTracer();
            GitConfigReader reader = new GitConfigReader(
                tracer,
                FakeBackend.Failing(OpenFailureError).Read,
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                {
                    cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)).ShouldBeTrue("The read timeout did not cancel the git.exe read.");
                    cancellation.ThrowIfCancellationRequested();
                    entries = null;
                    error = null;
                    return false;
                },
                new Hashtable())
            {
                ReadTimeout = TimeSpan.FromMilliseconds(50),
            };

            reader.TryGetBool("gvfs.test", out bool? value, out string? error).ShouldBeFalse();

            value.HasValue.ShouldBeFalse();
            error.ShouldContain("gvfs.test", "did not finish within");
            reader.GetBoolOrDefault("gvfs.test", true).ShouldBeTrue();
            tracer.RelatedWarningEvents[tracer.RelatedWarningEvents.Count - 1].ShouldContain("did not finish within");
        }

        [TestCase]
        public void AReadFailsWhenTheWorkingDirectoryDoesNotExist()
        {
            using MockTracer tracer = new MockTracer();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            Directory.Exists(enlistment.WorkingDirectoryBackingRoot).ShouldBeFalse();
            GitConfigReader reader = new GitConfigReader(tracer, enlistment, tracer, new Hashtable());

            reader.TryGetBool("gvfs.test", out bool? value, out string? error).ShouldBeFalse();

            value.HasValue.ShouldBeFalse();
            error.ShouldContain("does not exist");
            ((string)SingleFallback(tracer)["LibGit2Error"]).ShouldContain("does not exist");
        }

        [TestCase(null, false, false)]
        [TestCase("true", false, true)]
        [TestCase("maybe", true, false)]
        [TestCase("<fail>", true, false)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void GitRepoBoolReadsThrowWhenTheReadFailsOrTheValueIsNotABoolean(string? raw, bool throws, bool expected)
        {
            FakeBackend git = raw == "<fail>"
                ? FakeBackend.Failing("git error")
                : raw == null ? FakeBackend.Returning("gvfs.other", "true") : FakeBackend.Returning("gvfs.test", raw);
            GitRepo repo = new GitRepo(
                NullTracer.Instance,
                new GitConfigReader(NullTracer.Instance, FakeBackend.Failing(OpenFailureError).Read, git.Read, new Hashtable()));

            if (throws)
            {
                Assert.Throws<InvalidDataException>(() => repo.GetConfigBoolOrDefault("gvfs.test", false));
            }
            else
            {
                repo.GetConfigBoolOrDefault("gvfs.test", false).ShouldEqual(expected);
            }
        }

        private static GitConfigReader CreateLibGit2Reader(FakeBackend libGit2)
        {
            return new GitConfigReader(NullTracer.Instance, libGit2.Read, FakeBackend.Failing("git must not run").Read, new Hashtable());
        }

        private static int CountFallbacks(MockTracer tracer)
        {
            return tracer.RelatedEventNames.FindAll(name => name == "GitConfigReader_ReadWithGit").Count;
        }

        private static EventMetadata SingleFallback(MockTracer tracer)
        {
            List<int> indexes = new List<int>();
            for (int i = 0; i < tracer.RelatedEventNames.Count; ++i)
            {
                if (tracer.RelatedEventNames[i] == "GitConfigReader_ReadWithGit")
                {
                    indexes.Add(i);
                }
            }

            indexes.Count.ShouldEqual(1);
            return tracer.RelatedEventMetadata[indexes[0]];
        }

        private sealed class FakeBackend
        {
            private readonly Func<string[], (bool Success, Dictionary<string, List<string>>? Entries, string? Error)> read;

            private FakeBackend(Func<string[], (bool, Dictionary<string, List<string>>?, string?)> read)
            {
                this.read = read;
            }

            public int Reads { get; private set; }

            public string[]? LastNames { get; private set; }

            public static FakeBackend Returning(string name, string? value)
            {
                return new FakeBackend(names => (true, new Dictionary<string, List<string>> { { name, new List<string> { value! } } }, null));
            }

            public static FakeBackend Failing(string error)
            {
                return new FakeBackend(names => (false, null, error));
            }

            public static FakeBackend Throwing(Exception exception)
            {
                return new FakeBackend(names => throw exception);
            }

            public bool Read(string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error)
            {
                this.Reads++;
                this.LastNames = names;
                (bool success, entries, error) = this.read(names);
                return success;
            }
        }

        private sealed class ThrowingFallbackTracer : MockTracer
        {
            public override void RelatedEvent([TracepointId] int tracepointId, EventLevel error, string eventName, EventMetadata metadata)
            {
                if (eventName == "GitConfigReader_ReadWithGit")
                {
                    throw new InvalidOperationException("The fallback diagnostic sink failed.");
                }

                base.RelatedEvent(tracepointId, error, eventName, metadata);
            }
        }
    }
}
