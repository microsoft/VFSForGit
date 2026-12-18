using GVFS.Common.Tracing;
using GVFS.Platform.Windows;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace GVFS.Service.Updates
{
    internal static class UpdateSignatureVerifier
    {
        internal static void Verify(string path, FileStream file, ITracer tracer)
        {
#if DEBUG
            DebugUpdateTestMode.Verify(path, file, tracer, DebugUpdateTestMode.ReadMachineOptIn);
#else
            VerifyProduction(path, file);
#endif
        }

        internal static void VerifyProduction(string path, FileStream file)
        {
            using (X509Certificate2 certificate = AuthenticodeVerifier.Verify(path, file.SafeFileHandle))
            {
                if (!AuthenticodeVerifier.IsMicrosoftPublisher(certificate))
                {
                    throw new CryptographicException("The verified package publisher is not Microsoft Corporation.");
                }
            }
        }
    }
}
