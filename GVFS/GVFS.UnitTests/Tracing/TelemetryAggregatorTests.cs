using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using GVFS.Common.Tracing;
using NUnit.Framework;

namespace GVFS.UnitTests.Tracing
{
    [TestFixture]
    public class TelemetryAggregatorTests
    {
        [TestCase]
        public void StormRetainsOneSampleAndExactIntervalCounters()
        {
            TestClock clock = new TestClock();
            TelemetryAggregator aggregator = new TelemetryAggregator(clock);
            List<TraceEventMessage> output = new List<TraceEventMessage>();
            clock.Advance(TimeSpan.FromSeconds(5));
            for (int i = 0; i < 10000; ++i)
            {
                TraceEventMessage message = CreateMessage("QueryFileSizes");
                message.Payload = "{\"RequestId\":" + i + "}";
                aggregator.Record(message, output.Add);
            }

            Assert.That(output.Count, Is.EqualTo(1));
            clock.Advance(TimeSpan.FromSeconds(60));
            aggregator.Record(new TraceEventMessage(10636) { EventName = "UnfamiliarFailure" }, output.Add);

            Assert.That(output.Select(message => message.EventName), Is.EqualTo(new[] { "NetworkError", "TelemetrySummary", "UnfamiliarFailure" }));
            using (JsonDocument summary = JsonDocument.Parse(output[1].Payload))
            {
                JsonElement root = summary.RootElement;
                AssertCounts(root, 10000, 1, 9999);
                Assert.That(root.GetProperty("Operation").GetString(), Is.EqualTo("QueryFileSizes"));
                Assert.That(root.GetProperty("IntervalStartUtc").GetDateTime(), Is.EqualTo(clock.UtcStart.AddSeconds(5).UtcDateTime));
                Assert.That(root.GetProperty("IntervalEndUtc").GetDateTime(), Is.EqualTo(clock.UtcStart.AddSeconds(65).UtcDateTime));
                Assert.That(root.TryGetProperty("RequestId", out _), Is.False);
                Assert.That(root.GetProperty("OriginalEventName").GetString(), Is.EqualTo("NetworkError"));
                Assert.That(root.GetProperty("TelemetrySchemaVersion").GetInt32(), Is.EqualTo(3));
                Assert.That(root.GetProperty("OriginalTracepointId").GetInt32(), Is.EqualTo(output[0].TracepointId));
                Assert.That(output[1].TracepointId, Is.EqualTo(output[0].TracepointId));
                Assert.That(root.GetProperty("TelemetryAggregation").GetString(), Is.EqualTo("Summary"));
                Assert.That(root.GetProperty("AggregationResult").GetString(), Is.EqualTo("Rejected"));
                Assert.That(root.GetProperty("OverflowCount").GetInt64(), Is.Zero);
                Assert.That(root.GetProperty("LastObservedAtUtc").GetDateTime(), Is.EqualTo(clock.UtcStart.AddSeconds(5).UtcDateTime));
                Assert.That(root.TryGetProperty("PreviousState", out _), Is.False);
                Assert.That(output[1].Level, Is.EqualTo(EventLevel.Informational));
                Assert.That(output[1].Opcode, Is.EqualTo(EventOpcode.Info));
            }

            aggregator.Record(CreateMessage("QueryFileSizes"), output.Add);
            Assert.That(output.Count, Is.EqualTo(4), "The new interval permits a fresh sample.");
            aggregator.Flush(output.Add);
            aggregator.Flush(output.Add);
            Assert.That(output.Count, Is.EqualTo(5), "Repeated disposal flushes must not duplicate counters.");
        }

        [TestCase]
        public void CapacityOverflowIsBoundedAndCountedWithoutHidingUnknownFailures()
        {
            TelemetryAggregator aggregator = new TelemetryAggregator();
            List<TraceEventMessage> output = new List<TraceEventMessage>();
            for (int i = 0; i < TelemetryAggregator.Capacity + 100; ++i)
            {
                aggregator.Record(CreateMessage("Operation" + i), output.Add);
            }

            TraceEventMessage unknown = new TraceEventMessage(10637) { EventName = "NewNetworkFailure", Payload = "{\"HttpStatusCode\":401}" };
            aggregator.Record(unknown, output.Add);
            Assert.That(output.Count, Is.EqualTo(TelemetryAggregator.Capacity + 1));
            Assert.That(output.Last(), Is.SameAs(unknown));
            aggregator.Record(CreateMessage("Operation0"), output.Add);

            aggregator.Flush(output.Add);
            Assert.That(output.Count(message => message.EventName == "TelemetrySummary"), Is.EqualTo(TelemetryAggregator.Capacity + 1));
            using (JsonDocument overflow = JsonDocument.Parse(output.Last().Payload))
            {
                AssertCounts(overflow.RootElement, 100, 0, 100);
                Assert.That(overflow.RootElement.GetProperty("OverflowCount").GetInt64(), Is.EqualTo(100));
                Assert.That(overflow.RootElement.GetProperty("OriginalEventName").GetString(), Is.EqualTo("Overflow"));
                Assert.That(overflow.RootElement.GetProperty("Operation").GetString(), Is.EqualTo("Overflow"));
            }

            using (JsonDocument tracked = JsonDocument.Parse(output.First(message => message.EventName == "TelemetrySummary").Payload))
            {
                AssertCounts(tracked.RootElement, 2, 1, 1);
            }
        }

