using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace GVFS.Common.Tracing
{
    /// <summary>
    /// Empty implementation of ITracer that does nothing
    /// </summary>
    public sealed class NullTracer : ITracer
    {
        private NullTracer()
        {
        }

        public static ITracer Instance { get; } = new NullTracer();

        void IDisposable.Dispose()
        {

        }

        void ITracer.RelatedError([TracepointId] int tracepointId, EventMetadata metadata, string message)
        {

        }

        void ITracer.RelatedError([TracepointId] int tracepointId, EventMetadata metadata, string message, Keywords keywords)
        {

        }

        void ITracer.RelatedError([TracepointId] int tracepointId, string message)
        {

        }

        void ITracer.RelatedError([TracepointId] int tracepointId, string format, params object[] args)
        {

        }

        void ITracer.RelatedEvent([TracepointId] int tracepointId, EventLevel level, string eventName, EventMetadata metadata)
        {

        }

        void ITracer.RelatedEvent([TracepointId] int tracepointId, EventLevel level, string eventName, EventMetadata metadata, Keywords keywords)
        {

        }

        void ITracer.RelatedInfo([TracepointId] int tracepointId, string message)
        {

        }

        void ITracer.RelatedInfo([TracepointId] int tracepointId, string format, params object[] args)
        {

        }

        void ITracer.RelatedInfo([TracepointId] int tracepointId, EventMetadata metadata, string message)
        {

        }

        void ITracer.RelatedWarning([TracepointId] int tracepointId, EventMetadata metadata, string message)
        {

        }

        void ITracer.RelatedWarning([TracepointId] int tracepointId, EventMetadata metadata, string message, Keywords keywords)
        {

        }

        void ITracer.RelatedWarning([TracepointId] int tracepointId, string message)
        {

        }

        void ITracer.RelatedWarning([TracepointId] int tracepointId, string format, params object[] args)
        {

        }

        void ITracer.SetGitCommandSessionId(string sessionId)
        {

        }

        ITracer ITracer. StartActivity([TracepointId] int tracepointId, string activityName, EventLevel level)
        {
            return this;
        }

        ITracer ITracer. StartActivity([TracepointId] int tracepointId, string activityName, EventLevel level, EventMetadata metadata)
        {
            return this;
        }

        ITracer ITracer. StartActivity([TracepointId] int tracepointId, string activityName, EventLevel level, Keywords startStopKeywords, EventMetadata metadata)
        {
            return this;
        }

        TimeSpan ITracer.Stop(EventMetadata metadata)
        {
            return TimeSpan.Zero;
        }
    }
}
