using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common.Tracing;
using NUnit.Framework;
using System.Linq;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class JsonTracerTests
    {
        [TestCase]
        public void SeverityOverloadsAndImplicitActivityStopPreserveSourceIdentity()
        {
            using (JsonTracer tracer = new JsonTracer(10605, "Test", "Root", disableTelemetry: true))
            using (MockListener listener = new MockListener(EventLevel.Verbose, Keywords.Any))
            {
                tracer.AddEventListener(listener);
                tracer.WriteStartEvent(null, Keywords.Telemetry);
                tracer.RelatedInfo(10606, "info {0}", 1);
                tracer.RelatedWarning(10607, "warning {0}", 2);
                tracer.RelatedError(10608, "error {0}", 3);
                using (ITracer activity = tracer.StartActivity(10609, "Child", EventLevel.Informational, Keywords.Telemetry | Keywords.None, null))
                {
                    Assert.That(listener.Messages.Last().TracepointId, Is.EqualTo(10609));
                }

                tracer.Stop(null);
                Assert.That(listener.Messages.Select(message => message.TracepointId), Is.EqualTo(new[]
                {
                    10605, 10606, 10607, 10608,
                    10609, 10609, 10605,
                }));
                Assert.That(listener.Messages[4].ActivityId, Is.EqualTo(listener.Messages[5].ActivityId));
                Assert.That(listener.Messages[4].Opcode, Is.EqualTo(EventOpcode.Start));
                Assert.That(listener.Messages[5].Opcode, Is.EqualTo(EventOpcode.Stop));
            }
        }

        [TestCase]
        public void EventsAreFilteredByVerbosity()
        {
            using (JsonTracer tracer = new JsonTracer(10610, "Microsoft-GVFS-Test", "EventsAreFilteredByVerbosity1", disableTelemetry: true))
            using (MockListener listener = new MockListener(EventLevel.Informational, Keywords.Any))
            {
                tracer.AddEventListener(listener);

                tracer.RelatedEvent(10611, EventLevel.Informational, "ShouldReceive", metadata: null);
                listener.EventNamesRead.ShouldContain(name => name.Equals("ShouldReceive"));

                tracer.RelatedEvent(10612, EventLevel.Verbose, "ShouldNotReceive", metadata: null);
                listener.EventNamesRead.ShouldNotContain(name => name.Equals("ShouldNotReceive"));
            }

            using (JsonTracer tracer = new JsonTracer(10613, "Microsoft-GVFS-Test", "EventsAreFilteredByVerbosity2", disableTelemetry: true))
            using (MockListener listener = new MockListener(EventLevel.Verbose, Keywords.Any))
            {
                tracer.AddEventListener(listener);

                tracer.RelatedEvent(10614, EventLevel.Informational, "ShouldReceive", metadata: null);
                listener.EventNamesRead.ShouldContain(name => name.Equals("ShouldReceive"));

                tracer.RelatedEvent(10615, EventLevel.Verbose, "ShouldAlsoReceive", metadata: null);
                listener.EventNamesRead.ShouldContain(name => name.Equals("ShouldAlsoReceive"));
            }
        }

        [TestCase]
        public void EventsAreFilteredByKeyword()
        {
            // Network filters all but network out
            using (JsonTracer tracer = new JsonTracer(10616, "Microsoft-GVFS-Test", "EventsAreFilteredByKeyword1", disableTelemetry: true))
            using (MockListener listener = new MockListener(EventLevel.Verbose, Keywords.Network))
            {
                tracer.AddEventListener(listener);

                tracer.RelatedEvent(10617, EventLevel.Informational, "ShouldReceive", metadata: null, keyword: Keywords.Network);
                listener.EventNamesRead.ShouldContain(name => name.Equals("ShouldReceive"));

                tracer.RelatedEvent(10618, EventLevel.Verbose, "ShouldNotReceive", metadata: null);
                listener.EventNamesRead.ShouldNotContain(name => name.Equals("ShouldNotReceive"));
            }

            // Any filters nothing out
            using (JsonTracer tracer = new JsonTracer(10619, "Microsoft-GVFS-Test", "EventsAreFilteredByKeyword2", disableTelemetry: true))
            using (MockListener listener = new MockListener(EventLevel.Verbose, Keywords.Any))
            {
                tracer.AddEventListener(listener);

                tracer.RelatedEvent(10620, EventLevel.Informational, "ShouldReceive", metadata: null, keyword: Keywords.Network);
                listener.EventNamesRead.ShouldContain(name => name.Equals("ShouldReceive"));

                tracer.RelatedEvent(10621, EventLevel.Verbose, "ShouldAlsoReceive", metadata: null);
                listener.EventNamesRead.ShouldContain(name => name.Equals("ShouldAlsoReceive"));
            }

            // None filters everything out (including events marked as none)
            using (JsonTracer tracer = new JsonTracer(10622, "Microsoft-GVFS-Test", "EventsAreFilteredByKeyword3", disableTelemetry: true))
            using (MockListener listener = new MockListener(EventLevel.Verbose, Keywords.None))
            {
                tracer.AddEventListener(listener);

                tracer.RelatedEvent(10623, EventLevel.Informational, "ShouldNotReceive", metadata: null, keyword: Keywords.Network);
                listener.EventNamesRead.ShouldBeEmpty();

                tracer.RelatedEvent(10624, EventLevel.Verbose, "ShouldAlsoNotReceive", metadata: null);
                listener.EventNamesRead.ShouldBeEmpty();
            }
        }

        [TestCase]
        public void EventMetadataWithKeywordsIsOptional()
        {
            using (JsonTracer tracer = new JsonTracer(10625, "Microsoft-GVFS-Test", "EventMetadataWithKeywordsIsOptional", disableTelemetry: true))
            using (MockListener listener = new MockListener(EventLevel.Verbose, Keywords.Any))
            {
                tracer.AddEventListener(listener);

                tracer.RelatedWarning(10626, metadata: null, message: string.Empty, keywords: Keywords.Telemetry);
                listener.EventNamesRead.ShouldContain(x => x.Equals("Warning"));

                tracer.RelatedError(10627, metadata: null, message: string.Empty, keywords: Keywords.Telemetry);
                listener.EventNamesRead.ShouldContain(x => x.Equals("Error"));
            }
        }

        [TestCase]
        public void StartEventDoesNotDispatchTelemetry()
        {
            using (JsonTracer tracer = new JsonTracer(10628, "Microsoft-GVFS-Test", "StartEventDoesNotDispatchTelemetry", disableTelemetry: true))
            using (MockListener listener = new MockListener(EventLevel.Verbose, Keywords.Telemetry))
            {
                tracer.AddEventListener(listener);

                using (ITracer activity = tracer.StartActivity(10629, "TestActivity", EventLevel.Informational, Keywords.Telemetry, null))
                {
                    listener.EventNamesRead.ShouldBeEmpty();

                    activity.Stop(null);
                    listener.EventNamesRead.ShouldContain(x => x.Equals("TestActivity"));
                }
            }
        }

        [TestCase]
        public void StopEventIsDispatchedOnDispose()
        {
            using (JsonTracer tracer = new JsonTracer(10630, "Microsoft-GVFS-Test", "StopEventIsDispatchedOnDispose", disableTelemetry: true))
            using (MockListener listener = new MockListener(EventLevel.Verbose, Keywords.Telemetry))
            {
                tracer.AddEventListener(listener);

                using (ITracer activity = tracer.StartActivity(10631, "TestActivity", EventLevel.Informational, Keywords.Telemetry, null))
                {
                    listener.EventNamesRead.ShouldBeEmpty();
                }

                listener.EventNamesRead.ShouldContain(x => x.Equals("TestActivity"));
            }
        }
    }
}
