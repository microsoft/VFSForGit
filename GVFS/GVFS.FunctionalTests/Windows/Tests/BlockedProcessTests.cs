using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerTestCase
{
    [TestFixture]
    public class BlockedProcessTests : TestsWithEnlistmentPerTestCase
    {
        private const string ConfigKey = "gvfs.blocked-processes";
        private const string ProjectedFile = "GVFS.sln";

        [TestCase]
        public void BlockedProcessCannotEnumerateOrCreatePlaceholders()
        {
            this.SetBlockedProcesses(Path.GetFileName(Environment.ProcessPath));
            long before = this.GetPlaceholderCount();

            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(this.Enlistment.RepoRoot));
            Assert.Throws<UnauthorizedAccessException>(() => File.GetAttributes(this.Enlistment.GetVirtualPathTo(ProjectedFile)));
            Assert.Throws<UnauthorizedAccessException>(() => File.GetAttributes(this.Enlistment.GetVirtualPathTo("GVFS")));
            this.GetPlaceholderCount().ShouldEqual(before);

            ProcessResult allowed = ProcessHelper.Run(
                "cmd.exe", $"/d /c dir /b \"{this.Enlistment.RepoRoot}\"", this.Enlistment.RepoRoot);
            allowed.ExitCode.ShouldEqual(0, allowed.Errors);
            allowed.Output.ShouldContain(ProjectedFile);

            allowed = ProcessHelper.Run(
                "cmd.exe", $"/d /c type \"{this.Enlistment.GetVirtualPathTo(ProjectedFile)}\"", this.Enlistment.RepoRoot);
            allowed.ExitCode.ShouldEqual(0, allowed.Errors);
            allowed.Output.Length.ShouldBeAtLeast(1);

            this.SetBlockedProcesses(string.Empty);
            File.ReadAllText(this.Enlistment.GetVirtualPathTo(ProjectedFile)).Length.ShouldBeAtLeast(1);
        }

        [TestCase]
        public void BlockedProcessCannotHydrateExistingPlaceholderButCanReadHydratedFile()
        {
            string file = this.Enlistment.GetVirtualPathTo(ProjectedFile);
            new FileInfo(file).Length.ShouldBeAtLeast(1);

            this.SetBlockedProcesses(Path.GetFileName(Environment.ProcessPath));
            long before = this.GetPlaceholderCount();
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(file));
            this.GetPlaceholderCount().ShouldEqual(before);

            ProcessResult allowed = ProcessHelper.Run(
                "cmd.exe", $"/d /c type \"{file}\"", this.Enlistment.RepoRoot);
            allowed.ExitCode.ShouldEqual(0, allowed.Errors);
            allowed.Output.Length.ShouldBeAtLeast(1);

            // Once data is local, ProjFS does not ask GVFS to hydrate it again.
            File.ReadAllText(file).ShouldEqual(allowed.Output);
        }

        [TestCase("cmd.exe")]
        [TestCase("powershell.exe")]
        public void BlockedShellCannotEnumerateButOtherProcessesCan(string shell)
        {
            this.SetBlockedProcesses(shell.ToUpperInvariant());
            long before = this.GetPlaceholderCount();

            string arguments = shell == "cmd.exe"
                ? $"/d /c dir /s /b \"{this.Enlistment.RepoRoot}\""
                : $"-NoProfile -NonInteractive -Command \"Get-ChildItem -LiteralPath '{this.Enlistment.RepoRoot}' -Recurse -ErrorAction Stop\"";
            ProcessResult blocked;
            if (shell == "powershell.exe")
            {
                string directory = Environment.GetEnvironmentVariable("GVFS_TEST_DIAGNOSTICS_DIR") ??
                    this.Enlistment.EnlistmentRoot;
                Directory.CreateDirectory(directory);
                string diagnostic = Path.Combine(directory, "blocked-powershell-" + Guid.NewGuid().ToString("N") + ".log");
                File.WriteAllText(diagnostic, DateTime.UtcNow.ToString("O") + "|parent-before-start\n");
                string command = $"Get-ChildItem -LiteralPath '{this.Enlistment.RepoRoot}' -Recurse -ErrorAction Stop";
                ProcessStartInfo start = new ProcessStartInfo(shell)
                {
                    Arguments = "-NoProfile -NonInteractive -EncodedCommand " +
                        Convert.ToBase64String(Encoding.Unicode.GetBytes(CreatePowerShellDiagnosticScript(command))),
                    WorkingDirectory = this.Enlistment.RepoRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                start.Environment["GVFS_POWERSHELL_DIAGNOSTIC"] = diagnostic;
                try
                {
                    blocked = ProcessHelper.Run(start, timeoutMs: 30000);
                }
                finally
                {
                    File.AppendAllText(diagnostic, DateTime.UtcNow.ToString("O") + "|parent-after-run\n");
                    Console.WriteLine("PowerShell diagnostic: " + diagnostic);
                    Console.WriteLine(File.ReadAllText(diagnostic));
                }
            }
            else
            {
                blocked = ProcessHelper.Run(shell, arguments, this.Enlistment.RepoRoot, timeoutMs: 30000);
            }
            blocked.ExitCode.ShouldNotEqual(0);
            this.GetPlaceholderCount().ShouldEqual(before);

            Directory.GetFiles(this.Enlistment.RepoRoot).ShouldContain(path => Path.GetFileName(path) == ProjectedFile);
            File.ReadAllText(this.Enlistment.GetVirtualPathTo(ProjectedFile)).Length.ShouldBeAtLeast(1);
        }

        private static string CreatePowerShellDiagnosticScript(string command)
        {
            const string DiagnosticPrefix = @"
$script:diagnosticPath = $env:GVFS_POWERSHELL_DIAGNOSTIC
$script:diagnosticCount = 0
[IO.File]::AppendAllText($script:diagnosticPath, [DateTime]::UtcNow.ToString('O') + '|script-entry|pid=' + $PID + [Environment]::NewLine)
$ExecutionContext.InvokeCommand.PreCommandLookupAction = {
    param($sender, $eventArgs)
    if ($script:diagnosticCount -lt 128) {
        $script:diagnosticCount++
        $name = $eventArgs.CommandName
        $name = $name.Substring(0, [Math]::Min(200, $name.Length))
        [IO.File]::AppendAllText($script:diagnosticPath, [DateTime]::UtcNow.ToString('O') + '|lookup-start|' + $name + [Environment]::NewLine)
    }
}
$ExecutionContext.InvokeCommand.PostCommandLookupAction = {
    param($sender, $eventArgs)
    if ($script:diagnosticCount -lt 128) {
        $script:diagnosticCount++
        $name = $eventArgs.CommandName
        $name = $name.Substring(0, [Math]::Min(200, $name.Length))
        $kind = if ($null -eq $eventArgs.Command) { 'unresolved' } else { [string]$eventArgs.Command.CommandType }
        [IO.File]::AppendAllText($script:diagnosticPath, [DateTime]::UtcNow.ToString('O') + '|lookup-end|' + $name + '|' + $kind + [Environment]::NewLine)
    }
}
[IO.File]::AppendAllText($script:diagnosticPath, [DateTime]::UtcNow.ToString('O') + '|before-filesystem-command' + [Environment]::NewLine)
";
            return DiagnosticPrefix + "\ntry { " + command +
                " } finally { [IO.File]::AppendAllText($script:diagnosticPath, [DateTime]::UtcNow.ToString('O') + '|command-finally' + [Environment]::NewLine) }";
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BlockedRecursiveScanDoesNotCreateFolderPlaceholders(bool existingChildFolder)
        {
            this.SetBlockedProcesses("cmd.exe");
            string projectedFolder = this.Enlistment.GetVirtualPathTo("GVFS");
            string projectedChildFolder = Path.Combine(projectedFolder, "GVFS.Common");

            for (int existingFolder = 0; existingFolder < 2; existingFolder++)
            {
                if (existingFolder != 0)
                {
                    File.GetAttributes(projectedFolder).HasFlag(FileAttributes.Directory).ShouldBeTrue();
                    if (existingChildFolder)
                    {
                        File.GetAttributes(projectedChildFolder).HasFlag(FileAttributes.Directory).ShouldBeTrue();
                    }
                }

                this.AssertBlockedScanDoesNotExpandProjection(
                    "cmd.exe", $"/d /c dir /s /b \"{this.Enlistment.EnlistmentRoot}\"");
                this.AssertBlockedScanDoesNotExpandProjection(
                    "cmd.exe", $"/d /c dir /s /b \"{projectedChildFolder}\"");
            }

            File.GetAttributes(projectedChildFolder).HasFlag(FileAttributes.Directory).ShouldBeTrue();
            string childPlaceholder = Path.GetRelativePath(this.Enlistment.RepoRoot, projectedChildFolder) + "\0";
            this.GetFolderPlaceholderStates().ShouldContain(
                state => state.StartsWith(childPlaceholder, StringComparison.OrdinalIgnoreCase));
        }

        [TestCase]
        [SkipInCI("Requires an explicitly supplied WinDirStat executable.")]
        [Explicit("Set GVFS_TEST_SCANNER_EXE to a portable WinDirStat.exe.")]
        public void BlockedWinDirStatDoesNotCreateFolderPlaceholdersAcrossEnlistment()
        {
            string scanner = Environment.GetEnvironmentVariable("GVFS_TEST_SCANNER_EXE");
            Assert.That(scanner, Is.Not.Null.And.Not.Empty);
            Path.GetFileName(scanner).Equals("windirstat.exe", StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
            this.SetBlockedProcesses("windirstat.exe");

            for (int existingFolder = 0; existingFolder < 2; existingFolder++)
            {
                if (existingFolder != 0)
                {
                    File.GetAttributes(this.Enlistment.GetVirtualPathTo("GVFS"))
                        .HasFlag(FileAttributes.Directory).ShouldBeTrue();
                }

                string report = Path.Combine(this.Enlistment.EnlistmentRoot, "blocked-scan-" + existingFolder + ".csv");
                this.AssertBlockedScanDoesNotExpandProjection(
                    scanner, $"/SaveTo \"{report}\" \"{this.Enlistment.EnlistmentRoot}\"");
                File.Exists(report).ShouldBeTrue("WinDirStat did not produce its report.");
                Console.WriteLine($"WinDirStat whole-enlistment scan: existingFolder={existingFolder}, reportRows={File.ReadAllLines(report).Length}");
            }
        }

        [TestCase("rg*.exe")]
        [TestCase(null)]
        public void InvalidInitialBlockedProcessListWarnsAndRecoversWithoutRemount(string invalidValue)
        {
            this.Enlistment.UnmountGVFS();
            if (invalidValue == null)
            {
                File.AppendAllText(
                    Path.Combine(this.Enlistment.RepoRoot, ".git", "config"),
                    "[gvfs]\n\tblocked-processes\n");
            }
            else
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local {ConfigKey} \"{invalidValue}\"").ExitCode.ShouldEqual(0);
            }

            new GVFSProcess(this.Enlistment).TryMount(out string output, expectedExitCode: 0).ShouldBeTrue(output);
            string mountId = GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim();
            this.WaitForBlocking(false);

            string processName = Path.GetFileName(Environment.ProcessPath);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --replace-all {ConfigKey} \"{processName}\"").ExitCode.ShouldEqual(0);
            this.WaitForBlocking(true);
            GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim().ShouldEqual(mountId);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --replace-all {ConfigKey} \"\"").ExitCode.ShouldEqual(0);
            this.WaitForBlocking(false);
        }

        [TestCase]
        public void LiveBlockedProcessPolicyAddsResetsAndRemovesRulesWithoutRemount()
        {
            this.SetBlockedProcesses(string.Empty);
            string file = this.Enlistment.GetVirtualPathTo(ProjectedFile);
            new FileInfo(file).Length.ShouldBeAtLeast(1);
            string mountId = GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim();
            long before = this.GetPlaceholderCount();
            string processName = Path.GetFileName(Environment.ProcessPath);

            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} \"{processName}\"").ExitCode.ShouldEqual(0);
            this.WaitForBlocking(true);
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(this.Enlistment.RepoRoot));
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(file));
            this.GetPlaceholderCount().ShouldEqual(before);

            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} \"\"").ExitCode.ShouldEqual(0);
            this.WaitForBlocking(false);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} \"{processName}\"").ExitCode.ShouldEqual(0);
            this.WaitForBlocking(true);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --unset-all {ConfigKey}").ExitCode.ShouldEqual(0);
            this.WaitForBlocking(false);

            File.ReadAllText(file).Length.ShouldBeAtLeast(1);
            GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim().ShouldEqual(mountId);
        }

        [TestCase]
        public void InternalFolderRestartRetainsTheActiveBlockedProcessPolicy()
        {
            this.SetBlockedProcesses("cmd.exe");
            string path = this.Enlistment.GetVirtualPathTo(Path.Combine("EnumerateAndReadTestFiles", "a.txt"));
            string contents = File.ReadAllText(path);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --replace-all {ConfigKey} \"invalid*.exe\"").ExitCode.ShouldEqual(0);
            try
            {
                ProcessStartInfo start = new ProcessStartInfo(GVFSTestConfig.PathToGVFS)
                {
                    Arguments = "dehydrate --confirm --folders EnumerateAndReadTestFiles " +
                        TestConstants.InternalUseOnlyFlag + " " + GVFSHelpers.GetInternalParameter(),
                    WorkingDirectory = this.Enlistment.EnlistmentRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                ProcessResult result = ProcessHelper.Run(start, timeoutMs: 120000);
                result.ExitCode.ShouldEqual(0, result.Output + result.Errors);
                this.Enlistment.IsMounted().ShouldBeTrue();
                File.ReadAllText(path).ShouldEqual(contents);
                ProcessResult blocked = ProcessHelper.Run(
                    "cmd.exe", $"/d /c dir /b \"{this.Enlistment.RepoRoot}\"",
                    this.Enlistment.EnlistmentRoot, timeoutMs: 30000);
                blocked.ExitCode.ShouldNotEqual(0);
            }
            finally
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --replace-all {ConfigKey} \"\"").ExitCode.ShouldEqual(0);
            }
        }

        [TestCase]
        public void BlockedAbsentNameProbesRespectTheEarlyAdmissionPolicyAndExistingNegativeCache()
        {
            string folder = this.Enlistment.GetVirtualPathTo("GVFS");
            File.GetAttributes(folder).HasFlag(FileAttributes.Directory).ShouldBeTrue();
            this.SetBlockedProcesses(Path.GetFileName(Environment.ProcessPath));

            string coldName = Path.Combine(folder, "absent-" + Guid.NewGuid().ToString("N") + ".txt");
            Assert.Throws<UnauthorizedAccessException>(() => File.GetAttributes(coldName));

            string cachedName = Path.Combine(folder, "absent-" + Guid.NewGuid().ToString("N") + ".txt");
            ProcessResult allowed = ProcessHelper.Run(
                "cmd.exe", $"/d /c type \"{cachedName}\"", this.Enlistment.EnlistmentRoot, timeoutMs: 30000);
            allowed.ExitCode.ShouldNotEqual(0);
            Assert.Throws<FileNotFoundException>(() => File.GetAttributes(cachedName));

            string createdName = Path.Combine(folder, "local-" + Guid.NewGuid().ToString("N") + ".txt");
            bool created = false;
            try
            {
                try
                {
                    File.WriteAllText(createdName, "Local test contents.");
                    created = true;
                    File.ReadAllText(createdName).ShouldEqual("Local test contents.");
                    Console.WriteLine("Blocked-process cold local-file creation succeeded without projected data.");
                }
                catch (UnauthorizedAccessException)
                {
                    Console.WriteLine("Blocked-process cold local-file creation received access denied.");
                }
            }
            finally
            {
                if (created)
                {
                    File.Delete(createdName);
                }
            }
        }

        [TestCase]
        public void MultipleEntriesBlockBothProcessesAndResetRestoresAccess()
        {
            string testProcess = Path.GetFileName(Environment.ProcessPath);
            this.Enlistment.UnmountGVFS();
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --replace-all {ConfigKey} \"\"").ExitCode.ShouldEqual(0);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} cmd.exe").ExitCode.ShouldEqual(0);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} \"{testProcess}\"").ExitCode.ShouldEqual(0);
            this.Enlistment.MountGVFS();

            long before = this.GetPlaceholderCount();
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(this.Enlistment.RepoRoot));
            ProcessResult blocked = ProcessHelper.Run(
                "cmd.exe", $"/d /c dir /b \"{this.Enlistment.RepoRoot}\"", this.Enlistment.RepoRoot, timeoutMs: 30000);
            blocked.ExitCode.ShouldNotEqual(0);
            this.GetPlaceholderCount().ShouldEqual(before);

            this.Enlistment.UnmountGVFS();
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} \"\"").ExitCode.ShouldEqual(0);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} cmd.exe").ExitCode.ShouldEqual(0);
            this.Enlistment.MountGVFS();

            Directory.GetFiles(this.Enlistment.RepoRoot).ShouldContain(path => Path.GetFileName(path) == ProjectedFile);
            blocked = ProcessHelper.Run(
                "cmd.exe", $"/d /c dir /b \"{this.Enlistment.RepoRoot}\"", this.Enlistment.RepoRoot, timeoutMs: 30000);
            blocked.ExitCode.ShouldNotEqual(0);
        }

        [TestCase]
        [SkipInCI("Requires an explicitly supplied scanner executable.")]
        [Explicit("Set GVFS_TEST_SCANNER_EXE to a portable rg.exe or WinDirStat.exe.")]
        public void RecordScannerExperience()
        {
            string scanner = Environment.GetEnvironmentVariable("GVFS_TEST_SCANNER_EXE");
            Assert.That(scanner, Is.Not.Null.And.Not.Empty);
            string processName = Path.GetFileName(scanner);
            bool isRipgrep = processName.Equals("rg.exe", StringComparison.OrdinalIgnoreCase);
            Assert.That(isRipgrep || processName.Equals("windirstat.exe", StringComparison.OrdinalIgnoreCase), Is.True);

            string target = this.Enlistment.GetVirtualPathTo("EnumerateAndReadTestFiles");
            File.GetAttributes(target);
            string report = Path.Combine(this.Enlistment.EnlistmentRoot, "scan.csv");
            string arguments = isRipgrep
                ? $"--no-ignore --text --line-number . \"{target}\""
                : $"/SaveTo \"{report}\" \"{target}\"";

            this.SetBlockedProcesses(processName);
            long before = this.GetPlaceholderCount();
            ProcessResult blocked = ProcessHelper.Run(scanner, arguments, this.Enlistment.EnlistmentRoot, timeoutMs: 30000);
            long after = this.GetPlaceholderCount();
            Console.WriteLine($"Blocked {processName}: exit={blocked.ExitCode}, placeholderDelta={after - before}, stdout={blocked.Output}, stderr={blocked.Errors}");
            if (File.Exists(report))
            {
                Console.WriteLine("Blocked report: " + File.ReadAllText(report));
                File.Delete(report);
            }

            after.ShouldEqual(before);

            string directFileArguments = $"--no-ignore --text --line-number . \"{Path.Combine(target, "a.txt")}\"";
            if (isRipgrep)
            {
                ProcessResult direct = ProcessHelper.Run(scanner, directFileArguments, this.Enlistment.EnlistmentRoot, timeoutMs: 30000);
                Console.WriteLine($"Blocked cold direct-file {processName}: exit={direct.ExitCode}, stdout={direct.Output}, stderr={direct.Errors}");
                direct.ExitCode.ShouldEqual(2);
                this.GetPlaceholderCount().ShouldEqual(before);
            }

            this.SetBlockedProcesses(string.Empty);
            before = this.GetPlaceholderCount();
            ProcessResult allowed = ProcessHelper.Run(scanner, arguments, this.Enlistment.EnlistmentRoot, timeoutMs: 30000);
            after = this.GetPlaceholderCount();
            Console.WriteLine($"Allowed {processName}: exit={allowed.ExitCode}, placeholderDelta={after - before}, stdout={allowed.Output}, stderr={allowed.Errors}");
            allowed.ExitCode.ShouldEqual(0, allowed.Errors);
            if (File.Exists(report))
            {
                Console.WriteLine("Allowed report: " + File.ReadAllText(report));
            }

            if (isRipgrep)
            {
                this.SetBlockedProcesses(processName);
                before = this.GetPlaceholderCount();
                ProcessResult warm = ProcessHelper.Run(scanner, directFileArguments, this.Enlistment.EnlistmentRoot, timeoutMs: 30000);
                Console.WriteLine($"Blocked hydrated direct-file {processName}: exit={warm.ExitCode}, placeholderDelta={this.GetPlaceholderCount() - before}, stdout={warm.Output}, stderr={warm.Errors}");
                warm.ExitCode.ShouldEqual(0, warm.Errors);
                this.GetPlaceholderCount().ShouldEqual(before);
            }
        }

        private void SetBlockedProcesses(string names)
        {
            this.Enlistment.UnmountGVFS();
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --replace-all {ConfigKey} \"\"").ExitCode.ShouldEqual(0);
            if (!string.IsNullOrEmpty(names))
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, $"config --local --add {ConfigKey} \"{names}\"").ExitCode.ShouldEqual(0);
            }

            this.Enlistment.MountGVFS();
        }

        private void WaitForBlocking(bool blocked)
        {
            Stopwatch timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(45))
            {
                string path = this.Enlistment.GetVirtualPathTo("blocked-policy-probe-" + Guid.NewGuid().ToString("N"));
                bool denied;
                try
                {
                    File.GetAttributes(path);
                    Assert.Fail("The unique policy probe unexpectedly exists.");
                    return;
                }
                catch (UnauthorizedAccessException)
                {
                    denied = true;
                }
                catch (FileNotFoundException)
                {
                    denied = false;
                }

                if (denied == blocked)
                {
                    return;
                }

                Thread.Sleep(100);
            }

            Assert.Fail("The live blocked-process policy did not reach blocked=" + blocked + " within 45 seconds.");
        }

        private void AssertBlockedScanDoesNotExpandProjection(string scanner, string arguments)
        {
            this.Enlistment.WaitForBackgroundOperations();
            long placeholdersBefore = this.GetPlaceholderCount();
            long foldersBefore = this.GetPlaceholderCount(foldersOnly: true);
            string[] folderStatesBefore = this.GetFolderPlaceholderStates();

            ProcessResult result = ProcessHelper.Run(
                scanner, arguments, this.Enlistment.EnlistmentRoot, timeoutMs: 30000);

            long foldersAfter = this.GetPlaceholderCount(foldersOnly: true);
            long placeholdersAfter = this.GetPlaceholderCount();
            Console.WriteLine(
                $"Blocked recursive scan: process={Path.GetFileName(scanner)}, exit={result.ExitCode}, " +
                $"foldersBefore={foldersBefore}, foldersAfter={foldersAfter}, " +
                $"folderPlaceholderDelta={foldersAfter - foldersBefore}, " +
                $"filePlaceholderDelta={placeholdersAfter - placeholdersBefore - (foldersAfter - foldersBefore)}, stderr={result.Errors}");
            foldersAfter.ShouldEqual(foldersBefore, "Blocked scan created directory placeholders.");
            Assert.That(this.GetFolderPlaceholderStates(), Is.EqualTo(folderStatesBefore), "Blocked scan changed directory placeholder state.");
            placeholdersAfter.ShouldEqual(placeholdersBefore, "Blocked scan created file or directory placeholders.");
        }

        private string[] GetFolderPlaceholderStates()
        {
            string database = Path.Combine(this.Enlistment.DotGVFSRoot, "databases", "VFSForGit.sqlite");
            using (SqliteConnection connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False"))
            {
                connection.Open();
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT path, pathType FROM Placeholder WHERE pathType <> 0 ORDER BY path";
                    using (SqliteDataReader reader = command.ExecuteReader())
                    {
                        List<string> states = new List<string>();
                        while (reader.Read())
                        {
                            states.Add(reader.GetString(0) + "\0" + reader.GetInt64(1));
                        }

                        return states.ToArray();
                    }
                }
            }
        }

        private long GetPlaceholderCount(bool foldersOnly = false)
        {
            string database = Path.Combine(this.Enlistment.DotGVFSRoot, "databases", "VFSForGit.sqlite");
            using (SqliteConnection connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False"))
            {
                connection.Open();
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM Placeholder" + (foldersOnly ? " WHERE pathType <> 0" : string.Empty);
                    return (long)command.ExecuteScalar();
                }
            }
        }
    }
}
