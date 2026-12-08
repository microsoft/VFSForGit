using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace GVFS.Platform.Windows
{
    public static class AuthenticodeVerifier
    {
        private const uint NoUserInterface = 2;
        private const uint RevokeWholeChain = 1;
        private const uint FileChoice = 1;
        private const uint VerifyState = 1;
        private const uint CloseState = 2;
        private const uint RevocationChainExcludeRoot = 0x80;
        private const uint DisableMD2MD4 = 0x2000;
        private const uint RevocationStatusUnknown = 0x40;
        private const uint CertificateRevoked = 0x4;
        private const uint OfflineRevocation = 0x01000000;
        private const uint CheckMicrosoftApplicationRoot = 0x00020000;
        private const uint DisableMicrosoftFlightRoot = 0x00040000;
        private const int MicrosoftRootPolicy = 7;
        private const int MaximumCertificateBytes = 1024 * 1024;
        private const string CommonNameOid = "2.5.4.3";
        private const string OrganizationOid = "2.5.4.10";
        private const string CountryOid = "2.5.4.6";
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
                    UIChoice = NoUserInterface,
                    RevocationChecks = RevokeWholeChain,
                    UnionChoice = FileChoice,
                    File = filePointer,
                    StateAction = VerifyState,
                    ProviderFlags = RevocationChainExcludeRoot | DisableMD2MD4,
                };
                int result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                if (result != 0)
                {
                    throw new AuthenticodeVerificationException($"Authenticode verification failed for '{path}'", result);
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

                VerifyMicrosoftChain(signer.ChainContext);
                VerifyCounterSignerStatuses(signer.CounterSignerCount, index =>
                {
                    IntPtr counterPointer = WTHelperGetProvSignerFromChain(provider, 0, true, index);
                    if (counterPointer == IntPtr.Zero)
                    {
                        throw new AuthenticodeVerificationException(
                            "The timestamp signer revocation status is unavailable", unchecked((int)0x800B010E));
                    }

                    ProviderSigner counter = Marshal.PtrToStructure<ProviderSigner>(counterPointer);
                    if (counter.ChainContext == IntPtr.Zero)
                    {
                        throw new AuthenticodeVerificationException(
                            "The timestamp signer revocation status is unavailable", unchecked((int)0x800B010E));
                    }

                    return Marshal.PtrToStructure<ChainStatus>(counter.ChainContext).ErrorStatus;
                });
                ProviderCertificate providerCertificate = Marshal.PtrToStructure<ProviderCertificate>(signer.Certificates);
                if (providerCertificate.Certificate == IntPtr.Zero)
                {
                    throw new CryptographicException("The verified signer certificate context is absent.");
                }

                CertificateContext certificate = Marshal.PtrToStructure<CertificateContext>(providerCertificate.Certificate);
                if (certificate.Encoded == IntPtr.Zero || certificate.EncodedSize == 0 || certificate.EncodedSize > MaximumCertificateBytes)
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
                    data.StateAction = CloseState;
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
            return HasSingleSubjectValue(certificate, CommonNameOid, "Microsoft Corporation") &&
                HasSingleSubjectValue(certificate, OrganizationOid, "Microsoft Corporation") &&
                HasSingleSubjectValue(certificate, CountryOid, "US");
        }

        internal static void VerifyMicrosoftChain(IntPtr chainContext)
        {
            if (chainContext == IntPtr.Zero)
            {
                throw new CryptographicException("The verified signer has no certificate chain context.");
            }

            ChainStatus chain = Marshal.PtrToStructure<ChainStatus>(chainContext);
            VerifyRevocationStatus(chain.ErrorStatus);
            ChainPolicyParameters parameters = new ChainPolicyParameters
            {
                Size = (uint)Marshal.SizeOf<ChainPolicyParameters>(),
                Flags = DisableMicrosoftFlightRoot,
            };
            ChainPolicyStatus status = new ChainPolicyStatus { Size = (uint)Marshal.SizeOf<ChainPolicyStatus>() };
            if (!CertVerifyCertificateChainPolicy(new IntPtr(MicrosoftRootPolicy), chainContext, ref parameters, ref status))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not verify Microsoft root policy.");
            }

            if (status.Error != 0)
            {
                // Include the production application root, never Microsoft test roots.
                parameters.Flags |= CheckMicrosoftApplicationRoot;
                if (!CertVerifyCertificateChainPolicy(new IntPtr(MicrosoftRootPolicy), chainContext, ref parameters, ref status))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not verify Microsoft application-root policy.");
                }

                if (status.Error != 0)
                {
                    throw new AuthenticodeVerificationException("The signer does not chain to a Microsoft production root", unchecked((int)status.Error));
                }
            }
        }

        internal static void VerifyRevocationStatus(uint status)
        {
            if ((status & CertificateRevoked) != 0)
            {
                throw new AuthenticodeVerificationException("The signing certificate is revoked", unchecked((int)0x800B010C));
            }

            if ((status & (RevocationStatusUnknown | OfflineRevocation)) != 0)
            {
                throw new AuthenticodeVerificationException(
                    "Certificate revocation status is unavailable. Restore access to the revocation service, then retry",
                    unchecked((int)0x800B010E));
            }
        }

        internal static void VerifyCounterSignerStatuses(uint count, Func<uint, uint> readStatus)
        {
            ArgumentNullException.ThrowIfNull(readStatus);
            for (uint index = 0; index < count; ++index)
            {
                VerifyRevocationStatus(readStatus(index));
            }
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

        [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CertVerifyCertificateChainPolicy(
            IntPtr policy, IntPtr chain, ref ChainPolicyParameters parameters, ref ChainPolicyStatus status);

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
            public uint SignerType;
            public IntPtr Signer;
            public uint Error;
            public uint CounterSignerCount;
            public IntPtr CounterSigners;
            public IntPtr ChainContext;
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

        [StructLayout(LayoutKind.Sequential)]
        private struct ChainStatus
        {
            public uint Size;
            public uint ErrorStatus;
            public uint InfoStatus;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ChainPolicyParameters
        {
            public uint Size;
            public uint Flags;
            public IntPtr Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ChainPolicyStatus
        {
            public uint Size;
            public uint Error;
            public int ChainIndex;
            public int ElementIndex;
            public IntPtr Extra;
        }
    }

    public sealed class AuthenticodeVerificationException : CryptographicException
    {
        internal AuthenticodeVerificationException(string message, int trustError)
            : base($"{message} (0x{trustError:X8}).")
        {
            this.TrustError = trustError;
            this.HResult = trustError;
        }

        public int TrustError { get; }
        public bool IsRetryable => this.TrustError == unchecked((int)0x800B010E) ||
            this.TrustError == unchecked((int)0x80092013);
    }
}
