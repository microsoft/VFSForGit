using GVFS.FunctionalTests.FileSystemRunners;
using GVFS.FunctionalTests.Should;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    /// <summary>
    /// Functional tests for a remount after the mount found clean files, on a new enlistment, so
    /// that the modified paths database is empty after the dehydrate of the other tests.
    /// </summary>
    [TestFixture]
    public class AutoSparseIndexRemountTests : AutoSparseIndexTestsBase
    {
        private const string GitAttributes = ".gitattributes";

        private static readonly TimeSpan WaitTime = TimeSpan.FromSeconds(30);

        private readonly FileSystemRunner fileSystem = new SystemIORunner();

        [TestCase]
        public void GitAttributesStaysAfterARemountAndACheckout()
        {
            // GVFS keeps .gitattributes a modified path, and the root-only cone covers it, so the
            // check finds it clean. The next command applies what the check made pending.
            DateTimeOffset start = DateTimeOffset.Now;
            this.GitShouldSucceed("status --porcelain");
            this.WaitForACheckThatFoundACleanFile(start);
            this.GitShouldSucceed("status --porcelain");

            // The modified paths database adds .gitattributes again when it is empty. A checkout
            // then builds the projection, which deletes a placeholder that the projection does
            // not have.
            this.Enlistment.UnmountGVFS();
            this.Enlistment.MountGVFS();
            string branch = this.GitShouldSucceed("rev-parse --abbrev-ref HEAD").Trim();
            this.GitShouldSucceed("checkout --detach HEAD~1");
            try
            {
                File.Exists(this.Enlistment.GetVirtualPathTo(GitAttributes)).ShouldBeTrue($"{GitAttributes} was deleted");
                this.GitShouldSucceed("hash-object " + GitAttributes).Trim().ShouldEqual(this.GitShouldSucceed("rev-parse HEAD:" + GitAttributes).Trim());
                this.GitShouldSucceed("status --porcelain").ShouldNotContain(ignoreCase: true, GitAttributes);
                GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, GitAttributes);
            }
            finally
            {
                this.GitShouldSucceed("checkout " + branch);
            }
        }

        private void WaitForACheckThatFoundACleanFile(DateTimeOffset since)
        {
            DateTime end = DateTime.UtcNow + WaitTime;
            while (DateTime.UtcNow < end)
            {
                if (this.MountLogLines().Any(line =>
                    line.Contains("] ConeReconcile ") &&
                    line.Contains("\"NewlyCleanCount\":") &&
                    !line.Contains("\"NewlyCleanCount\":0") &&
                    EventTime(line) >= since))
                {
                    return;
                }

                Thread.Sleep(100);
            }

            Assert.Fail("The mount did not find a clean file");
        }

        private string[] MountLogLines()
        {
            string logs = Path.Combine(this.Enlistment.DotGVFSRoot, "logs");
            string log = Directory.GetFiles(logs, "*mount_process*").OrderBy(File.GetLastWriteTimeUtc).Last();
            using (StreamReader reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                return reader.ReadToEnd().Split('\n');
            }
        }

        private static DateTimeOffset EventTime(string line)
        {
            // "[2026-11-17 14:25:56.6848 -08:00] ConeReconcile {...}"
            int close = line.IndexOf(']');
            return line.StartsWith("[") && close > 0 &&
                DateTimeOffset.TryParse(line.Substring(1, close - 1), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTimeOffset time)
                ? time
                : DateTimeOffset.MinValue;
        }
    }
}
