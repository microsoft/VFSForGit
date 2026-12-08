using GVFS.Service.Updates;
using NUnit.Framework;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class InstallerVerifierTests
    {
        private static readonly Version Candidate = new Version(2, 1, 200, 1);
        private string parent;
        private string root;
        private string source;
        private SecurePackageStaging staging;
        private SecurityFloorStore floors;

        [SetUp]
        public void SetUp()
        {
            this.parent = Path.Combine(Path.GetTempPath(), "GVFS.PackageTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.parent);
            this.root = Path.Combine(this.parent, "broker");
            this.source = Path.Combine(this.parent, "download.exe");
            File.WriteAllText(this.source, "test signed bytes");
            SecurityIdentifier owner = WindowsIdentity.GetCurrent().User;
            this.staging = new SecurePackageStaging(this.root, owner);
            this.floors = new SecurityFloorStore(this.root, owner);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(this.parent, true);
        }

        [Test]
        public void VerificationUsesPrivateCopyAndReturnsItsHandleLease()
        {
            InstallerVerifier verifier = this.CreateVerifier(staged =>
            {
                Assert.That(staged.Path, Does.StartWith(this.root + Path.DirectorySeparatorChar));
                File.WriteAllText(this.source, "caller replacement");
                Assert.That(File.ReadAllText(staged.Path), Is.EqualTo("test signed bytes"));
                Assert.Throws<IOException>(() => File.WriteAllText(staged.Path, "replacement"));
                return this.Identity(Candidate);
            });

            string path;
            using (AuthorizedPackage package = verifier.VerifyAndStage(this.source, Candidate))
            {
                path = package.Path;
                Assert.That(package.Identity.Version, Is.EqualTo(Candidate));
                Assert.Throws<IOException>(() => File.Delete(path));
            }

            Assert.That(File.Exists(path), Is.False);
            Assert.That(File.ReadAllText(this.source), Is.EqualTo("caller replacement"));
        }

        [Test]
        public void TrustFailureRemovesCopyAndCannotReturnAuthorization()
        {
            InstallerVerifier verifier = this.CreateVerifier(_ => throw new CryptographicException("bad digest"));
            Assert.Throws<CryptographicException>(() => verifier.VerifyAndStage(this.source, Candidate));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void PolicyFailureRemovesCopy()
        {
            InstallerVerifier verifier = this.CreateVerifier(_ => this.Identity(new Version(2, 1, 200, 2)));
            Assert.Throws<InvalidOperationException>(() => verifier.VerifyAndStage(this.source, Candidate));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void StoredFloorAppliesToAnOlderBroker()
        {
            this.floors.Ratchet(new Version(2, 1, 300, 1));
            InstallerVerifier verifier = this.CreateVerifier(_ => this.Identity(Candidate));
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => verifier.VerifyAndStage(this.source, Candidate));
            Assert.That(error.Message, Does.Contain("security floor"));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void PersistenceFailurePreventsVerification()
        {
            this.floors.Ratchet(Candidate);
            File.WriteAllText(Path.Combine(this.root, SecurityFloorStore.FloorFileName), "corrupt");
            bool verified = false;
            InstallerVerifier verifier = this.CreateVerifier(_ =>
            {
                verified = true;
                return this.Identity(Candidate);
            });

            Assert.Throws<InvalidDataException>(() => verifier.VerifyAndStage(this.source, Candidate));
            Assert.That(verified, Is.False);
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void ReopenRepeatsTrustAndUsesTheCurrentSecurityFloor()
        {
            int trustChecks = 0;
            InstallerVerifier verifier = this.CreateVerifier(_ =>
            {
                ++trustChecks;
                return this.Identity(Candidate);
            });
            Guid id;
            using (AuthorizedPackage package = verifier.VerifyAndStage(this.source, Candidate))
            {
                id = package.Id;
                package.Retain();
            }

            this.floors.Ratchet(new Version(2, 1, 300, 1));
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => verifier.VerifyStaged(id, Candidate));
            Assert.That(error.Message, Does.Contain("security floor"));
            Assert.That(trustChecks, Is.EqualTo(2));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        private InstallerVerifier CreateVerifier(Func<StagedPackage, PackageIdentity> verify)
        {
            return new InstallerVerifier(this.staging, this.floors, new PackageAuthorizationPolicy(), verify);
        }

        private PackageIdentity Identity(Version version)
        {
            return new PackageIdentity(PackageAuthorizationPolicy.ExpectedProductName, version, PackageAuthorizationPolicy.GetProcessArchitecture());
        }
    }
}
