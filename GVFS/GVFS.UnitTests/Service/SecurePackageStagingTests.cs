using GVFS.Platform.Windows;
using GVFS.Service.Updates;
using NUnit.Framework;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
            this.staging = new SecurePackageStaging(this.root, WindowsIdentity.GetCurrent().User);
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
            Assert.Throws<IOException>(() => this.staging.Copy(path));
            Assert.That(Directory.Exists(this.root), Is.False);
        }

        [Test]
        public void CopyIsPrivateAndHoldsTheVerifiedFileUntilDisposal()
        {
            string stagedPath;
            string stagedDirectory;
            using (StagedPackage staged = this.staging.Copy(this.source))
            {
                stagedPath = staged.Path;
                stagedDirectory = staged.WorkingDirectory;
                Assert.That(stagedPath, Is.Not.EqualTo(this.source));
                Assert.That(File.ReadAllText(stagedPath), Is.EqualTo("test package"));
                Assert.That(Directory.GetFiles(stagedDirectory), Has.Length.EqualTo(1));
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
                Assert.Throws<IOException>(() => this.staging.Copy(this.source));
            }
        }

        [Test]
        public void DisposingOnePackageDoesNotRemoveAnother()
        {
            using (StagedPackage second = this.staging.Copy(this.source))
            {
                StagedPackage first = this.staging.Copy(this.source);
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
            using (StagedPackage staged = this.staging.Copy(this.source))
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
            }

            Assert.That(File.Exists(path), Is.False);
        }

        [Test]
        public void ReopenDoesNotCreateAMissingPackage()
        {
            using (StagedPackage staged = this.staging.Copy(this.source))
            {
                Assert.Throws<IOException>(() => this.staging.Open(Guid.NewGuid()));
                Assert.That(Directory.GetDirectories(this.root), Has.Length.EqualTo(1));
            }
        }

        [Test]
        public void UnsignedFileFailsRealAuthenticodeVerification()
        {
            using (StagedPackage staged = this.staging.Copy(this.source))
            {
                Assert.Throws<CryptographicException>(() =>
                {
                    using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(staged.Path, staged.File.SafeFileHandle))
                    {
                    }
                });
            }
        }

        [Test]
        public void RealSignaturePassesAndChangedSignedBytesFail()
        {
            string signedBinary = typeof(object).Assembly.Location;
            File.Copy(signedBinary, this.source, true);
            using (StagedPackage staged = this.staging.Copy(this.source))
            using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(staged.Path, staged.File.SafeFileHandle))
            {
                Assert.That(certificate.Subject, Is.Not.Empty);
            }

            using (FileStream changed = new FileStream(this.source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                changed.Position = 1024;
                int original = changed.ReadByte();
                Assert.That(original, Is.GreaterThanOrEqualTo(0));
                changed.Position = 1024;
                changed.WriteByte((byte)(original ^ 1));
            }

            using (StagedPackage staged = this.staging.Copy(this.source))
            {
                Assert.Throws<CryptographicException>(() =>
                {
                    using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(staged.Path, staged.File.SafeFileHandle))
                    {
                    }
                });
            }
        }

        [TestCase("CN=Microsoft Corporation, O=Microsoft Corporation, C=US", true)]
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
    }
}
