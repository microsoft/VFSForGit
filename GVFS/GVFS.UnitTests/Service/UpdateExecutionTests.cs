using GVFS.Common;
using GVFS.Platform.Windows;
using GVFS.Service;
using GVFS.Service.Updates;
using Microsoft.Win32.SafeHandles;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class UpdateExecutionTests
    {
        private string root;
        private string expected;
        private string current;
        private SecurityIdentifier owner;
        private const string Version = "2.1.200.1";

        [SetUp]
        public void SetUp()
        {
            this.root = Path.Combine(Path.GetTempPath(), "GVFS.UpdateExecutionTests", Guid.NewGuid().ToString("N"));
            this.expected = Path.Combine(this.root, "Versions", Version);
            this.current = Path.Combine(this.root, "Current");
            Directory.CreateDirectory(this.expected);
            this.owner = WindowsIdentity.GetCurrent().User;
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(this.current))
            {
                Directory.Delete(this.current);
            }

            Directory.Delete(this.root, true);
        }

        [Test]
        public void InstallerPreflightOwnsLockButChildExecutionDoesNot()
        {
            bool held = false;
            bool preflight = false;
            int result = WindowsUpdateOperations.RunInstaller(
                () =>
                {
                    held = true;
                    return new Lease(() => held = false);
                },
                () =>
                {
                    Assert.That(held, Is.True);
                    preflight = true;
                },
                () =>
                {
                    Assert.That(preflight, Is.True);
                    Assert.That(held, Is.False);
                    return 17;
                });
            Assert.That(result, Is.EqualTo(17));
        }

        [Test]
        public void FailedPreflightReleasesLockAndNeverStartsChild()
        {
            bool held = false;
            Assert.Throws<InvalidOperationException>(() => WindowsUpdateOperations.RunInstaller(
                () =>
                {
                    held = true;
                    return new Lease(() => held = false);
                },
                () => throw new InvalidOperationException("version exists"),
                () => throw new AssertionException("Child must not start.")));
            Assert.That(held, Is.False);
        }

        [Test]
        public void MissingProcessResultIsAnExplicitPreExecutionFailure()
        {
            Assert.Throws<InvalidOperationException>(() => WindowsUpdateOperations.RunInstallerProcess(new ProcessStartInfo(), _ => null));
        }

        [Test]
        public void PostStartWaitFailurePreservesUncertainOutcome()
        {
            Assert.Throws<UpdateExecutionUncertainException>(() => WindowsUpdateOperations.RunInstallerProcess(
                new ProcessStartInfo(), _ => new Process()));
        }

        [Test]
        public void HeldPackageLeaseAndReadHandleAllowTestChildToRunAndExit()
        {
            using (ProtectedDirectory package = ProtectedDirectory.OpenOrCreate(
                Path.Combine(this.root, "package-lease"), this.owner))
            using (FileStream lease = package.OpenFile(
                StagedPackage.LeaseFileName, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete))
            using (FileStream image = new FileStream(
                Environment.ProcessPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ProcessStartInfo start = new ProcessStartInfo(Environment.ProcessPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                start.ArgumentList.Add("--update-exit-probe");
                start.ArgumentList.Add("17");
                Assert.That(WindowsUpdateOperations.RunInstallerProcess(start, info =>
                {
                    Assert.Throws<ProtectedStateBusyException>(() => package.OpenFile(
                        StagedPackage.LeaseFileName, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete));
                    Assert.That(lease.CanWrite, Is.True);
                    Assert.That(image.CanRead, Is.True);
                    return Process.Start(info);
                }), Is.EqualTo(17));
                Assert.Throws<ProtectedStateBusyException>(() => package.OpenFile(
                    StagedPackage.LeaseFileName, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete));
                Assert.That(lease.SafeFileHandle.IsClosed, Is.False);
                Assert.That(image.SafeFileHandle.IsClosed, Is.False);
            }
        }

        [Test]
        public void HealthCheckReleasesMutexForTrustAndRechecksActualCurrentAfterwards()
        {
            Assert.That(DirectoryJunction.TryCreateOrUpdate(this.current, this.expected, out string error), Is.True, error);
            string other = Path.Combine(this.root, "Versions", "2.1.200.2");
            Directory.CreateDirectory(other);
            bool held = false;
            int snapshots = 0;
            Assert.Throws<InvalidOperationException>(() => WindowsUpdateOperations.VerifyInstalledPayload(
                this.expected, this.expected, Version, new Version(Version),
                () =>
                {
                    held = true;
                    return new Lease(() => held = false);
                },
                () =>
                {
                    ++snapshots;
                    Assert.That(held, Is.True);
                    WindowsUpdateOperations.VerifyCurrentTarget(this.root, this.expected, this.owner);
                    ServiceImage.VerifySnapshot("\"service.exe\"", 4, 42, "service.exe", 42);
                },
                () =>
                {
                    Assert.That(held, Is.False);
                    Assert.That(DirectoryJunction.TryCreateOrUpdate(this.current, other, out string updateError), Is.True, updateError);
                }));
            Assert.That(snapshots, Is.EqualTo(2));
            Assert.That(held, Is.False);
        }

        [Test]
        public void HealthCheckRejectsWrongServiceDirectoryBeforeTrust()
        {
            Assert.Throws<InvalidOperationException>(() => WindowsUpdateOperations.VerifyInstalledPayload(
                this.expected, Path.Combine(this.root, "wrong"), Version, new Version(Version),
                () => throw new AssertionException("No snapshot lock expected."),
                () => throw new AssertionException("No SCM snapshot expected."),
                () => throw new AssertionException("No trust call expected.")));
        }

        [TestCase("\"service.exe\" trailing")]
        [TestCase("service.exe")]
        [TestCase("\"other-version.exe\"")]
        public void ScmImageRejectsArgumentsUnquotedOrDifferentImages(string image)
        {
            Assert.Throws<InvalidOperationException>(() => ServiceImage.VerifySnapshot(image, 4, 42, "service.exe", 42));
        }

        [Test]
        public void ScmImageRejectsAnotherRunningProcess()
        {
            Assert.Throws<InvalidOperationException>(() => ServiceImage.VerifySnapshot("\"service.exe\"", 4, 43, "service.exe", 42));
        }

        [TestCase(2U)]
        [TestCase(3U)]
        public void PendingScmTransitionDefersHealthConclusion(uint state)
        {
            Assert.Throws<ProtectedStateBusyException>(() => ServiceImage.VerifySnapshot("\"service.exe\"", state, 42, "service.exe", 42));
        }

        [Test]
        public void CurrentObjectAclIsVerifiedWithoutChangingProtectedTarget()
        {
            Assert.That(DirectoryJunction.TryCreateOrUpdate(this.current, this.expected, out string error), Is.True, error);
            WindowsUpdateOperations.VerifyCurrentTarget(this.root, this.expected, this.owner);
            DirectorySecurity permissions = new DirectorySecurity();
            permissions.SetAccessRuleProtection(true, false);
            permissions.AddAccessRule(new FileSystemAccessRule(this.owner, FileSystemRights.FullControl, AccessControlType.Allow));
            permissions.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
            using (SafeFileHandle junction = CreateFileW(
                this.current, 0x00060000, 7, IntPtr.Zero, 3,
                (uint)(NativeMethods.FileAttributes.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FileAttributes.FILE_FLAG_OPEN_REPARSE_POINT),
                IntPtr.Zero))
            {
                Assert.That(junction.IsInvalid, Is.False);
                Assert.That(SetKernelObjectSecurity(junction, 4, permissions.GetSecurityDescriptorBinaryForm()), Is.True);
            }

            Assert.DoesNotThrow(() => ProtectedDirectory.GetCanonicalPath(this.expected, this.owner));
            Assert.Throws<UnauthorizedAccessException>(() => WindowsUpdateOperations.VerifyCurrentTarget(this.root, this.expected, this.owner));
        }

        private sealed class Lease : IDisposable
        {
            private readonly Action release;

            public Lease(Action release)
            {
                this.release = release;
            }

            public void Dispose()
            {
                this.release();
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);
    }
}
