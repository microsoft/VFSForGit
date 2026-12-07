using GVFS.FunctionalTests.Properties;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace GVFS.FunctionalTests.Tests
{
    [TestFixture]
    [NonParallelizable]
    public class LogRetentionTests
    {
        private string serviceName;
        private string root;
        private string logs;

        [SetUp]
        public void SetUp()
        {
            string testRoot = Environment.GetEnvironmentVariable("GVFS_TEST_DATA") ?? Settings.Default.EnlistmentRoot;
            this.root = Path.Combine(testRoot, "log-retention-" + Guid.NewGuid().ToString("N"));
            this.serviceName = "Test.GVFS.Retention." + Guid.NewGuid().ToString("N");
            this.logs = Path.Combine(this.root, "AppData", this.serviceName, "Logs");
            Directory.CreateDirectory(this.logs);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(this.root, recursive: true);
        }

        [TestCase("true", "false", true)]
        [TestCase("false", "true", false)]
        [TestCase(null, "true", false)]
        [TestCase("not-a-boolean", "true", false)]
        public void ServiceUsesTheSystemGateRatherThanTheUserGate(string systemValue, string globalValue, bool enabled)
        {
            string old = this.CreateLog("gvfs_clone_20000101_000000.log", expired: true);
            string newest = this.CreateLog("gvfs_clone_20261021_120000.log", expired: true);
            using (ServiceRun service = this.StartService(systemValue, globalValue))
            {
                File.Exists(old).ShouldEqual(!enabled);
                File.Exists(newest).ShouldEqual(true);
                File.Exists(Path.Combine(this.logs, ".gvfs-log-retention.lock")).ShouldEqual(enabled);
                string output = this.ReadServiceLog();
                output.Contains("LogRetentionSummary").ShouldEqual(enabled);
                if (systemValue == "not-a-boolean")
                {
                    output.ShouldContain("Cannot read gvfs.log-retention");
                }

                if (enabled)
                {
                    string line = output.Split('\n').Single(value => value.Contains("LogRetentionSummary"));
                    using (JsonDocument summary = JsonDocument.Parse(line.Substring(line.IndexOf('{'))))
                    {
                        summary.RootElement.GetProperty("DeletedFileCount").GetInt32().ShouldEqual(1);
                        summary.RootElement.GetProperty("DeletedBytes").GetInt64().ShouldEqual(Encoding.UTF8.GetByteCount("history"));
                        summary.RootElement.GetProperty("RetainedFileCount").GetInt32().ShouldEqual(2);
                        summary.RootElement.GetProperty("RetainedSizeSummaryComplete").GetBoolean().ShouldEqual(true);
                    }

                    line.Contains(this.root).ShouldEqual(false);
                }
            }
        }

        [TestCase]
        public void CleanupPreservesOpenReadonlyUnrelatedAndProtectedFiles()
        {
            string locked = this.CreateLog("gvfs_clone_20000101_000000.log", expired: true);
            string readOnly = this.CreateLog("gvfs_clone_20000102_000000.log", expired: true);
            string eligible = this.CreateLog("gvfs_clone_20000103_000000.log", expired: true);
            string newest = this.CreateLog("gvfs_clone_20261021_120000_part000002.log", expired: true);
            string mount = this.CreateLog("gvfs_mount_process_20000101_000000.log", expired: true);
            string mountVerb = this.CreateLog("gvfs_mount_verb_20261021_120000.log", expired: true);
            string unrelated = this.CreateLog("notes.log", expired: true);
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            try
            {
                using (FileStream active = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                using (ServiceRun service = this.StartService("true", "false"))
                {
                    File.Exists(locked).ShouldEqual(true);
                    File.Exists(readOnly).ShouldEqual(true);
                    File.Exists(eligible).ShouldEqual(false);
                    File.Exists(newest).ShouldEqual(true);
                    File.Exists(mount).ShouldEqual(true);
                    File.Exists(mountVerb).ShouldEqual(true);
                    File.ReadAllText(unrelated).ShouldEqual("history");
                    active.WriteByte(42);
                    active.Flush();
                }
            }
            finally
            {
                File.SetAttributes(readOnly, FileAttributes.Normal);
            }
        }

        [TestCase]
        public void FileReparsePointsAreNotDeletionCandidates()
        {
            string victim = Path.Combine(this.root, "outside.log");
            File.WriteAllText(victim, "outside");
            string link = Path.Combine(this.logs, "gvfs_clone_20000101_000000.log");
            File.CreateSymbolicLink(link, victim);
            try
            {
                this.CreateLog("gvfs_clone_20261021_120000.log", expired: true);
                using (ServiceRun service = this.StartService("true", "false"))
                {
                    File.Exists(link).ShouldEqual(true);
                    File.ReadAllText(victim).ShouldEqual("outside");
                }
            }
            finally
            {
                File.Delete(link);
            }
        }

        [TestCase]
        public void InaccessibleMetadataStaysIntactAndMakesSizeSummaryIncomplete()
        {
            string denied = this.CreateLog("gvfs_clone_20000101_000000.log", expired: true);
            this.CreateLog("gvfs_clone_20261021_120000.log", expired: true);
            FileInfo file = new FileInfo(denied);
            FileSecurity original = file.GetAccessControl();
            FileSecurity restricted = file.GetAccessControl();
            restricted.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User, FileSystemRights.ReadData | FileSystemRights.ReadAttributes, AccessControlType.Deny));
            file.SetAccessControl(restricted);
            try
            {
                Assert.Throws<UnauthorizedAccessException>(() =>
                {
                    using (FileStream stream = File.OpenRead(denied))
                    {
                    }
                });

                using (ServiceRun service = this.StartService("true", "false"))
                {
                    string line = this.ReadServiceLog().Split('\n').Single(value => value.Contains("LogRetentionSummary"));
                    using (JsonDocument summary = JsonDocument.Parse(line.Substring(line.IndexOf('{'))))
                    {
                        summary.RootElement.GetProperty("InaccessibleFileCount").GetInt32().ShouldEqual(1, line);
                        summary.RootElement.GetProperty("RetainedFileCount").GetInt32().ShouldEqual(3);
                        summary.RootElement.GetProperty("RetainedSizeSummaryComplete").GetBoolean().ShouldEqual(false);
                    }
                }
            }
            finally
            {
                FileSecurity restored = new FileSecurity();
                restored.SetSecurityDescriptorBinaryForm(original.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
                file.SetAccessControl(restored);
            }

            File.ReadAllText(denied).ShouldEqual("history");
        }

        [TestCase]
        public void DirectoryReparsePointsPreventCleanup()
        {
            Directory.Delete(this.logs);
            string target = Path.Combine(this.root, "outside");
            Directory.CreateDirectory(target);
            Directory.CreateSymbolicLink(this.logs, target);
            try
            {
                string old = this.CreateLog("gvfs_clone_20000101_000000.log", expired: true);
                this.CreateLog("gvfs_clone_20261021_120000.log", expired: true);
                using (ServiceRun service = this.StartService("true", "false"))
                {
                    File.Exists(old).ShouldEqual(true);
                    string output = this.ReadServiceLog();
                    output.ShouldContain("Log retention could not inspect the log directory");
                    output.Contains("LogRetentionSummary").ShouldEqual(false);
                }
            }
            finally
            {
                Directory.Delete(this.logs);
            }
        }

        [TestCase]
        public void ConcurrentCleanupAndSegmentCreationPreserveEveryActiveWriter()
        {
            for (int i = 1; i <= 240; i++)
            {
                this.CreateLog("gvfs_mount_process_20261021_120000_part" + i.ToString("D6") + ".log", expired: false);
            }

            Exception failure = null;
            using (ManualResetEvent stop = new ManualResetEvent(false))
            using (ManualResetEvent started = new ManualResetEvent(false))
            {
                Thread producer = new Thread(() =>
                {
                    try
                    {
                        int part = 241;
                        while (!stop.WaitOne(0))
                        {
                            string path = Path.Combine(this.logs, "gvfs_mount_process_20261021_120000_part" + part.ToString("D6") + ".log");
                            using (FileStream writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                            {
                                writer.Write(Encoding.UTF8.GetBytes("active segment\n"));
                                writer.Flush();
                                started.Set();
                                Thread.Sleep(2);
                                File.Exists(path).ShouldEqual(true);
                            }

                            part++;
                        }
                    }
                    catch (Exception e)
                    {
                        failure = e;
                    }
                });
                producer.Start();
                try
                {
                    started.WaitOne(TimeSpan.FromSeconds(5)).ShouldEqual(true);
                    using (ServiceRun service = this.StartService("true", "false"))
                    {
                        this.ReadServiceLog().ShouldContain("LogRetentionSummary");
                    }
                }
                finally
                {
                    stop.Set();
                    producer.Join(TimeSpan.FromSeconds(5)).ShouldEqual(true);
                }
            }

            failure.ShouldEqual(null);
        }

        private string CreateLog(string name, bool expired)
        {
            string path = Path.Combine(this.logs, name);
            string content = name.Contains("_part", StringComparison.Ordinal)
                ? "[test] LogSegmentContext {}" + Environment.NewLine + "history" + Environment.NewLine
                : "history";
            File.WriteAllText(path, content, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(expired ? -31 : 0));
            return path;
        }

        private ServiceRun StartService(string systemValue, string globalValue)
        {
            string system = Path.Combine(this.root, "system.config");
            string global = Path.Combine(this.root, "global.config");
            File.WriteAllText(system, systemValue == null ? string.Empty : "[gvfs]\nlog-retention = " + systemValue + "\n");
            File.WriteAllText(global, "[gvfs]\nlog-retention = " + globalValue + "\n");
            ProcessStartInfo info = new ProcessStartInfo(Settings.Default.PathToGVFSService)
            {
                Arguments = "--console --servicename=" + this.serviceName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            info.Environment["GVFS_COMMON_APPDATA_ROOT"] = Path.Combine(this.root, "AppData");
            info.Environment["GVFS_SECURE_DATA_ROOT"] = Path.Combine(this.root, "ProgramData");
            info.Environment["GIT_CONFIG_SYSTEM"] = system;
            info.Environment["GIT_CONFIG_GLOBAL"] = global;
            info.Environment["GIT_CONFIG_COUNT"] = "0";
            info.Environment.Remove("GIT_CONFIG_PARAMETERS");
            info.Environment.Remove("GIT_CONFIG_NOSYSTEM");
            return new ServiceRun(info, this.serviceName);
        }

        private string ReadServiceLog()
        {
            string path = Directory.GetFiles(this.logs, "gvfs_service_*.log").Single();
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader reader = new StreamReader(stream))
            {
                return reader.ReadToEnd();
            }
        }

        private sealed class ServiceRun : IDisposable
        {
            private readonly Process process;

            public ServiceRun(ProcessStartInfo info, string serviceName)
            {
                this.process = Process.Start(info);
                try
                {
                    bool ready = SpinWait.SpinUntil(
                        () => this.process.HasExited || File.Exists(@"\\.\pipe\" + serviceName + ".pipe"),
                        TimeSpan.FromSeconds(20));
                    ready.ShouldEqual(true, "The retention test service did not start.");
                    this.process.HasExited.ShouldEqual(
                        false,
                        this.process.HasExited ? this.process.StandardError.ReadToEnd() + this.process.StandardOutput.ReadToEnd() : string.Empty);
                }
                catch
                {
                    this.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                if (!this.process.HasExited)
                {
                    this.process.Kill();
                    this.process.WaitForExit(5000).ShouldEqual(true);
                }

                this.process.Dispose();
            }
        }
    }
}
