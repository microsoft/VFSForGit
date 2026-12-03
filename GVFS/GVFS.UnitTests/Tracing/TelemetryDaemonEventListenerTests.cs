using System.Linq;
using System.Text.Json;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using NUnit.Framework;

namespace GVFS.UnitTests.Tracing
{
    [TestFixture]
    public class TelemetryDaemonEventListenerTests
    {
        [TestCase("2147483648")]
        [TestCase("-2147483649")]
        [Category(GVFS.UnitTests.Category.CategoryConstants.ExceptionExpected)]
        public void PipeMessagesRejectTracepointIdsOutsideTheInt32Range(string id)
        {
            Assert.Throws<JsonException>(() => TelemetryDaemonEventListener.PipeMessage.FromJson("{\"tracepointId\":" + id + "}"));
        }

        [TestCase(2147483646)]
        [TestCase(int.MaxValue)]
        public void TraceMessageDataIsCorrectFormat(int tracepointId)
        {
            const string vfsVersion = "test-vfsVersion";
            const string vfsArchitecture = "test-architecture";
            const string providerName = "test-ProviderName";
            const string eventName = "test-eventName";
            const EventLevel level = EventLevel.Error;
            const EventOpcode opcode = EventOpcode.Start;
            const string enlistmentId = "test-enlistmentId";
            const string mountId = "test-mountId";
            const string gitCommandSessionId = "test_sessionId";
            const string payload = "test-payload";

            TelemetryDaemonEventListener.PipeMessage message = new TelemetryDaemonEventListener.PipeMessage
            {
                Version = vfsVersion,
                Architecture = vfsArchitecture,
                ProviderName = providerName,
                EventName = eventName,
                TracepointId = tracepointId,
                EventLevel = level,
                EventOpcode = opcode,
                Payload = new TelemetryDaemonEventListener.PipeMessage.PipeMessagePayload
                {
                    EnlistmentId = enlistmentId,
                    MountId = mountId,
                    GitCommandSessionId = gitCommandSessionId,
                    Json = payload
                },
            };

            string messageJson = message.ToJson();

            using (JsonDocument doc = JsonDocument.Parse(messageJson))
            {
                JsonElement root = doc.RootElement;
                root.EnumerateObject().Count().ShouldEqual(8);
                root.GetProperty("tracepointId").GetInt32().ShouldEqual(tracepointId);
                root.GetProperty("version").GetString().ShouldEqual(vfsVersion);
                root.GetProperty("architecture").GetString().ShouldEqual(vfsArchitecture);
                root.GetProperty("providerName").GetString().ShouldEqual(providerName);
                root.GetProperty("eventName").GetString().ShouldEqual(eventName);
                root.GetProperty("eventLevel").GetInt32().ShouldEqual((int)level);
                root.GetProperty("eventOpcode").GetInt32().ShouldEqual((int)opcode);

                JsonElement payloadElement = root.GetProperty("payload");
                payloadElement.EnumerateObject().Count().ShouldEqual(4);
                payloadElement.GetProperty("enlistmentId").GetString().ShouldEqual(enlistmentId);
                payloadElement.GetProperty("mountId").GetString().ShouldEqual(mountId);
                payloadElement.GetProperty("gitCommandSessionId").GetString().ShouldEqual(gitCommandSessionId);
                payloadElement.GetProperty("json").GetString().ShouldEqual(payload);
            }

            TelemetryDaemonEventListener.PipeMessage.FromJson(messageJson).TracepointId.ShouldEqual(tracepointId);
        }
    }
}
