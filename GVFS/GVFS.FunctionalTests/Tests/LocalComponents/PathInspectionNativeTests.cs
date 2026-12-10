using GVFS.Platform.Windows;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    [TestFixture]
    public class PathInspectionNativeTests
    {
        [TestCase]
        public void JunctionMetadataDoesNotFollowItsTargetOrInspectDescendants()
        {
            string root = Path.Combine(Path.GetTempPath(), "inspect-junction-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string junction = Path.Combine(root, "junction");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "file.txt"), "preserve");
            try
            {
                ProcessStartInfo start = new ProcessStartInfo("cmd.exe")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    Arguments = "/c mklink /J \"" + junction + "\" \"" + target + "\"",
                };
                using (Process process = Process.Start(start))
                {
                    Assert.That(process.WaitForExit(10000), Is.True);
                    Assert.That(process.ExitCode, Is.EqualTo(0), process.StandardError.ReadToEnd());
                }

                GVFS.Common.FileSystem.FileSystemPathInspection result = WindowsPathInspector.Inspect(Path.Combine(junction, "file.txt"), root);
                GVFS.Common.FileSystem.FileSystemPathEntry link = result.Entries.Single(entry => entry.Path == junction);
                Assert.That(link.ReparseTag, Is.EqualTo("0xA0000003"));
                Assert.That(link.ReparseDataBase64, Is.Not.Empty);
                Assert.That(result.Entries.Last().Presence, Is.EqualTo("SkippedAncestor"));
                Assert.That(result.Entries.Last().SkipReason, Is.EqualTo("AncestorNonProjFsReparsePoint"));
                Assert.That(File.ReadAllText(Path.Combine(target, "file.txt")), Is.EqualTo("preserve"));
            }
            finally
            {
                if (Directory.Exists(junction)) { Directory.Delete(junction); }
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
