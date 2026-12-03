using GVFS.Common;
using GVFS.Service;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class VersionedInstallLayoutTests
    {
        private string installRoot;
        private List<string> log;

        /// <summary>
        /// Migration names the version directory after the file version of the
        /// flat <c>GVFS.exe</c>, so the fixture needs a real binary whose file
        /// version is a plain four-part number. The test host itself is the only
        /// binary the test can rely on: a system library such as kernel32.dll
        /// reports a version with a build tag appended, which is not a legal
        /// directory name for a version.
        /// </summary>
        private static string VersionedBinarySource => Environment.ProcessPath;

        [SetUp]
        public void SetUp()
        {
            this.installRoot = Path.Combine(Path.GetTempPath(), "GVFS.VersionedInstallLayoutTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.installRoot);
            this.log = new List<string>();
        }

        [TearDown]
        public void TearDown()
        {
            DeleteInstallRoot(this.installRoot);
        }

        [TestCase]
        public void FixtureBinaryReportsAUsableVersion()
        {
            // Every migration test depends on this, so fail here with a clear
            // reason instead of failing inside a migration.
            string version = FileVersionInfo.GetVersionInfo(VersionedBinarySource).FileVersion;
            InstallLayout.IsValidVersionDirectoryName(version)
                .ShouldBeTrue($"'{VersionedBinarySource}' reports file version '{version}', which cannot name a version directory");
        }

        [TestCase]
        public void ActivationPointsCurrentAtTheVersion()
        {
            this.CreateVersion("1.0.0.1", "payload.txt");

            VersionedInstallLayout.TryActivateVersion(this.installRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            string junction = InstallLayout.GetCurrentJunctionPath(this.installRoot);
            InstallLayout.HasPayload(junction).ShouldBeTrue();
            File.Exists(Path.Combine(junction, "payload.txt")).ShouldBeTrue();
        }

        [TestCase]
        public void ActivationRetargetsCurrentToTheNewVersion()
        {
            this.CreateVersion("1.0.0.1", "old.txt");
            this.CreateVersion("1.0.0.2", "new.txt");

            VersionedInstallLayout.TryActivateVersion(this.installRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);
            VersionedInstallLayout.TryActivateVersion(this.installRoot, "1.0.0.2", this.Log, out errorMessage)
                .ShouldBeTrue(errorMessage);

            string junction = InstallLayout.GetCurrentJunctionPath(this.installRoot);
            File.Exists(Path.Combine(junction, "new.txt")).ShouldBeTrue();
            File.Exists(Path.Combine(junction, "old.txt")).ShouldBeFalse();
        }

        [TestCase]
        public void ActivationRefusesVersionWithoutPayload()
        {
            Directory.CreateDirectory(InstallLayout.GetVersionDirectory(this.installRoot, "1.0.0.1"));

            VersionedInstallLayout.TryActivateVersion(this.installRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeFalse();
            errorMessage.ShouldNotBeNull();

            // A junction that resolves to nothing is worse than no junction:
            // the directory still reports as existing.
            Directory.Exists(InstallLayout.GetCurrentJunctionPath(this.installRoot)).ShouldBeFalse();
        }

        [TestCase]
        public void ActivationRefusesVersionThatCannotNameADirectory()
        {
            this.CreateVersion("1.0.0.1", "payload.txt");
            VersionedInstallLayout.TryActivateVersion(this.installRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            foreach (string version in new[] { @"..\..\Windows", @"C:\Windows", "1.0.0.1 ", string.Empty })
            {
                VersionedInstallLayout.TryActivateVersion(this.installRoot, version, this.Log, out errorMessage)
                    .ShouldBeFalse($"'{version}' must not name a version directory");
                errorMessage.ShouldNotBeNull();
            }

            // The junction that was already there still points at the version it
            // was pointing at before the rejected calls.
            File.Exists(Path.Combine(InstallLayout.GetCurrentJunctionPath(this.installRoot), "payload.txt")).ShouldBeTrue();
        }

        [TestCase]
        public void ActivationKeepsThePreviousTargetWhenTheNewVersionHasNoPayload()
        {
            this.CreateVersion("1.0.0.1", "old.txt");
            this.CreateVersion("1.0.0.2", "new.txt");

            VersionedInstallLayout.TryActivateVersion(this.installRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            File.Delete(Path.Combine(InstallLayout.GetVersionDirectory(this.installRoot, "1.0.0.2"), InstallLayout.PayloadProbeFileName));

            VersionedInstallLayout.TryActivateVersion(this.installRoot, "1.0.0.2", this.Log, out errorMessage)
                .ShouldBeFalse("Activation must fail when the version it points at has no payload");

            string junction = InstallLayout.GetCurrentJunctionPath(this.installRoot);
            InstallLayout.HasPayload(junction).ShouldBeTrue("The previous target must stay");
            File.Exists(Path.Combine(junction, "old.txt")).ShouldBeTrue();
        }

        [TestCase]
        public void HasPayloadIsFalseForDanglingJunction()
        {
            string target = InstallLayout.GetVersionDirectory(this.installRoot, "1.0.0.1");
            Directory.CreateDirectory(target);
            File.Copy(VersionedBinarySource, Path.Combine(target, InstallLayout.PayloadProbeFileName));

            string junction = InstallLayout.GetCurrentJunctionPath(this.installRoot);
            VersionedInstallLayout.TryActivateVersion(this.installRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            Directory.Delete(target, recursive: true);

            Directory.Exists(junction).ShouldBeTrue("A junction with a missing target still reports as an existing directory");
            InstallLayout.HasPayload(junction).ShouldBeFalse();
        }

        [TestCase]
        public void FlatInstallCopyLeavesTheFlatInstallIntact()
        {
            string flatVersion = this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.installRoot, "gvfs.config"), string.Empty);
            Directory.CreateDirectory(Path.Combine(this.installRoot, "ProjFS"));
            File.WriteAllText(Path.Combine(this.installRoot, "ProjFS", "ProjectedFSLib.dll"), string.Empty);

            // Directories and files that belong to the install root, not to a version.
            Directory.CreateDirectory(Path.Combine(this.installRoot, "ProgramData"));
            File.WriteAllText(Path.Combine(this.installRoot, "ProgramData", "gvfs.config"), string.Empty);
            Directory.CreateDirectory(Path.Combine(this.installRoot, "Filter"));
            File.WriteAllText(Path.Combine(this.installRoot, "Filter", "PrjFlt.inf"), string.Empty);
            File.WriteAllText(Path.Combine(this.installRoot, "unins000.exe"), string.Empty);

            VersionedInstallLayout.TryCopyFlatInstall(this.installRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            string versionDirectory = InstallLayout.GetVersionDirectory(this.installRoot, flatVersion);
            InstallLayout.HasPayload(versionDirectory).ShouldBeTrue();
            File.Exists(Path.Combine(versionDirectory, "gvfs.config")).ShouldBeTrue();
            File.Exists(Path.Combine(versionDirectory, "ProjFS", "ProjectedFSLib.dll")).ShouldBeTrue();
            Directory.Exists(Path.Combine(versionDirectory, "ProgramData")).ShouldBeFalse();
            Directory.Exists(Path.Combine(versionDirectory, "Filter")).ShouldBeFalse();
            File.Exists(Path.Combine(versionDirectory, "unins000.exe")).ShouldBeFalse();

            // The previous service registration and PATH entry still point at the
            // flat files, so the copy must not change them.
            InstallLayout.HasPayload(this.installRoot).ShouldBeTrue("The flat install must stay intact");
            File.Exists(Path.Combine(this.installRoot, "ProjFS", "ProjectedFSLib.dll")).ShouldBeTrue();
            Directory.GetDirectories(InstallLayout.GetVersionsDirectory(this.installRoot)).Length
                .ShouldEqual(1, "No staging directory may be left behind");
        }

        [TestCase]
        public void FlatInstallCopyReplacesAnInterruptedCopy()
        {
            string flatVersion = this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.installRoot, "payload.dll"), string.Empty);

            // Reproduce a run that died part way through the copy.
            string staging = Path.Combine(InstallLayout.GetVersionsDirectory(this.installRoot), ".migrating-" + flatVersion);
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "stale.dll"), string.Empty);

            VersionedInstallLayout.TryCopyFlatInstall(this.installRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            string versionDirectory = InstallLayout.GetVersionDirectory(this.installRoot, flatVersion);
            File.Exists(Path.Combine(versionDirectory, "payload.dll")).ShouldBeTrue();
            File.Exists(Path.Combine(versionDirectory, "stale.dll")).ShouldBeFalse("The interrupted copy must not be reused");
            Directory.Exists(staging).ShouldBeFalse();
        }

        [TestCase]
        public void FlatInstallCopyRefusesAVersionDirectoryItDidNotCreate()
        {
            string flatVersion = this.CreateFlatInstall();
            string versionDirectory = InstallLayout.GetVersionDirectory(this.installRoot, flatVersion);
            Directory.CreateDirectory(versionDirectory);
            File.WriteAllText(Path.Combine(versionDirectory, "unknown.txt"), string.Empty);

            VersionedInstallLayout.TryCopyFlatInstall(this.installRoot, this.Log, out string errorMessage)
                .ShouldBeFalse("A version directory without a payload must not be overwritten");
            errorMessage.ShouldNotBeNull();

            File.Exists(Path.Combine(versionDirectory, "unknown.txt")).ShouldBeTrue();
            InstallLayout.HasPayload(this.installRoot).ShouldBeTrue();
        }

        [TestCase]
        public void FlatInstallCopyDoesNothingWhenThereIsNoFlatInstall()
        {
            this.CreateVersion("1.0.0.1", "payload.txt");

            VersionedInstallLayout.TryCopyFlatInstall(this.installRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            Directory.GetFiles(this.installRoot).Length.ShouldEqual(0);
            Directory.GetDirectories(InstallLayout.GetVersionsDirectory(this.installRoot)).Length.ShouldEqual(1);
        }

        [TestCase]
        public void FlatInstallRemovalKeepsTheHooksExecutableAndTheInstallRootFiles()
        {
            this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.installRoot, "GVFS.Hooks.exe"), "hooks");
            File.WriteAllText(Path.Combine(this.installRoot, "payload.dll"), string.Empty);
            Directory.CreateDirectory(Path.Combine(this.installRoot, "ProjFS"));
            File.WriteAllText(Path.Combine(this.installRoot, "ProjFS", "ProjectedFSLib.dll"), string.Empty);
            Directory.CreateDirectory(Path.Combine(this.installRoot, "ProgramData"));
            File.WriteAllText(Path.Combine(this.installRoot, "ProgramData", "gvfs.config"), string.Empty);
            File.WriteAllText(Path.Combine(this.installRoot, "unins000.exe"), string.Empty);
            this.CopyFlatInstallAndActivateNewVersion();

            VersionedInstallLayout.RemoveFlatInstall(this.installRoot, this.Log);

            InstallLayout.HasPayload(this.installRoot).ShouldBeFalse();
            File.Exists(Path.Combine(this.installRoot, "payload.dll")).ShouldBeFalse();
            Directory.Exists(Path.Combine(this.installRoot, "ProjFS")).ShouldBeFalse();

            // Enlistments that a flat install mounted run the hooks through the
            // absolute path that was recorded at mount time, until they are
            // mounted again.
            File.Exists(Path.Combine(this.installRoot, "GVFS.Hooks.exe"))
                .ShouldBeTrue("The hooks executable must stay at the flat path");
            File.Exists(Path.Combine(this.installRoot, "unins000.exe")).ShouldBeTrue();
            File.Exists(Path.Combine(this.installRoot, "ProgramData", "gvfs.config")).ShouldBeTrue();
            InstallLayout.HasPayload(InstallLayout.GetCurrentJunctionPath(this.installRoot)).ShouldBeTrue();
        }

        [TestCase]
        public void FlatInstallRemovalKeepsGVFSExeWhileAFileIsInUse()
        {
            this.CreateFlatInstall();
            string lockedFile = Path.Combine(this.installRoot, "locked.dll");
            File.WriteAllText(lockedFile, string.Empty);
            File.WriteAllText(Path.Combine(this.installRoot, "free.dll"), string.Empty);
            this.CopyFlatInstallAndActivateNewVersion();

            using (File.Open(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                VersionedInstallLayout.RemoveFlatInstall(this.installRoot, this.Log);
            }

            File.Exists(Path.Combine(this.installRoot, "free.dll")).ShouldBeFalse();
            File.Exists(lockedFile).ShouldBeTrue();
            InstallLayout.HasPayload(this.installRoot)
                .ShouldBeTrue("GVFS.exe must stay while other flat files remain, so that a later install finds them");

            // The next install finds the leftover flat install and finishes the job.
            VersionedInstallLayout.TryCopyFlatInstall(this.installRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);
            VersionedInstallLayout.RemoveFlatInstall(this.installRoot, this.Log);

            File.Exists(lockedFile).ShouldBeFalse();
            InstallLayout.HasPayload(this.installRoot).ShouldBeFalse();
        }

        [TestCase]
        public void FlatInstallRemovalDoesNothingWithoutACompleteCopy()
        {
            this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.installRoot, "payload.dll"), string.Empty);
            this.CreateVersion("9.9.9.9", "new.txt");
            VersionedInstallLayout.TryActivateVersion(this.installRoot, "9.9.9.9", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            VersionedInstallLayout.RemoveFlatInstall(this.installRoot, this.Log);

            InstallLayout.HasPayload(this.installRoot).ShouldBeTrue("The flat install is the only copy of its version");
            File.Exists(Path.Combine(this.installRoot, "payload.dll")).ShouldBeTrue();
        }

        [TestCase]
        public void FlatInstallRemovalDoesNothingWhenCurrentDoesNotResolve()
        {
            this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.installRoot, "payload.dll"), string.Empty);
            VersionedInstallLayout.TryCopyFlatInstall(this.installRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            VersionedInstallLayout.RemoveFlatInstall(this.installRoot, this.Log);

            InstallLayout.HasPayload(this.installRoot).ShouldBeTrue("The flat install is the active install until Current resolves");
            File.Exists(Path.Combine(this.installRoot, "payload.dll")).ShouldBeTrue();
        }

        [TestCase]
        public void ApplyLayoutCopiesTheFlatInstallAndActivatesTheNewVersion()
        {
            // TryApplyLayout also locks the layout down to administrators, which
            // is what the installer runs it elevated for. A non-elevated run
            // cannot write under the directory it just protected.
            if (!IsElevated())
            {
                Assert.Ignore("TryApplyLayout sets an administrators-only DACL, so it has to run elevated.");
            }

            string flatVersion = this.CreateFlatInstall();
            this.CreateVersion("2.0.0.0", "new.txt");

            VersionedInstallLayout.TryApplyLayout(this.installRoot, "2.0.0.0", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            string junction = InstallLayout.GetCurrentJunctionPath(this.installRoot);
            File.Exists(Path.Combine(junction, "new.txt")).ShouldBeTrue();
            InstallLayout.HasPayload(InstallLayout.GetVersionDirectory(this.installRoot, flatVersion)).ShouldBeTrue();
            InstallLayout.HasPayload(this.installRoot).ShouldBeTrue("The flat install stays until the installer removes it");
        }

        private static bool IsElevated()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        /// <summary>
        /// Deletes the junction before the tree, because a recursive delete that
        /// starts at the install root can otherwise walk through <c>Current</c>.
        /// </summary>
        private static void DeleteInstallRoot(string path)
        {
            string junction = InstallLayout.GetCurrentJunctionPath(path);
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }

            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }

        /// <summary>
        /// Lays down a flat install and returns the version that migration will
        /// name its version directory after.
        /// </summary>
        private string CreateFlatInstall()
        {
            string flatProbe = Path.Combine(this.installRoot, InstallLayout.PayloadProbeFileName);
            File.Copy(VersionedBinarySource, flatProbe);
            return FileVersionInfo.GetVersionInfo(flatProbe).FileVersion;
        }

        /// <summary>
        /// Brings the layout to the state in which the installer removes a flat
        /// install: the flat install is copied, and <c>Current</c> resolves to a
        /// newer version.
        /// </summary>
        private void CopyFlatInstallAndActivateNewVersion()
        {
            VersionedInstallLayout.TryCopyFlatInstall(this.installRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);
            this.CreateVersion("9.9.9.9", "new.txt");
            VersionedInstallLayout.TryActivateVersion(this.installRoot, "9.9.9.9", this.Log, out errorMessage)
                .ShouldBeTrue(errorMessage);
        }

        private void CreateVersion(string version, string extraFileName)
        {
            string directory = InstallLayout.GetVersionDirectory(this.installRoot, version);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, InstallLayout.PayloadProbeFileName), string.Empty);
            File.WriteAllText(Path.Combine(directory, extraFileName), string.Empty);
        }

        private void Log(string message)
        {
            this.log.Add(message);
        }
    }
}
