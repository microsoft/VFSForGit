using GVFS.Common.Tracing;
using GVFS.Platform.Windows;
using GVFS.Service.Updates;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class UpdateSignatureVerifierTests
    {
        private string unsignedFile;

        [SetUp]
        public void SetUp()
        {
            this.unsignedFile = Path.Combine(AppContext.BaseDirectory, "GVFS.UnitTests.exe");
        }

        [Test]
        public void ProductionConstructionRequiresWarningSinkBeforeAnyOperation()
        {
            Assert.Throws<ArgumentNullException>(() => new InstallerVerifier("unused", null));
            Assert.Throws<ArgumentNullException>(() => new WindowsUpdateOperations("unused", null));
        }

#if DEBUG
        [Test]
        public void ExplicitMachineOptInAcceptsUnsignedFileWithWarning()
        {
            using (MockTracer tracer = new MockTracer())
            using (FileStream file = LocalPackageFile.OpenRead(this.unsignedFile))
            {
                DebugUpdateTestMode.Verify(this.unsignedFile, file, tracer, () => 1);
                Assert.That(tracer.RelatedEventNames, Is.EqualTo(new[] { DebugUpdateTestMode.WarningEvent }));
                Assert.That(tracer.RelatedEventLevels, Is.EqualTo(new[] { EventLevel.Warning }));
                Assert.That(tracer.RelatedEventMetadata[0]["Path"], Is.EqualTo(this.unsignedFile));
                Assert.That(tracer.RelatedEventMetadata[0]["Message"], Does.Contain("DEBUG UPDATE TEST MODE"));
                Assert.That(tracer.RelatedEventMetadata[0]["Message"], Does.Contain("Never use this mode on production machines"));
            }
        }

        [TestCase(null)]
        [TestCase(0)]
        [TestCase(2)]
        [TestCase("1")]
        [TestCase(1L)]
        public void MissingOrNonDwordOneOptInRejectsUnsignedFile(object value)
        {
            using (MockTracer tracer = new MockTracer())
            using (FileStream file = LocalPackageFile.OpenRead(this.unsignedFile))
            {
                Assert.Throws<AuthenticodeVerificationException>(() =>
                    DebugUpdateTestMode.Verify(this.unsignedFile, file, tracer, () => value));
                Assert.That(tracer.RelatedEventNames, Is.Empty);
            }
        }

        [Test]
        public void OptInReadFailureDoesNotAcceptUnsignedFile()
        {
            using (MockTracer tracer = new MockTracer())
            using (FileStream file = LocalPackageFile.OpenRead(this.unsignedFile))
            {
                Assert.Throws<UnauthorizedAccessException>(() =>
                    DebugUpdateTestMode.Verify(this.unsignedFile, file, tracer, () => throw new UnauthorizedAccessException("Cannot read the opt-in.")));
                Assert.That(tracer.RelatedEventNames, Is.Empty);
            }
        }

        [Test]
        public void EnabledModeWithoutWarningSinkFailsClosed()
        {
            using (FileStream file = LocalPackageFile.OpenRead(this.unsignedFile))
            {
                Assert.Throws<ArgumentNullException>(() =>
                    DebugUpdateTestMode.Verify(this.unsignedFile, file, null, () => 1));
            }
        }
#else
        [Test]
        public void ReleaseContainsNoTestModeEntryPoint()
        {
            Assembly service = typeof(InstallerVerifier).Assembly;
            Assert.That(service.GetType("GVFS.Service.Updates.DebugUpdateTestMode", throwOnError: false), Is.Null);
            Assert.That(
                service.GetTypes().SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    .Any(method => method.Name == "ReadMachineOptIn"),
                Is.False);
        }

        [Test]
        public void ReleaseVerifierRejectsUnsignedPackages()
        {
            using (MockTracer tracer = new MockTracer())
            using (FileStream file = LocalPackageFile.OpenRead(this.unsignedFile))
            {
                Assert.Throws<AuthenticodeVerificationException>(() =>
                    UpdateSignatureVerifier.Verify(this.unsignedFile, file, tracer));
                Assert.That(tracer.RelatedEventNames, Is.Empty);
            }
        }
#endif
    }
}
