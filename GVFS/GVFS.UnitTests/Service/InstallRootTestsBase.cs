using GVFS.Platform.Windows;
using GVFS.Service;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace GVFS.UnitTests.Service
{
    /// <summary>
    /// Creates an install root in a temporary directory for each test, and
    /// deletes it afterwards without following the junctions in it.
    /// </summary>
    public abstract class InstallRootTestsBase
    {
        private readonly List<string> log = new List<string>();

        /// <summary>
        /// Migration names the version directory after the file version of the
        /// flat <c>GVFS.exe</c>, so the fixture needs a real binary whose file
        /// version is a plain four-part number. The test host itself is the only
        /// binary the test can rely on: a system library such as kernel32.dll
        /// reports a version with a build tag appended.
        /// </summary>
        protected static string VersionedBinarySource => Environment.ProcessPath;

        protected string InstallRoot { get; private set; }

        protected string ServiceImagePath => Path.Combine(InstallLayout.GetVersionDirectory(this.InstallRoot, "9.9.9.9"), "GVFS.Service.exe");

        [SetUp]
        public void CreateInstallRoot()
        {
            this.InstallRoot = Path.Combine(Path.GetTempPath(), "GVFS.InstallLayoutTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.InstallRoot);
            this.log.Clear();
        }

        [TearDown]
        public void DeleteInstallRoot()
        {
            foreach (string junction in new[] { InstallLayout.GetCurrentJunctionPath(this.InstallRoot), InstallLayout.GetVersionsDirectory(this.InstallRoot) })
            {
                if (Directory.Exists(junction) && DirectoryJunction.IsJunction(junction))
                {
                    Directory.Delete(junction);
                }
            }

            if (Directory.Exists(this.InstallRoot))
            {
                Directory.Delete(this.InstallRoot, recursive: true);
            }

            if (Directory.Exists(this.InstallRoot + ".outside"))
            {
                Directory.Delete(this.InstallRoot + ".outside", recursive: true);
            }
        }

        protected static string GetFixedFileVersion(string path)
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
        }

        protected void CreatePayload(string directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, InstallLayout.PayloadProbeFileName), string.Empty);
        }

        protected void CreateVersion(string version, string extraFileName)
        {
            string directory = InstallLayout.GetVersionDirectory(this.InstallRoot, version);
            this.CreatePayload(directory);
            File.WriteAllText(Path.Combine(directory, extraFileName), string.Empty);
        }

        /// <summary>
        /// Lays down a flat install and returns the version that migration will
        /// name its version directory after.
        /// </summary>
        protected string CreateFlatInstall()
        {
            string flatProbe = Path.Combine(this.InstallRoot, InstallLayout.PayloadProbeFileName);
            File.Copy(VersionedBinarySource, flatProbe);
            return GetFixedFileVersion(flatProbe);
        }

        protected string CreateOutsideDirectory()
        {
            string outside = this.InstallRoot + ".outside";
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "outside.txt"), string.Empty);
            return outside;
        }

        /// <summary>
        /// Brings the layout to the state in which the installer removes a flat
        /// install: the flat install is copied, and <c>Current</c> resolves to a
        /// newer version.
        /// </summary>
        protected void CopyFlatInstallAndActivateNewVersion()
        {
            FlatInstallMigration.TryCopyFlatInstall(this.InstallRoot, this.Log, out string errorMessage)
                .ShouldBeTrue(errorMessage);
            this.CreateVersion("9.9.9.9", "new.txt");
            InstallLayout.TryActivateVersion(this.InstallRoot, "9.9.9.9", this.Log, out errorMessage)
                .ShouldBeTrue(errorMessage);
        }

        protected void Log(string message)
        {
            this.log.Add(message);
        }
    }
}
