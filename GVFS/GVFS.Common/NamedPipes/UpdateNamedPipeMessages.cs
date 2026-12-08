using System.Text.Json.Serialization;

namespace GVFS.Common.NamedPipes
{
    public static partial class NamedPipeMessages
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        public sealed class StageUpdateRequest
        {
            public const string Header = nameof(StageUpdateRequest);

            public string InstallerPath { get; set; }
            public string ExpectedVersion { get; set; }

            public static StageUpdateRequest FromMessage(Message message)
            {
                return GVFSJsonOptions.Deserialize<StageUpdateRequest>(message.Body);
            }

            public Message ToMessage()
            {
                return new Message(Header, GVFSJsonOptions.Serialize(this));
            }

            public sealed class Response : BaseResponse<StageUpdateRequest>
            {
                public string AttemptId { get; set; }
                public string ExpectedVersion { get; set; }
                public bool Retryable { get; set; }

                public static Response FromMessage(Message message)
                {
                    return GVFSJsonOptions.Deserialize<Response>(message.Body);
                }
            }
        }
    }
}
