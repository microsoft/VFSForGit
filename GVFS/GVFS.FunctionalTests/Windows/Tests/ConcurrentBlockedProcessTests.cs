using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerTestCase
{
    [TestFixture]
    [NonParallelizable]
    public class ConcurrentBlockedProcessTests : TestsWithEnlistmentPerTestCase
    {
        private const string ConfigKey = "gvfs.blocked-processes";
        private const int ReadTimeoutMilliseconds = 30000;
        private static readonly string[] FileNames = { "a", "a.txt", "a_1.txt", "a_10.txt", "A_100.txt", "z_test.txt", "zctest.txt", "_a", "_aB", "_C" };

        public ConcurrentBlockedProcessTests()
            : base(forcePerRepoObjectCache: true)
        {
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BlockedReadsDoNotFailAllowedHydrationInProgress(bool denyBeforeHydration)
        {
            this.ConfigureBlockedTestProcess();

            for (int i = 0; i < 5; i++)
            {
                string path = this.PrepareColdFile(FileNames[i], out byte[] expected, out string blobPath);
                if (denyBeforeHydration)
                {
                    Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes(path));
                }

                string copyPath = Path.Combine(this.Enlistment.EnlistmentRoot, "allowed-" + i);
                Task<ProcessResult> allowed = null;
                Task<byte[]> blocked = null;
                using (ManualResetEventSlim readStarted = new ManualResetEventSlim(false))
                {
                    try
                    {
                        using (FileReadOplock barrier = new FileReadOplock(blobPath))
                        {
                            allowed = Task.Run(() => this.CopyWithAllowedProcess(path, copyPath));
                            barrier.WaitForBlockedReader(ReadTimeoutMilliseconds).ShouldBeTrue("Allowed hydration did not reach the blob read barrier.");
                            allowed.IsCompleted.ShouldBeFalse("Allowed hydration completed before the barrier release.");

                            blocked = Task.Run(() =>
                            {
                                readStarted.Set();
                                return ReadBlockedFile(path);
                            });
                            readStarted.Wait(ReadTimeoutMilliseconds).ShouldBeTrue("Blocked reader did not start.");
                            bool blockedFinished = blocked.Wait(500);
                            if (blockedFinished)
                            {
                                Assert.That(blocked.Result, Is.Null, "A cold blocked read must not return contents before the allowed hydration completes.");
                            }

                            allowed.IsCompleted.ShouldBeFalse("Blocked access completed or failed the allowed hydration before the barrier release.");
                            Console.WriteLine($"Held hydration: denyBeforeHydration={denyBeforeHydration}, file={FileNames[i]}, blockedFinishedBeforeRelease={blockedFinished}");
                        }
                    }
                    finally
                    {
                        if (allowed != null)
                        {
                            allowed.Wait(ReadTimeoutMilliseconds).ShouldBeTrue("Allowed reader did not finish after the barrier release.");
                        }

                        if (blocked != null)
                        {
                            blocked.Wait(ReadTimeoutMilliseconds).ShouldBeTrue("Blocked reader did not finish after the barrier release.");
                        }
                    }
                }

                allowed.Result.ExitCode.ShouldEqual(0, allowed.Result.Errors + allowed.Result.Output);
                Assert.That(File.ReadAllBytes(copyPath), Is.EqualTo(expected), "Allowed reader received incorrect contents.");
                if (blocked.Result != null)
                {
                    Assert.That(blocked.Result, Is.EqualTo(expected), "A coalesced blocked read received incorrect contents.");
                }

                Console.WriteLine($"Held hydration completed: denyBeforeHydration={denyBeforeHydration}, file={FileNames[i]}, allowedExit={allowed.Result.ExitCode}, blockedSharedContents={blocked.Result != null}");
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SimultaneousColdReadsDoNotFailAllowedProcess(bool startBlockedFirst)
        {
            this.ConfigureBlockedTestProcess();
            int denied = 0;
            int shared = 0;
            for (int i = 0; i < FileNames.Length; i++)
            {
                string path = this.PrepareColdFile(FileNames[i], out byte[] expected, out string _);
                string copyPath = Path.Combine(this.Enlistment.EnlistmentRoot, "race-" + i);
                string eventPrefix = "Local\\GVFS.BlockedHydration." + Guid.NewGuid().ToString("N");
                using (EventWaitHandle allowedReady = new EventWaitHandle(false, EventResetMode.AutoReset, eventPrefix + ".ready"))
                using (EventWaitHandle startAllowed = new EventWaitHandle(false, EventResetMode.ManualReset, eventPrefix + ".allowed"))
                using (ManualResetEventSlim blockedReady = new ManualResetEventSlim(false))
                using (ManualResetEventSlim startBlocked = new ManualResetEventSlim(false))
                {
                    Task<ProcessResult> allowed = Task.Run(() => this.ReadWithReadyAllowedProcess(
                        path, copyPath, eventPrefix + ".ready", eventPrefix + ".allowed"));
                    Task<byte[]> blocked = Task.Run(() =>
                    {
                        blockedReady.Set();
                        startBlocked.Wait(ReadTimeoutMilliseconds).ShouldBeTrue();
                        return ReadBlockedFile(path);
                    });
                    try
                    {
                        allowedReady.WaitOne(ReadTimeoutMilliseconds).ShouldBeTrue("Allowed process did not reach the start gate.");
                        blockedReady.Wait(ReadTimeoutMilliseconds).ShouldBeTrue();
                    }
                    finally
                    {
                        if (startBlockedFirst)
                        {
                            startBlocked.Set();
                            startAllowed.Set();
                        }
                        else
                        {
                            startAllowed.Set();
                            startBlocked.Set();
                        }
                    }

                    Task.WaitAll(new Task[] { blocked, allowed }, ReadTimeoutMilliseconds).ShouldBeTrue("Concurrent readers did not finish.");
                    allowed.Result.ExitCode.ShouldEqual(0, allowed.Result.Errors + allowed.Result.Output);
                    Assert.That(File.ReadAllBytes(copyPath), Is.EqualTo(expected), "Allowed reader received incorrect contents.");
                    if (blocked.Result == null)
                    {
                        denied++;
                    }
                    else
                    {
                        Assert.That(blocked.Result, Is.EqualTo(expected));
                        shared++;
                    }
                }
            }

            Console.WriteLine($"Simultaneous reads: startBlockedFirst={startBlockedFirst}, denied={denied}, shared={shared}, allowedSuccesses={FileNames.Length}");
        }

        private static byte[] ReadBlockedFile(string path)
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        private void ConfigureBlockedTestProcess()
        {
            foreach (string name in FileNames)
            {
                new FileInfo(this.Enlistment.GetVirtualPathTo(Path.Combine("EnumerateAndReadTestFiles", name)))
                    .Length.ShouldBeAtLeast(1);
            }

            this.Enlistment.UnmountGVFS();
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --replace-all {ConfigKey} \"\"").ExitCode.ShouldEqual(0);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} \"{Path.GetFileName(Environment.ProcessPath)}\"").ExitCode.ShouldEqual(0);
            this.Enlistment.MountGVFS();
        }

        private string PrepareColdFile(string name, out byte[] expected, out string blobPath)
        {
            string relativePath = "EnumerateAndReadTestFiles/" + name;
            ProcessResult objectId = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"rev-parse HEAD:{relativePath}");
            objectId.ExitCode.ShouldEqual(0, objectId.Errors);
            string sha = objectId.Output.Trim();
            ProcessResult contents = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"cat-file blob {sha}");
            contents.ExitCode.ShouldEqual(0, contents.Errors);
            expected = Encoding.UTF8.GetBytes(contents.Output);
            expected.Length.ShouldBeAtLeast(1);

            string objectsRoot = GVFSHelpers.GetPersistedGitObjectsRoot(this.Enlistment.DotGVFSRoot);
            blobPath = Path.Combine(objectsRoot, sha.Substring(0, 2), sha.Substring(2));
            File.Exists(blobPath).ShouldBeTrue("The test requires a cached loose blob.");

            string path = this.Enlistment.GetVirtualPathTo(relativePath.Replace('/', Path.DirectorySeparatorChar));
            new FileInfo(path).Length.ShouldEqual((long)expected.Length);
            Marshal.ThrowExceptionForHR(PrjGetOnDiskFileState(path, out FileState state));
            state.ShouldEqual(FileState.Placeholder, "Each attempt must start with an unhydrated placeholder.");
            return path;
        }

        private ProcessResult CopyWithAllowedProcess(string path, string destination)
        {
            return ProcessHelper.Run(
                "cmd.exe",
                $"/d /c copy /b \"{path}\" \"{destination}\"",
                this.Enlistment.EnlistmentRoot,
                timeoutMs: ReadTimeoutMilliseconds);
        }

        private ProcessResult ReadWithReadyAllowedProcess(string path, string destination, string readyEvent, string startEvent)
        {
            string script =
                $"$ready = [Threading.EventWaitHandle]::OpenExisting('{readyEvent}');" +
                $"$start = [Threading.EventWaitHandle]::OpenExisting('{startEvent}');" +
                "$ready.Set() | Out-Null;" +
                $"if (-not $start.WaitOne({ReadTimeoutMilliseconds})) {{ exit 11 }};" +
                "try {" +
                $"[IO.File]::WriteAllBytes('{destination.Replace("'", "''")}', [IO.File]::ReadAllBytes('{path.Replace("'", "''")}'));" +
                "exit 0 } catch { [Console]::Error.WriteLine($_.Exception.ToString()); exit 12 }";
            return ProcessHelper.Run(
                "powershell.exe",
                "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
                this.Enlistment.EnlistmentRoot,
                timeoutMs: ReadTimeoutMilliseconds);
        }

        private enum FileState : uint
        {
            Placeholder = 1,
        }

        [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int PrjGetOnDiskFileState(string destinationFileName, out FileState fileState);
    }
}
