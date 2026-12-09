using System.Text.Json.Serialization;

namespace GVFS.Common.NamedPipes
{
    public static partial class NamedPipeMessages
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        public sealed class RunUpdateRequest
        {
            public const string Header = nameof(RunUpdateRequest);
            public string AttemptId { get; set; }

            public static RunUpdateRequest FromMessage(Message message)
            {
                return GVFSJsonOptions.Deserialize<RunUpdateRequest>(message.Body);
            }

            public Message ToMessage()
            {
                return new Message(Header, GVFSJsonOptions.Serialize(this));
            }

            public sealed class Response
            {
                public const string Header = RunUpdateRequest.Header + ResponseSuffix;
                public CompletionState State { get; set; }
                public string ErrorMessage { get; set; }
                public bool Retryable { get; set; }
                public string AttemptId { get; set; }

                public Message ToMessage()
                {
                    return new Message(Header, GVFSJsonOptions.Serialize(this));
                }

                public static Response FromMessage(Message message)
                {
                    return GVFSJsonOptions.Deserialize<Response>(message.Body);
                }
            }
        }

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

            public sealed class Response
            {
                public const string Header = StageUpdateRequest.Header + ResponseSuffix;

                public CompletionState State { get; set; }
                public string ErrorMessage { get; set; }
                public string AttemptId { get; set; }
                public string ExpectedVersion { get; set; }
                public string AttemptState { get; set; }
                public string AttemptError { get; set; }
                public bool Retryable { get; set; }

                public Message ToMessage()
                {
                    return new Message(Header, GVFSJsonOptions.Serialize(this));
                }

                public static Response FromMessage(Message message)
                {
                    return GVFSJsonOptions.Deserialize<Response>(message.Body);
                }
            }

        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        public sealed class GetUpdateStatusRequest
        {
            public const string Header = nameof(GetUpdateStatusRequest);

            public string AttemptId { get; set; }

            public static GetUpdateStatusRequest FromMessage(Message message)
            {
                return GVFSJsonOptions.Deserialize<GetUpdateStatusRequest>(message.Body);
            }

            public Message ToMessage()
            {
                return new Message(Header, GVFSJsonOptions.Serialize(this));
            }

            public sealed class Response
            {
                public const string Header = GetUpdateStatusRequest.Header + ResponseSuffix;

                public CompletionState State { get; set; }
                public string ErrorMessage { get; set; }
                public bool Retryable { get; set; }
                public string AttemptId { get; set; }
                public string ExpectedVersion { get; set; }
                public string AttemptState { get; set; }
                public string AttemptError { get; set; }
                public int? InstallerExitCode { get; set; }
                public bool CleanupComplete { get; set; }

                public Message ToMessage()
                {
                    return new Message(Header, GVFSJsonOptions.Serialize(this));
                }

                public static Response FromMessage(Message message)
                {
                    return GVFSJsonOptions.Deserialize<Response>(message.Body);
                }
            }
        }
    }
}
