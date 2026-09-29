using GVFS.Platform.Windows;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.IO;
using System.Threading;

namespace GVFS.UnitTests.Windows
{
    [TestFixture]
    public class DirectoryJunctionTests
    {
        private string testRoot;

        [SetUp]
        public void SetUp()
        {
            this.testRoot = Path.Combine(Path.GetTempPath(), "GVFS.DirectoryJunctionTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.testRoot);
        }

        [TearDown]
        public void TearDown()
        {
            DeleteTestRoot(this.testRoot);
        }

        [TestCase]
        public void CreatesJunctionThatResolvesToTarget()
        {
            string target = this.CreateTargetWithFile("first", "payload.txt");
            string junction = Path.Combine(this.testRoot, "Current");

            DirectoryJunction.TryCreateOrUpdate(junction, target, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            DirectoryJunction.IsJunction(junction).ShouldBeTrue();
            File.Exists(Path.Combine(junction, "payload.txt")).ShouldBeTrue();

            DirectoryJunction.TryGetTarget(junction, out string actualTarget, out errorMessage)
                .ShouldBeTrue(errorMessage);
            actualTarget.ShouldEqual(target);
        }

        [TestCase]
        public void RetargetsExistingJunctionWithoutRemovingIt()
        {
            string first = this.CreateTargetWithFile("first", "first.txt");
            string second = this.CreateTargetWithFile("second", "second.txt");
            string junction = Path.Combine(this.testRoot, "Current");

            DirectoryJunction.TryCreateOrUpdate(junction, first, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            DirectoryJunction.TryCreateOrUpdate(junction, second, out errorMessage)
                .ShouldBeTrue(errorMessage);

            // The directory entry is rewritten in place, so it is never absent.
            // Recreating it instead would leave a window where the path does
            // not resolve for any other process.
            DirectoryJunction.TryGetTarget(junction, out string actualTarget, out errorMessage)
                .ShouldBeTrue(errorMessage);
            actualTarget.ShouldEqual(second);

            File.Exists(Path.Combine(junction, "second.txt")).ShouldBeTrue();
            File.Exists(Path.Combine(junction, "first.txt")).ShouldBeFalse();
        }

        [TestCase]
        public void RetargetSucceedsWhileTargetIsInUse()
        {
            string first = this.CreateTargetWithFile("first", "locked.txt");
            string second = this.CreateTargetWithFile("second", "second.txt");
            string junction = Path.Combine(this.testRoot, "Current");

            DirectoryJunction.TryCreateOrUpdate(junction, first, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            // A running version holds its files open. Retargeting must not
            // depend on the old target being free.
            using (FileStream stream = File.Open(Path.Combine(first, "locked.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                DirectoryJunction.TryCreateOrUpdate(junction, second, out errorMessage)
                    .ShouldBeTrue(errorMessage);
            }

            DirectoryJunction.TryGetTarget(junction, out string actualTarget, out errorMessage)
                .ShouldBeTrue(errorMessage);
            actualTarget.ShouldEqual(second);
        }

        [TestCase]
        public void RetargetNeverLeavesThePathUnresolvable()
        {
            // This is the reason the junction is rewritten in place instead of
            // being deleted and recreated. Every process on the machine resolves
            // gvfs.exe through this path, so a window where it does not resolve
            // is a failed command for whoever hits it.
            string first = this.CreateTargetWithFile("first", "GVFS.exe");
            string second = this.CreateTargetWithFile("second", "GVFS.exe");
            string junction = Path.Combine(this.testRoot, "Current");

            DirectoryJunction.TryCreateOrUpdate(junction, first, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            string probe = Path.Combine(junction, "GVFS.exe");
            long misses = 0;
            long probes = 0;
            Exception probeFailure = null;
            using (ManualResetEventSlim stop = new ManualResetEventSlim(false))
            {
                Thread prober = new Thread(() =>
                {
                    try
                    {
                        while (!stop.IsSet)
                        {
                            if (!File.Exists(probe))
                            {
                                Interlocked.Increment(ref misses);
                            }

                            Interlocked.Increment(ref probes);
                        }
                    }
                    catch (Exception e)
                    {
                        probeFailure = e;
                    }
                });

                prober.Start();
                try
                {
                    for (int i = 0; i < 2000; i++)
                    {
                        DirectoryJunction.TryCreateOrUpdate(junction, (i % 2) == 0 ? second : first, out errorMessage)
                            .ShouldBeTrue(errorMessage);
                    }
                }
                finally
                {
                    stop.Set();
                    prober.Join();
                }
            }

            probeFailure.ShouldBeNull();
            Interlocked.Read(ref probes).ShouldNotEqual(0L, "The probe thread must have run");
            Interlocked.Read(ref misses).ShouldEqual(0L, "Current must resolve through every retarget");
        }

        [TestCase]
        public void RefusesToReplaceRealDirectory()
        {
            string target = this.CreateTargetWithFile("first", "payload.txt");
            string realDirectory = Path.Combine(this.testRoot, "Current");
            Directory.CreateDirectory(realDirectory);
            File.WriteAllText(Path.Combine(realDirectory, "user-data.txt"), string.Empty);

            DirectoryJunction.TryCreateOrUpdate(realDirectory, target, out string errorMessage)
                .ShouldBeFalse();
            errorMessage.ShouldNotBeNull();

            File.Exists(Path.Combine(realDirectory, "user-data.txt")).ShouldBeTrue();
        }

        [TestCase]
        public void RejectsPathThatIsNotFullyQualified()
        {
            DirectoryJunction.TryCreateOrUpdate("Current", this.testRoot, out string errorMessage)
                .ShouldBeFalse();
            errorMessage.ShouldNotBeNull();

            DirectoryJunction.TryCreateOrUpdate(Path.Combine(this.testRoot, "Current"), "target", out errorMessage)
                .ShouldBeFalse();
            errorMessage.ShouldNotBeNull();
        }

        [TestCase]
        public void ReadingTargetOfRealDirectoryFails()
        {
            string realDirectory = Path.Combine(this.testRoot, "NotAJunction");
            Directory.CreateDirectory(realDirectory);

            DirectoryJunction.IsJunction(realDirectory).ShouldBeFalse();
            DirectoryJunction.TryGetTarget(realDirectory, out string target, out string errorMessage)
                .ShouldBeFalse();
            target.ShouldBeNull();
            errorMessage.ShouldNotBeNull();
        }

        /// <summary>
        /// Deletes any junction in the tree before the tree itself, because a
        /// recursive delete can otherwise walk through a junction and delete what
        /// it points at.
        /// </summary>
        private static void DeleteTestRoot(string path)
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            foreach (string directory in Directory.GetDirectories(path))
            {
                if (DirectoryJunction.IsJunction(directory))
                {
                    Directory.Delete(directory);
                }
            }

            Directory.Delete(path, recursive: true);
        }

        private string CreateTargetWithFile(string directoryName, string fileName)
        {
            string directory = Path.Combine(this.testRoot, directoryName);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, fileName), string.Empty);
            return directory;
        }
    }
}
