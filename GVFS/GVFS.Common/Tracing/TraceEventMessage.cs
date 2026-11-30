using System;

namespace GVFS.Common.Tracing
{
    public class TraceEventMessage
    {
        public TraceEventMessage([TracepointId] int tracepointId)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tracepointId);
            if (!TracepointCatalog.IsRegistered(tracepointId))
            {
                throw new ArgumentOutOfRangeException(nameof(tracepointId), tracepointId, "Build the caller assembly with the tracepoint source generator enabled.");
            }

            this.TracepointId = tracepointId;
        }

        [TracepointId]
        public int TracepointId { get; }

        public string EventName { get; set; }
        public Guid ActivityId { get; set; }
        public Guid ParentActivityId { get; set; }
        public EventLevel Level { get; set; }
        public Keywords Keywords { get; set; }
        public EventOpcode Opcode { get; set; }
        public string Payload { get; set; }
        public TelemetryAggregation TelemetryAggregation { get; set; }
    }
}
