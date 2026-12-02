using GVFS.CommandLine;
using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.UnitTests.CommandLine
{
    [TestFixture]
    public class ServiceVerbTests
    {
        [TestCase(ReturnCode.Success)]
        [TestCase(ReturnCode.FilterError)]
        public void CallerOwnedOrTrustedMountKeepsItsIdentityAndResult(ReturnCode result)
        {
            TestServiceVerb verb = new TestServiceVerb { Discoverable = true, CallerResult = result };
            Assert.That(verb.MountRepo(@"C:\Repos\OwnerRepo"), Is.EqualTo(result));
            Assert.That(verb.CallerMounts, Is.EqualTo(1));
            Assert.That(verb.OwnerRequests, Is.Zero);
        }

        [TestCase(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Mounted, ReturnCode.Success, 0)]
        [TestCase(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.NotApplicable, ReturnCode.FilterError, 1)]
        [TestCase(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Failure, ReturnCode.GenericError, 0)]
        public void OwnerResponseControlsDispatchWithoutSilentIdentityFallback(
            NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome outcome,
            ReturnCode expected,
            int callerMounts)
        {
            TestServiceVerb verb = new TestServiceVerb { CallerResult = ReturnCode.FilterError };
            verb.Client.Response = new NamedPipeMessages.MountAsSessionOwnerRequest.Response
            {
                Outcome = outcome,
                State = outcome == NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Mounted
                    ? NamedPipeMessages.CompletionState.Success
                    : outcome == NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.NotApplicable
                        ? NamedPipeMessages.CompletionState.NotCompleted
                        : NamedPipeMessages.CompletionState.Failure,
            }.ToMessage();
            Assert.That(verb.MountRepo(@"C:\Repos\OwnerRepo"), Is.EqualTo(expected));
            Assert.That(verb.CallerMounts, Is.EqualTo(callerMounts));
            Assert.That(verb.Client.Disposed, Is.True);
        }

        [TestCase("connect")]
        [TestCase("send")]
        [TestCase("read")]
        [TestCase("access-denied")]
        [TestCase("unexpected")]
        [TestCase("invalid-json")]
        [TestCase("null-json")]
        [TestCase("inconsistent-result")]
        public void IpcFailuresNeverReportSuccessOrLaunchAsCaller(string failure)
        {
            TestServiceVerb verb = new TestServiceVerb();
            switch (failure)
            {
                case "connect":
                    verb.Client.ConnectError = new IOException();
                    break;
                case "send":
                    verb.Client.SendError = new BrokenPipeException("Send failed.", null);
                    break;
                case "read":
                    verb.Client.ReadError = new BrokenPipeException("Read failed.", null);
                    break;
                case "access-denied":
                    verb.Client.SendError = new UnauthorizedAccessException();
                    break;
                case "unexpected":
                    verb.Client.Response = new NamedPipeMessages.Message("Unexpected", string.Empty);
                    break;
                case "invalid-json":
                    verb.Client.Response = new NamedPipeMessages.Message(NamedPipeMessages.MountAsSessionOwnerRequest.Response.Header, "{");
                    break;
                case "null-json":
                    verb.Client.Response = new NamedPipeMessages.Message(NamedPipeMessages.MountAsSessionOwnerRequest.Response.Header, "null");
                    break;
                case "inconsistent-result":
                    verb.Client.Response = new NamedPipeMessages.MountAsSessionOwnerRequest.Response
                    {
                        Outcome = NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Mounted,
                        State = NamedPipeMessages.CompletionState.Failure,
                    }.ToMessage();
                    break;
            }

            Assert.That(verb.MountRepo(@"C:\Repos\OwnerRepo"), Is.EqualTo(ReturnCode.GenericError));
            Assert.That(verb.CallerMounts, Is.Zero);
            Assert.That(verb.Client.Disposed, Is.True);
        }

        [Test]
        public void BatchContinuesAfterOwnerLaunchFailure()
        {
            TestServiceVerb verb = new TestServiceVerb
            {
                DiscoverableRepo = @"C:\Repos\Second",
            };
            verb.Client.Response = new NamedPipeMessages.MountAsSessionOwnerRequest.Response
            {
                Outcome = NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Failure,
                ErrorMessage = "Launch failed.",
            }.ToMessage();
            List<string> failedRepos = verb.MountRepos(new[] { @"C:\Repos\First", @"C:\Repos\Second" });
            Assert.That(failedRepos, Is.EqualTo(new[] { @"C:\Repos\First" }));
            Assert.That(verb.CallerMounts, Is.EqualTo(1));
        }

        private class TestServiceVerb : ServiceVerb
        {
            public TestServiceVerb()
            {
                this.Output = TextWriter.Null;
            }

            public bool Discoverable { get; set; }
            public string DiscoverableRepo { get; set; }
            public ReturnCode CallerResult { get; set; } = ReturnCode.Success;
            public int CallerMounts { get; private set; }
            public int OwnerRequests { get; private set; }
            public MockNamedPipeClient Client { get; } = new MockNamedPipeClient();

            protected override bool CanMountAsCaller(string repoRoot)
            {
                return this.Discoverable || string.Equals(repoRoot, this.DiscoverableRepo, StringComparison.Ordinal);
            }

            protected override bool IsRepoAvailableToMount(string repoRoot)
            {
                return true;
            }

            protected override ReturnCode MountAsCaller(string repoRoot)
            {
                ++this.CallerMounts;
                return this.CallerResult;
            }

            protected override NamedPipeClient CreateOwnerMountClient()
            {
                ++this.OwnerRequests;
                return this.Client;
            }
        }
    }
}
