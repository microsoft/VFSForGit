using GVFS.Common.NamedPipes;
using GVFS.Platform.Windows;
using GVFS.Service;
using GVFS.Service.Handlers;
using GVFS.UnitTests.Mock.Common;
using Moq;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Windows.Platform
{
    [TestFixture]
    public class PipeClientIdentityTests
    {
        [TestCase(TokenImpersonationLevel.Identification, true)]
        [TestCase(TokenImpersonationLevel.Anonymous, false)]
        public void PipeAuthenticationUsesTheActualTokenNotMessageIdentity(TokenImpersonationLevel level, bool expected)
        {
            string pipeName = "GVFSOwnerMountTests-" + Guid.NewGuid().ToString("N");
            MockTracer tracer = new MockTracer();
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut))
            using (NamedPipeClient client = new NamedPipeClient(pipeName, level))
            {
                Task<PipeClientIdentity> authenticate = Task.Run(() =>
                {
                    server.WaitForConnection();
                    NamedPipeServer.Connection connection = new NamedPipeServer.Connection(server, tracer, () => false);
                    connection.ReadRequest();
                    bool authenticated = PipeClientIdentity.TryGet(connection, tracer, out PipeClientIdentity caller);
                    Assert.That(authenticated, Is.EqualTo(expected));
                    return caller;
                });

                Assert.That(client.Connect(), Is.True);
                client.SendRequest("Forged caller SID and session 999");
                Assert.That(authenticate.Wait(TimeSpan.FromSeconds(10)), Is.True, "Pipe authentication timed out.");
                PipeClientIdentity actual = authenticate.GetAwaiter().GetResult();
                if (expected)
                {
                    using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    using (Process process = Process.GetCurrentProcess())
                    {
                        Assert.That(actual.UserSid, Is.EqualTo(identity.User.Value));
                        Assert.That(actual.SessionId, Is.EqualTo(process.SessionId));
                        Assert.That(actual.IsAdministrator, Is.EqualTo(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)));
                    }
                }
                else
                {
                    Assert.That(actual, Is.Null);
                }
            }
        }

        [Test]
        public void MalformedOwnerRequestReturnsFailureWithoutReadingRegistry()
        {
            string pipeName = "GVFSOwnerMountTests-" + Guid.NewGuid().ToString("N");
            MockTracer tracer = new MockTracer();
            Mock<IRepoRegistry> registry = new Mock<IRepoRegistry>(MockBehavior.Strict);
            using (NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut))
            using (NamedPipeClient client = new NamedPipeClient(pipeName, TokenImpersonationLevel.Identification))
            {
                Task handleRequest = Task.Run(() =>
                {
                    server.WaitForConnection();
                    NamedPipeServer.Connection connection = new NamedPipeServer.Connection(server, tracer, () => false);
                    new MountAsSessionOwnerHandler(tracer, registry.Object, connection).Run(connection.ReadMessage());
                });

                Assert.That(client.Connect(), Is.True);
                client.SendRequest(new NamedPipeMessages.Message(NamedPipeMessages.MountAsSessionOwnerRequest.Header, "{"));
                Task<NamedPipeMessages.Message> readResponse = Task.Run(() => client.ReadResponse());
                Assert.That(Task.WaitAll(new Task[] { handleRequest, readResponse }, TimeSpan.FromSeconds(10)), Is.True, "Owner request timed out.");
                NamedPipeMessages.MountAsSessionOwnerRequest.Response response =
                    NamedPipeMessages.MountAsSessionOwnerRequest.Response.FromMessage(readResponse.GetAwaiter().GetResult());
                Assert.That(response.Outcome, Is.EqualTo(NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Failure));
                Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
                Assert.That(response.ErrorMessage, Is.Not.Empty);
            }
        }
    }
}
