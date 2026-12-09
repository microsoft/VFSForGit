using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.FunctionalTests.Tools;
using NUnit.Framework;

namespace GVFS.FunctionalTests.Tests
{
    [TestFixture]
    public class RunUpdateIpcTests
    {
        [TestCase("null", "canonical")]
        [TestCase("{", "JSON")]
        [TestCase("{\"AttemptId\":\"..\\\\record.json\"}", "canonical")]
        [TestCase("{\"AttemptId\":\"FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF\"}", "canonical")]
        [TestCase("{\"AttemptId\":\"00000000000000000000000000000000\"}", "canonical")]
        [TestCase("{\"AttemptId\":\"11111111111111111111111111111111\",\"Arguments\":\"/DIR=caller\"}", "Arguments")]
        public void RunRequestRejectsMalformedIdentifierAndCallerArguments(string json, string phrase)
        {
            string pipe = GVFSPlatform.Instance.GetGVFSServiceNamedPipeName(GVFSServiceProcess.TestServiceName);
            using (NamedPipeClient client = new NamedPipeClient(pipe))
            {
                Assert.That(client.Connect(), Is.True);
                client.SendRequest(new NamedPipeMessages.Message(NamedPipeMessages.RunUpdateRequest.Header, json));
                NamedPipeMessages.Message message = client.ReadResponse();
                Assert.That(message.Header, Is.EqualTo("RunUpdateRequestResponse"));
                NamedPipeMessages.RunUpdateRequest.Response response = NamedPipeMessages.RunUpdateRequest.Response.FromMessage(message);
                Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
                Assert.That(response.ErrorMessage, Does.Contain(phrase));
                Assert.That(response.AttemptId, Is.Null);
            }
        }
    }
}
