using GVFS.Common;
using GVFS.Platform.Windows;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.IO;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class InstallLayoutTests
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
            string root = CreateInstallRoot();
            try
            {
                CreatePayload(InstallLayout.GetVersionDirectory(root, "1.0.0.1"));
                CreatePayload(InstallLayout.GetVersionDirectory(root, "1.0.0.2"));
                DirectoryJunction.TryCreateOrUpdate(InstallLayout.GetCurrentJunctionPath(root), InstallLayout.GetVersionDirectory(root, "1.0.0.1"), out string error)
                    .ShouldBeTrue(error);

                InstallLayout.TryGetActivePayloadDirectory(InstallLayout.GetVersionDirectory(root, "1.0.0.2"), out string payloadDirectory, out error)
                    .ShouldBeTrue(error);
                payloadDirectory.ShouldEqual(InstallLayout.GetCurrentJunctionPath(root));
            }
            finally
            {
                DeleteInstallRoot(root);
            }
        }

        [TestCase]
        public void ActivePayloadIsNeverAVersionDirectoryWithoutCurrent()
        {
            string root = CreateInstallRoot();
            try
            {
                string versionDirectory = InstallLayout.GetVersionDirectory(root, "1.0.0.1");
                CreatePayload(versionDirectory);

                // A binary under Versions\ is not proof that its version is the
                // active one, and a missing Current is not proof of a flat install.
                InstallLayout.TryGetActivePayloadDirectory(versionDirectory, out string payloadDirectory, out string error)
                    .ShouldBeFalse();
                payloadDirectory.ShouldBeNull();
                error.ShouldNotBeNull();
            }
            finally
            {
                DeleteInstallRoot(root);
            }
        }

        [TestCase]
        public void ActivePayloadIsTheFlatInstallWhenThereIsNoCurrent()
        {
            string root = CreateInstallRoot();
            try
            {
                CreatePayload(root);
                CreatePayload(InstallLayout.GetVersionDirectory(root, "1.0.0.1"));

                foreach (string binaryDirectory in new[] { root, InstallLayout.GetVersionDirectory(root, "1.0.0.1") })
                {
                    InstallLayout.TryGetActivePayloadDirectory(binaryDirectory, out string payloadDirectory, out string error)
                        .ShouldBeTrue(error);
                    payloadDirectory.ShouldEqual(root);
                }
            }
            finally
            {
                DeleteInstallRoot(root);
            }
        }

        [TestCase]
        public void ActivePayloadRejectsABrokenCurrent()
        {
            string root = CreateInstallRoot();
            try
            {
                // The flat payload must not hide a junction that resolves to nothing.
                CreatePayload(root);
                string target = InstallLayout.GetVersionDirectory(root, "1.0.0.1");
                Directory.CreateDirectory(target);
                DirectoryJunction.TryCreateOrUpdate(InstallLayout.GetCurrentJunctionPath(root), target, out string error)
                    .ShouldBeTrue(error);

                InstallLayout.TryGetActivePayloadDirectory(root, out string payloadDirectory, out error)
                    .ShouldBeFalse();
                payloadDirectory.ShouldBeNull();
                error.ShouldNotBeNull();
            }
            finally
            {
                DeleteInstallRoot(root);
            }
        }

        private static string CreateInstallRoot()
        {
            string root = Path.Combine(Path.GetTempPath(), "GVFS.InstallLayoutTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return root;
        }

        private static void CreatePayload(string directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, InstallLayout.PayloadProbeFileName), string.Empty);
        }

        private static void DeleteInstallRoot(string root)
        {
            string junction = InstallLayout.GetCurrentJunctionPath(root);
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }

            Directory.Delete(root, recursive: true);
        }
    }
}
