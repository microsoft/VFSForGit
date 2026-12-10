using GVFS.FunctionalTests.Tools;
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
        [TestCase, Order(0)]
        public void ReportsIndexAndLiveProjectionWithoutReadingFileContents()
        {
            const string relativePath = "Scripts/CreateCommonAssemblyVersion.bat";
            string database = Path.Combine(this.Enlistment.DotGVFSRoot, "databases", "VFSForGit.sqlite");
            string before = GVFSHelpers.GetAllSQLitePlaceholdersAsString(database);
            Assert.That(before, Does.Not.Contain("Scripts\\CreateCommonAssemblyVersion.bat" + GVFSHelpers.PlaceholderFieldDelimiter));
            using (JsonDocument first = this.Inspect(relativePath))
            using (JsonDocument second = this.Inspect(relativePath))
            {
                Assert.That(first.RootElement.GetProperty("Index").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                Assert.That(first.RootElement.GetProperty("Index").GetProperty("Entries").GetArrayLength(), Is.EqualTo(1));
                Assert.That(first.RootElement.GetProperty("Mount").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                Assert.That(first.RootElement.GetProperty("Mount").GetProperty("Projection").GetProperty("Entries").EnumerateArray()
                    .Any(entry => entry.GetProperty("Path").GetString() == relativePath), Is.True);
                Assert.That(first.RootElement.GetProperty("FileSystem").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                Assert.That(first.RootElement.GetProperty("PlaceholderDatabase").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                Assert.That(first.RootElement.GetProperty("ModifiedPaths").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                JsonElement[] physical = first.RootElement.GetProperty("FileSystem").GetProperty("Entries").EnumerateArray().ToArray();
                JsonElement physicalTarget = physical.Single(entry => entry.GetProperty("IsTarget").GetBoolean());
                if (physicalTarget.GetProperty("Presence").GetString() == "SkippedAncestor")
                {
                    Assert.That(physicalTarget.GetProperty("SkipReason").GetString(), Is.EqualTo("AncestorNotOnDisk"));
                    Assert.That(physical.Any(entry => entry.GetProperty("Presence").GetString() == "NotOnDisk"), Is.True);
                }
                else
                {
                    Assert.That(physicalTarget.GetProperty("Presence").GetString(), Is.EqualTo("NotOnDisk"));
                }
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

            Assert.That(GVFSHelpers.GetAllSQLitePlaceholdersAsString(database), Is.EqualTo(before));
        }

        [TestCase]
        public void ReportsMissingFileAndUnmountedProjectionWithoutMounting()
        {
            this.Enlistment.UnmountGVFS();
            try
            {
                using (JsonDocument report = this.Inspect("missing-inspect-directory/file.txt"))
                {
                    Assert.That(report.RootElement.GetProperty("Mount").GetProperty("Status").GetString(), Is.EqualTo("Unavailable"));
                    Assert.That(report.RootElement.GetProperty("Index").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                    Assert.That(report.RootElement.GetProperty("Index").GetProperty("Entries").GetArrayLength(), Is.EqualTo(0));
                    Assert.That(report.RootElement.GetProperty("ModifiedPaths").GetProperty("Source").GetString(), Is.EqualTo("ModifiedPathsFile"));
                    Assert.That(report.RootElement.GetProperty("PlaceholderDatabase").GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                    Assert.That(Directory.Exists(Path.Combine(this.Enlistment.RepoRoot, "missing-inspect-directory")), Is.False);
                }
            }
            finally
            {
                this.Enlistment.MountGVFS();
            }
        }

        [TestCase]
        public void ExportsRawPlaceholderEvidenceAndRejectsExistingOrInTreeOutput()
        {
            string output = Path.Combine(Path.GetTempPath(), "inspect-export-" + Guid.NewGuid().ToString("N"));
            string inTree = "inspect-output-" + Guid.NewGuid().ToString("N");
            try
            {
                using (JsonDocument report = this.Inspect(".gitignore", output))
                {
                    JsonElement target = report.RootElement.GetProperty("FileSystem").GetProperty("Entries").EnumerateArray()
                        .Single(entry => entry.GetProperty("IsTarget").GetBoolean());
                    Assert.That(target.GetProperty("ReparseTag").GetString(), Is.EqualTo("0x9000001C"));
                    Assert.That(target.GetProperty("ProjFsReparseData").GetProperty("Status").GetString(), Is.EqualTo("Decoded"));
                    JsonElement databaseEntry = report.RootElement.GetProperty("PlaceholderDatabase").GetProperty("Entries").EnumerateArray()
                        .Single(entry => entry.GetProperty("Path").GetString() == ".gitignore");
                    Assert.That(databaseEntry.GetProperty("Kind").GetString(), Is.EqualTo("File"));
                    Assert.That(string.Equals(databaseEntry.GetProperty("Sha").GetString(),
                        report.RootElement.GetProperty("Index").GetProperty("Entries")[0].GetProperty("Sha").GetString(),
                        StringComparison.OrdinalIgnoreCase), Is.True);
                    using (JsonDocument saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "report.json"))))
                    {
                        int index = 0;
                        int buffers = 0;
                        foreach (JsonElement entry in saved.RootElement.GetProperty("FileSystem").GetProperty("Entries").EnumerateArray())
                        {
                            if (entry.TryGetProperty("ReparseDataBase64", out JsonElement raw) && raw.ValueKind == JsonValueKind.String)
                            {
                                Assert.That(File.ReadAllBytes(Path.Combine(output, index.ToString("D4") + ".reparse.bin")),
                                    Is.EqualTo(Convert.FromBase64String(raw.GetString())));
                                ++buffers;
                            }

                            ++index;
                        }

                        Assert.That(buffers, Is.GreaterThan(0));
                    }
                }

                byte[] original = File.ReadAllBytes(Path.Combine(output, "report.json"));
                using (JsonDocument rejected = this.Inspect(".gitignore", output, expectedExitCode: 3))
                {
                    Assert.That(rejected.RootElement.GetProperty("CommandError").GetString(), Does.Contain("already exists"));
                    Assert.That(rejected.RootElement.GetProperty("FileSystem").GetProperty("Entries").GetArrayLength(), Is.GreaterThan(0));
                }

                Assert.That(File.ReadAllBytes(Path.Combine(output, "report.json")), Is.EqualTo(original));
                using (JsonDocument rejected = this.Inspect(".gitignore", Path.Combine(this.Enlistment.RepoRoot, inTree), expectedExitCode: 3))
                {
                    Assert.That(rejected.RootElement.GetProperty("CommandError").GetString(), Does.Contain("outside the working tree"));
                }

                Assert.That(Directory.Exists(Path.Combine(this.Enlistment.RepoRoot, inTree)), Is.False);
            }
            finally
            {
                if (Directory.Exists(output)) { Directory.Delete(output, recursive: true); }
            }
        }

        [TestCase]
        public void ReportsKnownGitOwnedPathsFromTheLiveModifiedSet()
        {
            string name = "inspect-owned-" + Guid.NewGuid().ToString("N") + ".txt";
            string file = Path.Combine(this.Enlistment.RepoRoot, name);
            try
            {
                File.WriteAllText(file, "local content");
                this.Enlistment.WaitForBackgroundOperations();
                using (JsonDocument report = this.Inspect(name))
                {
                    JsonElement modified = report.RootElement.GetProperty("ModifiedPaths");
                    Assert.That(modified.GetProperty("Status").GetString(), Is.EqualTo("Complete"));
                    Assert.That(modified.GetProperty("Source").GetString(), Is.EqualTo("LiveModifiedPaths"));
                    Assert.That(modified.GetProperty("Entries").EnumerateArray()
                        .Any(entry => entry.GetProperty("Path").GetString() == name && entry.GetProperty("Kind").GetString() == "File"), Is.True);
                }
            }
            finally
            {
                File.Delete(file);
            }
        }

        private JsonDocument Inspect(string relativePath, string outputDirectory = null, int expectedExitCode = 0)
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
            if (outputDirectory != null)
            {
                start.ArgumentList.Add("--output");
                start.ArgumentList.Add(outputDirectory);
            }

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

                Assert.That(process.ExitCode, Is.EqualTo(expectedExitCode), error.GetAwaiter().GetResult());
                return JsonDocument.Parse(output.GetAwaiter().GetResult());
            }
        }
    }
}
