using GVFS.Common;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Linq;

namespace GVFS.UnitTests.Mock.Common
{
    public class MockTracer : ITracer
    {
        private AutoResetEvent waitEvent;
        private readonly object relatedEventsLock = new object();

        public MockTracer()
        {
            this.waitEvent = new AutoResetEvent(false);
            this.RelatedInfoEvents = new List<string>();
            this.RelatedWarningEvents = new List<string>();
            this.RelatedErrorEvents = new List<string>();
            this.RelatedEventNames = new List<string>();
            this.RelatedEventLevels = new List<EventLevel>();
            this.RelatedEventKeywords = new List<Keywords>();
            this.RelatedEventMetadata = new List<EventMetadata>();
            this.RelatedEventTracepointIds = new List<int>();
            this.StopMetadata = new List<EventMetadata>();
            this.TelemetryWarnings = new List<EventMetadata>();
            this.StartMetadata = new List<EventMetadata>();
        }

        public MockTracer StartActivityTracer { get; private set; }
        public string WaitRelatedEventName { get; set; }
        public Action<string, EventMetadata> RelatedEventCallback { get; set; }

        public List<string> RelatedInfoEvents { get; }
        public List<string> RelatedWarningEvents { get; }
        public List<string> RelatedErrorEvents { get; }

        // Names of events reported via RelatedEvent (which, unlike RelatedInfo/Warning/Error,
        // do not otherwise get recorded). Lets tests assert a specific diagnostic event fired.
        public List<string> RelatedEventNames { get; }
        public List<EventLevel> RelatedEventLevels { get; }
        public List<Keywords> RelatedEventKeywords { get; }
        public List<EventMetadata> RelatedEventMetadata { get; }
        public List<int> RelatedEventTracepointIds { get; }

        // Metadata passed to each Stop() call, in order — lets tests assert on activity-summary
        // fields (e.g. HydrateFilesStage's FailureSignatureCounts) that Stop would otherwise discard.
        public List<EventMetadata> StopMetadata { get; }
        public List<EventMetadata> StartMetadata { get; }

        // Warnings reported with Keywords.Telemetry, which a telemetry listener would ship off the machine.
        public List<EventMetadata> TelemetryWarnings { get; }

        public void WaitForRelatedEvent()
        {
            this.waitEvent.WaitOne();
        }

        public virtual void RelatedEvent([TracepointId] int tracepointId, EventLevel error, string eventName, EventMetadata metadata)
        {
            this.RecordEvent(tracepointId, error, eventName, metadata, Keywords.None);
        }

        public virtual void RelatedEvent([TracepointId] int tracepointId, EventLevel error, string eventName, EventMetadata metadata, Keywords keyword)
        {
            this.RecordEvent(tracepointId, error, eventName, metadata, keyword);
        }

        public RecordedEvent[] SnapshotRelatedEvents()
        {
            lock (this.relatedEventsLock)
            {
                return this.RelatedEventNames.Select((name, index) => new RecordedEvent(
                    this.RelatedEventTracepointIds[index],
                    name,
                    this.RelatedEventLevels[index],
                    this.RelatedEventMetadata[index] == null ? null : new EventMetadata(this.RelatedEventMetadata[index]),
                    this.RelatedEventKeywords[index])).ToArray();
            }
        }

        private void RecordEvent([TracepointId] int tracepointId, EventLevel level, string eventName, EventMetadata metadata, Keywords keyword)
        {
            lock (this.relatedEventsLock)
            {
                this.RelatedEventNames.Add(eventName);
                this.RelatedEventLevels.Add(level);
                this.RelatedEventKeywords.Add(keyword);
                this.RelatedEventMetadata.Add(metadata);
                this.RelatedEventTracepointIds.Add(tracepointId);
                if (eventName == this.WaitRelatedEventName)
                {
                    this.waitEvent.Set();
                }
            }

            this.RelatedEventCallback?.Invoke(eventName, metadata);
        }

