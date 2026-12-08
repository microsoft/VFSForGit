using GVFS.Common.Tracing;
using NUnit.Framework;
using System;
using System.IO;
using System.Text;

namespace GVFS.UnitTests.Tracing
{
    [TestFixture]
    public class LogFileDiscoveryTests
    {
        [TestCase("", false)]
        [TestCase("[time] LogSegmentContext {}", false)]
        [TestCase("[time] LogSegmentContext {}\r\n", false)]
        [TestCase("[time] LogSegmentContext {}\r\npartial", false)]
        [TestCase("[time] LogSegmentContext {}\r\n[time] Record {}\r\n", true)]
        [TestCase("[time] Other {}\r\n[time] Record {}\r\n", false)]
        public void OnlyPreparedSegmentsWithACompleteRecordAreReady(string text, bool expected)
        {
            using (MemoryStream stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
            {
                Assert.That(LogFileDiscovery.IsCompleteSegment(stream), Is.EqualTo(expected));
            }
        }

        [TestCase]
        public void ContextInspectionIsBoundedAndDoesNotReadTheWholeRecord()
        {
            string text = "[time] LogSegmentContext {}" + Environment.NewLine + new string('x', 8192) + Environment.NewLine;
            using (MemoryStream stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
            {
                Assert.That(LogFileDiscovery.IsCompleteSegment(stream), Is.True);
            }
        }
    }
}
