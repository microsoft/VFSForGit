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
    public class InstallLayoutTests : InstallRootTestsBase
    {
        [TestCase]
        public void GetInstallRootResolvesVersionDirectory()
        {
            InstallLayout.GetInstallRoot(Path.Combine(@"C:\app", "Versions", "1.2.3.4"))
                .ShouldEqual(@"C:\app");
        }
        [TestCase]
        public void GetInstallRootResolvesCurrentJunction()
        {
            InstallLayout.GetInstallRoot(Path.Combine(@"C:\app", "Current"))
                .ShouldEqual(@"C:\app");
            InstallLayout.GetInstallRoot(Path.Combine(@"C:\app", "Current") + @"\")
                .ShouldEqual(@"C:\app");
        }
        [TestCase]
        public void GetInstallRootOfFlatInstallIsTheDirectoryItself()
        {
            InstallLayout.GetInstallRoot(@"C:\app").ShouldEqual(@"C:\app");
        }
        [TestCase]
        public void ValidVersionNamesAreAccepted()
        {
            foreach (string version in new[] { "1.0.0.1", "0.2.26062.18961", "2.0", "1.0.0" })
            {
                InstallLayout.IsValidVersionDirectoryName(version).ShouldBeTrue(version);
                InstallLayout.GetVersionDirectory(@"C:\app", version)
                    .ShouldEqual(Path.Combine(@"C:\app", "Versions", version));
            }
        }
        [TestCase]
        public void NamesThatEscapeTheVersionsDirectoryAreRejected()
        {
            // The caller retargets the junction that the LocalSystem service
            // resolves its own binaries through, so a name that resolves anywhere
            // other than an immediate child of Versions\ must not produce a path.
            string[] rejected =
            {
                null,
                string.Empty,
                "   ",
                ".",
                "..",
                @"..\..\Windows",
                "../../Windows",
                @"C:\Windows",
                @"\\server\share",
                @"\\?\C:\Windows",
                @"Versions\1.0.0.1",
                "1.0.0.1.",
                "1.0.0.1 ",
                " 1.0.0.1",
                "\t1.0.0.1",
                "not-a-version",
                "1.0.0.1<",
                "+1.0",
                "1.+0",
                "1 .0",
                "1. 0",
                "01.02.03.04",
                "1",
                "1.2.3.4.5",
                "1..2",
                "4294967296.0",
                "1.-1",
            };

            foreach (string version in rejected)
            {
                InstallLayout.IsValidVersionDirectoryName(version).ShouldBeFalse($"'{version}' must be rejected");
                InstallLayout.GetVersionDirectory(@"C:\app", version).ShouldBeNull($"'{version}' must not produce a path");
            }
        }
        [TestCase]
        public void HasPayloadIsFalseForMissingDirectory()
        {
            InstallLayout.HasPayload(null).ShouldBeFalse();
            InstallLayout.HasPayload(string.Empty).ShouldBeFalse();
            InstallLayout.HasPayload(Path.Combine(Path.GetTempPath(), "GVFS.InstallLayoutTests.DoesNotExist")).ShouldBeFalse();
        }
        [TestCase]
        public void ActivePayloadIsCurrentForABinaryInAnotherVersion()
        {
            string root = this.InstallRoot;
            this.CreatePayload(InstallLayout.GetVersionDirectory(root, "1.0.0.1"));
            this.CreatePayload(InstallLayout.GetVersionDirectory(root, "1.0.0.2"));
            DirectoryJunction.TryCreateOrUpdate(InstallLayout.GetCurrentJunctionPath(root), InstallLayout.GetVersionDirectory(root, "1.0.0.1"), out string error)
                .ShouldBeTrue(error);

            InstallLayout.TryGetActivePayloadDirectory(InstallLayout.GetVersionDirectory(root, "1.0.0.2"), out string payloadDirectory, out error)
                .ShouldBeTrue(error);
            payloadDirectory.ShouldEqual(InstallLayout.GetCurrentJunctionPath(root));
        }
        [TestCase]
        public void ActivePayloadIsNeverAVersionDirectoryWithoutCurrent()
        {
            string root = this.InstallRoot;
            string versionDirectory = InstallLayout.GetVersionDirectory(root, "1.0.0.1");
            this.CreatePayload(versionDirectory);

            // A binary under Versions\ is not proof that its version is the
            // active one, and a missing Current is not proof of a flat install.
            InstallLayout.TryGetActivePayloadDirectory(versionDirectory, out string payloadDirectory, out string error)
                .ShouldBeFalse();
            payloadDirectory.ShouldBeNull();
            error.ShouldNotBeNull();
        }
        [TestCase]
        public void ActivePayloadIsTheFlatInstallWhenThereIsNoCurrent()
        {
            string root = this.InstallRoot;
            this.CreatePayload(root);
            this.CreatePayload(InstallLayout.GetVersionDirectory(root, "1.0.0.1"));

            foreach (string binaryDirectory in new[] { root, InstallLayout.GetVersionDirectory(root, "1.0.0.1") })
            {
                InstallLayout.TryGetActivePayloadDirectory(binaryDirectory, out string payloadDirectory, out string error)
                    .ShouldBeTrue(error);
                payloadDirectory.ShouldEqual(root);
            }
        }
        [TestCase]
        public void ActivePayloadRejectsABrokenCurrent()
        {
            string root = this.InstallRoot;
            // The flat payload must not hide a junction that resolves to nothing.
            this.CreatePayload(root);
            string target = InstallLayout.GetVersionDirectory(root, "1.0.0.1");
            Directory.CreateDirectory(target);
            DirectoryJunction.TryCreateOrUpdate(InstallLayout.GetCurrentJunctionPath(root), target, out string error)
                .ShouldBeTrue(error);

            InstallLayout.TryGetActivePayloadDirectory(root, out string payloadDirectory, out error)
                .ShouldBeFalse();
            payloadDirectory.ShouldBeNull();
            error.ShouldNotBeNull();
        }
        [TestCase]
        public void ActivationPointsCurrentAtTheVersion()
        {
            this.CreateVersion("1.0.0.1", "payload.txt");

            InstallLayout.TryActivateVersion(this.InstallRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            string junction = InstallLayout.GetCurrentJunctionPath(this.InstallRoot);
            InstallLayout.HasPayload(junction).ShouldBeTrue();
            File.Exists(Path.Combine(junction, "payload.txt")).ShouldBeTrue();
        }
        [TestCase]
        public void ActivationRetargetsCurrentToTheNewVersion()
        {
            this.CreateVersion("1.0.0.1", "old.txt");
            this.CreateVersion("1.0.0.2", "new.txt");

            InstallLayout.TryActivateVersion(this.InstallRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);
            InstallLayout.TryActivateVersion(this.InstallRoot, "1.0.0.2", this.Log, out errorMessage)
                .ShouldBeTrue(errorMessage);

            string junction = InstallLayout.GetCurrentJunctionPath(this.InstallRoot);
            File.Exists(Path.Combine(junction, "new.txt")).ShouldBeTrue();
            File.Exists(Path.Combine(junction, "old.txt")).ShouldBeFalse();
        }
        [TestCase]
        public void ActivationRefusesVersionWithoutPayload()
        {
            Directory.CreateDirectory(InstallLayout.GetVersionDirectory(this.InstallRoot, "1.0.0.1"));

            InstallLayout.TryActivateVersion(this.InstallRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeFalse();
            errorMessage.ShouldNotBeNull();

            // A junction that resolves to nothing is worse than no junction:
            // the directory still reports as existing.
            Directory.Exists(InstallLayout.GetCurrentJunctionPath(this.InstallRoot)).ShouldBeFalse();
        }
        [TestCase]
        public void ActivationRefusesVersionThatCannotNameADirectory()
        {
            this.CreateVersion("1.0.0.1", "payload.txt");
            InstallLayout.TryActivateVersion(this.InstallRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            foreach (string version in new[] { @"..\..\Windows", @"C:\Windows", "1.0.0.1 ", string.Empty })
            {
                InstallLayout.TryActivateVersion(this.InstallRoot, version, this.Log, out errorMessage)
                    .ShouldBeFalse($"'{version}' must not name a version directory");
                errorMessage.ShouldNotBeNull();
            }

            // The junction that was already there still points at the version it
            // was pointing at before the rejected calls.
            File.Exists(Path.Combine(InstallLayout.GetCurrentJunctionPath(this.InstallRoot), "payload.txt")).ShouldBeTrue();
        }
        [TestCase]
        public void ActivationKeepsThePreviousTargetWhenTheNewVersionHasNoPayload()
        {
            this.CreateVersion("1.0.0.1", "old.txt");
            this.CreateVersion("1.0.0.2", "new.txt");

            InstallLayout.TryActivateVersion(this.InstallRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            File.Delete(Path.Combine(InstallLayout.GetVersionDirectory(this.InstallRoot, "1.0.0.2"), InstallLayout.PayloadProbeFileName));

            InstallLayout.TryActivateVersion(this.InstallRoot, "1.0.0.2", this.Log, out errorMessage)
                .ShouldBeFalse("Activation must fail when the version it points at has no payload");

            string junction = InstallLayout.GetCurrentJunctionPath(this.InstallRoot);
            InstallLayout.HasPayload(junction).ShouldBeTrue("The previous target must stay");
            File.Exists(Path.Combine(junction, "old.txt")).ShouldBeTrue();
        }
        [TestCase]
        public void ActivationRefusesARealCurrentDirectoryAndLeavesItAlone()
        {
            this.CreateVersion("1.0.0.1", "payload.txt");
            string current = InstallLayout.GetCurrentJunctionPath(this.InstallRoot);
            Directory.CreateDirectory(current);
            File.WriteAllText(Path.Combine(current, "keep.txt"), string.Empty);

            InstallLayout.TryActivateVersion(this.InstallRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeFalse("A real directory must not be turned into a junction");
            errorMessage.ShouldNotBeNull();

            DirectoryJunction.IsJunction(current).ShouldBeFalse();
            File.Exists(Path.Combine(current, "keep.txt")).ShouldBeTrue();
        }
        [TestCase]
        public void HasPayloadIsFalseForDanglingJunction()
        {
            string target = InstallLayout.GetVersionDirectory(this.InstallRoot, "1.0.0.1");
            Directory.CreateDirectory(target);
            File.Copy(VersionedBinarySource, Path.Combine(target, InstallLayout.PayloadProbeFileName));

            string junction = InstallLayout.GetCurrentJunctionPath(this.InstallRoot);
            InstallLayout.TryActivateVersion(this.InstallRoot, "1.0.0.1", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            Directory.Delete(target, recursive: true);

            Directory.Exists(junction).ShouldBeTrue("A junction with a missing target still reports as an existing directory");
            InstallLayout.HasPayload(junction).ShouldBeFalse();
        }
        [TestCase]
        public void ApplyLayoutCopiesTheFlatInstallAndActivatesTheNewVersion()
        {
            string flatVersion = this.CreateFlatInstall();
            this.CreateVersion("2.0.0.0", "new.txt");

            InstallLayout.TryApplyLayout(this.InstallRoot, "2.0.0.0", this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            string junction = InstallLayout.GetCurrentJunctionPath(this.InstallRoot);
            File.Exists(Path.Combine(junction, "new.txt")).ShouldBeTrue();
            InstallLayout.HasPayload(InstallLayout.GetVersionDirectory(this.InstallRoot, flatVersion)).ShouldBeTrue();
            InstallLayout.HasPayload(this.InstallRoot).ShouldBeTrue("The flat install stays until the installer removes it");
        }
        [TestCase]
        public void ApplyLayoutRefusesALinkedVersionsDirectory()
        {
            string outside = this.CreateOutsideDirectory();
            this.CreateFlatInstall();
            DirectoryJunction.TryCreateOrUpdate(InstallLayout.GetVersionsDirectory(this.InstallRoot), outside, out string errorMessage)
                .ShouldBeTrue(errorMessage);

            InstallLayout.TryApplyLayout(this.InstallRoot, "2.0.0.0", this.Log, out errorMessage)
                .ShouldBeFalse("An elevated copy must not write through a link");
            errorMessage.ShouldNotBeNull();
            Directory.GetFileSystemEntries(outside).Length.ShouldEqual(1, "Nothing may be written at the link's target");
        }
    }
}
