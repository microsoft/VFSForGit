using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace GVFS.Common.Git
{
    public enum PackValidationStatus
    {
        Valid,
        Malformed,
        Unsupported,
    }

    public sealed class PackFileMetadata
    {
        internal PackFileMetadata(long length, uint objectCount, byte[] checksum, bool checksumVerified)
        {
            this.Length = length;
            this.ObjectCount = objectCount;
            this.Checksum = checksum;
            this.ChecksumVerified = checksumVerified;
        }

        public long Length { get; }
        public uint ObjectCount { get; }
        public ReadOnlyMemory<byte> Checksum { get; }
        public bool ChecksumVerified { get; }
    }

    public sealed class PackFileValidationResult
    {
        internal PackFileValidationResult(PackValidationStatus status, string error, PackFileMetadata metadata = null)
        {
            this.Status = status;
            this.Error = error;
            this.Metadata = metadata;
        }

        public PackValidationStatus Status { get; }
        public string Error { get; }
        public PackFileMetadata Metadata { get; }
    }

    /// <summary>
    /// Checks SHA-1 pack headers, lengths, and trailer hashes. It does not derive object mappings or verify CRCs.
    /// I/O and cancellation exceptions propagate. The caller owns the seekable stream and its file identity.
    /// </summary>
    public static class PackFileValidator
    {
        public static PackFileValidationResult ReadMetadata(Stream stream, CancellationToken cancellationToken = default)
        {
            return Validate(stream, verifyChecksum: false, cancellationToken);
        }

        public static PackFileValidationResult Validate(Stream stream, bool verifyChecksum = true, CancellationToken cancellationToken = default)
        {
            PackValidationIO.RequireSeekable(stream);
            long originalPosition = stream.Position;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                long length = stream.Length;
                if (length < 32)
                {
                    return new PackFileValidationResult(PackValidationStatus.Malformed, "The pack is shorter than its header and trailer.");
                }

                stream.Position = 0;
                byte[] header = PackValidationIO.ReadBytes(stream, 12);
                if (!header.AsSpan(0, 4).SequenceEqual("PACK"u8))
                {
                    return new PackFileValidationResult(PackValidationStatus.Malformed, "Invalid pack signature.");
                }

                uint version = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
                if (version != 2 && version != 3)
                {
                    return new PackFileValidationResult(PackValidationStatus.Unsupported, $"Unsupported pack version {version}.");
                }

                uint count = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
                if ((count == 0 && length != 32) || count > length - 32)
                {
                    return new PackFileValidationResult(PackValidationStatus.Malformed, "The pack object count does not fit its length.");
                }

                stream.Position = length - 20;
                byte[] checksum = PackValidationIO.ReadBytes(stream, 20);
                if (verifyChecksum && !PackValidationIO.HashPrefix(stream, length - 20, cancellationToken).AsSpan().SequenceEqual(checksum))
                {
                    return new PackFileValidationResult(PackValidationStatus.Malformed, "The pack trailer checksum does not match.");
                }

                return new PackFileValidationResult(
                    PackValidationStatus.Valid, null, new PackFileMetadata(length, count, checksum, verifyChecksum));
            }
            catch (PackValidationIO.IncompleteDataException)
            {
                return new PackFileValidationResult(PackValidationStatus.Malformed, "The pack ends before its declared tables or trailer.");
            }
            finally
            {
                stream.Position = originalPosition;
            }
        }
    }

    internal static class PackValidationIO
    {
        public static void RequireSeekable(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Validation requires a readable, seekable stream.", nameof(stream));
            }
        }

        public static byte[] ReadBytes(Stream stream, int count)
        {
            byte[] bytes = new byte[count];
            ReadExactly(stream, bytes);
            return bytes;
        }

        public static void ReadExactly(Stream stream, Span<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                int received = stream.Read(bytes);
                if (received == 0)
                {
                    throw new IncompleteDataException();
                }

                bytes = bytes.Slice(received);
            }
        }

        public static byte[] HashPrefix(Stream stream, long length, CancellationToken cancellationToken)
        {
            stream.Position = 0;
            using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
            {
                byte[] buffer = new byte[64 * 1024];
                while (length > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(length, buffer.Length);
                    ReadExactly(stream, buffer.AsSpan(0, count));
                    hash.AppendData(buffer, 0, count);
                    length -= count;
                }

                return hash.GetHashAndReset();
            }
        }

        internal sealed class IncompleteDataException : Exception
        {
        }
    }
}
