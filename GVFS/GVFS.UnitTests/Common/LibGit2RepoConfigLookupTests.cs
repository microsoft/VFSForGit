using GVFS.Common.Git;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class LibGit2RepoConfigLookupTests
    {
        private const string LockedConfigError =
            "Failed to get config handle: could not open 'C:\\repo\\.git\\config': The process cannot access the file because it is being used by another process.";

        [TestCase]
        public void GetConfigBoolOrDefaultOnRepoReturnsConfiguredValue()
        {
            MockTracer tracer = new MockTracer();

            using (MockConfigRepo repo = new MockConfigRepo(tracer, true))
            {
                bool value = repo.GetConfigBoolOrDefault("gvfs.test", false);

                value.ShouldEqual(true);
                tracer.RelatedWarningEvents.Count.ShouldEqual(0);
            }
        }

        [TestCase]
        public void GetConfigBoolOrDefaultOnRepoReturnsDefaultWhenKeyIsUnset()
        {
            MockTracer tracer = new MockTracer();

            using (MockConfigRepo repo = new MockConfigRepo(tracer, (bool?)null))
            {
                bool value = repo.GetConfigBoolOrDefault("gvfs.test", true);

                value.ShouldEqual(true);
                tracer.RelatedWarningEvents.Count.ShouldEqual(0);
            }
        }

        [TestCase]
        public void GetConfigBoolOrDefaultOnRepoReturnsDefaultOnLibGit2ExceptionAndLogsOnce()
        {
            MockTracer tracer = new MockTracer();

            using (MockConfigRepo repo = new MockConfigRepo(tracer, new LibGit2Exception("boom")))
            {
                bool value = repo.GetConfigBoolOrDefault("gvfs.test", false);

                value.ShouldEqual(false);
                tracer.RelatedWarningEvents.Count.ShouldEqual(1);
                tracer.RelatedWarningEvents[0].ShouldContain("Failed to read gvfs.test config, using default: boom");
            }
        }

        [TestCase]
        public void GetConfigBoolOrDefaultOnRepoReturnsDefaultOnInvalidDataExceptionAndLogsOnce()
        {
            MockTracer tracer = new MockTracer();

            using (MockConfigRepo repo = new MockConfigRepo(tracer, new InvalidDataException("corrupt config")))
            {
                bool value = repo.GetConfigBoolOrDefault("gvfs.test", false);

                value.ShouldEqual(false);
                tracer.RelatedWarningEvents.Count.ShouldEqual(1);
                tracer.RelatedWarningEvents[0].ShouldContain("Failed to read gvfs.test config, using default: corrupt config");
            }
        }

        [TestCase("GIT_CONFIG", "C:\\config")]
        [TestCase("git_config", "C:\\config")]
        [TestCase("GIT_CONFIG", "")]
        [TestCase("GIT_CONFIG_GLOBAL", "relative.gitconfig")]
        [TestCase("GIT_CONFIG_GLOBAL", "")]
        [TestCase("GIT_CONFIG_SYSTEM", "relative.gitconfig")]
        [TestCase("GIT_CONFIG_NOSYSTEM", "maybe")]
        [TestCase("GIT_COMMON_DIR", "relative.git")]
        [TestCase("GIT_CONFIG_GLOBAL", "C:\\NUL")]
        [TestCase("GIT_CONFIG_GLOBAL", "C:\\config\\con.gitconfig")]
        [TestCase("GIT_CONFIG_SYSTEM", "\\\\.\\pipe\\config")]
        [TestCase("GIT_CONFIG_SYSTEM", "\\\\?\\C:\\config")]
        public void EnvironmentChangesGitConfigDetectsConfigThatLibGit2CannotSelect(string name, string value)
        {
            Hashtable environment = new Hashtable { { "PATH", "C:\\bin" }, { name, value } };

            LibGit2Repo.EnvironmentChangesGitConfig(environment).ShouldBeTrue();
        }

        [TestCase("GIT_CONFIG_GLOBAL")]
        [TestCase("GIT_CONFIG_SYSTEM")]
        public void EnvironmentChangesGitConfigDetectsAConfigPathThatIsADirectory(string name)
        {
            Hashtable environment = new Hashtable { { name, Path.GetTempPath() } };

            LibGit2Repo.EnvironmentChangesGitConfig(environment).ShouldBeTrue();
        }

        [TestCase]
        public void EnvironmentChangesGitConfigIgnoresConfigThatTheReaderApplies()
        {
            // The paths are under a new directory name, so Directory.Exists finds no directory.
            string missing = Path.Combine(Path.GetTempPath(), "LibGit2RepoConfigLookupTests_" + Guid.NewGuid().ToString("N"));
            Hashtable environment = new Hashtable
            {
                { "GIT_DIR", "C:\\repo\\.git\\worktrees\\wt" },
                { "GIT_TRACE", "1" },
                { "GIT_CONFIG_COUNT", "1" },
                { "GIT_CONFIG_KEY_0", "gvfs.max-retries" },
                { "GIT_CONFIG_VALUE_0", "3" },
                { "GIT_CONFIG_PARAMETERS", "'gvfs.max-retries'='3'" },
                { "GIT_CONFIG_GLOBAL", Path.Combine(missing, "global.gitconfig") },
                { "GIT_CONFIG_NOSYSTEM", "1" },
                { "GIT_COMMON_DIR", Path.Combine(missing, ".git") },
                { "GIT_WORK_TREE", "C:\\repo" },
            };

            LibGit2Repo.EnvironmentChangesGitConfig(environment).ShouldBeFalse();
            environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
            environment["GIT_CONFIG_NOSYSTEM"] = "0";
            environment["GIT_CONFIG_SYSTEM"] = "/dev/null";
            LibGit2Repo.EnvironmentChangesGitConfig(environment).ShouldBeFalse();

            // git.exe does not read GIT_CONFIG_SYSTEM when GIT_CONFIG_NOSYSTEM is true.
            environment["GIT_CONFIG_NOSYSTEM"] = "true";
            environment["GIT_CONFIG_SYSTEM"] = "relative.gitconfig";
            LibGit2Repo.EnvironmentChangesGitConfig(environment).ShouldBeFalse();
        }

        [TestCase]
        public void AFailureToReadADevNullSelectionIsNotTransient()
        {
            Hashtable environment = new Hashtable { { "GIT_CONFIG_GLOBAL", "/dev/null" } };
            string message = "Failed to get config handle: could not open 'C:/dev/null': The process cannot access the file because it is being used by another process.";

            string description = DescribeConfigReadFailure(message, environment);

            description.ShouldContain("'/dev/null', which git does not read. Reason: The process cannot access the file");
            GitConfigReadRetry.IsTransientFileAccessError(description).ShouldBeFalse();
        }

        [TestCase]
        public void AFailureToReadASelectedGlobalFileKeepsItsTransientText()
        {
            Hashtable environment = new Hashtable { { "GIT_CONFIG_GLOBAL", "C:\\global\\gitconfig" } };
            string message = "Failed to get config handle: could not open 'C:/global/gitconfig': The process cannot access the file because it is being used by another process.";

            string description = DescribeConfigReadFailure(message, environment);

            description.ShouldEqual(message);
            GitConfigReadRetry.IsTransientFileAccessError(description).ShouldBeTrue();
        }

        [TestCase]
        public void TryGetConfigEntriesReportsAnUnopenableRepository()
        {
            string missingRepoPath = Path.Combine(
                Path.GetTempPath(),
                "LibGit2RepoConfigLookupTests_" + Guid.NewGuid().ToString("N"));

            LibGit2Repo.TryGetConfigEntries(new MockTracer(), missingRepoPath, new[] { "gvfs.test" }, out Dictionary<string, List<string>> values, out string error)
                .ShouldBeFalse();

            values.ShouldBeNull();
            error.ShouldContain("Error while reading Git configuration: Couldn't open repo at");
        }

        [TestCase]
        public void GetConfigBoolRetriesTransientLibGit2Failure()
        {
            MockTracer tracer = new MockTracer();
            int delayCount = 0;
            Queue<object> results = new Queue<object>();
            results.Enqueue(new LibGit2Exception(LockedConfigError));
            results.Enqueue(true);

            using (MockConfigRepo repo = new MockConfigRepo(tracer, results, delay => ++delayCount))
            {
                repo.GetConfigBool("gvfs.test").ShouldEqual(true);
            }

            delayCount.ShouldEqual(1);
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            tracer.RelatedWarningEvents[0].ShouldContain("Transient failure while reading git config");
        }

        [TestCase]
        public void GetConfigStringRetriesTransientLibGit2Failure()
        {
            int delayCount = 0;
            Queue<object> results = new Queue<object>();
            results.Enqueue(new LibGit2Exception(LockedConfigError));
            results.Enqueue("configured-value");

            using (MockConfigRepo repo = new MockConfigRepo(new MockTracer(), results, delay => ++delayCount))
            {
                repo.GetConfigString("gvfs.test").ShouldEqual("configured-value");
            }

            delayCount.ShouldEqual(1);
        }

        [TestCase]
        public void GetConfigBoolRethrowsAfterRetryBudget()
        {
            MockTracer tracer = new MockTracer();
            int delayCount = 0;
            Queue<object> results = new Queue<object>();
            for (int i = 0; i < GitConfigReadRetry.MaxAttempts; ++i)
            {
                results.Enqueue(new LibGit2Exception(LockedConfigError));
            }

            using (MockConfigRepo repo = new MockConfigRepo(tracer, results, delay => ++delayCount))
            {
                Assert.Throws<LibGit2Exception>(() => repo.GetConfigBool("gvfs.test"));
            }

            delayCount.ShouldEqual(GitConfigReadRetry.MaxAttempts - 1);
            results.Count.ShouldEqual(0);
            tracer.RelatedWarningEvents.Count.ShouldEqual(GitConfigReadRetry.MaxAttempts);
            tracer.RelatedWarningEvents[GitConfigReadRetry.MaxAttempts - 1].ShouldContain("persisted after all attempts");
        }

        [TestCase]
        public void GetConfigBoolDoesNotRetryNonTransientLibGit2Failure()
        {
            int delayCount = 0;
            Queue<object> results = new Queue<object>();
            results.Enqueue(new LibGit2Exception("Failed to get config handle: could not open 'C:\\repo\\.git\\config': The system cannot find the file specified."));
            results.Enqueue(true);

            using (MockConfigRepo repo = new MockConfigRepo(new MockTracer(), results, delay => ++delayCount))
            {
                Assert.Throws<LibGit2Exception>(() => repo.GetConfigBool("gvfs.test"));
            }

            delayCount.ShouldEqual(0);
            results.Count.ShouldEqual(1);
        }

        [TestCase]
        public void ForEachMultiVarConfigInvokesCallbackOncePerValueAcrossRetries()
        {
            int delayCount = 0;
            Queue<object> results = new Queue<object>();
            results.Enqueue(new LibGit2Exception(LockedConfigError));
            results.Enqueue(new List<string> { "first", "second" });
            List<string> callbackValues = new List<string>();

            using (MockConfigRepo repo = new MockConfigRepo(new MockTracer(), results, delay => ++delayCount))
            {
                repo.ForEachMultiVarConfig("safe.directory", callbackValues.Add);
            }

            delayCount.ShouldEqual(1);
            callbackValues.ShouldMatchInOrder("first", "second");
        }

        [TestCase]
        public void RepositoryOpenRetriesTransientFailure()
        {
            MockTracer tracer = new MockTracer();
            int delayCount = 0;
            Queue<string> openErrors = new Queue<string>();
            openErrors.Enqueue("could not open 'C:\\repo\\.git\\config': The process cannot access the file because it is being used by another process.");
            openErrors.Enqueue("could not open 'C:\\repo\\.git\\config': Permission denied");

            using (MockOpenRepo.Create(tracer, openErrors, delay => ++delayCount, GitConfigReadRetry.MaxAttempts))
            {
            }

            delayCount.ShouldEqual(2);
            openErrors.Count.ShouldEqual(0);
        }

        [TestCase]
        public void RepositoryOpenStopsAfterConfiguredAttempts()
        {
            int delayCount = 0;
            Queue<string> openErrors = new Queue<string>();
            for (int i = 0; i < 5; ++i)
            {
                openErrors.Enqueue("could not open 'C:\\repo\\.git\\config': Permission denied");
            }

            Assert.Throws<InvalidDataException>(
                () => MockOpenRepo.Create(new MockTracer(), openErrors, delay => ++delayCount, maxAttempts: 2));

            delayCount.ShouldEqual(1);
            openErrors.Count.ShouldEqual(3);
        }

        [TestCase]
        public void RepositoryOpenDoesNotRetryNonTransientFailure()
        {
            int delayCount = 0;
            Queue<string> openErrors = new Queue<string>();
            openErrors.Enqueue("could not find repository at 'C:\\repo'");

            Assert.Throws<InvalidDataException>(
                () => MockOpenRepo.Create(new MockTracer(), openErrors, delay => ++delayCount, GitConfigReadRetry.MaxAttempts));

            delayCount.ShouldEqual(0);
        }

        [TestCase(0, "true\n", "", true)]
        [TestCase(0, "false\r\n", "", false)]
        [TestCase(1, "", "", null)]
        public void TryParseConfigBoolOutputParsesGitOutput(int exitCode, string output, string errors, bool? expected)
        {
            LibGit2Repo.TryParseConfigBoolOutput("gvfs.test", exitCode, output, errors, out bool? value, out string error).ShouldBeTrue();

            value.ShouldEqual(expected);
            error.ShouldBeNull();
        }

        [TestCase(128, "", "fatal: bad boolean config value 'maybe' for 'gvfs.test'")]
        [TestCase(1, "", "error: could not lock config file")]
        [TestCase(0, "maybe\n", "")]
        public void TryParseConfigBoolOutputReportsFailures(int exitCode, string output, string errors)
        {
            LibGit2Repo.TryParseConfigBoolOutput("gvfs.test", exitCode, output, errors, out bool? value, out string error).ShouldBeFalse();

            value.HasValue.ShouldBeFalse();
            error.ShouldContain("Error while reading 'gvfs.test' from config");
        }

        private static string DescribeConfigReadFailure(string message, Hashtable environment)
        {
            LibGit2Repo.Native.Init();
            try
            {
                return LibGit2Repo.DescribeConfigReadFailure(message, GitConfigEnvironment.GetLevelsGitDoesNotRead(environment), environment);
            }
            finally
            {
                LibGit2Repo.Native.Shutdown();
            }
        }

        private class MockConfigRepo : LibGit2Repo
        {
            private readonly bool? value;
            private readonly Exception exceptionToThrow;
            private readonly Queue<object> results;

            public MockConfigRepo(MockTracer tracer, bool? value)
                : base(tracer)
            {
                this.value = value;
            }

            public MockConfigRepo(MockTracer tracer, Exception exceptionToThrow)
                : base(tracer)
            {
                this.exceptionToThrow = exceptionToThrow;
            }

            public MockConfigRepo(MockTracer tracer, Queue<object> results, Action<TimeSpan> configReadDelay)
                : base(tracer, configReadDelay)
            {
                this.results = results;
            }

            protected override bool? GetConfigBoolOnce(string name)
            {
                if (this.results != null)
                {
                    object result = this.results.Dequeue();
                    if (result is Exception exception)
                    {
                        throw exception;
                    }

                    return (bool?)result;
                }

                if (this.exceptionToThrow != null)
                {
                    throw this.exceptionToThrow;
                }

                return this.value;
            }

            protected override string GetConfigStringOnce(string name)
            {
                object result = this.results.Dequeue();
                if (result is Exception exception)
                {
                    throw exception;
                }

                return (string)result;
            }

            protected override List<string> GetMultiVarConfigValues(string key)
            {
                object result = this.results.Dequeue();
                if (result is Exception exception)
                {
                    throw exception;
                }

                return (List<string>)result;
            }

            // This mock never calls the base LibGit2Repo(tracer, repoPath) constructor, so it
            // never initializes native libgit2 state or a real RepoHandle. Override Dispose(bool)
            // to skip the base implementation's native Free/Shutdown calls, which would otherwise
            // run on an uninitialized handle without a matching Init (same pattern as
            // LibGit2RepoInvokerTests.MockLibGit2Repo and LibGit2RepoSafeDirectoryTests.MockSafeDirectoryRepo).
            protected override void Dispose(bool disposing)
            {
            }
        }

        // Exercises the real LibGit2Repo(tracer, repoPath, ...) constructor with the native open
        // replaced. State is passed through thread-static fields because the base constructor
        // calls the virtual members before derived constructors run.
        private class MockOpenRepo : LibGit2Repo
        {
            [ThreadStatic]
            private static Queue<string> pendingOpenErrors;

            private MockOpenRepo(MockTracer tracer, Action<TimeSpan> configReadDelay, int maxAttempts)
                : base(tracer, "C:\\repo", configReadDelay, maxAttempts)
            {
            }

            private string LastOpenError { get; set; }

            public static MockOpenRepo Create(MockTracer tracer, Queue<string> openErrors, Action<TimeSpan> configReadDelay, int maxAttempts)
            {
                pendingOpenErrors = openErrors;
                try
                {
                    return new MockOpenRepo(tracer, configReadDelay, maxAttempts);
                }
                finally
                {
                    pendingOpenErrors = null;
                }
            }

            protected override void InitNative()
            {
            }

            protected override void ShutdownNative()
            {
            }

            protected override Native.ResultCode TryOpenRepo(string path, out IntPtr repoHandle)
            {
                repoHandle = IntPtr.Zero;
                this.LastOpenError = pendingOpenErrors.Count > 0 ? pendingOpenErrors.Dequeue() : null;
                return this.LastOpenError == null ? Native.ResultCode.Success : Native.ResultCode.Failure;
            }

            protected override string GetLastNativeError()
            {
                return this.LastOpenError;
            }

            protected override void Dispose(bool disposing)
            {
            }
        }
    }
}
