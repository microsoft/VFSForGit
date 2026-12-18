using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace GVFS.Common.Git
{
    public enum PackIndexValidationLevel
    {
        Envelope,
        Structural,
        Checksum,
    }

    public sealed class PackIndexValidationResult
    {
        internal PackIndexValidationResult(
            PackValidationStatus status, PackIndexValidationLevel level, string error, uint objectCount = 0,
            byte[] packChecksum = null, bool? expectedPackChecksumVerified = null)
        {
            this.Status = status;
            this.Level = level;
            this.Error = error;
            this.ObjectCount = objectCount;
            this.PackChecksum = packChecksum ?? Array.Empty<byte>();
            this.ExpectedPackChecksumVerified = expectedPackChecksumVerified;
        }

        public PackValidationStatus Status { get; }
        public PackIndexValidationLevel Level { get; }
        public string Error { get; }
        public uint ObjectCount { get; }
        public ReadOnlyMemory<byte> PackChecksum { get; }
        public bool? ExpectedPackChecksumVerified { get; }
    }

    /// <summary>
    /// Checks SHA-1 v2 indexes without changing the stream. Unknown signatures are not interpreted as v1.
    /// Envelope uses bounded reads. Structural and Checksum use linear work and bounded memory.
    /// Expected pack metadata is optional; its ChecksumVerified property states the pack's separate assurance.
    /// OID order is nondecreasing. Normal Git index generation can retain duplicate packed objects.
    /// The result labels index checks separately from ExpectedPackChecksumVerified.
    /// I/O exceptions propagate. These checks do not establish object mappings or CRC correctness.
    /// </summary>
    public static class PackIndexValidator
    {
        private const int HeaderAndFanoutSize = 1032;
        private const int TrailerSize = 40;
        private const int ObjectEntrySize = 28;

        public static PackIndexValidationResult Validate(
            Stream stream,
            PackIndexValidationLevel level = PackIndexValidationLevel.Checksum,
            PackFileMetadata expectedPack = null,
            CancellationToken cancellationToken = default)
        {
            PackValidationIO.RequireSeekable(stream);
            if (!Enum.IsDefined(level))
            {
                throw new ArgumentOutOfRangeException(nameof(level));
            }

            long originalPosition = stream.Position;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                long length = stream.Length;
                if (length < 8)
                {
                    return Invalid(level, "The index header is incomplete.");
                }

                stream.Position = 0;
                byte[] header = PackValidationIO.ReadBytes(stream, 8);
                if (BinaryPrimitives.ReadUInt32BigEndian(header) != 0xff744f63
                    || BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)) != 2)
                {
                    return new PackIndexValidationResult(PackValidationStatus.Unsupported, level, "Unsupported pack index signature or version.");
                }

                if (length < HeaderAndFanoutSize + TrailerSize)
                {
                    return Invalid(level, "The index fanout or trailer is incomplete.");
                }

                uint[] fanout = new uint[256];
                byte[] table = PackValidationIO.ReadBytes(stream, 1024);
                uint previous = 0;
                for (int i = 0; i < fanout.Length; i++)
                {
                    fanout[i] = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(i * 4));
                    if (fanout[i] < previous)
                    {
                        return Invalid(level, "The index fanout is not monotonic.");
                    }

                    previous = fanout[i];
                }

                uint count = fanout[255];
                long minimumLength = HeaderAndFanoutSize + ((long)ObjectEntrySize * count) + TrailerSize;
                long largeTableBytes = length - minimumLength;
                if (largeTableBytes < 0 || largeTableBytes % 8 != 0 || largeTableBytes / 8 > count
                    || largeTableBytes / 8 > 0x80000000L)
                {
                    return Invalid(level, "The index length does not match its tables.");
                }

                long largeCount = largeTableBytes / 8;
                stream.Position = length - TrailerSize;
                byte[] packChecksum = PackValidationIO.ReadBytes(stream, 20);
                byte[] indexChecksum = PackValidationIO.ReadBytes(stream, 20);
                if (expectedPack != null
                    && (count != expectedPack.ObjectCount || !packChecksum.AsSpan().SequenceEqual(expectedPack.Checksum.Span)))
                {
                    return Invalid(level, "The index does not match the pack count or checksum.");
                }

                if (level >= PackIndexValidationLevel.Structural)
                {
                    string error = ValidateTables(stream, fanout, count, largeCount, expectedPack, cancellationToken);
                    if (error != null)
                    {
                        return Invalid(level, error);
                    }
                }

                if (level == PackIndexValidationLevel.Checksum
                    && !PackValidationIO.HashPrefix(stream, length - 20, cancellationToken).AsSpan().SequenceEqual(indexChecksum))
                {
                    return Invalid(level, "The index checksum does not match.");
                }

                return new PackIndexValidationResult(
                    PackValidationStatus.Valid, level, null, count, packChecksum, expectedPack?.ChecksumVerified);
            }
            catch (PackValidationIO.IncompleteDataException)
            {
                return Invalid(level, "The index ends before its declared tables or trailer.");
            }
            finally
            {
                stream.Position = originalPosition;
            }
        }

        private static string ValidateTables(
            Stream stream, uint[] fanout, uint count, long largeCount, PackFileMetadata pack, CancellationToken cancellationToken)
        {
            stream.Position = HeaderAndFanoutSize;
            Span<byte> oid = stackalloc byte[20];
            Span<byte> previousOid = stackalloc byte[20];
            int bucket = 0;
            for (long i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackValidationIO.ReadExactly(stream, oid);
                if (i > 0 && oid.SequenceCompareTo(previousOid) < 0)
                {
                    return "The index object IDs are not sorted.";
                }

                while (bucket < oid[0])
                {
                    if (fanout[bucket++] != i)
                    {
                        return "The index fanout does not match its object IDs.";
                    }
                }

                oid.CopyTo(previousOid);
            }

            while (bucket < fanout.Length)
            {
                if (fanout[bucket++] != count)
                {
                    return "The index fanout does not match its object IDs.";
                }
            }

            long offsetTable = HeaderAndFanoutSize + (24L * count);
            stream.Position = offsetTable;
            Span<byte> offsetBytes = stackalloc byte[8];
            long references = 0;
            for (long i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackValidationIO.ReadExactly(stream, offsetBytes.Slice(0, 4));
                uint offset = BinaryPrimitives.ReadUInt32BigEndian(offsetBytes);
                if ((offset & 0x80000000) != 0)
                {
                    uint reference = offset & 0x7fffffff;
                    if (reference >= largeCount)
                    {
                        return "The index large-offset reference is outside its table.";
                    }

                    references++;
                }
                else if (!IsPackOffset(offset, pack))
                {
                    return "The index offset is outside the pack.";
                }
            }

            if (references != largeCount)
            {
                return "The index length does not match its large-offset references.";
            }

            for (long i = 0; i < largeCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackValidationIO.ReadExactly(stream, offsetBytes);
                ulong offset = BinaryPrimitives.ReadUInt64BigEndian(offsetBytes);
                if (offset > long.MaxValue || !IsPackOffset((long)offset, pack))
                {
                    return "The index large offset is outside the pack.";
                }
            }

            return null;
        }

        private static bool IsPackOffset(long offset, PackFileMetadata pack)
        {
            return offset >= 12 && (pack == null || offset < pack.Length - 20);
        }

        private static PackIndexValidationResult Invalid(PackIndexValidationLevel level, string error)
        {
            return new PackIndexValidationResult(PackValidationStatus.Malformed, level, error);
        }
    }
}
