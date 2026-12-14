using GVFS.Platform.Windows;
using GVFS.Service.Updates;
using NUnit.Framework;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class SecurePackageStagingTests
    {
        private string parent;
        private string source;
        private string root;
        private SecurePackageStaging staging;

        [SetUp]
        public void SetUp()
        {
            this.parent = Path.Combine(Path.GetTempPath(), "GVFS.PackageTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.parent);
            this.source = Path.Combine(this.parent, "download.exe");
            File.WriteAllText(this.source, "test package");
            File.WriteAllText(Path.Combine(this.parent, "untrusted.dll"), "do not stage");
            this.root = Path.Combine(this.parent, "broker");
            this.staging = new SecurePackageStaging(
                this.root, WindowsIdentity.GetCurrent().User, Path.Combine(this.parent, "installed-product"));
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(this.parent, true);
        }

        [TestCase(@"\\server\share\installer.exe")]
        [TestCase(@"\\?\C:\installer.exe")]
        [TestCase(@"\\.\pipe\installer")]
        [TestCase(@"C:installer.exe")]
        [TestCase(@"\installer.exe")]
        [TestCase(@"C:\installer.exe:stream")]
        [TestCase(@"C:\dir\..\installer.exe")]
        [TestCase(@"C:\dir.\installer.exe")]
        [TestCase(@"C:\dir \installer.exe")]
        [TestCase(@"C:\CON.exe")]
        [TestCase(@"C:\NUL .exe")]
        [TestCase(@"C:\LPT1")]
        [TestCase("C:\\COM\u00b9")]
        [TestCase(@"C:\CONIN$")]
        [TestCase(@"C:\CONOUT$")]
        [TestCase(@"C:\installer.exe ")]
        [TestCase(@"C:\dir\\installer.exe")]
        public void NonLocalOrAmbiguousPathSyntaxIsRejected(string path)
        {
            Assert.That(LocalPackageFile.IsLocalPathSyntax(path), Is.False);
            Assert.Throws<IOException>(() => this.CopySource(path));
            Assert.That(Directory.Exists(this.root), Is.False);
        }

        [Test]
        public void CopyIsPrivateAndHoldsTheVerifiedFileUntilDisposal()
        {
            string stagedPath;
            string stagedDirectory;
            using (StagedPackage staged = this.CopySource(this.source))
            {
                stagedPath = staged.Path;
                stagedDirectory = staged.WorkingDirectory;
                Assert.That(stagedPath, Is.Not.EqualTo(this.source));
                Assert.That(File.ReadAllText(stagedPath), Is.EqualTo("test package"));
                Assert.That(Directory.GetFiles(stagedDirectory), Has.Length.EqualTo(2));
                File.WriteAllText(this.source, "changed after copy");
                Assert.That(File.ReadAllText(stagedPath), Is.EqualTo("test package"));
                Assert.Throws<IOException>(() => File.WriteAllText(stagedPath, "replacement"));
                Assert.Throws<IOException>(() => File.Delete(stagedPath));
                Assert.Throws<IOException>(() => Directory.Move(stagedDirectory, stagedDirectory + "-renamed"));
            }

            Assert.That(File.Exists(stagedPath), Is.False);
            Assert.That(Directory.Exists(stagedDirectory), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(this.parent, "untrusted.dll")), Is.EqualTo("do not stage"));
        }

        [Test]
        public void SourceWithAnOpenWriterIsRejected()
        {
            using (FileStream writer = new FileStream(this.source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                Assert.Throws<IOException>(() => this.CopySource(this.source));
            }
        }

        [Test]
        public void DisposingOnePackageDoesNotRemoveAnother()
        {
            using (StagedPackage second = this.CopySource(this.source))
            {
                StagedPackage first = this.CopySource(this.source);
                first.Dispose();
                Assert.Throws<ObjectDisposedException>(() => _ = first.Path);
                Assert.That(File.ReadAllText(second.Path), Is.EqualTo("test package"));
            }
        }

        [Test]
        public void RetainedCopyReopensByIdWithANewHandleLease()
        {
            Guid id;
            string path;
            using (StagedPackage staged = this.CopySource(this.source))
            {
                id = staged.Id;
                path = staged.Path;
                staged.Retain();
            }

            Assert.That(File.Exists(path), Is.True);
            using (StagedPackage reopened = this.staging.Open(id))
            {
                Assert.That(reopened.Path, Is.EqualTo(path));
                Assert.That(File.ReadAllText(reopened.Path), Is.EqualTo("test package"));
                Assert.Throws<IOException>(() => File.Delete(path));
                reopened.DeleteOnDispose();
            }

            Assert.That(File.Exists(path), Is.False);
        }

        [Test]
        public void ReopenDoesNotCreateAMissingPackage()
        {
            using (StagedPackage staged = this.CopySource(this.source))
            {
                Assert.Throws<DirectoryNotFoundException>(() => this.staging.Open(Guid.NewGuid()));
                Assert.That(Directory.GetDirectories(this.root), Has.Length.EqualTo(1));
            }
        }

        [Test]
        public void ASecondOwnerCannotOpenTheSamePackage()
        {
            using (StagedPackage staged = this.CopySource(this.source))
            {
                StagedPackage second = null;
                try
                {
                    Assert.Throws<ProtectedStateBusyException>(() => second = this.staging.Open(staged.Id));
                }
                finally
                {
                    second?.Retain();
                    second?.Dispose();
                }
            }
        }

        [Test]
        public void UnsignedFileFailsRealAuthenticodeVerification()
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "GVFS.UnitTests.exe"), this.source, true);
            using (StagedPackage staged = this.CopySource(this.source))
            {
                AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(() =>
                {
                    using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(staged.Path, staged.File.SafeFileHandle))
                    {
                    }
                });
                Assert.That(error.TrustError, Is.EqualTo(unchecked((int)0x800B0100)));
            }
        }

        [Test]
        public void RealSignaturePassesAndChangedSignedBytesFail()
        {
            string signedBinary = typeof(object).Assembly.Location;
            File.Copy(signedBinary, this.source, true);
            using (StagedPackage staged = this.CopySource(this.source))
            using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(staged.Path, staged.File.SafeFileHandle))
            {
                Assert.That(certificate.Subject, Does.Contain("O=Microsoft Corporation"));
                Assert.That(AuthenticodeVerifier.IsMicrosoftPublisher(certificate), Is.False, certificate.Subject);
            }

            using (FileStream changed = new FileStream(this.source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                const int SignedByteOffset = 1024;
                changed.Position = SignedByteOffset;
                int original = changed.ReadByte();
                Assert.That(original, Is.GreaterThanOrEqualTo(0));
                changed.Position = SignedByteOffset;
                changed.WriteByte((byte)(original ^ 1));
            }

            using (StagedPackage staged = this.CopySource(this.source))
            {
                AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(() =>
                {
                    using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(staged.Path, staged.File.SafeFileHandle))
                    {
                    }
                });
                Assert.That(error.TrustError, Is.EqualTo(unchecked((int)0x80096010)));
            }
        }

        [TestCase("CN=Microsoft Corporation, O=Microsoft Corporation, C=US", true)]
        [TestCase("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US", true)]
        [TestCase("CN=Microsoft Corporation Ltd, O=Microsoft Corporation, C=US", false)]
        [TestCase("CN=Microsoft Corporation, O=Other, C=US", false)]
        [TestCase("CN=Other, O=Microsoft Corporation, C=US", false)]
        [TestCase("CN=Microsoft Corporation, O=Microsoft Corporation, C=GB", false)]
        [TestCase("CN=Microsoft Corporation, CN=Other, O=Microsoft Corporation, C=US", false)]
        public void PublisherIdentityRequiresExactUnambiguousSubject(string subject, bool expected)
        {
            using (RSA key = RSA.Create(2048))
            {
                CertificateRequest request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1)))
                {
                    Assert.That(AuthenticodeVerifier.IsMicrosoftPublisher(certificate), Is.EqualTo(expected));
                }
            }
        }

        [TestCase(@"\\?\C:\packages\setup.exe", true)]
        [TestCase(@"\\?\UNC\server\share\setup.exe", false)]
        [TestCase(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\setup.exe", false)]
        [TestCase(@"\\?\GLOBALROOT\Device\HarddiskVolume1\setup.exe", false)]
        [TestCase(@"C:\packages\setup.exe", false)]
        public void ResolvedHandlePathMustUseALocalDrive(string path, bool expected)
        {
            Assert.That(LocalPackageFile.IsLocalFinalPath(path), Is.EqualTo(expected));
        }

        [TestCase(@"C:\Program Files (x86)\a-b.exe")]
        [TestCase("C:\\packages\\\u03b1.exe")]
        [TestCase(@"C:\packages\.hidden.exe")]
        public void CanonicalLocalNamesAreAccepted(string path)
        {
            Assert.That(LocalPackageFile.IsLocalPathSyntax(path), Is.True);
        }

        [Test]
        public void SourceJunctionIsRejectedBeforeTheLeafOpens()
        {
            string link = Path.Combine(this.parent, "link");
            string target = Path.Combine(this.parent, "outside");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "setup.exe"), "unchanged");
            Assert.That(DirectoryJunction.TryCreateOrUpdate(link, target, out string error), Is.True, error);
            try
            {
                Assert.Throws<IOException>(() => this.CopySource(Path.Combine(link, "setup.exe")));
                Assert.That(File.ReadAllText(Path.Combine(target, "setup.exe")), Is.EqualTo("unchanged"));
                Assert.That(Directory.Exists(this.root), Is.False);
            }
            finally
            {
                Directory.Delete(link);
            }
        }

        [Test]
        public void AncestorsCannotBeRenamedDuringThePackageLease()
        {
            using (StagedPackage staged = this.CopySource(this.source))
            {
                Assert.Throws<IOException>(() => Directory.Move(this.root, this.root + "-renamed"));
                Assert.Throws<IOException>(() => Directory.Move(this.parent, this.parent + "-renamed"));
            }
        }

        [TestCase(0, false)]
        [TestCase(8, false)]
        [TestCase(9, true)]
        public void CopyCountsActualBytesNotReportedLength(int bytes, bool tooLarge)
        {
            using (Stream source = new IncorrectLengthStream(new byte[bytes]))
            using (MemoryStream destination = new MemoryStream())
            {
                if (tooLarge)
                {
                    Assert.Throws<InvalidDataException>(() => SecurePackageStaging.CopyBounded(source, destination, 8));
                }
                else
                {
                    SecurePackageStaging.CopyBounded(source, destination, 8);
                    Assert.That(destination.Length, Is.EqualTo(bytes));
                }

                Assert.That(destination.Length, Is.LessThanOrEqualTo(8));
            }
        }

        [Test]
        public void CopyReadFailureDeletesPartialOutput()
        {
            Guid id = Guid.NewGuid();
            using (FileStream source = new FaultingSource(this.source))
            {
                Assert.Throws<IOException>(() => this.staging.Copy(source, id));
                Assert.That(source.CanRead, Is.True);
            }

            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
            this.staging.Discard(id);
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void RecordedPackageIdCannotOverwriteAnExistingAttempt()
        {
            Guid id = Guid.NewGuid();
            using (FileStream source = LocalPackageFile.OpenRead(this.source))
            using (StagedPackage staged = this.staging.Copy(source, id))
            {
                Assert.That(staged.Id, Is.EqualTo(id));
                source.Position = 0;
                Assert.Throws<IOException>(() => this.staging.Copy(source, id));
                Assert.That(File.ReadAllText(staged.Path), Is.EqualTo("test package"));
            }
        }

        [Test]
        public void RecordedPackageIdCannotOverwriteARetainedAttemptWithoutAnOwner()
        {
            Guid id = Guid.NewGuid();
            string path;
            using (FileStream source = LocalPackageFile.OpenRead(this.source))
            {
                using (StagedPackage staged = this.staging.Copy(source, id))
                {
                    path = staged.Path;
                    staged.Retain();
                }

                source.Position = 0;
                Assert.Throws<IOException>(() => this.staging.Copy(source, id));
            }

            Assert.That(File.ReadAllText(path), Is.EqualTo("test package"));
            this.staging.Discard(id);
        }

        [Test]
        public void CopyOverflowDeletesPartialOutputBeforeRecordCleanup()
        {
            using (FileStream source = LocalPackageFile.OpenRead(this.source))
            {
                Assert.Throws<InvalidDataException>(() => this.staging.Copy(source, Guid.NewGuid(), 8));
            }

            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void AProtectedChildBelowAMutableSourceAncestorStillGetsAPin()
        {
            const string ProtectedChildName = "emulated-protected-child";
            string child = Path.Combine(this.parent, ProtectedChildName);
            string destination = Path.Combine(this.parent, "move-target");
            Directory.CreateDirectory(child);
            Directory.CreateDirectory(destination);
            string sourcePath = Path.Combine(child, "setup.exe");
            File.WriteAllText(sourcePath, "bytes");
            bool checkedChild = false;
            using (FileStream source = LocalPackageFile.OpenRead(
                sourcePath,
                (handle, volumeRoot) =>
                    string.Equals(Path.GetFileName(LocalPackageFile.GetFinalPath(handle)), ProtectedChildName, StringComparison.Ordinal) ||
                    ProtectedDirectory.IsProtectedAncestor(handle, volumeRoot),
                directory =>
                {
                    if (string.Equals(directory, child, StringComparison.OrdinalIgnoreCase))
                    {
                        checkedChild = true;
                        Assert.Throws<IOException>(() => Directory.Move(child, Path.Combine(destination, "moved")));
                    }
                }))
            {
                Assert.That(checkedChild, Is.True);
                Assert.That(source.ReadByte(), Is.EqualTo((int)'b'));
            }
        }

        [Test]
        public void TerminalDiscardIsExclusiveAndIdempotentAfterAnInterruptedDelete()
        {
            Guid id;
            string path;
            using (StagedPackage staged = this.CopySource(this.source))
            {
                id = staged.Id;
                path = staged.Path;
                Assert.Throws<ProtectedStateBusyException>(() => this.staging.Discard(id));
                staged.Retain();
            }

            File.Delete(path);
            this.staging.Discard(id);
            this.staging.Discard(id);
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void TerminalDiscardDoesNotDeleteUnexpectedFiles()
        {
            Guid id;
            string unexpected;
            using (StagedPackage staged = this.CopySource(this.source))
            {
                id = staged.Id;
                unexpected = Path.Combine(staged.WorkingDirectory, "unexpected");
                File.WriteAllText(unexpected, "keep");
                staged.Retain();
            }

            Assert.Throws<IOException>(() => this.staging.Discard(id));
            Assert.That(File.ReadAllText(unexpected), Is.EqualTo("keep"));
            File.Delete(unexpected);
            this.staging.Discard(id);
        }

        [Test]
        public void ReopenRejectsALinkedPackageWithoutTouchingItsTarget()
        {
            Guid id;
            string packageDirectory;
            using (StagedPackage staged = this.CopySource(this.source))
            {
                id = staged.Id;
                packageDirectory = staged.WorkingDirectory;
            }

            string outside = Path.Combine(this.parent, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "sentinel"), "keep");
            Assert.That(DirectoryJunction.TryCreateOrUpdate(packageDirectory, outside, out string error), Is.True, error);
            try
            {
                Assert.Throws<IOException>(() => this.staging.Open(id));
                Assert.Throws<IOException>(() => this.staging.Discard(id));
                Assert.That(File.ReadAllText(Path.Combine(outside, "sentinel")), Is.EqualTo("keep"));
            }
            finally
            {
                Directory.Delete(packageDirectory);
            }
        }

        [Test]
        public void MicrosoftSubjectOnACustomRootIsNotAMicrosoftProductionChain()
        {
            using (RSA key = RSA.Create(2048))
            {
                CertificateRequest request = new CertificateRequest(
                    "CN=Microsoft Corporation, O=Microsoft Corporation, C=US", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                using (X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1)))
                using (X509Chain chain = new X509Chain())
                {
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(certificate);
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    chain.ChainPolicy.DisableCertificateDownloads = true;
                    Assert.That(chain.Build(certificate), Is.True);
                    Assert.That(AuthenticodeVerifier.IsMicrosoftPublisher(certificate), Is.True);
                    AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(
                        () => AuthenticodeVerifier.VerifyMicrosoftChain(chain.ChainContext));
                    Assert.That(error.TrustError, Is.EqualTo(unchecked((int)0x800B0109)));
                }
            }
        }

        [TestCase(0x40U)]
        [TestCase(0x01000000U)]
        public void UnknownRevocationStatusFailsClosedEvenIfSoftpubAcceptsIt(uint status)
        {
            AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(
                () => AuthenticodeVerifier.VerifyRevocationStatus(status));
            Assert.That(error.IsRetryable, Is.True);
        }

        [TestCase(0x4U)]
        [TestCase(0x01000044U)]
        public void DefinitivelyRevokedCertificateAlwaysFailsWithoutRetry(uint status)
        {
            AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(
                () => AuthenticodeVerifier.VerifyRevocationStatus(status));
            Assert.That(error.TrustError, Is.EqualTo(unchecked((int)0x800B010C)));
            Assert.That(error.IsRetryable, Is.False);
        }

        [TestCase(0x40U)]
        [TestCase(0x01000000U)]
        public void TimestampWithUnknownOrOfflineStatusFailsWithRetry(uint status)
        {
            uint[] statuses = { 0, status };
            AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(() =>
                AuthenticodeVerifier.VerifyCounterSignerStatuses((uint)statuses.Length, index => statuses[index]));
            Assert.That(error.TrustError, Is.EqualTo(unchecked((int)0x800B010E)));
            Assert.That(error.IsRetryable, Is.True);
        }

        [Test]
        public void TimestampWithRevokedStatusFailsWithoutRetry()
        {
            AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(() =>
                AuthenticodeVerifier.VerifyCounterSignerStatuses(1, _ => 0x4U));
            Assert.That(error.TrustError, Is.EqualTo(unchecked((int)0x800B010C)));
            Assert.That(error.IsRetryable, Is.False);
        }

        [Test]
        public void KnownTimestampStatusesAreAccepted()
        {
            AuthenticodeVerifier.VerifyCounterSignerStatuses(1, _ => 0);
        }

        [Test]
        public void SignatureVerificationUsesTheRetainedHandleNotAnotherPath()
        {
            File.Copy(typeof(object).Assembly.Location, this.source, true);
            using (StagedPackage signed = this.CopySource(this.source))
            {
                File.Copy(Path.Combine(AppContext.BaseDirectory, "GVFS.UnitTests.exe"), this.source, true);
                using (StagedPackage unsigned = this.CopySource(this.source))
                {
                    using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(unsigned.Path, signed.File.SafeFileHandle))
                    {
                        Assert.That(certificate.Subject, Does.Contain("O=Microsoft Corporation"));
                    }

                    AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(() =>
                    {
                        using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(signed.Path, unsigned.File.SafeFileHandle))
                        {
                        }
                    });
                    Assert.That(error.TrustError, Is.EqualTo(unchecked((int)0x800B0100)));
                }
            }
        }

        [TestCase("SetupGVFS.exe")]
        [TestCase("package.lease")]
        public void ReopenRejectsUnsafeFileAclWithoutDeletingTheRetainedPackage(string name)
        {
            Guid id;
            string directory;
            using (StagedPackage staged = this.CopySource(this.source))
            {
                id = staged.Id;
                directory = staged.WorkingDirectory;
                staged.Retain();
            }

            FileInfo file = new FileInfo(Path.Combine(directory, name));
            FileSecurity security = file.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
            file.SetAccessControl(security);
            Assert.Throws<UnauthorizedAccessException>(() => this.staging.Open(id));
            Assert.That(File.Exists(Path.Combine(directory, "SetupGVFS.exe")), Is.True);
        }

        private StagedPackage CopySource(string path)
        {
            using (FileStream openedAsCaller = LocalPackageFile.OpenRead(path))
            {
                return this.staging.Copy(openedAsCaller);
            }
        }

        private sealed class IncorrectLengthStream : MemoryStream
        {
            public IncorrectLengthStream(byte[] bytes)
                : base(bytes)
            {
            }

            public override long Length => 0;
        }

        private sealed class FaultingSource : FileStream
        {
            private bool read;

            public FaultingSource(string path)
                : base(path, FileMode.Open, FileAccess.Read, FileShare.Read)
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (this.read)
                {
                    throw new IOException("copy read failed");
                }

                this.read = true;
                return base.Read(buffer, offset, count);
            }
        }
    }
}