        public sealed class RecordedEvent
        {
            public RecordedEvent(int tracepointId, string name, EventLevel level, EventMetadata metadata, Keywords keyword)
            {
                this.TracepointId = tracepointId;
                this.Name = name;
                this.Level = level;
                this.Metadata = metadata;
                this.Keyword = keyword;
            }

            public string Name { get; }
            public int TracepointId { get; }
            public EventLevel Level { get; }
            public EventMetadata Metadata { get; }
            public Keywords Keyword { get; }
        }

        public void RelatedInfo([TracepointId] int tracepointId, string message)
        {
            this.RelatedInfoEvents.Add(message);
        }

        public void RelatedInfo([TracepointId] int tracepointId, EventMetadata metadata, string message)
        {
            metadata[TracingConstants.MessageKey.InfoMessage] = message;
            this.RelatedInfoEvents.Add(GVFSJsonOptions.Serialize(metadata));
        }

        public void RelatedInfo([TracepointId] int tracepointId, string format, params object[] args)
        {
            this.RelatedInfo(tracepointId, string.Format(format, args));
        }

        public void RelatedWarning([TracepointId] int tracepointId, EventMetadata metadata, string message)
        {
            if (metadata != null)
            {
                metadata[TracingConstants.MessageKey.WarningMessage] = message;
                this.RelatedWarningEvents.Add(GVFSJsonOptions.Serialize(metadata));
            }
            else if (message != null)
            {
                this.RelatedWarning(tracepointId, message);
            }
        }

        public void RelatedWarning([TracepointId] int tracepointId, EventMetadata metadata, string message, Keywords keyword)
        {
            this.RelatedWarning(tracepointId, metadata, message);
            if (metadata != null && (keyword & Keywords.Telemetry) != 0)
            {
                this.TelemetryWarnings.Add(metadata);
            }
        }

        public void RelatedWarning([TracepointId] int tracepointId, string message)
        {
            this.RelatedWarningEvents.Add(message);
        }

        public void RelatedWarning([TracepointId] int tracepointId, string format, params object[] args)
        {
            this.RelatedWarningEvents.Add(string.Format(format, args));
        }

        public void RelatedError([TracepointId] int tracepointId, EventMetadata metadata, string message)
        {
            metadata[TracingConstants.MessageKey.ErrorMessage] = message;
            this.RelatedErrorEvents.Add(GVFSJsonOptions.Serialize(metadata));
        }

        public void RelatedError([TracepointId] int tracepointId, EventMetadata metadata, string message, Keywords keyword)
        {
            this.RelatedError(tracepointId, metadata, message);
        }

        public void RelatedError([TracepointId] int tracepointId, string message)
        {
            this.RelatedErrorEvents.Add(message);
        }

        public void RelatedError([TracepointId] int tracepointId, string format, params object[] args)
        {
            this.RelatedErrorEvents.Add(string.Format(format, args));
        }

        public ITracer StartActivity([TracepointId] int tracepointId, string activityName, EventLevel level)
        {
            return this.StartActivity(tracepointId, activityName, level, metadata: null);
        }

        public ITracer StartActivity([TracepointId] int tracepointId, string activityName, EventLevel level, EventMetadata metadata)
        {
            return this.StartActivity(tracepointId, activityName, level, Keywords.None, metadata);
        }

        public ITracer StartActivity([TracepointId] int tracepointId, string activityName, EventLevel level, Keywords startStopKeywords, EventMetadata metadata)
        {
            this.StartMetadata.Add(metadata);
            this.StartActivityTracer = this.StartActivityTracer ?? new MockTracer();
            return this.StartActivityTracer;
        }

        public TimeSpan Stop(EventMetadata metadata)
        {
            this.StopMetadata.Add(metadata);
            return TimeSpan.Zero;
        }

        public void SetGitCommandSessionId(string sessionId)
        {
        }

        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (this.waitEvent != null)
                {
                    this.waitEvent.Dispose();
                    this.waitEvent = null;
                }
            }
        }
    }
}