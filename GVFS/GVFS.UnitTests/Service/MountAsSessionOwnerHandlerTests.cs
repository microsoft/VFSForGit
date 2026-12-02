using GVFS.Common.NamedPipes;
using GVFS.Platform.Windows;
using GVFS.Service;
using GVFS.Service.Handlers;
using GVFS.UnitTests.Mock.Common;
using Moq;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class MountAsSessionOwnerHandlerTests
    {
        private const string RepoRoot = @"C:\Repos\OwnerRepo";
        private const string OwnerSid = "S-1-5-21-100-200-300-1001";
        private const string AdminSid = "S-1-5-21-100-200-300-1002";

        private Mock<IRepoRegistry> registry;
        private Mock<ISessionOwnerMount> session;
        private TestHandler handler;
        private List<RepoRegistration> repos;

        [SetUp]
        public void Setup()
        {
            this.repos = new List<RepoRegistration> { new RepoRegistration(RepoRoot, OwnerSid) };
            string error = null;
            this.registry = new Mock<IRepoRegistry>(MockBehavior.Strict);
            this.registry.Setup(registry => registry.TryGetActiveRepos(out this.repos, out error)).Returns(true);
            this.session = new Mock<ISessionOwnerMount>(MockBehavior.Strict);
            this.session.SetupGet(session => session.UserSid).Returns(OwnerSid);
            this.session.Setup(session => session.OwnsRepository(RepoRoot)).Returns(true);
            this.session.Setup(session => session.MountRepository(RepoRoot)).Returns(true);
            this.session.Setup(session => session.Dispose());
            this.handler = new TestHandler(this.registry.Object, this.session.Object)
            {
                Caller = new PipeClientIdentity { UserSid = AdminSid, SessionId = 7, IsAdministrator = true },
                ActiveSession = true,
                Authenticated = true,
            };
        }

        [Test]
        public void AlternateAdministratorMountsOnlyInAuthenticatedCallerSession()
        {
            NamedPipeMessages.MountAsSessionOwnerRequest.Response response = this.Mount();
            Assert.That(response.Outcome, Is.EqualTo(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Mounted));
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Success));
            Assert.That(this.handler.OpenedSessionId, Is.EqualTo(7));
            this.session.Verify(session => session.MountRepository(RepoRoot), Times.Once);
            this.session.Verify(session => session.Dispose(), Times.Once);
        }

        [TestCase("ordinary-caller")]
        [TestCase("session-zero")]
        [TestCase("disconnected-session")]
        [TestCase("same-user")]
        [TestCase("different-session-owner")]
        [TestCase("no-session-user")]
        [TestCase("missing-registration-owner")]
        [TestCase("acl-owner-mismatch")]
        [TestCase("administrators-group-registration")]
        public void IneligibleOwnersNeverLaunch(string scenario)
        {
            switch (scenario)
            {
                case "ordinary-caller":
                    this.handler.Caller.IsAdministrator = false;
                    break;
                case "session-zero":
                    this.handler.Caller.SessionId = 0;
                    break;
                case "disconnected-session":
                    this.handler.ActiveSession = false;
                    break;
                case "same-user":
                    this.handler.Caller.UserSid = OwnerSid;
                    break;
                case "different-session-owner":
                    this.session.SetupGet(session => session.UserSid).Returns("S-1-5-21-100-200-300-1003");
                    break;
                case "no-session-user":
                    this.session.SetupGet(session => session.UserSid).Returns((string)null);
                    break;
                case "missing-registration-owner":
                    this.repos[0].OwnerSID = null;
                    break;
                case "acl-owner-mismatch":
                    this.session.Setup(session => session.OwnsRepository(RepoRoot)).Returns(false);
                    break;
                case "administrators-group-registration":
                    this.repos[0].OwnerSID = "S-1-5-32-544";
                    break;
            }

            Assert.That(this.Mount().Outcome, Is.EqualTo(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.NotApplicable));
            this.session.Verify(session => session.MountRepository(It.IsAny<string>()), Times.Never);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MissingOrAmbiguousRegistrationsNeverLaunch(bool duplicate)
        {
            if (duplicate)
            {
                this.repos.Add(new RepoRegistration(RepoRoot, OwnerSid));
            }
            else
            {
                this.repos.Clear();
            }

            Assert.That(this.Mount().Outcome, Is.EqualTo(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.NotApplicable));
            Assert.That(this.handler.OpenedSessionId, Is.Null);
        }

        [Test]
        public void AuthenticationFailureDoesNotReadRegistryOrOpenSession()
        {
            this.handler.Authenticated = false;
            Assert.That(this.Mount().Outcome, Is.EqualTo(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Failure));
            this.registry.Verify(registry => registry.TryGetActiveRepos(out It.Ref<List<RepoRegistration>>.IsAny, out It.Ref<string>.IsAny), Times.Never);
            Assert.That(this.handler.OpenedSessionId, Is.Null);
        }

        [Test]
        public void RegistryFailureIsNotAnIneligibleOwner()
        {
            string error = "Registry is unavailable.";
            this.registry.Setup(registry => registry.TryGetActiveRepos(out this.repos, out error)).Returns(false);
            NamedPipeMessages.MountAsSessionOwnerRequest.Response response = this.Mount();
            Assert.That(response.Outcome, Is.EqualTo(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Failure));
            Assert.That(response.ErrorMessage, Does.Contain("registry is unavailable"));
            Assert.That(this.handler.OpenedSessionId, Is.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ValidationAndLaunchFailuresRemainFailures(bool validationFailure)
        {
            if (validationFailure)
            {
                this.session.Setup(session => session.OwnsRepository(RepoRoot)).Throws(new IOException("Owner read failed."));
            }
            else
            {
                this.session.Setup(session => session.MountRepository(RepoRoot)).Returns(false);
            }

            NamedPipeMessages.MountAsSessionOwnerRequest.Response response = this.Mount();
            Assert.That(response.Outcome, Is.EqualTo(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Failure));
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.ErrorMessage, Is.Not.Empty);
            this.session.Verify(session => session.Dispose(), Times.Once);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(@"relative\repo")]
        public void InvalidPathsNeverOpenSession(string repoRoot)
        {
            NamedPipeMessages.MountAsSessionOwnerRequest.Response response = this.handler.Mount(
                new NamedPipeMessages.MountAsSessionOwnerRequest { EnlistmentRoot = repoRoot });
            Assert.That(response.Outcome, Is.EqualTo(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Failure));
            Assert.That(this.handler.OpenedSessionId, Is.Null);
        }

        private NamedPipeMessages.MountAsSessionOwnerRequest.Response Mount()
        {
            return this.handler.Mount(new NamedPipeMessages.MountAsSessionOwnerRequest { EnlistmentRoot = RepoRoot });
        }

        private class TestHandler : MountAsSessionOwnerHandler
        {
            private readonly ISessionOwnerMount session;

            public TestHandler(IRepoRegistry registry, ISessionOwnerMount session)
                : base(new MockTracer(), registry, null)
            {
                this.session = session;
            }

            public PipeClientIdentity Caller { get; set; }
            public bool ActiveSession { get; set; }
            public bool Authenticated { get; set; }
            public int? OpenedSessionId { get; private set; }

            protected override bool TryGetCaller(out PipeClientIdentity caller)
            {
                caller = this.Caller;
                return this.Authenticated;
            }

            protected override bool IsActiveSession(int sessionId)
            {
                Assert.That(sessionId, Is.EqualTo(this.Caller.SessionId));
                return this.ActiveSession;
            }

            protected override ISessionOwnerMount OpenSession(int sessionId)
            {
                this.OpenedSessionId = sessionId;
                return this.session;
            }
        }
    }
}
