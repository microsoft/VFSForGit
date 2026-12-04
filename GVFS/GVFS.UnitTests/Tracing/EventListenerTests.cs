using System;
using System.Globalization;
using System.Reflection;
using GVFS.Common.Tracing;
using Moq;
using NUnit.Framework;

namespace GVFS.UnitTests.Tracing
{
    [TestFixture]
    public class EventListenerTests
    {
        [TestCase(2147483646, EventOpcode.Info, "Information [TracepointId=2147483646] {\"value\":1}")]
        [TestCase(int.MaxValue, EventOpcode.Stop, "Information (Stop) [TracepointId=2147483647] {\"value\":1}")]
        public void DiagnosticLogLinesRetainInvariantSourceIdentity(int tracepointId, EventOpcode opcode, string expectedSuffix)
        {
            CultureInfo previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
                TestEventListener listener = new TestEventListener(EventLevel.Informational, Keywords.Any, null);
                Assert.That(listener.Format(tracepointId, opcode), Does.EndWith("] " + expectedSuffix));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [TestCase(0)]
        [TestCase(-1)]
        [TestCase(1)]
        [Category(GVFS.UnitTests.Category.CategoryConstants.ExceptionExpected)]
        public void RuntimeConstructionRejectsInvalidOrUnregisteredIds(int tracepointId)
        {
            // Reflection exercises the runtime guard without bypassing the compiler contract in product code.
            foreach (Type type in new[] { typeof(TraceEventMessage), typeof(JsonTracer) })
            {
                object[] arguments = type == typeof(TraceEventMessage)
                    ? new object[] { tracepointId }
                    : new object[] { tracepointId, "Test", "Invalid", true };
                TargetInvocationException exception = Assert.Throws<TargetInvocationException>(() => Activator.CreateInstance(type, arguments));
                Assert.That(exception.InnerException, Is.TypeOf<ArgumentOutOfRangeException>());
                ArgumentOutOfRangeException range = (ArgumentOutOfRangeException)exception.InnerException;
                Assert.That(range.ParamName, Is.EqualTo("tracepointId"));
                Assert.That(range.ActualValue, Is.EqualTo(tracepointId));
            }
        }

        [TestCase]
        [Category(GVFS.UnitTests.Category.CategoryConstants.ExceptionExpected)]
        public void GeneratedRegistrationValidatesTheBatchBeforeChangingTheInventory()
        {
            MethodInfo register = typeof(TracepointCatalog).GetMethod("RegisterGeneratedIds");
            TargetInvocationException exception = Assert.Throws<TargetInvocationException>(() =>
                register.Invoke(null, new object[] { new[] { 1, 0 } }));
            Assert.That(exception.InnerException, Is.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(TracepointCatalog.IsRegistered(1), Is.False);
        }

        [TestCase]
        public void EventListener_RecordMessage_ExceptionThrownInternally_RaisesFailureEventWithErrorMessage()
        {
            string expectedErrorMessage = $"test error message unique={Guid.NewGuid():N}";

            Mock<IEventListenerEventSink> eventSink = new Mock<IEventListenerEventSink>();

            TraceEventMessage message = new TraceEventMessage(10635) { Level = EventLevel.Error, Keywords = Keywords.None };
            TestEventListener listener = new TestEventListener(EventLevel.Informational, Keywords.Any, eventSink.Object)
            {
                RecordMessageInternalCallback = _ => throw new Exception(expectedErrorMessage)
            };

            listener.RecordMessage(message);

            eventSink.Verify(
                x => x.OnListenerFailure(listener, It.Is<string>(msg => msg.Contains(expectedErrorMessage))),
                times: Times.Once);
        }

        private class TestEventListener : EventListener
        {
            public TestEventListener(EventLevel maxVerbosity, Keywords keywordFilter, IEventListenerEventSink eventSink)
                : base(maxVerbosity, keywordFilter, eventSink)
            {
            }

            public Action<TraceEventMessage> RecordMessageInternalCallback { get; set; }
            public string Format(int tracepointId, EventOpcode opcode)
                => this.GetLogString(tracepointId, "Information", opcode, "{\"value\":1}");

            protected override void RecordMessageInternal(TraceEventMessage message)
            {
                this.RecordMessageInternalCallback?.Invoke(message);
            }
        }
    }
}
