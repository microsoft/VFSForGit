using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    [TestFixture]
    public class FileReadOplockTests
    {
        [TestCase]
        public void DisposeCancelsAnOplockWithoutACompetingReader()
        {
            IsolatedTestProcess.Run(() =>
            {
                string path = Path.Combine(Path.GetTempPath(), "oplock-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(path, "Private oplock cancellation test.");
                try
                {
                    Stopwatch timer = Stopwatch.StartNew();
                    using (FileReadOplock barrier = new FileReadOplock(path))
                    {
                        barrier.WaitForBlockedReader(0).ShouldBeFalse();
                    }

                    Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(35)));
                }
                finally
                {
                    File.Delete(path);
                }
            });
        }
    }
}