        [TestCase]
        public void ConcurrentObservationsDoNotDuplicateSamplesOrLoseCounts()
        {
            TelemetryAggregator aggregator = new TelemetryAggregator();
            ConcurrentQueue<TraceEventMessage> output = new ConcurrentQueue<TraceEventMessage>();
            Parallel.For(0, 10000, i => aggregator.Record(CreateMessage("Download"), output.Enqueue));
            Assert.That(output.Count, Is.EqualTo(1));

            aggregator.Flush(output.Enqueue);
            using (JsonDocument summary = JsonDocument.Parse(output.Last().Payload))
            {
                AssertCounts(summary.RootElement, 10000, 1, 9999);
            }
        }

        [TestCase]
        public void EvictionBatchWeightsKeepSuccessAndFailureSeparate()
        {
            TelemetryAggregator aggregator = new TelemetryAggregator();
            List<TraceEventMessage> output = new List<TraceEventMessage>();
            aggregator.Record(CreateMessage("EvictLruCommit", TelemetryFailureCategory.None, "Succeeded", 12), output.Add);
            aggregator.Record(CreateMessage("EvictLruCommit", TelemetryFailureCategory.EvictionUnavailable, "CouldNotEvict", 3), output.Add);
            aggregator.Flush(output.Add);

            using (JsonDocument success = JsonDocument.Parse(output[2].Payload))
            using (JsonDocument failure = JsonDocument.Parse(output[3].Payload))
            {
                AssertCounts(success.RootElement, 12, 1, 11);
                AssertCounts(failure.RootElement, 3, 1, 2);
                Assert.That(success.RootElement.GetProperty("AggregationResult").GetString(), Is.EqualTo("Succeeded"));
                Assert.That(failure.RootElement.GetProperty("AggregationResult").GetString(), Is.EqualTo("CouldNotEvict"));
            }
        }

        [TestCase("event")]
        [TestCase("operation")]
        [TestCase("category")]
        [TestCase("result")]
        [TestCase("level")]
        [TestCase("opcode")]
        [TestCase("tracepoint")]
        public void EachKeyDimensionKeepsItsOwnSample(string dimension)
        {
            TelemetryAggregator aggregator = new TelemetryAggregator();
            List<TraceEventMessage> output = new List<TraceEventMessage>();
            TraceEventMessage first = CreateMessage("Download");
            TraceEventMessage second = CreateMessage(
                dimension == "operation" ? "QueryFileSizes" : "Download",
                dimension == "category" ? TelemetryFailureCategory.NetworkUnavailable : TelemetryFailureCategory.CircuitBreakerOpen,
                dimension == "result" ? "Failed" : "Rejected");
            if (dimension == "event")
            {
                second.EventName = "Error";
            }
            else if (dimension == "level")
            {
                second.Level = EventLevel.Warning;
            }
            else if (dimension == "opcode")
            {
                second.Opcode = EventOpcode.Stop;
            }
            else if (dimension == "tracepoint")
            {
                second = CreateOtherMessage("Download");
            }

            aggregator.Record(first, output.Add);
            aggregator.Record(second, output.Add);
            aggregator.Record(first, output.Add);
            aggregator.Record(second, output.Add);
            Assert.That(output.Count, Is.EqualTo(2));
            aggregator.Flush(output.Add);
            foreach (TraceEventMessage summary in output.Skip(2))
            {
                using (JsonDocument payload = JsonDocument.Parse(summary.Payload))
                {
                    AssertCounts(payload.RootElement, 2, 1, 1);
                }
            }
        }

