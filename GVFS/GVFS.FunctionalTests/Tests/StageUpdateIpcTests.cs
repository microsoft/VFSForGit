using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.FunctionalTests.Tools;
using NUnit.Framework;
using System;
using System.IO;

namespace GVFS.FunctionalTests.Tests
{
    [TestFixture]
    public class StageUpdateIpcTests
    {
        [TestCase("null")]
        [TestCase("{")]
        [TestCase("{\"InstallerPath\":\"C:\\\\unused.exe\",\"ExpectedVersion\":\"2.1.1.1\",\"Arguments\":\"/DIR=caller\"}")]
        public void MalformedRequestReturnsExplicitFailure(string json)
        {
            this.AssertFailure(new NamedPipeMessages.Message(NamedPipeMessages.StageUpdateRequest.Header, json));
        }

        [TestCase(@"\\server\share\SetupGVFS.exe", "2.1.1.1")]
        [TestCase(@"C:\unused.exe", "2.1")]
        [TestCase(@"C:\unused.exe", "02.1.1.1")]
        [TestCase(@"C:\unused.exe", "2.1.1.1 /DIR=caller")]
        public void UnsafePathOrVersionReturnsExplicitFailure(string path, string version)
        {
            this.AssertFailure(new NamedPipeMessages.StageUpdateRequest
            {
                InstallerPath = path,
                ExpectedVersion = version
            }.ToMessage());
        }

        [Test]
        public void SourceOpenFailureReturnsExplicitFailureWithoutAStagedAttempt()
        {
            this.AssertFailure(new NamedPipeMessages.StageUpdateRequest
            {
                InstallerPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.exe"),
                ExpectedVersion = "2.1.65535.65535"
            }.ToMessage());
        }

        private void AssertFailure(NamedPipeMessages.Message request)
        {
            string pipe = GVFSPlatform.Instance.GetGVFSServiceNamedPipeName(GVFSServiceProcess.TestServiceName);
            using (NamedPipeClient client = new NamedPipeClient(pipe))
            {
                Assert.That(client.Connect(), Is.True);
                client.SendRequest(request);
                NamedPipeMessages.Message message = client.ReadResponse();
                Assert.That(message.Header, Is.EqualTo("StageUpdateRequestResponse"));
                NamedPipeMessages.StageUpdateRequest.Response response = NamedPipeMessages.StageUpdateRequest.Response.FromMessage(message);
                Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
                Assert.That(response.ErrorMessage, Is.Not.Empty);
                Assert.That(response.AttemptId, Is.Null);
            }
        }
    }
}
