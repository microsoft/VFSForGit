using System;
using System.Diagnostics;
using System.IO.Pipes;
using GVFS.Common.Git;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GVFS.Common.Tracing
{
    public class TelemetryDaemonEventListener : EventListener, IQueuedPipeStringWriterEventSink
    {
        private readonly string providerName;
        private readonly string enlistmentId;
        private readonly string mountId;
        private readonly string vfsVersion;
        private readonly string vfsArchitecture;
        private readonly TelemetryAggregator aggregator;

        private QueuedPipeStringWriter pipeWriter;

        internal TelemetryDaemonEventListener(
            string providerName,
            string enlistmentId,
            string mountId,
            string pipeName,
            IEventListenerEventSink eventSink,
            TimeProvider timeProvider = null,
            TimeSpan? writeTimeout = null)
            : base(EventLevel.Verbose, Keywords.Telemetry, eventSink)
        {
            this.providerName = providerName;
            this.enlistmentId = enlistmentId;
            this.mountId = mountId;
            this.vfsVersion = ProcessHelper.GetCurrentProcessVersion();
            this.vfsArchitecture = ProcessHelper.GetCurrentProcessArchitecture();
            this.aggregator = new TelemetryAggregator(timeProvider);

            this.pipeWriter = new QueuedPipeStringWriter(
                () => new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous),
                this,
                writeTimeout: writeTimeout);
            this.pipeWriter.Start();
        }

        public string GitCommandSessionId { get; set; }

        public static TelemetryDaemonEventListener CreateIfEnabled(string gitBinRoot, string providerName, string enlistmentId, string mountId, IEventListenerEventSink eventSink, TimeSpan? writeTimeout = null)
        {
            return CreateIfEnabled(gitBinRoot, providerName, enlistmentId, mountId, eventSink, globalConfigPath: null, writeTimeout: writeTimeout);
        }

        /// <summary>
        /// Creates a TelemetryDaemonEventListener if the telemetry pipe config
        /// is set.  When <paramref name="globalConfigPath"/> is provided, reads
        /// that file directly instead of using <c>git config --global</c>.
        /// This avoids mutating the process-wide HOME environment variable
        /// when the caller needs to read another user's config (e.g.
        /// GVFS.Service reading the logged-on user's .gitconfig).
        /// </summary>
        public static TelemetryDaemonEventListener CreateIfEnabled(string gitBinRoot, string providerName, string enlistmentId, string mountId, IEventListenerEventSink eventSink, string globalConfigPath, TimeSpan? writeTimeout = null)
        {
            // This listener is disabled unless the user specifies the proper git config setting.
            string telemetryPipe = GetConfigValue(gitBinRoot, GVFSConstants.GitConfig.GVFSTelemetryPipe, globalConfigPath);
            if (!string.IsNullOrEmpty(telemetryPipe))
            {
                return new TelemetryDaemonEventListener(providerName, enlistmentId, mountId, telemetryPipe, eventSink, writeTimeout: writeTimeout);
            }
            else
            {
                return null;
            }
        }

        public override void Dispose()
        {
            if (this.pipeWriter != null)
            {
                this.aggregator.Flush(this.SendMessage);
                this.pipeWriter.Stop();
                this.pipeWriter.Dispose();
                this.pipeWriter = null;
            }

            base.Dispose();
        }

        internal bool TryFlush(TimeSpan timeout)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            this.aggregator.Flush(this.SendMessage);
            TimeSpan remaining = timeout - elapsed.Elapsed;
            return this.pipeWriter.TryFlush(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }

        void IQueuedPipeStringWriterEventSink.OnStateChanged(
            QueuedPipeStringWriter writer,
            QueuedPipeStringWriterState state,
            Exception exception)
        {
            switch (state)
            {
                case QueuedPipeStringWriterState.Failing:
                    this.RaiseListenerFailure(exception?.ToString());
                    break;
                case QueuedPipeStringWriterState.Healthy:
                    this.RaiseListenerRecovery();
                    break;
            }
        }

        protected override void RecordMessageInternal(TraceEventMessage message)
        {
            this.aggregator.Record(message, this.SendMessage);
        }

        private void SendMessage(TraceEventMessage message)
        {
            string pipeMessage = this.CreatePipeMessage(message);

            bool dropped = !this.pipeWriter.TryEnqueue(pipeMessage);

            if (dropped)
            {
                this.RaiseListenerFailure("Pipe delivery queue is full. Message was dropped.");
            }
        }

        private static string GetConfigValue(string gitBinRoot, string configKey, string globalConfigPath = null)
        {
            string value = string.Empty;
            string error;

            GitProcess.ConfigResult result = GitProcess.GetFromSystemConfig(gitBinRoot, configKey);
            if (!result.TryParseAsString(out value, out error, defaultValue: string.Empty) || string.IsNullOrWhiteSpace(value))
            {
                if (!string.IsNullOrEmpty(globalConfigPath))
                {
                    result = GitProcess.GetFromFileConfig(gitBinRoot, globalConfigPath, configKey);
                }
                else
                {
                    result = GitProcess.GetFromGlobalConfig(gitBinRoot, configKey);
                }

                result.TryParseAsString(out value, out error, defaultValue: string.Empty);
            }

            return value.TrimEnd('\r', '\n');
        }

        private string CreatePipeMessage(TraceEventMessage message)
        {
            var pipeMessage = new PipeMessage
            {
                Version = this.vfsVersion,
                Architecture = this.vfsArchitecture,
                ProviderName = this.providerName,
                EventName = message.EventName,
                TracepointId = message.TracepointId,
                EventLevel = message.Level,
                EventOpcode = message.Opcode,
                Payload = new PipeMessage.PipeMessagePayload
                {
                    EnlistmentId = this.enlistmentId,
                    MountId = this.mountId,
                    GitCommandSessionId = message.EventName == TelemetryAggregator.SummaryEventName ? null : this.GitCommandSessionId,
                    Json = message.Payload
                },

                // Other TraceEventMessage properties are not used
            };

            return pipeMessage.ToJson();
        }

        public class PipeMessage
        {
            [JsonPropertyName("version")]
            public string Version { get; set; }
            [JsonPropertyName("architecture")]
            public string Architecture { get; set; }
            [JsonPropertyName("providerName")]
            public string ProviderName { get; set; }
            [JsonPropertyName("eventName")]
            public string EventName { get; set; }
            [JsonPropertyName("tracepointId")]
            public int TracepointId { get; set; }
            [JsonPropertyName("eventLevel")]
            public EventLevel EventLevel { get; set; }
            [JsonPropertyName("eventOpcode")]
            public EventOpcode EventOpcode { get; set; }
            [JsonPropertyName("payload")]
            public PipeMessagePayload Payload { get; set; }

            public static PipeMessage FromJson(string json)
            {
                return GVFSJsonOptions.Deserialize<PipeMessage>(json);
            }

            public string ToJson()
            {
                return GVFSJsonOptions.Serialize(this);
            }

            public class PipeMessagePayload
            {
                [JsonPropertyName("enlistmentId")]
                public string EnlistmentId { get; set; }
                [JsonPropertyName("mountId")]
                public string MountId { get; set; }
                [JsonPropertyName("gitCommandSessionId")]
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                public string GitCommandSessionId { get; set; }
                [JsonPropertyName("json")]
                public string Json { get; set; }
            }
        }
    }
}