        [TestCase]
        public void OverflowRetainsSeparateSourceIdsWithBoundedDimensionCardinality()
        {
            TelemetryAggregator aggregator = new TelemetryAggregator();
            List<TraceEventMessage> output = new List<TraceEventMessage>();
            for (int i = 0; i < TelemetryAggregator.Capacity; ++i)
            {
                aggregator.Record(CreateMessage("Fill" + i), output.Add);
            }

            for (int i = 0; i < 10000; ++i)
            {
                aggregator.Record(CreateMessage("Overflow" + i), output.Add);
                aggregator.Record(CreateOtherMessage("Overflow" + i), output.Add);
            }

            Assert.That(output.Count, Is.EqualTo(TelemetryAggregator.Capacity));
            aggregator.Flush(output.Add);
            TraceEventMessage[] fallback = output.Skip(TelemetryAggregator.Capacity * 2).ToArray();
            Assert.That(fallback.Length, Is.EqualTo(2));
            Assert.That(fallback[0].TracepointId, Is.Not.EqualTo(fallback[1].TracepointId));
            foreach (TraceEventMessage message in fallback)
            {
                using JsonDocument payload = JsonDocument.Parse(message.Payload);
                AssertCounts(payload.RootElement, 10000, 0, 10000);
                Assert.That(payload.RootElement.GetProperty("OriginalTracepointId").GetInt32(), Is.EqualTo(message.TracepointId));
                Assert.That(payload.RootElement.GetProperty("OverflowCount").GetInt64(), Is.EqualTo(10000));
                Assert.That(payload.RootElement.GetProperty("AggregationResult").GetString(), Is.EqualTo("Overflow"));
                Assert.That(payload.RootElement.GetProperty("TelemetrySchemaVersion").GetInt32(), Is.EqualTo(3));
                Assert.That(payload.RootElement.GetProperty("OriginalEventName").GetString(), Is.EqualTo("Overflow"));
            }

            int flushed = output.Count;
            aggregator.Flush(output.Add);
            Assert.That(output.Count, Is.EqualTo(flushed));
        }

        private static TraceEventMessage CreateOtherMessage(string operation)
        {
            return new TraceEventMessage(10638)
            {
                EventName = "NetworkError",
                Level = EventLevel.Error,
                Keywords = Keywords.Telemetry,
                TelemetryAggregation = new TelemetryAggregation(operation, TelemetryFailureCategory.CircuitBreakerOpen, "Rejected"),
            };
        }

        [TestCase("event")]
        [TestCase("level")]
        [TestCase("opcode")]
        public void OverflowKeepsLegacyMarkersAndOmitsOnlyMixedDimensions(string dimension)
        {
            TelemetryAggregator aggregator = new TelemetryAggregator();
            List<TraceEventMessage> output = new List<TraceEventMessage>();
            for (int i = 0; i < TelemetryAggregator.Capacity; ++i)
            {
                aggregator.Record(CreateMessage("Fill" + i), output.Add);
            }

            TraceEventMessage message = CreateMessage("Overflow");
            aggregator.Record(message, output.Add);
            if (dimension == "event")
            {
                message.EventName = "OtherEvent";
            }
            else if (dimension == "level")
            {
                message.Level = EventLevel.Warning;
            }
            else
            {
                message.Opcode = EventOpcode.Stop;
            }
            aggregator.Record(message, output.Add);
            aggregator.Flush(output.Add);

            using JsonDocument payload = JsonDocument.Parse(output.Last().Payload);
            AssertCounts(payload.RootElement, 2, 0, 2);
            Assert.That(output.Last().TracepointId, Is.EqualTo(message.TracepointId));
            Assert.That(payload.RootElement.GetProperty("OriginalEventName").GetString(), Is.EqualTo("Overflow"));
            Assert.That(payload.RootElement.TryGetProperty("OriginalEventLevel", out JsonElement level), Is.EqualTo(dimension != "level"));
            Assert.That(payload.RootElement.TryGetProperty("OriginalEventOpcode", out JsonElement opcode), Is.EqualTo(dimension != "opcode"));
            if (dimension != "level")
            {
                Assert.That(level.GetInt32(), Is.EqualTo((int)EventLevel.Error));
            }

            if (dimension != "opcode")
            {
                Assert.That(opcode.GetInt32(), Is.EqualTo((int)EventOpcode.Info));
            }
        }

        private static TraceEventMessage CreateMessage(
            string operation,
            TelemetryFailureCategory category = TelemetryFailureCategory.CircuitBreakerOpen,
            string result = "Rejected",
            long count = 1)
        {
            return new TraceEventMessage(10639)
            {
                EventName = "NetworkError",
                Level = EventLevel.Error,
                Keywords = Keywords.Telemetry,
                TelemetryAggregation = new TelemetryAggregation(operation, category, result, count),
            };
        }

        private static void AssertCounts(JsonElement root, long observed, long sampled, long suppressed)
        {
            Assert.That(root.GetProperty("ObservedCount").GetInt64(), Is.EqualTo(observed));
            Assert.That(root.GetProperty("SampleCount").GetInt64(), Is.EqualTo(sampled));
            Assert.That(root.GetProperty("SuppressedCount").GetInt64(), Is.EqualTo(suppressed));
        }

        internal sealed class TestClock : TimeProvider
        {
            private TimeSpan elapsed;

            public DateTimeOffset UtcStart { get; } = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override DateTimeOffset GetUtcNow() => this.UtcStart + this.elapsed;
            public override long GetTimestamp() => this.elapsed.Ticks;

            public void Advance(TimeSpan interval)
            {
                this.elapsed += interval;
            }
        }
    }
}
