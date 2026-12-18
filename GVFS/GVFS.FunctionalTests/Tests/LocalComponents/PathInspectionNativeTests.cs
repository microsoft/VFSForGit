using GVFS.Common;
using GVFS.FunctionalTests.Tools;
using GVFS.Platform.Windows;
using GVFS.UnitTests.Mock.Git;
using GVFS.Virtualization.Projection;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace GVFS.FunctionalTests.Tests.LocalComponents
{
    [TestFixture]
    public class PathInspectionNativeTests
    {
        [TestCase]
        public void LargeIndexInspectionDoesNotAllocateProjectionPools()
        {
            // Static projection pools require a fresh process for each allocation measurement.
            IsolatedTestProcess.Run(() =>
            {
                string root = Path.Combine(Path.GetTempPath(), "inspect-index-allocation-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                try
                {
                    GitIndexV4Writer.Entry[] entries = Enumerable.Range(0, 100000)
                        .Select(number => new GitIndexV4Writer.Entry(
                            "folder/file-" + number.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + ".txt"))
                        .ToArray();
                    byte[] contents = GitIndexV4Writer.Create(entries);
                    string index = Path.Combine(root, "index");
                    File.WriteAllBytes(index, contents.Concat(SHA1.HashData(contents)).ToArray());

                    long before = GC.GetAllocatedBytesForCurrentThread();
                    IndexPathInspection result = GitIndexProjection.InspectIndex(index, "folder/file-099999.txt");
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

                    Assert.That(result.Status, Is.EqualTo("Complete"), result.Error);
                    Assert.That(result.Entries.Single().Path, Is.EqualTo("folder/file-099999.txt"));
                    Assert.That(allocated, Is.LessThan(16 * 1024 * 1024),
                        "A single-path inspection must not allocate repository-sized projection pools.");
                }
                finally
                {
                    Directory.Delete(root, recursive: true);
                }
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DiscoveryFailurePreservesStructuredRawEvidence(bool json)
        {
            string root = Path.Combine(Path.GetTempPath(), "inspect-discovery-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string file = Path.Combine(root, "file.txt");
            File.WriteAllText(file, "preserve");
            try
            {
                ProcessStartInfo start = new ProcessStartInfo(GVFSTestConfig.PathToGVFS)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                start.ArgumentList.Add("inspect");
                start.ArgumentList.Add("path");
                start.ArgumentList.Add(file);
                if (json) { start.ArgumentList.Add("--json"); }
                using (Process process = Process.Start(start))
                {
                    System.Threading.Tasks.Task<string> output = process.StandardOutput.ReadToEndAsync();
                    System.Threading.Tasks.Task<string> errors = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(30000))
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit();
                        Assert.Fail("Inspection exceeded thirty seconds.");
                    }

                    Assert.That(process.ExitCode, Is.EqualTo(3));
                    Assert.That(errors.GetAwaiter().GetResult(), Does.Contain("Path inspection failed:"));
                    using (System.Text.Json.JsonDocument report = System.Text.Json.JsonDocument.Parse(output.GetAwaiter().GetResult()))
                    {
                        Assert.That(report.RootElement.GetProperty("State").GetString(), Is.EqualTo("Failed"));
                        Assert.That(report.RootElement.GetProperty("FileSystem").GetProperty("Entries").EnumerateArray()
                            .Any(entry => entry.GetProperty("IsTarget").GetBoolean() &&
                                entry.GetProperty("FileIndex").ValueKind == System.Text.Json.JsonValueKind.String), Is.True);
                    }
                }
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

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
