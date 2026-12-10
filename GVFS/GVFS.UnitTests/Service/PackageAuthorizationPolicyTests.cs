using GVFS.Service.Updates;
using NUnit.Framework;
using System;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class PackageAuthorizationPolicyTests
    {
        private static readonly Version Floor = new Version(2, 1, 100, 1);
        private static readonly Version Candidate = new Version(2, 1, 200, 1);

        [TestCase("2.1.100.0", false)]
        [TestCase("2.1.100.1", true)]
        [TestCase("2.1.199.1", true)]
        public void SecurityFloorIsInclusiveAndNotTheNewestRelease(string version, bool allowed)
        {
            Version candidate = Version.Parse(version);
            PackageAuthorizationPolicy policy = new PackageAuthorizationPolicy();
            Assert.That(policy.TryAuthorize(
                Identity(candidate), candidate, Floor, out _), Is.EqualTo(allowed));
        }

        [TestCase("vfs for git")]
        [TestCase("VFS for Git ")]
        [TestCase("VFS for Git Setup")]
        [TestCase(null)]
        public void ProductIdentityMustMatchExactly(string product)
        {
            PackageAuthorizationPolicy policy = new PackageAuthorizationPolicy();
            PackageIdentity identity = new PackageIdentity(product, Candidate);
            Assert.That(policy.TryAuthorize(identity, Candidate, Floor, out string error), Is.False);
            Assert.That(error, Does.Contain("product"));
        }

        [Test]
        public void RequestedVersionMustMatchSignedFixedVersion()
        {
            PackageAuthorizationPolicy policy = new PackageAuthorizationPolicy();
            Assert.That(policy.TryAuthorize(Identity(Candidate), new Version(2, 1, 200, 2), Floor, out string error), Is.False);
            Assert.That(error, Does.Contain("requested version"));
        }

        [TestCase("2.1")]
        [TestCase("2.1.1")]
        [TestCase("2.1.65536.1")]
        public void NonPeExpectedVersionIsRejected(string expected)
        {
            PackageAuthorizationPolicy policy = new PackageAuthorizationPolicy();
            Assert.That(policy.TryAuthorize(Identity(Candidate), Version.Parse(expected), Floor, out string error), Is.False);
            Assert.That(error, Does.Contain("four-part"));
        }

        private static PackageIdentity Identity(Version version)
        {
            return new PackageIdentity(PackageAuthorizationPolicy.ExpectedProductName, version);
        }
    }
}
