using GVFS.Platform.Windows;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Windows
{
    [TestFixture]
    public class WindowsInspectionOutputTests
    {
        [TestCase]
        [Category("ExceptionExpected")]
        public void ConcurrentReservationsDoNotShareOrOverwriteAnEvidenceDirectory()
        {
            string parent = Path.Combine(Path.GetTempPath(), "inspect-output-" + Guid.NewGuid().ToString("N"));
            string output = Path.Combine(parent, "evidence");
            try
            {
                bool[] successes = new bool[2];
                Parallel.For(0, 2, index =>
                {
                    try
                    {
                        WindowsInspectionOutput.CreateNewDirectory(output);
                        successes[index] = true;
                        File.WriteAllText(Path.Combine(output, "owner.txt"), index.ToString());
                    }
                    catch (IOException exception)
                    {
                        Assert.That(exception.HResult, Is.EqualTo(unchecked((int)0x800700B7)));
                    }
                });
                Assert.That(successes.Count(success => success), Is.EqualTo(1));
                Assert.That(File.ReadAllText(Path.Combine(output, "owner.txt")), Is.EqualTo(Array.IndexOf(successes, true).ToString()));
            }
            finally
            {
                if (Directory.Exists(parent)) { Directory.Delete(parent, recursive: true); }
            }
        }
    }
}
