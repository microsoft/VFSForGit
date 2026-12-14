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
        [TestCase("null", "installer path")]
        [TestCase("{", "JSON")]
        [TestCase("{\"InstallerPath\":\"C:\\\\unused.exe\",\"ExpectedVersion\":\"2.1.1.1\",\"Arguments\":\"/DIR=caller\"}", "Arguments")]
        public void MalformedRequestReturnsExplicitFailure(string json, string phrase)
        {
            this.AssertFailure(new NamedPipeMessages.Message(NamedPipeMessages.StageUpdateRequest.Header, json), phrase);
        }

        [TestCase(@"\\server\share\SetupGVFS.exe", "2.1.1.1", "fixed local drive")]
        [TestCase(@"C:\unused.exe", "2.1", "canonical four-part")]
        [TestCase(@"C:\unused.exe", "02.1.1.1", "canonical four-part")]
        [TestCase(@"C:\unused.exe", "2.1.1.1 /DIR=caller", "canonical four-part")]
        public void UnsafePathOrVersionReturnsExplicitFailure(string path, string version, string phrase)
        {
            this.AssertFailure(new NamedPipeMessages.StageUpdateRequest
            {
                InstallerPath = path,
                ExpectedVersion = version
            }.ToMessage(), phrase);
        }

        [Test]
        public void SourceOpenFailureReturnsExplicitFailure()
        {
            this.AssertFailure(new NamedPipeMessages.StageUpdateRequest
            {
                InstallerPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.exe"),
                ExpectedVersion = "2.1.65535.65535"
            }.ToMessage());
        }

        [Test]
        public void StatusRequestRejectsNoncanonicalAttemptId()
        {
            string pipe = GVFSPlatform.Instance.GetGVFSServiceNamedPipeName(GVFSServiceProcess.TestServiceName);
            using (NamedPipeClient client = new NamedPipeClient(pipe))
            {
                Assert.That(client.Connect(), Is.True);
                client.SendRequest(new NamedPipeMessages.GetUpdateStatusRequest { AttemptId = @"..\record.json" }.ToMessage());
                NamedPipeMessages.Message message = client.ReadResponse();
                Assert.That(message.Header, Is.EqualTo("GetUpdateStatusRequestResponse"));
                NamedPipeMessages.GetUpdateStatusRequest.Response response = NamedPipeMessages.GetUpdateStatusRequest.Response.FromMessage(message);
                Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
                Assert.That(response.ErrorMessage, Does.Contain("canonical 32-character GUID"));
            }
        }

        private void AssertFailure(NamedPipeMessages.Message request, string phrase = null)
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
                if (phrase != null)
                {
                    Assert.That(response.ErrorMessage, Does.Contain(phrase));
                }

                Assert.That(response.AttemptId, Is.Null);
            }
        }
    }
}
