using GVFS.Service;
using GVFS.Service.Updates;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.IO;
using System.Security.Cryptography;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class UpdatePayloadTests
    {
        private string directory;
        private string version;

        [SetUp]
        public void SetUp()
        {
            this.directory = Path.Combine(AppContext.BaseDirectory, "UpdatePayloadTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.directory);
            this.version = InstallLayout.GetBinaryVersion(typeof(Program).Assembly.Location);
            foreach (string file in WindowsUpdateOperations.SignedExecutables)
            {
                File.Copy(typeof(Program).Assembly.Location, Path.Combine(this.directory, file));
            }
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(this.directory, true);
        }

        [Test]
        public void MissingNativeHookRejectsOtherwiseCompletePayload()
        {
            File.Delete(Path.Combine(this.directory, "GVFS.ReadObjectHook.exe"));
            Assert.Throws<IOException>(() => WindowsUpdateOperations.VerifyPayload(this.directory, this.version, (_, _) => { }));
        }

        [Test]
        public void IncorrectFixedVersionRejectsPayload()
        {
            Assert.Throws<InvalidDataException>(() => WindowsUpdateOperations.VerifyPayload(
                this.directory, "65535.65535.65535.65535", (_, _) => { }));
        }

        [Test]
        public void SignatureFailureInNativeHookRejectsPayload()
        {
            Assert.Throws<CryptographicException>(() => WindowsUpdateOperations.VerifyPayload(
                this.directory, this.version, (path, _) =>
                {
                    if (Path.GetFileName(path) == "GVFS.VirtualFileSystemHook.exe")
                    {
                        throw new CryptographicException("Untrusted native hook.");
                    }
                }));
        }

        [Test]
        public void RealTrustVerifierRejectsUnsignedPayload()
        {
            Assert.Throws<GVFS.Platform.Windows.AuthenticodeVerificationException>(() => WindowsUpdateOperations.VerifyPayload(
                this.directory, this.version, UpdateSignatureVerifier.VerifyProduction));
        }

#if DEBUG
        [Test]
        public void DebugOptInVerifiesEveryPayloadFileVersionAndWarnsForEachSignature()
        {
            using (MockTracer tracer = new MockTracer())
            {
                WindowsUpdateOperations.VerifyPayload(
                    this.directory, this.version,
                    (path, file) => DebugUpdateTestMode.Verify(path, file, tracer, () => 1));
                Assert.That(tracer.RelatedEventNames, Has.Count.EqualTo(WindowsUpdateOperations.SignedExecutables.Length));
                foreach (string name in WindowsUpdateOperations.SignedExecutables)
                {
                    Assert.That(tracer.RelatedEventMetadata, Has.One.Matches<GVFS.Common.Tracing.EventMetadata>(
                        metadata => (string)metadata["Path"] == Path.Combine(this.directory, name)));
                }
            }
        }

        [Test]
        public void DebugOptInStillRejectsIncorrectPayloadVersion()
        {
            using (MockTracer tracer = new MockTracer())
            {
                Assert.Throws<InvalidDataException>(() => WindowsUpdateOperations.VerifyPayload(
                    this.directory, "65535.65535.65535.65535",
                    (path, file) => DebugUpdateTestMode.Verify(path, file, tracer, () => 1)));
            }
        }
#endif
    }
}
