using GVFS.Service.Updates;
using GVFS.Platform.Windows;
using GVFS.UnitTests.Mock.Common;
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
            string installRoot = Path.Combine(this.parent, "installed-product");
            this.staging = new SecurePackageStaging(this.root, owner, installRoot);
            this.floors = new SecurityFloorStore(this.root, owner, installRoot);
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
                Assert.Throws<IOException>(() => File.WriteAllText(this.source, "caller replacement"));
                Assert.That(File.ReadAllText(staged.Path), Is.EqualTo("test signed bytes"));
                Assert.Throws<IOException>(() => File.WriteAllText(staged.Path, "replacement"));
                return this.Identity(Candidate);
            });

            string path;
            using (AuthorizedPackage package = this.VerifySource(verifier))
            {
                path = package.Path;
                Assert.That(package.Identity.Version, Is.EqualTo(Candidate));
                File.WriteAllText(this.source, "caller replacement");
                Assert.That(File.ReadAllText(path), Is.EqualTo("test signed bytes"));
                Assert.Throws<IOException>(() => File.Delete(path));
            }

            Assert.That(File.Exists(path), Is.False);
            Assert.That(File.ReadAllText(this.source), Is.EqualTo("caller replacement"));
        }

        [Test]
        public void TrustFailureRemovesCopyAndCannotReturnAuthorization()
        {
            InstallerVerifier verifier = this.CreateVerifier(_ => throw new CryptographicException("bad digest"));
            Assert.Throws<CryptographicException>(() => this.VerifySource(verifier));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void PolicyFailureRemovesCopy()
        {
            InstallerVerifier verifier = this.CreateVerifier(_ => this.Identity(new Version(2, 1, 200, 2)));
            Assert.Throws<InvalidOperationException>(() => this.VerifySource(verifier));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void StoredFloorAppliesToAnOlderBroker()
        {
            this.floors.Ratchet(new Version(2, 1, 300, 1));
            InstallerVerifier verifier = this.CreateVerifier(_ => this.Identity(Candidate));
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => this.VerifySource(verifier));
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

            Assert.Throws<InvalidDataException>(() => this.VerifySource(verifier));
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
            using (AuthorizedPackage package = this.VerifySource(verifier))
            {
                id = package.Id;
                package.Retain();
            }

            this.floors.Ratchet(new Version(2, 1, 300, 1));
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => verifier.VerifyStaged(id, Candidate));
            Assert.That(error.Message, Does.Contain("security floor"));
            Assert.That(trustChecks, Is.EqualTo(2));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
            this.staging.Discard(id);
        }

        [Test]
        public void FloorRaisedDuringTrustRejectsThePackage()
        {
            InstallerVerifier verifier = this.CreateVerifier(_ =>
            {
                this.floors.Ratchet(new Version(2, 1, 300, 1));
                return this.Identity(Candidate);
            });
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            {
                using (AuthorizedPackage package = this.VerifySource(verifier))
                {
                }
            });
            Assert.That(error.Message, Does.Contain("security floor"));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void FailedReopenPreservesRetainedBytesForTheRecordOwner()
        {
            Guid id;
            string path;
            InstallerVerifier accepted = this.CreateVerifier(_ => this.Identity(Candidate));
            using (AuthorizedPackage package = this.VerifySource(accepted))
            {
                id = package.Id;
                path = package.Path;
                package.Retain();
            }

            InstallerVerifier unavailable = this.CreateVerifier(_ => throw new CryptographicException("revocation unavailable"));
            Assert.Throws<CryptographicException>(() => unavailable.VerifyStaged(id, Candidate));
            Assert.That(File.Exists(path), Is.True);
            this.staging.Discard(id);
        }

        [Test]
        public void ProductionVerifierRejectsUnsignedBytesAndCleansThePrivateCopy()
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "GVFS.UnitTests.exe"), this.source, true);
            InstallerVerifier verifier = this.CreateVerifier(VerifyProductionIdentity);
            AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(() => this.VerifySource(verifier));
            Assert.That(error.TrustError, Is.EqualTo(unchecked((int)0x800B0100)));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void ProductionVerifierRejectsADifferentMicrosoftProductSigner()
        {
            File.Copy(typeof(object).Assembly.Location, this.source, true);
            InstallerVerifier verifier = this.CreateVerifier(VerifyProductionIdentity);
            CryptographicException error = Assert.Throws<CryptographicException>(() => this.VerifySource(verifier));
            Assert.That(error.Message, Does.Contain("publisher"));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void ProductionMetadataUsesFixedVersion()
        {
            File.Copy(typeof(object).Assembly.Location, this.source, true);
            using (FileStream opened = LocalPackageFile.OpenRead(this.source))
            using (StagedPackage staged = this.staging.Copy(opened))
            {
                PackageIdentity identity = InstallerVerifier.ReadIdentity(staged);
                Assert.That(identity.Version.ToString(), Is.EqualTo(GVFS.Service.InstallLayout.GetBinaryVersion(staged.Path)));
                Assert.That(identity.ProductName, Is.Not.EqualTo("VFS for Git"));
            }
        }

        [Test]
        public void RetainedTamperFailsProductionTrustWithoutDeletingTheRecordOwnersCopy()
        {
            File.Copy(typeof(object).Assembly.Location, this.source, true);
            Guid id;
            string path;
            using (FileStream opened = LocalPackageFile.OpenRead(this.source))
            using (StagedPackage staged = this.staging.Copy(opened))
            {
                id = staged.Id;
                path = staged.Path;
                staged.Retain();
            }

            using (FileStream changed = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                changed.Position = 1024;
                int original = changed.ReadByte();
                changed.Position = 1024;
                changed.WriteByte((byte)(original ^ 1));
            }

            InstallerVerifier verifier = this.CreateVerifier(VerifyProductionIdentity);
            AuthenticodeVerificationException error = Assert.Throws<AuthenticodeVerificationException>(() => verifier.VerifyStaged(id, Candidate));
            Assert.That(error.TrustError, Is.EqualTo(unchecked((int)0x80096010)));
            Assert.That(File.Exists(path), Is.True);
            this.staging.Discard(id);
        }

#if DEBUG
        [Test]
        public void DebugOptInPreservesStagingLeaseAndRechecksTrustOnReopen()
        {
            using (MockTracer tracer = new MockTracer())
            {
                InstallerVerifier verifier = this.CreateVerifier(package =>
                {
                    DebugUpdateTestMode.Verify(package.Path, package.File, tracer, () => 1);
                    return this.Identity(Candidate);
                });
                Guid id;
                string path;
                using (AuthorizedPackage package = this.VerifySource(verifier))
                {
                    id = package.Id;
                    path = package.Path;
                    Assert.Throws<IOException>(() => File.WriteAllText(path, "replacement"));
                    package.Retain();
                }

                using (AuthorizedPackage package = verifier.VerifyStaged(id, Candidate))
                {
                    Assert.That(package.Identity.Version, Is.EqualTo(Candidate));
                    package.DeleteOnDispose();
                }

                Assert.That(tracer.RelatedEventNames, Has.Count.EqualTo(2));
                Assert.That(File.Exists(path), Is.False);
            }
        }

        [TestCase("Other product", "2.1.200.1", "0.0.0.0", "product")]
        [TestCase("VFS for Git", "2.1.200.2", "0.0.0.0", "requested version")]
        [TestCase("VFS for Git", "2.1.200.1", "2.1.300.1", "security floor")]
        public void DebugOptInDoesNotBypassPackagePolicy(string product, string version, string floor, string failure)
        {
            this.floors.Ratchet(new Version(floor));
            using (MockTracer tracer = new MockTracer())
            {
                InstallerVerifier verifier = this.CreateVerifier(package =>
                {
                    DebugUpdateTestMode.Verify(package.Path, package.File, tracer, () => 1);
                    return new PackageIdentity(product, new Version(version));
                });

                InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => this.VerifySource(verifier));
                Assert.That(error.Message, Does.Contain(failure));
                Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
                Assert.That(tracer.RelatedEventNames, Is.EqualTo(new[] { DebugUpdateTestMode.WarningEvent }));
            }
        }

        [Test]
        public void DebugOptInRejectsRealNonGvfsProductMetadata()
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "GVFS.UnitTests.exe"), this.source, true);
            using (MockTracer tracer = new MockTracer())
            {
                InstallerVerifier verifier = this.CreateVerifier(package =>
                {
                    DebugUpdateTestMode.Verify(package.Path, package.File, tracer, () => 1);
                    return InstallerVerifier.ReadIdentity(package);
                });
                InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => this.VerifySource(verifier));
                Assert.That(error.Message, Does.Contain("product"));
                Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
            }
        }
#endif

        private static PackageIdentity VerifyProductionIdentity(StagedPackage package)
        {
            UpdateSignatureVerifier.VerifyProduction(package.Path, package.File);
            return InstallerVerifier.ReadIdentity(package);
        }

        private AuthorizedPackage VerifySource(InstallerVerifier verifier)
        {
            using (FileStream openedAsCaller = LocalPackageFile.OpenRead(this.source))
            {
                return verifier.VerifyAndStage(openedAsCaller, Candidate);
            }
        }

        private InstallerVerifier CreateVerifier(Func<StagedPackage, PackageIdentity> verify)
        {
            return new InstallerVerifier(this.staging, this.floors, new PackageAuthorizationPolicy(), verify);
        }

        private PackageIdentity Identity(Version version)
        {
            return new PackageIdentity(PackageAuthorizationPolicy.ExpectedProductName, version);
        }
    }
}
