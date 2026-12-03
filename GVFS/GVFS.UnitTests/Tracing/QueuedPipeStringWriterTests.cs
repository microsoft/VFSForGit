using System;
using System.Diagnostics;
using System.Threading;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using Moq;
using NUnit.Framework;

namespace GVFS.UnitTests.Tracing
{
    [TestFixture]
    public class QueuedPipeStringWriterTests
    {
        [TestCase(false)]
        [TestCase(true)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void FlushTimesOutForAnInFlightWriteOrAFullQueue(bool fullQueue)
        {
            using (ManualResetEventSlim entered = new ManualResetEventSlim())
            using (ManualResetEventSlim release = new ManualResetEventSlim())
            using (QueuedPipeStringWriter writer = new QueuedPipeStringWriter(
                () =>
                {
                    entered.Set();
                    release.Wait();
                    throw new Exception("Synthetic unavailable pipe");
                },
                eventSink: null,
                maxQueueSize: 1))
            {
                writer.Start();
                try
                {
                    Assert.That(writer.TryEnqueue("In flight"), Is.True);
                    Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                    if (fullQueue)
                    {
                        Assert.That(writer.TryEnqueue("Queued"), Is.True);
                    }

                    Stopwatch elapsed = Stopwatch.StartNew();
                    Assert.That(writer.TryFlush(TimeSpan.FromMilliseconds(100)), Is.False);
                    Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
                }
                finally
                {
                    release.Set();
                }

                Assert.That(writer.TryFlush(TimeSpan.FromSeconds(5)), Is.True);
            }
        }

        [TestCase]
        public void Stop_RaisesStateStopped()
        {
            // Capture event invocations
            Mock<IQueuedPipeStringWriterEventSink> eventSink = new Mock<IQueuedPipeStringWriterEventSink>();

            // createPipeFunc returns `null` since the test will never enqueue any messaged to write
            QueuedPipeStringWriter writer = new QueuedPipeStringWriter(
                () => null,
                eventSink.Object);

            // Try to write some dummy data
            writer.Start();
            writer.Stop();

            eventSink.Verify(
                x => x.OnStateChanged(writer, QueuedPipeStringWriterState.Stopped, null),
                Times.Once);
        }

        [TestCase]
        public void MissingPipe_RaisesStateFailing()
        {
            const string inputMessage = "FooBar";

            // Capture event invocations
            Mock<IQueuedPipeStringWriterEventSink> eventSink = new Mock<IQueuedPipeStringWriterEventSink>();

            QueuedPipeStringWriter writer = new QueuedPipeStringWriter(
                () => throw new Exception("Failing pipe connection"),
                eventSink.Object);

            // Try to write some dummy data
            writer.Start();
            bool queueOk = writer.TryEnqueue(inputMessage);
            writer.Stop();

            queueOk.ShouldBeTrue();
            eventSink.Verify(
                x => x.OnStateChanged(writer, QueuedPipeStringWriterState.Failing, It.IsAny<Exception>()),
                Times.Once);
            eventSink.Verify(
                x => x.OnStateChanged(writer, QueuedPipeStringWriterState.Stopped, It.IsAny<Exception>()),
                Times.Once);
        }
    }
}
