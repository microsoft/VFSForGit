using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.UnitTests.Category;
using NUnit.Framework;
using System;
using System.IO;

namespace GVFS.UnitTests.Tracing
{
    [TestFixture]
    public class LogRotationConfigTests
    {
        [TestCase("true\n", true)]
        [TestCase("false\r\n", false)]
        [TestCase("true\r\n", true)]
        public void CanonicalGitBooleansControlRotation(string output, bool expected)
        {
            TestGitProcess git = new TestGitProcess(new GitProcess.Result(output, string.Empty, 0));
            Assert.That(LogRotationConfig.ReadEnabled(git, false, out string error), Is.EqualTo(expected));
            Assert.That(error, Is.Null);
            Assert.That(git.Scope, Is.EqualTo(GitConfigBoolScope.Merged));
            Assert.That(git.Timeout, Is.EqualTo(TimeSpan.FromSeconds(5)));
        }

        [TestCase]
        public void MissingConfigurationUsesTheFalseDefaultWithoutAWarning()
        {
            TestGitProcess git = new TestGitProcess(new GitProcess.Result(string.Empty, string.Empty, 1));
            Assert.That(LogRotationConfig.ReadEnabled(git, false, out string error), Is.False);
            Assert.That(GVFSConstants.GitConfig.LogRotationDefault, Is.False);
            Assert.That(error, Is.Null);
        }

        [TestCase("", "fatal: invalid boolean", 128)]
        [TestCase("", "fatal: access denied", 1)]
        [TestCase("", "warning: unable to access config: access denied", 1)]
        [TestCase("", "", 128)]
        [TestCase("not a boolean", "", 0)]
        public void InvalidValuesAndReadFailuresDisableRotationWithAWarning(string output, string errors, int exitCode)
        {
            TestGitProcess git = new TestGitProcess(new GitProcess.Result(output, errors, exitCode));
            Assert.That(LogRotationConfig.ReadEnabled(git, false, out string error), Is.False);
            Assert.That(error, Does.Contain("gvfs.log-rotation"));
            Assert.That(error, Does.Contain("disabled"));
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void LaunchAndAccessExceptionsProduceWarnings()
        {
            foreach (Exception exception in new Exception[]
            {
                new IOException("read failure"),
                new UnauthorizedAccessException("access failure"),
                new System.ComponentModel.Win32Exception("launch failure"),
            })
            {
                TestGitProcess git = new TestGitProcess(null) { ReadError = exception };
                Assert.That(LogRotationConfig.ReadEnabled(git, false, out string error), Is.False);
                Assert.That(error, Does.Contain(exception.Message));
            }
        }

        [TestCase]
        public void ServiceConfigurationUsesTheSharedSystemReaderWithIncludes()
        {
            TestGitProcess git = new TestGitProcess(new GitProcess.Result("true\n", string.Empty, 0));
            Assert.That(LogRotationConfig.ReadEnabled(git, true, out string error), Is.True);
            Assert.That(error, Is.Null);
            Assert.That(git.Scope, Is.EqualTo(GitConfigBoolScope.System));
            Assert.That(git.Arguments, Is.EqualTo("config --system --includes --type=bool gvfs.log-rotation"));
            Assert.That(git.Timeout, Is.EqualTo(TimeSpan.FromSeconds(5)));
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        public void TruncatedMissingResultsAreNotSilentlyTreatedAsMissing(bool outputTruncated, bool errorsTruncated)
        {
            TestGitProcess git = new TestGitProcess(new GitProcess.Result(string.Empty, string.Empty, 1, outputTruncated, errorsTruncated));
            Assert.That(LogRotationConfig.ReadEnabled(git, false, out string error), Is.False);
            Assert.That(error, Is.Not.Null);
        }

        [TestCase]
        public void MissingGitDuringUpgradeDisablesRotationWithAWarning()
        {
            Assert.That(LogRotationConfig.ReadEnabled(null, false, out string error, @"mock:\enlistment\src"), Is.False);
            Assert.That(error, Does.Contain("Git is not available"));
        }

        internal class TestGitProcess : GitProcess
        {
            private readonly Result result;

            public TestGitProcess(Result result)
                : base(@"mock:\git.exe", workingDirectoryRoot: null)
            {
                this.result = result;
            }

            public Exception ReadError { get; set; }
            public GitConfigBoolScope Scope { get; private set; }
            public TimeSpan Timeout { get; private set; }
            public string Arguments { get; private set; }

            public override bool TryGetBoolFromConfig(string settingName, GitConfigBoolScope scope, TimeSpan timeout, ITracer tracer, out bool? value, out string error)
            {
                Assert.That(settingName, Is.EqualTo("gvfs.log-rotation"));
                this.Scope = scope;
                this.Timeout = timeout;
                return GitProcessConfigReader.TryReadBool(
                    settingName,
                    scope,
                    (arguments, cancellation) =>
                    {
                        this.Arguments = arguments;
                        if (this.ReadError != null)
                        {
                            throw this.ReadError;
                        }

                        return this.result;
                    },
                    timeout,
                    tracer,
                    out value,
                    out error);
            }
        }
    }
}
