using GVFS.FunctionalTests.FileSystemRunners;
using GVFS.FunctionalTests.Properties;
using GVFS.FunctionalTests.Should;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using Microsoft.Win32.SafeHandles;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    [TestFixture]
    public class MountTests : TestsWithEnlistmentPerFixture
    {
        private const int GVFSGenericError = 3;
        // These values are a shipped command-line contract. Do not bind them to product constants.
        private const int GVFSMissingDiskLayoutVersion = 12;
        private const string MissingDiskLayoutVersionMessage = "The .gvfs metadata is incomplete";
        private const string GVFSLogMessage = "Run 'gvfs log";
        private const uint GenericRead = 2147483648;
        private const uint FileFlagBackupSemantics = 3355443;
        private readonly int fileDeletedBackgroundOperationCode;
        private readonly int directoryDeletedBackgroundOperationCode;

        private FileSystemRunner fileSystem;

        public MountTests()
        {
            this.fileSystem = new SystemIORunner();

            this.fileDeletedBackgroundOperationCode = 3;
            this.directoryDeletedBackgroundOperationCode = 11;
        }

        [TestCaseSource(typeof(MountSubfolders), MountSubfolders.MountFolders)]
        public void SecondMountAttemptFails(string mountSubfolder)
        {
            this.MountShouldFail(0, "already mounted", this.Enlistment.GetVirtualPathTo(mountSubfolder));
        }

        [TestCase]
        public void MountFailsOutsideEnlistment()
        {
            this.MountShouldFail("is not a valid GVFS enlistment", Path.GetDirectoryName(this.Enlistment.EnlistmentRoot));
        }

        [TestCase]
        public void MountCopiesMissingReadObjectHook()
        {
            this.Enlistment.UnmountGVFS();

            string readObjectPath = this.Enlistment.GetDotGitPath("hooks", "read-object" + Settings.Default.BinaryFileNameExtension);
            readObjectPath.ShouldBeAFile(this.fileSystem);
            this.fileSystem.DeleteFile(readObjectPath);
            readObjectPath.ShouldNotExistOnDisk(this.fileSystem);
            this.Enlistment.MountGVFS();
            readObjectPath.ShouldBeAFile(this.fileSystem);
        }

        [TestCase]
        public void MountSucceedsWhileCommandHookExecutablesAreMappedAsImages()
        {
            this.Enlistment.UnmountGVFS();

            // A process that maps a file as an image blocks a rename onto that file. The x64
            // emulation cache service on Arm64 Windows can hold a new hook executable with the same effect.
            string[] hookPaths = new[]
            {
                this.Enlistment.GetDotGitPath("hooks", "pre-command" + Settings.Default.BinaryFileNameExtension),
                this.Enlistment.GetDotGitPath("hooks", "post-command" + Settings.Default.BinaryFileNameExtension),
            };

            List<IntPtr> mappedImages = new List<IntPtr>();
            try
            {
                foreach (string hookPath in hookPaths)
                {
                    IntPtr image = NativeMethods.LoadLibraryEx(hookPath, IntPtr.Zero, NativeMethods.LoadLibraryAsImageResource);
                    image.ShouldNotEqual(IntPtr.Zero, $"Failed to map {hookPath} as an image. Error: {Marshal.GetLastWin32Error()}");
                    mappedImages.Add(image);
                }

                this.HookReplacementShouldFail(hookPaths[0]);

                this.Enlistment.MountGVFS();
            }
            finally
            {
                foreach (IntPtr image in mappedImages)
                {
                    NativeMethods.FreeLibrary(image);
                }
            }
        }

        [TestCase]
        public void MountSetsCoreHooksPath()
        {
            try
            {
                GVFSHelpers.RegisterForOfflineIO();

                this.Enlistment.UnmountGVFS();

                GitProcess.Invoke(this.Enlistment.RepoBackingRoot, "config --unset core.hookspath");
                string.IsNullOrWhiteSpace(
                    GitProcess.Invoke(this.Enlistment.RepoBackingRoot, "config core.hookspath"))
                    .ShouldBeTrue();

                this.Enlistment.MountGVFS();
                string expectedHooksPath = this.Enlistment.GetDotGitPath("hooks");
                expectedHooksPath = GitHelpers.ConvertPathToGitFormat(expectedHooksPath);

                GitProcess.Invoke(
                    this.Enlistment.RepoRoot, "config core.hookspath")
                    .Trim('\n')
                    .ShouldEqual(expectedHooksPath);
            }
            finally
            {
                GVFSHelpers.UnregisterForOfflineIO();
            }
        }

        [TestCase]
        public void MountChangesMountId()
        {
            string mountId = GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id")
                .Trim('\n');
            this.Enlistment.UnmountGVFS();
            this.Enlistment.MountGVFS();
            GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id")
                .Trim('\n')
                .ShouldNotEqual(mountId, "gvfs.mount-id should change on every mount");
        }

        [TestCase]
        public void MountFailsWithUniqueExitCodeWhenDiskLayoutVersionIsMissing()
        {
            this.Enlistment.UnmountGVFS();

            string majorVersion;
            string minorVersion;
            GVFSHelpers.GetPersistedDiskLayoutVersion(this.Enlistment.DotGVFSRoot, out majorVersion, out minorVersion);
            majorVersion.ShouldNotBeNull();
            minorVersion.ShouldNotBeNull();

            try
            {
                GVFSHelpers.DeletePersistedDiskLayoutMajorVersion(this.Enlistment.DotGVFSRoot);

                this.MountShouldFail(
                    GVFSMissingDiskLayoutVersion,
                    MissingDiskLayoutVersionMessage,
                    additionalExpectedErrorMessage: GVFSLogMessage);
            }
            finally
            {
                GVFSHelpers.SaveDiskLayoutVersion(this.Enlistment.DotGVFSRoot, majorVersion, minorVersion);
            }

            this.Enlistment.MountGVFS();
        }

        [TestCase]
        public void MountFailsWhenNoOnDiskVersion()
        {
            this.Enlistment.UnmountGVFS();

            // Get the current disk layout version
            string majorVersion;
            string minorVersion;
            GVFSHelpers.GetPersistedDiskLayoutVersion(this.Enlistment.DotGVFSRoot, out majorVersion, out minorVersion);

            int majorVersionNum;
            int minorVersionNum;
            int.TryParse(majorVersion.ShouldNotBeNull(), out majorVersionNum).ShouldEqual(true);
            int.TryParse(minorVersion.ShouldNotBeNull(), out minorVersionNum).ShouldEqual(true);

            // Move the RepoMetadata database to a temp file
            string versionDatabasePath = Path.Combine(this.Enlistment.DotGVFSRoot, GVFSHelpers.RepoMetadataName);
            versionDatabasePath.ShouldBeAFile(this.fileSystem);

            string tempDatabasePath = versionDatabasePath + "_MountFailsWhenNoOnDiskVersion";
            tempDatabasePath.ShouldNotExistOnDisk(this.fileSystem);

            try
            {
                this.fileSystem.MoveFile(versionDatabasePath, tempDatabasePath);
                versionDatabasePath.ShouldNotExistOnDisk(this.fileSystem);

                this.MountShouldFail(
                    GVFSMissingDiskLayoutVersion,
                    MissingDiskLayoutVersionMessage,
                    additionalExpectedErrorMessage: GVFSLogMessage);
            }
            finally
            {
                // Move the RepoMetadata database back
                this.fileSystem.DeleteFile(versionDatabasePath);
                this.fileSystem.MoveFile(tempDatabasePath, versionDatabasePath);
            }

            tempDatabasePath.ShouldNotExistOnDisk(this.fileSystem);
            versionDatabasePath.ShouldBeAFile(this.fileSystem);

            this.Enlistment.MountGVFS();
        }

        [TestCase]
        public void MountReportsUpgradeExceptionWithoutStackTrace()
        {
            this.Enlistment.UnmountGVFS();

            string metadataPath = Path.Combine(this.Enlistment.DotGVFSRoot, GVFSHelpers.RepoMetadataName);
            string originalMetadata = File.ReadAllText(metadataPath);

            try
            {
                File.WriteAllText(metadataPath, "\r\n");

                string output = this.MountShouldFail(
                    GVFSGenericError,
                    "Failed to upgrade repo disk layout.",
                    additionalExpectedErrorMessage: GVFSLogMessage);

                output.ShouldContain("Index was outside the bounds of the array.");
                output.ShouldNotContain(
                    ignoreCase: false,
                    "System.IndexOutOfRangeException",
                    "FileBasedCollectionException",
                    "TryLoadFromDisk",
                    "TryRunAllUpgrades");

                this.LatestGVFSLogShouldContain("System.IndexOutOfRangeException");
                this.LatestGVFSLogShouldContain("TryLoadFromDisk");
                this.LatestGVFSLogShouldContain("TryRunAllUpgrades");
            }
            finally
            {
                File.WriteAllText(metadataPath, originalMetadata);
            }

            this.Enlistment.MountGVFS();
        }

        [TestCase]
        public void MountFailsWhenNoLocalCacheRootInRepoMetadata()
        {
            this.Enlistment.UnmountGVFS();

            string majorVersion;
            string minorVersion;
            GVFSHelpers.GetPersistedDiskLayoutVersion(this.Enlistment.DotGVFSRoot, out majorVersion, out minorVersion);
            majorVersion.ShouldNotBeNull();
            minorVersion.ShouldNotBeNull();

            string objectsRoot = GVFSHelpers.GetPersistedGitObjectsRoot(this.Enlistment.DotGVFSRoot).ShouldNotBeNull();

            string metadataPath = Path.Combine(this.Enlistment.DotGVFSRoot, GVFSHelpers.RepoMetadataName);
            string metadataBackupPath = metadataPath + ".backup";
            this.fileSystem.MoveFile(metadataPath, metadataBackupPath);

            try
            {
                this.fileSystem.CreateEmptyFile(metadataPath);
                GVFSHelpers.SaveDiskLayoutVersion(this.Enlistment.DotGVFSRoot, majorVersion, minorVersion);
                GVFSHelpers.SaveGitObjectsRoot(this.Enlistment.DotGVFSRoot, objectsRoot);

                this.MountShouldFail(GVFSGenericError, expectedErrorMessage: null);
                this.LatestGVFSLogShouldContain("Failed to determine local cache path from repo metadata");
            }
            finally
            {
                this.fileSystem.DeleteFile(metadataPath);
                this.fileSystem.MoveFile(metadataBackupPath, metadataPath);
            }

            this.Enlistment.MountGVFS();
        }

        [TestCase]
        public void MountFailsWhenNoGitObjectsRootInRepoMetadata()
        {
            this.Enlistment.UnmountGVFS();

            string majorVersion;
            string minorVersion;
            GVFSHelpers.GetPersistedDiskLayoutVersion(this.Enlistment.DotGVFSRoot, out majorVersion, out minorVersion);
            majorVersion.ShouldNotBeNull();
            minorVersion.ShouldNotBeNull();

            string localCacheRoot = GVFSHelpers.GetPersistedLocalCacheRoot(this.Enlistment.DotGVFSRoot).ShouldNotBeNull();

            string metadataPath = Path.Combine(this.Enlistment.DotGVFSRoot, GVFSHelpers.RepoMetadataName);
            string metadataBackupPath = metadataPath + ".backup";
            this.fileSystem.MoveFile(metadataPath, metadataBackupPath);

            try
            {
                this.fileSystem.CreateEmptyFile(metadataPath);
                GVFSHelpers.SaveDiskLayoutVersion(this.Enlistment.DotGVFSRoot, majorVersion, minorVersion);
                GVFSHelpers.SaveLocalCacheRoot(this.Enlistment.DotGVFSRoot, localCacheRoot);

                this.MountShouldFail(GVFSGenericError, expectedErrorMessage: null);
                this.LatestGVFSLogShouldContain("Failed to determine git objects root from repo metadata");
            }
            finally
            {
                this.fileSystem.DeleteFile(metadataPath);
                this.fileSystem.MoveFile(metadataBackupPath, metadataPath);
            }

            this.Enlistment.MountGVFS();
        }

        [TestCase]
        public void MountRegeneratesAlternatesFileWhenMissingGitObjectsRoot()
        {
            this.Enlistment.UnmountGVFS();

            string objectsRoot = GVFSHelpers.GetPersistedGitObjectsRoot(this.Enlistment.DotGVFSRoot).ShouldNotBeNull();

            string alternatesFilePath = this.Enlistment.GetDotGitPath("objects", "info", "alternates");
            alternatesFilePath.ShouldBeAFile(this.fileSystem).WithContents(objectsRoot);
            this.fileSystem.WriteAllText(alternatesFilePath, "Z:\\invalidPath");

            this.Enlistment.MountGVFS();

            alternatesFilePath.ShouldBeAFile(this.fileSystem).WithContents(objectsRoot);
        }

        [TestCase]
        public void MountRegeneratesAlternatesFileWhenMissingFromDisk()
        {
            this.Enlistment.UnmountGVFS();

            string objectsRoot = GVFSHelpers.GetPersistedGitObjectsRoot(this.Enlistment.DotGVFSRoot).ShouldNotBeNull();

            string alternatesFilePath = this.Enlistment.GetDotGitPath("objects", "info", "alternates");
            alternatesFilePath.ShouldBeAFile(this.fileSystem).WithContents(objectsRoot);
            this.fileSystem.DeleteFile(alternatesFilePath);

            this.Enlistment.MountGVFS();

            alternatesFilePath.ShouldBeAFile(this.fileSystem).WithContents(objectsRoot);
        }

        [TestCase]
        public void MountCanProcessSavedBackgroundQueueTasks()
        {
            string deletedFileEntry = "Test_EPF_WorkingDirectoryTests/1/2/3/4/ReadDeepProjectedFile.cpp";
            string deletedDirEntry = "Test_EPF_WorkingDirectoryTests/1/2/3/4/";
            GVFSHelpers.ModifiedPathsShouldNotContain(this.Enlistment, this.fileSystem, deletedFileEntry);
            GVFSHelpers.ModifiedPathsShouldNotContain(this.Enlistment, this.fileSystem, deletedDirEntry);
            this.Enlistment.UnmountGVFS();

            // Prime the background queue with delete messages
            string deleteFilePath = Path.Combine("Test_EPF_WorkingDirectoryTests", "1", "2", "3", "4", "ReadDeepProjectedFile.cpp");
            string deleteDirPath = Path.Combine("Test_EPF_WorkingDirectoryTests", "1", "2", "3", "4");
            string persistedDeleteFileTask = $"A 1\0{this.fileDeletedBackgroundOperationCode}\0{deleteFilePath}\0";
            string persistedDeleteDirectoryTask = $"A 2\0{this.directoryDeletedBackgroundOperationCode}\0{deleteDirPath}\0";
            this.fileSystem.WriteAllText(
                Path.Combine(this.Enlistment.EnlistmentRoot, GVFSTestConfig.DotGVFSRoot, "databases", "BackgroundGitOperations.dat"),
                $"{persistedDeleteFileTask}\r\n{persistedDeleteDirectoryTask}\r\n");

            // Background queue should process the delete messages and modifiedPaths should show the change
            this.Enlistment.MountGVFS();
            this.Enlistment.WaitForBackgroundOperations();
            GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, deletedFileEntry);
            GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, deletedDirEntry);
        }

        [TestCase]
        public void MountingARepositoryThatRequiresPlaceholderUpdatesWorks()
        {
            string placeholderRelativePath = Path.Combine("EnumerateAndReadTestFiles", "a.txt");
            string placeholderPath = this.Enlistment.GetVirtualPathTo(placeholderRelativePath);

            // Ensure the placeholder is on disk and hydrated
            placeholderPath.ShouldBeAFile(this.fileSystem).WithContents();

            this.Enlistment.UnmountGVFS();

            File.Delete(placeholderPath);
            GVFSHelpers.DeletePlaceholder(
                Path.Combine(this.Enlistment.DotGVFSRoot, TestConstants.Databases.VFSForGit),
                placeholderRelativePath);
            GVFSHelpers.SetPlaceholderUpdatesRequired(this.Enlistment.DotGVFSRoot, true);

            this.Enlistment.MountGVFS();
        }

        [TestCaseSource(typeof(MountSubfolders), MountSubfolders.MountFolders)]
        public void MountFailsAfterBreakingDowngrade(string mountSubfolder)
        {
            MountSubfolders.EnsureSubfoldersOnDisk(this.Enlistment, this.fileSystem);
            this.Enlistment.UnmountGVFS();

            string majorVersion;
            string minorVersion;
            GVFSHelpers.GetPersistedDiskLayoutVersion(this.Enlistment.DotGVFSRoot, out majorVersion, out minorVersion);

            int majorVersionNum;
            int minorVersionNum;
            int.TryParse(majorVersion.ShouldNotBeNull(), out majorVersionNum).ShouldEqual(true);
            int.TryParse(minorVersion.ShouldNotBeNull(), out minorVersionNum).ShouldEqual(true);

            GVFSHelpers.SaveDiskLayoutVersion(this.Enlistment.DotGVFSRoot, (majorVersionNum + 1).ToString(), "0");

            this.MountShouldFail("do not allow mounting after downgrade", this.Enlistment.GetVirtualPathTo(mountSubfolder));

            GVFSHelpers.SaveDiskLayoutVersion(this.Enlistment.DotGVFSRoot, majorVersionNum.ToString(), minorVersionNum.ToString());
            this.Enlistment.MountGVFS();
        }

        [TestCaseSource(typeof(MountSubfolders), MountSubfolders.MountFolders)]
        public void MountFailsUpgradingFromInvalidUpgradePath(string mountSubfolder)
        {
            MountSubfolders.EnsureSubfoldersOnDisk(this.Enlistment, this.fileSystem);
            string headCommitId = GitProcess.Invoke(this.Enlistment.RepoRoot, "rev-parse HEAD");

            this.Enlistment.UnmountGVFS();

            string majorVersion;
            string minorVersion;
            GVFSHelpers.GetPersistedDiskLayoutVersion(this.Enlistment.DotGVFSRoot, out majorVersion, out minorVersion);

            int majorVersionNum;
            int minorVersionNum;
            int.TryParse(majorVersion.ShouldNotBeNull(), out majorVersionNum).ShouldEqual(true);
            int.TryParse(minorVersion.ShouldNotBeNull(), out minorVersionNum).ShouldEqual(true);

            // 1 will always be below the minumum support version number
            GVFSHelpers.SaveDiskLayoutVersion(this.Enlistment.DotGVFSRoot, "1", "0");
            this.MountShouldFail("Breaking change to GVFS disk layout has been made since cloning", this.Enlistment.GetVirtualPathTo(mountSubfolder));

            GVFSHelpers.SaveDiskLayoutVersion(this.Enlistment.DotGVFSRoot, majorVersionNum.ToString(), minorVersionNum.ToString());
            this.Enlistment.MountGVFS();
        }

        // Ported from ProjFS's BugRegressionTest
        [TestCase]
        public void ProjFS_CMDHangNoneActiveInstance()
        {
            this.Enlistment.UnmountGVFS();

            using (SafeFileHandle handle = NativeMethods.CreateFile(
                Path.Combine(this.Enlistment.RepoRoot, "aaa", "aaaa"),
                GenericRead,
                FileShare.Read,
                IntPtr.Zero,
                FileMode.Open,
                FileFlagBackupSemantics,
                IntPtr.Zero))
            {
                int lastError = Marshal.GetLastWin32Error();
                handle.IsInvalid.ShouldEqual(true);
                lastError.ShouldNotEqual(0); // 0 == ERROR_SUCCESS
            }

            this.Enlistment.MountGVFS();
        }

        private string MountShouldFail(int expectedExitCode, string expectedErrorMessage, string mountWorkingDirectory = null, string additionalExpectedErrorMessage = null)
        {
            string enlistmentRoot = this.Enlistment.EnlistmentRoot;

            // TODO: 865304 Use app.config instead of --internal* arguments
            ProcessStartInfo processInfo = new ProcessStartInfo(GVFSTestConfig.PathToGVFS);
            processInfo.Arguments = "mount " + TestConstants.InternalUseOnlyFlag + " " + GVFSHelpers.GetInternalParameter();
            processInfo.WindowStyle = ProcessWindowStyle.Hidden;
            processInfo.WorkingDirectory = string.IsNullOrEmpty(mountWorkingDirectory) ? enlistmentRoot : mountWorkingDirectory;
            processInfo.UseShellExecute = false;
            processInfo.RedirectStandardOutput = true;
            processInfo.RedirectStandardError = true;

            ProcessResult result = ProcessHelper.Run(processInfo);
            result.ExitCode.ShouldEqual(expectedExitCode, $"mount exit code was not {expectedExitCode}. Output: {result.Output}");

            if (expectedErrorMessage != null)
            {
                string combinedOutput = result.Output + "\n" + result.Errors;
                combinedOutput.ShouldContain(expectedErrorMessage);

                if (additionalExpectedErrorMessage != null)
                {
                    combinedOutput.ShouldContain(additionalExpectedErrorMessage);
                }
            }

            return result.Output + "\n" + result.Errors;
        }

        private void HookReplacementShouldFail(string hookPath)
        {
            string replacementPath = hookPath + ".replacement";
            File.Copy(hookPath, replacementPath, overwrite: true);
            try
            {
                bool replaced;
                try
                {
                    File.Move(replacementPath, hookPath, overwrite: true);
                    replaced = true;
                }
                catch (UnauthorizedAccessException)
                {
                    replaced = false;
                }

                replaced.ShouldBeFalse($"The mapped image must block a rename onto {hookPath}");
            }
            finally
            {
                File.Delete(replacementPath);
            }
        }

        private void MountShouldFail(string expectedErrorMessage, string mountWorkingDirectory = null)
        {
            this.MountShouldFail(GVFSGenericError, expectedErrorMessage, mountWorkingDirectory);
        }

        [TestCase]
        public async Task RuntimePoliciesChangeWithoutRemount()
        {
            string configPath = this.Enlistment.GetDotGitPath("config");
            byte[] originalConfig = File.ReadAllBytes(configPath);
            string probePath = Path.Combine(this.Enlistment.RepoRoot, "runtime-policy-" + Guid.NewGuid().ToString("N") + ".txt");
            string cachePath = Path.Combine(this.Enlistment.DotGVFSRoot, "gitStatusCache", "GitStatusCache.dat");
            this.Enlistment.UnmountGVFS();
            try
            {
                SetConfig("gvfs.status-cache-backoff-seconds", "86400");
                SetConfig("gvfs.max-active-enumerations", "0");
                this.Enlistment.MountGVFS();
                string mountId = GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim();
                string mountLog = Directory.GetFiles(this.Enlistment.GVFSLogsRoot, "*mount_process*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc).First();
                GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog).ShouldContain("Git status cache enabled.");
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "status --porcelain").ExitCode.ShouldEqual(0);
                await AssertCacheRemainsAbsent();

                await ChangePolicies("0", "1");
                await WaitFor(() => File.Exists(cachePath), "The live zero backoff did not release the pending status scan.");
                await ChangePolicies("86400", "0");
                File.WriteAllText(probePath, "Invalidate the status cache.");
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "status --porcelain").ExitCode.ShouldEqual(0);
                await AssertCacheRemainsAbsent();
                await ChangePolicies("0", "1");
                await WaitFor(() => File.Exists(cachePath), "The pending status scan did not resume after the next live change.");
                GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim().ShouldEqual(mountId);

                async Task ChangePolicies(string backoff, string maximum)
                {
                    int offset = GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog).Length;
                    SetConfig("gvfs.status-cache-backoff-seconds", backoff);
                    SetConfig("gvfs.max-active-enumerations", maximum);
                    await WaitFor(() =>
                    {
                        string log = GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog);
                        string[] changes = log.Substring(Math.Min(offset, log.Length)).Split('\n')
                            .Where(line => line.Contains("GitConfigOptionsReloaded")).ToArray();
                        return changes.Any(line => line.Contains("\"OptionsType\":\"GitStatusCacheConfig\"")) &&
                            changes.Any(line => line.Contains("\"OptionsType\":\"ActiveEnumerationConfig\""));
                    }, "The mount did not accept both live runtime policies.");
                    GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim().ShouldEqual(mountId);
                }
            }
            finally
            {
                try
                {
                    File.Delete(probePath);
                }
                finally
                {
                    this.Enlistment.UnmountGVFS();
                    File.WriteAllBytes(configPath, originalConfig);
                    this.Enlistment.MountGVFS();
                }
            }

            void SetConfig(string name, string value)
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoBackingRoot, "config --local " + name + " " + value)
                    .ExitCode.ShouldEqual(0);
            }

            async Task AssertCacheRemainsAbsent()
            {
                Stopwatch observation = Stopwatch.StartNew();
                while (observation.Elapsed < TimeSpan.FromSeconds(5))
                {
                    File.Exists(cachePath).ShouldBeFalse("The live backoff did not delay the next status scan.");
                    await Task.Delay(100);
                }
            }

            async Task WaitFor(Func<bool> ready, string error)
            {
                Stopwatch wait = Stopwatch.StartNew();
                while (wait.Elapsed < TimeSpan.FromSeconds(30))
                {
                    if (ready())
                    {
                        return;
                    }

                    await Task.Delay(100);
                }

                throw new AssertionException(error);
            }
        }

        [TestCase]
        public void MountIgnoresInheritedGitConfigParameters()
        {
            const string BackoffKey = "gvfs.status-cache-backoff-seconds";
            string configPath = this.Enlistment.GetDotGitPath("config");
            byte[] originalConfig = File.ReadAllBytes(configPath);
            string marker = Guid.NewGuid().ToString("N");
            this.Enlistment.UnmountGVFS();
            try
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoBackingRoot, $"config --local {BackoffKey} 7")
                    .ExitCode.ShouldEqual(0);

                // `git -c` gives its settings to child processes in GIT_CONFIG_PARAMETERS. The verb passes
                // its environment to the mount process, as when a Git hook runs `gvfs mount`.
                this.Enlistment.MountGVFS(new Dictionary<string, string>
                {
                    { "GIT_CONFIG_PARAMETERS", $"'{BackoffKey}=13' 'gvfs.mount-environment-marker={marker}'" },
                });

                string mountLog = Directory.GetFiles(this.Enlistment.GVFSLogsRoot, "gvfs_mount_process_*.log")
                    .OrderByDescending(File.GetCreationTimeUtc).First();
                string log = GVFSHelpers.ReadAllTextFromWriteLockedFile(mountLog);

                // The mount and its git.exe children do not get the override, so the file value applies.
                log.ShouldContain("Git status cache enabled. Backoff time: 7000ms", "RemovedInheritedGitConfigParameters");
                log.ShouldNotContain(ignoreCase: false, unexpectedSubstrings: marker);
            }
            finally
            {
                this.Enlistment.UnmountGVFS();
                File.WriteAllBytes(configPath, originalConfig);
                this.Enlistment.MountGVFS();
            }
        }

        [TestCase]
        public async Task RetryConfigurationChangesAffectTheMountedRequestorWithoutRemount()
        {
            string objectId = Guid.NewGuid().ToString("N") + "01234567";
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int requests = 0;
            Task server = ServeRequests();
            string configPath = this.Enlistment.GetDotGitPath("config");
            byte[] originalConfig = File.ReadAllBytes(configPath);
            this.Enlistment.UnmountGVFS();
            try
            {
                GitProcess.InvokeProcess(this.Enlistment.RepoBackingRoot,
                    $"config --local gvfs.cache-server http://127.0.0.1:{port}").ExitCode.ShouldEqual(0);
                foreach (string endpoint in new[] { "get", "post", "sizes", "prefetch" })
                {
                    GitProcess.InvokeProcess(this.Enlistment.RepoBackingRoot,
                        $"config --local --unset-all gvfs.{endpoint}.cache-server");
                }

                GitProcess.InvokeProcess(this.Enlistment.RepoBackingRoot,
                    "config --local gvfs.max-retries 1").ExitCode.ShouldEqual(0);
                this.Enlistment.MountGVFS();
                string mountId = GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim();
                int before = Volatile.Read(ref requests);
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "cat-file blob " + objectId,
                    timeoutMs: 30000).ExitCode.ShouldNotEqual(0);
                int originalAttempts = Volatile.Read(ref requests) - before;
                originalAttempts.ShouldBeAtLeast(2);
                (originalAttempts % 2).ShouldEqual(0);

                string mountLog = Directory.GetFiles(this.Enlistment.GVFSLogsRoot, "*mount_process*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc).First();
                int offset = ReadLog(mountLog).Length;
                GitProcess.InvokeProcess(this.Enlistment.RepoBackingRoot,
                    "config --local gvfs.max-retries 0").ExitCode.ShouldEqual(0);
                Stopwatch wait = Stopwatch.StartNew();
                bool reloaded = false;
                while (wait.Elapsed < TimeSpan.FromSeconds(30))
                {
                    string log = ReadLog(mountLog);
                    reloaded = log.Substring(Math.Min(offset, log.Length)).Split('\n').Any(
                        line => line.Contains("RetryConfig_LoadedRetryConfig") && line.Contains("\"MaxRetries\":0"));
                    if (reloaded)
                    {
                        break;
                    }

                    await Task.Delay(100);
                }

                reloaded.ShouldBeTrue("The mount did not accept the new retry policy.");
                before = Volatile.Read(ref requests);
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "cat-file blob " + objectId,
                    timeoutMs: 30000).ExitCode.ShouldNotEqual(0);
                (Volatile.Read(ref requests) - before).ShouldEqual(originalAttempts / 2);
                GitProcess.Invoke(this.Enlistment.RepoRoot, "config gvfs.mount-id").Trim().ShouldEqual(mountId);
            }
            finally
            {
                try
                {
                    this.Enlistment.UnmountGVFS();
                    File.WriteAllBytes(configPath, originalConfig);
                    this.Enlistment.MountGVFS();
                }
                finally
                {
                    cancellation.Cancel();
                    listener.Stop();
                    try
                    {
                        await server;
                    }
                    catch (Exception e) when (cancellation.IsCancellationRequested &&
                        (e is OperationCanceledException || e is SocketException || e is ObjectDisposedException))
                    {
                    }
                }
            }

            string ReadLog(string path)
            {
                using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using StreamReader reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }

            async Task ServeRequests()
            {
                while (!cancellation.IsCancellationRequested)
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync(cancellation.Token);
                    using NetworkStream stream = client.GetStream();
                    using StreamReader reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    string request = await reader.ReadLineAsync(cancellation.Token);
                    string line;
                    do
                    {
                        line = await reader.ReadLineAsync(cancellation.Token);
                    }
                    while (!string.IsNullOrEmpty(line));
                    if (request != null && request.Contains(objectId))
                    {
                        Interlocked.Increment(ref requests);
                    }

                    byte[] response = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(response.AsMemory(), cancellation.Token);
                }
            }
        }

        private void LatestGVFSLogShouldContain(string expectedMessage)
        {
            string logsRoot = this.Enlistment.GVFSLogsRoot;
            logsRoot.ShouldBeADirectory(this.fileSystem);

            // Mount errors may be in GVFS.Mount's log, not the verb's log.
            // Search all recent log files for the expected message.
            string[] logFiles = Directory.GetFiles(logsRoot, "*.log");
            logFiles.Length.ShouldBeAtLeast(1, "No GVFS log files found in " + logsRoot);

            foreach (string logFile in logFiles)
            {
                string contents = File.ReadAllText(logFile);
                if (contents.Contains(expectedMessage))
                {
                    return;
                }
            }

            // Not found in any log — fail with the contents of the most recent log for diagnostics
            string latestLog = logFiles
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .First();
            string latestContents = File.ReadAllText(latestLog);
            latestContents.ShouldContain(expectedMessage);
        }

        private class MountSubfolders
        {
            public const string MountFolders = "Folders";

            public static object[] Folders
            {
                get
                {
                    // On Linux, an unmounted repository is completely empty, so we must
                    // only try to mount from the root of the virtual path.

                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                    {
                        return new object[] { new object[] { string.Empty } };
                    }
                    else
                    {
                        return new object[]
                        {
                            new object[] { string.Empty },
                            new object[] { "GVFS" },
                        };
                    }
                }
            }

            public static void EnsureSubfoldersOnDisk(GVFSFunctionalTestEnlistment enlistment, FileSystemRunner fileSystem)
            {
                // Enumerate the directory to ensure that the folder is on disk after GVFS is unmounted
                foreach (object[] folder in Folders)
                {
                    string folderPath = enlistment.GetVirtualPathTo((string)folder[0]);
                    folderPath.ShouldBeADirectory(fileSystem).WithItems();
                }
            }
        }
    }
}
