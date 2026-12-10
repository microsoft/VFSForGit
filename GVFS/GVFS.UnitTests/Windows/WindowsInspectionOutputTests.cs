using GVFS.Platform.Windows;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Security.AccessControl;
using System.Security.Principal;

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
                        using (IDisposable reservation = WindowsInspectionOutput.CreateNewDirectory(output))
                        {
                            successes[index] = true;
                            File.WriteAllText(Path.Combine(output, "owner.txt"), index.ToString());
                        }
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

        [TestCase]
        [Category("ExceptionExpected")]
        public void ReservationPreventsDirectoryReplacementAndRestrictsAccess()
        {
            string parent = Path.Combine(Path.GetTempPath(), "inspect-guard-" + Guid.NewGuid().ToString("N"));
            string output = Path.Combine(parent, "evidence");
            try
            {
                using (IDisposable reservation = WindowsInspectionOutput.CreateNewDirectory(output))
                {
                    Assert.Throws<IOException>(() => Directory.Move(output, Path.Combine(parent, "replaced")));
                    string staged = Path.Combine(output, "staged.json");
                    string published = Path.Combine(output, "report.json");
                    File.WriteAllText(staged, "{}");
                    File.Move(staged, published);
                    Assert.That(File.ReadAllText(published), Is.EqualTo("{}"));
                    DirectorySecurity security = new DirectoryInfo(output).GetAccessControl();
                    Assert.That(security.AreAccessRulesProtected, Is.True);
                    AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                    Assert.That(rules.Count, Is.EqualTo(2));
                    using (WindowsIdentity current = WindowsIdentity.GetCurrent())
                    {
                        foreach (FileSystemAccessRule rule in rules)
                        {
                            Assert.That(rule.IdentityReference.Value, Is.AnyOf(current.User.Value, "S-1-5-18"));
                        }
                    }
                }

                Directory.Move(output, Path.Combine(parent, "replaced"));
            }
            finally
            {
                if (Directory.Exists(parent)) { Directory.Delete(parent, recursive: true); }
            }
        }
    }
}
