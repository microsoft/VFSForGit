using Microsoft.Win32.SafeHandles;
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace GVFS.Platform.Windows
{
    public static class AuthenticodeVerifier
    {
        private static readonly Guid VerifyAction = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        public static X509Certificate2 Verify(string path, SafeFileHandle file)
        {
            ArgumentNullException.ThrowIfNull(path);
            ArgumentNullException.ThrowIfNull(file);
            if (file.IsInvalid || file.IsClosed)
            {
                throw new ArgumentException("An open file handle is required.", nameof(file));
            }

            IntPtr pathPointer = Marshal.StringToCoTaskMemUni(path);
            IntPtr filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
            TrustData data = default;
            Guid action = VerifyAction;
            bool addedReference = false;
            try
            {
                file.DangerousAddRef(ref addedReference);
                TrustFile info = new TrustFile
                {
                    Size = (uint)Marshal.SizeOf<TrustFile>(),
                    Path = pathPointer,
                    File = file.DangerousGetHandle(),
                };
                Marshal.StructureToPtr(info, filePointer, false);
                data = new TrustData
                {
                    Size = (uint)Marshal.SizeOf<TrustData>(),
                    UIChoice = 2,
                    RevocationChecks = 1,
                    UnionChoice = 1,
                    File = filePointer,
                    StateAction = 1,
                    // Check revocation for the chain except the root; reject
                    // obsolete digest algorithms. Do not permit offline fallback.
                    ProviderFlags = 0x80 | 0x2000,
                };
                int result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                if (result != 0)
                {
                    throw new CryptographicException($"Authenticode verification failed for '{path}' (0x{result:X8}).");
                }

                IntPtr provider = WTHelperProvDataFromStateData(data.StateData);
                IntPtr signerPointer = provider == IntPtr.Zero
                    ? IntPtr.Zero
                    : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                if (signerPointer == IntPtr.Zero)
                {
                    throw new CryptographicException("The verified file has no signer.");
                }

                ProviderSigner signer = Marshal.PtrToStructure<ProviderSigner>(signerPointer);
                if (signer.CertificateCount == 0 || signer.Certificates == IntPtr.Zero)
                {
                    throw new CryptographicException("The verified signer has no certificate.");
                }

                ProviderCertificate providerCertificate = Marshal.PtrToStructure<ProviderCertificate>(signer.Certificates);
                if (providerCertificate.Certificate == IntPtr.Zero)
                {
                    throw new CryptographicException("The verified signer certificate context is absent.");
                }

                CertificateContext certificate = Marshal.PtrToStructure<CertificateContext>(providerCertificate.Certificate);
                if (certificate.Encoded == IntPtr.Zero || certificate.EncodedSize == 0 || certificate.EncodedSize > 1024 * 1024)
                {
                    throw new CryptographicException("The verified signer certificate is invalid.");
                }

                byte[] encoded = new byte[certificate.EncodedSize];
                Marshal.Copy(certificate.Encoded, encoded, 0, encoded.Length);
                return X509CertificateLoader.LoadCertificate(encoded);
            }
            finally
            {
                if (data.StateData != IntPtr.Zero)
                {
                    data.StateAction = 2;
                    WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                }

                if (addedReference)
                {
                    file.DangerousRelease();
                }

                Marshal.FreeHGlobal(filePointer);
                Marshal.FreeCoTaskMem(pathPointer);
            }
        }

        public static bool IsMicrosoftPublisher(X509Certificate2 certificate)
        {
            ArgumentNullException.ThrowIfNull(certificate);
            return HasSingleSubjectValue(certificate, "2.5.4.3", "Microsoft Corporation") &&
                HasSingleSubjectValue(certificate, "2.5.4.10", "Microsoft Corporation") &&
                HasSingleSubjectValue(certificate, "2.5.4.6", "US");
        }

        private static bool HasSingleSubjectValue(X509Certificate2 certificate, string oid, string expected)
        {
            int matches = 0;
            foreach (X500RelativeDistinguishedName name in certificate.SubjectName.EnumerateRelativeDistinguishedNames())
            {
                if (name.HasMultipleElements)
                {
                    return false;
                }

                if (name.GetSingleElementType().Value == oid)
                {
                    if (!string.Equals(name.GetSingleElementValue(), expected, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    ++matches;
                }
            }

            return matches == 1;
        }

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvSignerFromChain(
            IntPtr provider, uint signerIndex, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

        [StructLayout(LayoutKind.Sequential)]
        private struct TrustFile
        {
            public uint Size;
            public IntPtr Path;
            public IntPtr File;
            public IntPtr KnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData
        {
            public uint Size;
            public IntPtr Policy;
            public IntPtr SIP;
            public uint UIChoice;
            public uint RevocationChecks;
            public uint UnionChoice;
            public IntPtr File;
            public uint StateAction;
            public IntPtr StateData;
            public IntPtr URL;
            public uint ProviderFlags;
            public uint UIContext;
            public IntPtr SignatureSettings;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProviderSigner
        {
            public uint Size;
            public System.Runtime.InteropServices.ComTypes.FILETIME VerifyAsOf;
            public uint CertificateCount;
            public IntPtr Certificates;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProviderCertificate
        {
            public uint Size;
            public IntPtr Certificate;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CertificateContext
        {
            public uint Encoding;
            public IntPtr Encoded;
            public uint EncodedSize;
        }
    }
}
