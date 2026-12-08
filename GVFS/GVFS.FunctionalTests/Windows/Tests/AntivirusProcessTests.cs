using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerTestCase
{
    [TestFixture]
    [NonParallelizable]
    public class AntivirusProcessTests : TestsWithEnlistmentPerTestCase
    {
        private const string ConfigKey = "gvfs.blocked-processes";

        [TestCase("")]
        [TestCase("MsSense.exe")]
        [TestCase("MsSense.exe;MsMpEng.exe")]
        [SkipInCI("Requires explicit consent and a supplied Defender scanner executable.")]
        [Explicit("Runs bounded Microsoft Defender custom scans. Set GVFS_TEST_DEFENDER_EXE to MpCmdRun.exe.")]
        public void RecordDefenderHydrationWithBlockedProcesses(string blockedProcesses)
        {
            string scanner = Environment.GetEnvironmentVariable("GVFS_TEST_DEFENDER_EXE");
            Assert.That(scanner, Is.Not.Null.And.Not.Empty);
            File.Exists(scanner).ShouldBeTrue("The Defender command-line scanner is unavailable.");

            string target = this.Enlistment.GetVirtualPathTo("EnumerateAndReadTestFiles");
            File.GetAttributes(target).HasFlag(FileAttributes.Directory).ShouldBeTrue();
            this.Enlistment.UnmountGVFS();
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --replace-all {ConfigKey} \"\"").ExitCode.ShouldEqual(0);
            if (!string.IsNullOrEmpty(blockedProcesses))
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} \"{blockedProcesses}\"").ExitCode.ShouldEqual(0);
            }

            this.Enlistment.MountGVFS();
            string mountLog = Directory.GetFiles(this.Enlistment.GVFSLogsRoot, "gvfs_mount_process_*.log")
                .OrderBy(path => path, StringComparer.Ordinal).Last();
            Console.WriteLine($"Antivirus experiment: blockedProcesses=[{blockedProcesses}], target={target}");

            this.RunScopedScan(scanner, target, "directory", expectSuccess: string.IsNullOrEmpty(blockedProcesses));

            string directFile = Path.Combine(target, "a.txt");
            new FileInfo(directFile).Length.ShouldBeAtLeast(1);
            Marshal.ThrowExceptionForHR(PrjGetOnDiskFileState(directFile, out uint state));
            Console.WriteLine($"Direct scan file state before scan: 0x{state:X}");
            this.RunScopedScan(scanner, directFile, "direct-file", expectSuccess: string.IsNullOrEmpty(blockedProcesses));
            Marshal.ThrowExceptionForHR(PrjGetOnDiskFileState(directFile, out state));
            Console.WriteLine($"Direct scan file state after scan: 0x{state:X}");

            ProcessResult expected = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "rev-parse HEAD:GVFS.sln");
            expected.ExitCode.ShouldEqual(0, expected.Errors);
            string userFile = this.Enlistment.GetVirtualPathTo("GVFS.sln");
            byte[] contents = File.ReadAllBytes(userFile);
            using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
            {
                hash.AppendData(Encoding.ASCII.GetBytes("blob " + contents.Length + "\0"));
                hash.AppendData(contents);
                Convert.ToHexStringLower(hash.GetHashAndReset()).ShouldEqual(
                    expected.Output.Trim(), "The antivirus policy disrupted a normal user read.");
            }

            Console.WriteLine("Normal user read returned the exact Git blob bytes.");

            // The endpoint sensor has no equivalent custom-scan command. Observe a bounded post-access interval.
            Thread.Sleep(5000);
            this.Enlistment.UnmountGVFS();
            foreach (string line in File.ReadLines(mountLog))
            {
                if (line.Contains(" Heartbeat ") || line.Contains(" BlockedProcess "))
                {
                    Console.WriteLine("Antivirus callback evidence: " + line);
                }
            }
        }

        private void RunScopedScan(string scanner, string target, string phase, bool expectSuccess)
        {
            long before = this.GetPlaceholderCount();
            ProcessResult scan = ProcessHelper.Run(
                scanner, $"-Scan -ScanType 3 -File \"{target}\" -ReturnHR",
                this.Enlistment.EnlistmentRoot, timeoutMs: 60000);
            long after = this.GetPlaceholderCount();
            Console.WriteLine(
                $"Defender scan: phase={phase}, exit={scan.ExitCode}, placeholderDelta={after - before}, " +
                $"stdout={scan.Output}, stderr={scan.Errors}");
            if (expectSuccess)
            {
                scan.ExitCode.ShouldEqual(0, scan.Errors + scan.Output);
            }
        }

        private long GetPlaceholderCount()
        {
            string database = Path.Combine(this.Enlistment.DotGVFSRoot, "databases", "VFSForGit.sqlite");
            using (SqliteConnection connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False"))
            {
                connection.Open();
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM Placeholder";
                    return (long)command.ExecuteScalar();
                }
            }
        }

        [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int PrjGetOnDiskFileState(string destinationFileName, out uint fileState);
    }
}
