using System;
using System.Collections.Generic;
using System.Threading;

namespace GVFS.Common.Tracing
{
    internal sealed class TelemetryAggregator
    {
        internal const int Capacity = 64;
        internal const string SummaryEventName = "TelemetrySummary";
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

        private readonly Lock gate = new Lock();
        private readonly TimeProvider timeProvider;
        private readonly Dictionary<(int TracepointId, Dimensions Dimensions), Counter> counters = new Dictionary<(int, Dimensions), Counter>();
        private readonly Dictionary<int, Counter> overflow = new Dictionary<int, Counter>();
        private long intervalStarted;

        public TelemetryAggregator(TimeProvider timeProvider = null)
        {
            this.timeProvider = timeProvider ?? TimeProvider.System;
            this.intervalStarted = this.timeProvider.GetTimestamp();
        }

        public void Record(TraceEventMessage message, Action<TraceEventMessage> emit)
        {
            List<Counter> completed = null;
            DateTime now;
            bool sample = true;
            lock (this.gate)
            {
                now = this.timeProvider.GetUtcNow().UtcDateTime;
                if (this.timeProvider.GetElapsedTime(this.intervalStarted) >= Interval)
                {
                    completed = this.Drain();
                }

                TelemetryAggregation aggregation = message.TelemetryAggregation;
                if (aggregation != null)
                {
                    (int TracepointId, Dimensions Dimensions) key = (message.TracepointId, new Dimensions(message.EventName, aggregation.Operation, aggregation.FailureCategory.ToString(), aggregation.Result, aggregation.PreviousState, message.Level, message.Opcode));
                    if (!this.counters.TryGetValue(key, out Counter counter))
                    {
                        if (this.counters.Count < Capacity)
                        {
                            counter = new Counter(message.TracepointId, key.Dimensions, now);
                            this.counters.Add(key, counter);
                        }
                        else
                        {
                            // Generated module inventories bound this dictionary independently of dimension cardinality.
                            if (!this.overflow.TryGetValue(message.TracepointId, out counter))
                            {
                                counter = new Counter(message.TracepointId, new Dimensions(message.EventName, "Overflow", "Overflow", "Overflow", null, message.Level, message.Opcode), now, isOverflow: true);
                                this.overflow.Add(message.TracepointId, counter);
                            }
                            else
                            {
                                counter.MixedLevel |= counter.Key.Level != message.Level;
                                counter.MixedOpcode |= counter.Key.Opcode != message.Opcode;
                            }
                        }
                    }

                    sample = counter.ObservedCount == 0 && !counter.IsOverflow;
                    counter.ObservedCount += aggregation.Count;
                    counter.LastObservedAtUtc = now;
                    if (sample)
                    {
                        ++counter.SampleCount;
                    }
                }
            }

            EmitSummaries(completed, now, emit);
            if (sample)
            {
                emit(message);
            }
        }

        public void Flush(Action<TraceEventMessage> emit)
        {
            List<Counter> completed;
            lock (this.gate)
            {
                completed = this.Drain();
            }

            EmitSummaries(completed, this.timeProvider.GetUtcNow().UtcDateTime, emit);
        }

        private static void EmitSummaries(List<Counter> completed, DateTime now, Action<TraceEventMessage> emit)
        {
            if (completed == null)
            {
                return;
            }

            foreach (Counter counter in completed)
            {
                EventMetadata metadata = new EventMetadata
                {
                    { "TelemetrySchemaVersion", TelemetryAggregation.SchemaVersion },
                    { "TelemetryAggregation", "Summary" },
                    { "OriginalEventName", counter.IsOverflow ? "Overflow" : counter.Key.EventName },
                    { "OriginalTracepointId", counter.TracepointId },
                    { "Operation", counter.Key.Operation },
                    { "FailureCategory", counter.Key.Category },
                    { "AggregationResult", counter.Key.Result },
                    { "ObservedCount", counter.ObservedCount },
                    { "SampleCount", counter.SampleCount },
                    { "SuppressedCount", counter.ObservedCount - counter.SampleCount },
                    { "IntervalStartUtc", counter.StartedAtUtc.ToString("O") },
                    { "IntervalEndUtc", now.ToString("O") },
                    { "LastObservedAtUtc", counter.LastObservedAtUtc.ToString("O") },
                    { "OverflowCount", counter.IsOverflow ? counter.ObservedCount : 0L },
                };
                if (!counter.MixedLevel)
                {
                    metadata.Add("OriginalEventLevel", (int)counter.Key.Level);
                }

                if (!counter.MixedOpcode)
                {
                    metadata.Add("OriginalEventOpcode", (int)counter.Key.Opcode);
                }

                if (counter.Key.PreviousState != null)
                {
                    metadata.Add("PreviousState", counter.Key.PreviousState);
                }

                emit(new TraceEventMessage(counter.TracepointId)
                {
                    EventName = SummaryEventName,
                    Level = EventLevel.Informational,
                    Keywords = Keywords.Telemetry,
                    Opcode = EventOpcode.Info,
                    Payload = EventMetadataConverter.SerializeToString(metadata),
                });
            }
        }

        private List<Counter> Drain()
        {
            List<Counter> completed = new List<Counter>(this.counters.Values);
            completed.AddRange(this.overflow.Values);
            this.overflow.Clear();

            this.counters.Clear();
            this.intervalStarted = this.timeProvider.GetTimestamp();
            return completed;
        }

        private readonly record struct Dimensions(string EventName, string Operation, string Category, string Result, string PreviousState, EventLevel Level, EventOpcode Opcode);

        private sealed class Counter
        {
            public Counter([TracepointId] int tracepointId, Dimensions key, DateTime startedAtUtc, bool isOverflow = false)
            {
                this.TracepointId = tracepointId;
                this.Key = key;
                this.IsOverflow = isOverflow;
                this.StartedAtUtc = startedAtUtc;
                this.LastObservedAtUtc = startedAtUtc;
            }

            [TracepointId]
            public int TracepointId { get; }
            public Dimensions Key { get; }
            public bool IsOverflow { get; }
            public bool MixedLevel { get; set; }
            public bool MixedOpcode { get; set; }
            public DateTime StartedAtUtc { get; }
            public long ObservedCount { get; set; }
            public long SampleCount { get; set; }
            public DateTime LastObservedAtUtc { get; set; }
        }
    }
}
