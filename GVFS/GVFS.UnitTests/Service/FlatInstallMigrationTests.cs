using GVFS.Platform.Windows;
using GVFS.Service;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class FlatInstallMigrationTests : InstallRootTestsBase
    {
        [TestCase]
        public void FixtureBinaryReportsAUsableVersion()
        {
            // Every migration test depends on this, so fail here with a clear
            // reason instead of failing inside a migration.
            string version = GetFixedFileVersion(VersionedBinarySource);
            InstallLayout.IsValidVersionDirectoryName(version)
                .ShouldBeTrue($"'{VersionedBinarySource}' reports file version '{version}', which cannot name a version directory");
        }
        [TestCase]
        public void FlatInstallCopyLeavesTheFlatInstallIntact()
        {
            string flatVersion = this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.InstallRoot, "gvfs.config"), string.Empty);
            Directory.CreateDirectory(Path.Combine(this.InstallRoot, "ProjFS"));
            File.WriteAllText(Path.Combine(this.InstallRoot, "ProjFS", "ProjectedFSLib.dll"), string.Empty);

            // Directories and files that belong to the install root, not to a version.
            Directory.CreateDirectory(Path.Combine(this.InstallRoot, "ProgramData"));
            File.WriteAllText(Path.Combine(this.InstallRoot, "ProgramData", "gvfs.config"), string.Empty);
            Directory.CreateDirectory(Path.Combine(this.InstallRoot, "Filter"));
            File.WriteAllText(Path.Combine(this.InstallRoot, "Filter", "PrjFlt.inf"), string.Empty);
            File.WriteAllText(Path.Combine(this.InstallRoot, "unins000.exe"), string.Empty);

            FlatInstallMigration.TryCopyFlatInstall(this.InstallRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            string versionDirectory = InstallLayout.GetVersionDirectory(this.InstallRoot, flatVersion);
            InstallLayout.HasPayload(versionDirectory).ShouldBeTrue();
            File.Exists(Path.Combine(versionDirectory, "gvfs.config")).ShouldBeTrue();
            File.Exists(Path.Combine(versionDirectory, "ProjFS", "ProjectedFSLib.dll")).ShouldBeTrue();
            Directory.Exists(Path.Combine(versionDirectory, "ProgramData")).ShouldBeFalse();
            Directory.Exists(Path.Combine(versionDirectory, "Filter")).ShouldBeFalse();
            File.Exists(Path.Combine(versionDirectory, "unins000.exe")).ShouldBeFalse();

            // The previous service registration and PATH entry still point at the
            // flat files, so the copy must not change them.
            InstallLayout.HasPayload(this.InstallRoot).ShouldBeTrue("The flat install must stay intact");
            File.Exists(Path.Combine(this.InstallRoot, "ProjFS", "ProjectedFSLib.dll")).ShouldBeTrue();
            Directory.GetDirectories(InstallLayout.GetVersionsDirectory(this.InstallRoot)).Length
                .ShouldEqual(1, "No staging directory may be left behind");
        }
        [TestCase]
        public void FlatInstallCopyReplacesAnInterruptedCopy()
        {
            string flatVersion = this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.InstallRoot, "payload.dll"), string.Empty);

            // Reproduce a run that died part way through the copy.
            string staging = Path.Combine(InstallLayout.GetVersionsDirectory(this.InstallRoot), ".migrating-" + flatVersion);
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "stale.dll"), string.Empty);

            FlatInstallMigration.TryCopyFlatInstall(this.InstallRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            string versionDirectory = InstallLayout.GetVersionDirectory(this.InstallRoot, flatVersion);
            File.Exists(Path.Combine(versionDirectory, "payload.dll")).ShouldBeTrue();
            File.Exists(Path.Combine(versionDirectory, "stale.dll")).ShouldBeFalse("The interrupted copy must not be reused");
            Directory.Exists(staging).ShouldBeFalse();
        }
        [TestCase]
        public void FlatInstallCopyRefusesAVersionDirectoryItDidNotCreate()
        {
            string flatVersion = this.CreateFlatInstall();
            string versionDirectory = InstallLayout.GetVersionDirectory(this.InstallRoot, flatVersion);
            Directory.CreateDirectory(versionDirectory);
            File.WriteAllText(Path.Combine(versionDirectory, "unknown.txt"), string.Empty);

            FlatInstallMigration.TryCopyFlatInstall(this.InstallRoot, this.Log, out string errorMessage)
                .ShouldBeFalse("A version directory without a payload must not be overwritten");
            errorMessage.ShouldNotBeNull();

            File.Exists(Path.Combine(versionDirectory, "unknown.txt")).ShouldBeTrue();
            InstallLayout.HasPayload(this.InstallRoot).ShouldBeTrue();
        }
        [TestCase]
        public void FlatInstallCopyDoesNothingWhenThereIsNoFlatInstall()
        {
            this.CreateVersion("1.0.0.1", "payload.txt");

            FlatInstallMigration.TryCopyFlatInstall(this.InstallRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            Directory.GetFiles(this.InstallRoot).Length.ShouldEqual(0);
            Directory.GetDirectories(InstallLayout.GetVersionsDirectory(this.InstallRoot)).Length.ShouldEqual(1);
        }
        [TestCase]
        public void FlatInstallRemovalKeepsTheHooksExecutableAndTheInstallRootFiles()
        {
            this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.InstallRoot, "GVFS.Hooks.exe"), "hooks");
            File.WriteAllText(Path.Combine(this.InstallRoot, "payload.dll"), string.Empty);
            Directory.CreateDirectory(Path.Combine(this.InstallRoot, "ProjFS"));
            File.WriteAllText(Path.Combine(this.InstallRoot, "ProjFS", "ProjectedFSLib.dll"), string.Empty);
            Directory.CreateDirectory(Path.Combine(this.InstallRoot, "ProgramData"));
            File.WriteAllText(Path.Combine(this.InstallRoot, "ProgramData", "gvfs.config"), string.Empty);
            File.WriteAllText(Path.Combine(this.InstallRoot, "unins000.exe"), string.Empty);
            this.CopyFlatInstallAndActivateNewVersion();

            FlatInstallMigration.RemoveFlatInstall(this.InstallRoot, this.ServiceImagePath, this.Log);

            InstallLayout.HasPayload(this.InstallRoot).ShouldBeFalse();
            File.Exists(Path.Combine(this.InstallRoot, "payload.dll")).ShouldBeFalse();
            Directory.Exists(Path.Combine(this.InstallRoot, "ProjFS")).ShouldBeFalse();

            // Enlistments that a flat install mounted run the hooks through the
            // absolute path that was recorded at mount time, until they are
            // mounted again.
            File.Exists(Path.Combine(this.InstallRoot, "GVFS.Hooks.exe"))
                .ShouldBeTrue("The hooks executable must stay at the flat path");
            File.Exists(Path.Combine(this.InstallRoot, "unins000.exe")).ShouldBeTrue();
            File.Exists(Path.Combine(this.InstallRoot, "ProgramData", "gvfs.config")).ShouldBeTrue();
            InstallLayout.HasPayload(InstallLayout.GetCurrentJunctionPath(this.InstallRoot)).ShouldBeTrue();
        }
        [TestCase]
        public void FlatInstallRemovalKeepsGVFSExeWhileAFileIsInUse()
        {
            this.CreateFlatInstall();
            string lockedFile = Path.Combine(this.InstallRoot, "locked.dll");
            File.WriteAllText(lockedFile, string.Empty);
            File.WriteAllText(Path.Combine(this.InstallRoot, "free.dll"), string.Empty);
            this.CopyFlatInstallAndActivateNewVersion();

            using (File.Open(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                FlatInstallMigration.RemoveFlatInstall(this.InstallRoot, this.ServiceImagePath, this.Log);
            }

            File.Exists(Path.Combine(this.InstallRoot, "free.dll")).ShouldBeFalse();
            File.Exists(lockedFile).ShouldBeTrue();
            InstallLayout.HasPayload(this.InstallRoot)
                .ShouldBeTrue("GVFS.exe must stay while other flat files remain, so that a later install finds them");

            // The next install finds the leftover flat install and finishes the job.
            FlatInstallMigration.TryCopyFlatInstall(this.InstallRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);
            FlatInstallMigration.RemoveFlatInstall(this.InstallRoot, this.ServiceImagePath, this.Log);

            File.Exists(lockedFile).ShouldBeFalse();
            InstallLayout.HasPayload(this.InstallRoot).ShouldBeFalse();
        }
        [TestCase]
        public void FlatInstallRemovalDoesNothingWithoutACompleteCopy()
        {
            this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.InstallRoot, "payload.dll"), string.Empty);
            this.CreateVersion("9.9.9.9", "new.txt");
            InstallLayout.TryActivateVersion(this.InstallRoot, "9.9.9.9", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            FlatInstallMigration.RemoveFlatInstall(this.InstallRoot, this.ServiceImagePath, this.Log);

            InstallLayout.HasPayload(this.InstallRoot).ShouldBeTrue("The flat install is the only copy of its version");
            File.Exists(Path.Combine(this.InstallRoot, "payload.dll")).ShouldBeTrue();
        }
        [TestCase]
        public void FlatInstallRemovalDoesNothingWhenCurrentDoesNotResolve()
        {
            this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.InstallRoot, "payload.dll"), string.Empty);
            FlatInstallMigration.TryCopyFlatInstall(this.InstallRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            FlatInstallMigration.RemoveFlatInstall(this.InstallRoot, this.ServiceImagePath, this.Log);

            InstallLayout.HasPayload(this.InstallRoot).ShouldBeTrue("The flat install is the active install until Current resolves");
            File.Exists(Path.Combine(this.InstallRoot, "payload.dll")).ShouldBeTrue();
        }
        [TestCase]
        public void FlatInstallCopyAndRemovalNeverFollowALink()
        {
            string outside = this.CreateOutsideDirectory();
            string flatVersion = this.CreateFlatInstall();
            string link = Path.Combine(this.InstallRoot, "Linked");
            DirectoryJunction.TryCreateOrUpdate(link, outside, out string errorMessage).ShouldBeTrue(errorMessage);

            this.CopyFlatInstallAndActivateNewVersion();
            FlatInstallMigration.RemoveFlatInstall(this.InstallRoot, this.ServiceImagePath, this.Log);

            Directory.Exists(Path.Combine(InstallLayout.GetVersionDirectory(this.InstallRoot, flatVersion), "Linked"))
                .ShouldBeFalse("The copy must not include the link's target");
            File.Exists(Path.Combine(outside, "outside.txt")).ShouldBeTrue("The removal must not delete the link's target");
            Directory.Delete(link);
        }
        [TestCase]
        public void FlatInstallCopyReplacesAnEmptyVersionDirectory()
        {
            string flatVersion = this.CreateFlatInstall();
            Directory.CreateDirectory(InstallLayout.GetVersionDirectory(this.InstallRoot, flatVersion));

            FlatInstallMigration.TryCopyFlatInstall(this.InstallRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            InstallLayout.HasPayload(InstallLayout.GetVersionDirectory(this.InstallRoot, flatVersion)).ShouldBeTrue();
        }
        [TestCase]
        public void FlatInstallRemovalKeepsAFileThatHasNoCopy()
        {
            this.CreateFlatInstall();
            this.CopyFlatInstallAndActivateNewVersion();

            // A file that appeared after the copy, or that the copy lacks.
            string notes = Path.Combine(this.InstallRoot, "notes.txt");
            File.WriteAllText(notes, "operator notes");

            FlatInstallMigration.RemoveFlatInstall(this.InstallRoot, this.ServiceImagePath, this.Log);

            File.Exists(notes).ShouldBeTrue("A file without a copy must not be deleted");
            InstallLayout.HasPayload(this.InstallRoot).ShouldBeTrue("GVFS.exe must stay while another flat file stays");
        }
        [TestCase]
        public void FlatInstallRemovalRefusesWhileTheServiceRunsTheFlatBinary()
        {
            this.CreateFlatInstall();
            File.WriteAllText(Path.Combine(this.InstallRoot, "payload.dll"), string.Empty);
            this.CopyFlatInstallAndActivateNewVersion();

            FlatInstallMigration.RemoveFlatInstall(this.InstallRoot, Path.Combine(this.InstallRoot, "GVFS.Service.exe"), this.Log);
            FlatInstallMigration.RemoveFlatInstall(this.InstallRoot, null, this.Log);

            InstallLayout.HasPayload(this.InstallRoot).ShouldBeTrue();
            File.Exists(Path.Combine(this.InstallRoot, "payload.dll")).ShouldBeTrue();
        }
    }
}
