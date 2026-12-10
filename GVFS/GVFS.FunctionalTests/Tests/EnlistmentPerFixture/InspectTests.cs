using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    [TestFixture]
    public class InspectTests : TestsWithEnlistmentPerFixture
    {
        [TestCase]
        public void ReportsIndexAndLiveProjectionWithoutReadingFileContents()
        {
            const string relativePath = "Scripts/CreateCommonAssemblyVersion.bat";
            using (JsonDocument first = this.Inspect(relativePath))
            using (JsonDocument second = this.Inspect(relativePath))
            {
                Assert.That(first.RootElement.GetProperty("Index").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                Assert.That(first.RootElement.GetProperty("Index").GetProperty("Entries").GetArrayLength(), Is.EqualTo(1));
                Assert.That(first.RootElement.GetProperty("Mount").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                Assert.That(first.RootElement.GetProperty("Mount").GetProperty("Projection").GetProperty("Entries").GetArrayLength(), Is.GreaterThanOrEqualTo(1));
                Assert.That(
                    first.RootElement.GetProperty("FileSystem").GetProperty("Entries").GetRawText(),
                    Is.Not.Empty);
                foreach (JsonElement entry in first.RootElement.GetProperty("FileSystem").GetProperty("Entries").EnumerateArray())
                {
                    JsonElement later = second.RootElement.GetProperty("FileSystem").GetProperty("Entries").EnumerateArray()
                        .Single(candidate => candidate.GetProperty("Path").GetString() == entry.GetProperty("Path").GetString());
                    Assert.That(later.GetProperty("Presence").GetString(), Is.EqualTo(entry.GetProperty("Presence").GetString()));
                    if (entry.TryGetProperty("ReparseDataBase64", out JsonElement raw))
                    {
                        Assert.That(later.GetProperty("ReparseDataBase64").GetRawText(), Is.EqualTo(raw.GetRawText()));
                    }
                }

                Assert.That(
                    second.RootElement.GetProperty("PlaceholderDatabase").GetProperty("Entries").GetRawText(),
                    Is.EqualTo(first.RootElement.GetProperty("PlaceholderDatabase").GetProperty("Entries").GetRawText()));
                Assert.That(
                    second.RootElement.GetProperty("ModifiedPaths").GetProperty("Entries").GetRawText(),
                    Is.EqualTo(first.RootElement.GetProperty("ModifiedPaths").GetProperty("Entries").GetRawText()));
            }
        }

        [TestCase]
        public void ReportsMissingFileAndUnmountedProjectionWithoutMounting()
        {
            this.Enlistment.UnmountGVFS();
            try
            {
                using (JsonDocument report = this.Inspect("missing-inspect-directory/file.txt"))
                {
                    Assert.That(report.RootElement.GetProperty("Mount").GetProperty("Status").GetString(), Is.EqualTo("TimedOut"));
                    Assert.That(report.RootElement.GetProperty("Index").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                    Assert.That(report.RootElement.GetProperty("Index").GetProperty("Entries").GetArrayLength(), Is.EqualTo(0));
                    Assert.That(Directory.Exists(Path.Combine(this.Enlistment.RepoRoot, "missing-inspect-directory")), Is.False);
                }
            }
            finally
            {
                this.Enlistment.MountGVFS();
            }
        }

        private JsonDocument Inspect(string relativePath)
        {
            ProcessStartInfo start = new ProcessStartInfo(GVFSTestConfig.PathToGVFS)
            {
                WorkingDirectory = this.Enlistment.RepoRoot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("inspect");
            start.ArgumentList.Add("path");
            start.ArgumentList.Add(relativePath);
            start.ArgumentList.Add("--json");
            using (Process process = Process.Start(start))
            {
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(30000))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                    Assert.Fail("Path inspection exceeded thirty seconds.");
                }

                Assert.That(process.ExitCode, Is.EqualTo(0), error.GetAwaiter().GetResult());
                return JsonDocument.Parse(output.GetAwaiter().GetResult());
            }
        }
    }
}
