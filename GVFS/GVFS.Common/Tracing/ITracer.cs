using System;

namespace GVFS.Common.Tracing
{
    public interface ITracer : IDisposable
    {
        ITracer StartActivity([TracepointId] int tracepointId, string activityName, EventLevel level);

        ITracer StartActivity([TracepointId] int tracepointId, string activityName, EventLevel level, EventMetadata metadata);
        ITracer StartActivity([TracepointId] int tracepointId, string activityName, EventLevel level, Keywords startStopKeywords, EventMetadata metadata);

        void SetGitCommandSessionId(string sessionId);

        void RelatedEvent([TracepointId] int tracepointId, EventLevel level, string eventName, EventMetadata metadata);

        void RelatedEvent([TracepointId] int tracepointId, EventLevel level, string eventName, EventMetadata metadata, Keywords keywords);

        void RelatedInfo([TracepointId] int tracepointId, string message);

        void RelatedInfo([TracepointId] int tracepointId, string format, params object[] args);

        void RelatedInfo([TracepointId] int tracepointId, EventMetadata metadata, string message);

        void RelatedWarning([TracepointId] int tracepointId, EventMetadata metadata, string message);

        void RelatedWarning([TracepointId] int tracepointId, EventMetadata metadata, string message, Keywords keywords);

        void RelatedWarning([TracepointId] int tracepointId, string message);

        void RelatedWarning([TracepointId] int tracepointId, string format, params object[] args);

        void RelatedError([TracepointId] int tracepointId, EventMetadata metadata, string message);

        void RelatedError([TracepointId] int tracepointId, EventMetadata metadata, string message, Keywords keywords);

        void RelatedError([TracepointId] int tracepointId, string message);

        void RelatedError([TracepointId] int tracepointId, string format, params object[] args);

        TimeSpan Stop(EventMetadata metadata);
    }
}