using GVFS.Common.Git;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.UnitTests.Prefetch
{
    [TestFixture]
    public class PackValidationTests
    {
        [TestCase(0, false)]
        [TestCase(3, false)]
        [TestCase(3, true)]
        public void AcceptsMatchingPackAndIndex(int count, bool largeOffsets)
        {
            PackTestData data = PackTestData.Create(count, largeOffsets);
            using MemoryStream pack = new MemoryStream(data.Pack);
            using MemoryStream index = new MemoryStream(data.Index);
            pack.Position = 1;
            index.Position = 1;

            PackFileValidationResult packResult = PackFileValidator.Validate(pack);
            Assert.That(packResult.Status, Is.EqualTo(PackValidationStatus.Valid));
            Assert.That(packResult.Metadata.ChecksumVerified, Is.True);
            Assert.That(PackIndexValidator.Validate(index, expectedPack: packResult.Metadata).Status, Is.EqualTo(PackValidationStatus.Valid));
            Assert.That(pack.Position, Is.EqualTo(1));
            Assert.That(index.Position, Is.EqualTo(1));
        }

        [TestCase("signature")]
        [TestCase("count")]
        [TestCase("checksum")]
        [TestCase("truncated")]
        [TestCase("tail")]
        public void RejectsInvalidPack(string damage)
        {
            byte[] bytes = PackTestData.Create().Pack;
            switch (damage)
            {
                case "signature": bytes[0] = 0; break;
                case "count": PackTestData.SetUInt32(bytes, 8, uint.MaxValue); PackTestData.Resign(bytes); break;
                case "checksum": bytes[12] ^= 1; break;
                case "truncated": bytes = bytes.Take(bytes.Length - 1).ToArray(); break;
                case "tail": bytes = bytes.Concat(new byte[1]).ToArray(); break;
            }

            using MemoryStream pack = new MemoryStream(bytes);
            Assert.That(PackFileValidator.Validate(pack).Status, Is.EqualTo(PackValidationStatus.Malformed));
        }

        [TestCase(1U, PackValidationStatus.Unsupported)]
        [TestCase(3U, PackValidationStatus.Valid)]
        public void HandlesExplicitPackVersions(uint version, PackValidationStatus status)
        {
            byte[] bytes = PackTestData.Create().Pack;
            PackTestData.SetUInt32(bytes, 4, version);
            PackTestData.Resign(bytes);
            using MemoryStream pack = new MemoryStream(bytes);
            Assert.That(PackFileValidator.Validate(pack).Status, Is.EqualTo(status));
        }

        [TestCase("fanout-order")]
        [TestCase("fanout-bucket")]
        [TestCase("huge-count")]
        [TestCase("oid-order")]
        [TestCase("offset-header")]
        [TestCase("offset-trailer")]
        [TestCase("large-reference")]
        [TestCase("unused-large-table")]
        [TestCase("index-checksum")]
        [TestCase("pack-association")]
        [TestCase("count-association")]
        [TestCase("truncated")]
        [TestCase("tail")]
        public void RejectsMalformedIndex(string damage)
        {
            PackTestData data = PackTestData.Create();
            byte[] bytes = data.Index;
            switch (damage)
            {
                case "fanout-order": PackTestData.SetUInt32(bytes, 8, uint.MaxValue); break;
                case "fanout-bucket":
                    for (int i = 0; i < 256; i++) PackTestData.SetUInt32(bytes, 8 + (i * 4), 3);
                    break;
                case "huge-count": PackTestData.SetUInt32(bytes, 1028, uint.MaxValue); break;
                case "oid-order":
                    for (int i = 0; i < 3; i++)
                    {
                        bytes.AsSpan(1032 + (20 * i), 20).Fill(127);
                        bytes[1051 + (20 * i)] = (byte)(3 - i);
                    }
                    for (int i = 0; i < 256; i++) PackTestData.SetUInt32(bytes, 8 + (i * 4), i < 127 ? 0U : 3U);
                    break;
                case "offset-header": PackTestData.SetUInt32(bytes, 1032 + (24 * 3), 0); break;
                case "offset-trailer": PackTestData.SetUInt32(bytes, 1032 + (24 * 3), (uint)data.Pack.Length - 20); break;
                case "large-reference": PackTestData.SetUInt32(bytes, 1032 + (24 * 3), 0x80000000); break;
                case "unused-large-table": bytes = bytes.Take(bytes.Length - 40).Concat(new byte[8]).Concat(bytes.Skip(bytes.Length - 40)).ToArray(); break;
                case "index-checksum": bytes[bytes.Length - 1] ^= 1; break;
                case "pack-association": bytes[bytes.Length - 40] ^= 1; break;
                case "count-association":
                    PackTestData.SetUInt32(data.Pack, 8, 2);
                    PackTestData.Resign(data.Pack);
                    data.Pack.AsSpan(data.Pack.Length - 20).CopyTo(bytes.AsSpan(bytes.Length - 40));
                    break;
                case "truncated": bytes = bytes.Take(bytes.Length - 1).ToArray(); break;
                case "tail": bytes = bytes.Concat(new byte[1]).ToArray(); break;
            }

            if (damage != "index-checksum") PackTestData.Resign(bytes);
            using MemoryStream pack = new MemoryStream(data.Pack);
            using MemoryStream index = new MemoryStream(bytes);
            Assert.That(PackIndexValidator.Validate(index, expectedPack: PackFileValidator.Validate(pack).Metadata).Status,
                Is.EqualTo(PackValidationStatus.Malformed));
        }

        [Test]
        public void AcceptsNondecreasingIdsForDuplicatePackedObjects()
        {
            PackTestData data = PackTestData.Create(3, duplicateObjects: true);
            using MemoryStream pack = new MemoryStream(data.Pack);
            using MemoryStream index = new MemoryStream(data.Index);
            Assert.That(PackIndexValidator.Validate(index, expectedPack: PackFileValidator.Validate(pack).Metadata).Status,
                Is.EqualTo(PackValidationStatus.Valid));
        }

        [Test]
        public void ChecksEveryLargeOffsetEvenWhenReferencesRepeat()
        {
            PackTestData data = PackTestData.Create(2, largeOffsets: true);
            PackTestData.SetUInt32(data.Index, 1032 + (24 * 2) + 4, 0x80000000);
            data.Index.AsSpan(1032 + (28 * 2) + 8, 8).Fill(255);
            PackTestData.Resign(data.Index);
            using MemoryStream pack = new MemoryStream(data.Pack);
            using MemoryStream index = new MemoryStream(data.Index);
            PackIndexValidationResult result = PackIndexValidator.Validate(index, expectedPack: PackFileValidator.Validate(pack).Metadata);
            Assert.That(result.Status, Is.EqualTo(PackValidationStatus.Malformed));
            Assert.That(result.Error, Does.Contain("large offset is outside"));
        }

        [Test]
        public void EnvelopeRejectsUnaddressableLargeTablesWithBoundedReads()
        {
            using SparseIndexStream stream = new SparseIndexStream(0x80000001, 0x80000001);
            Assert.That(PackIndexValidator.Validate(stream, PackIndexValidationLevel.Envelope).Status,
                Is.EqualTo(PackValidationStatus.Malformed));
            Assert.That(stream.BytesRead, Is.EqualTo(1032));
        }

        [TestCase(0)]
        [TestCase(4)]
        public void DoesNotGuessLegacyIndexesFromUnknownHeaders(int byteOffset)
        {
            byte[] bytes = PackTestData.Create().Index;
            bytes[byteOffset] ^= 1;
            using MemoryStream stream = new MemoryStream(bytes);
            Assert.That(PackIndexValidator.Validate(stream).Status, Is.EqualTo(PackValidationStatus.Unsupported));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RejectsOutOfBoundsLargeOffset(bool exceedsSignedLength)
        {
            PackTestData data = PackTestData.Create(3, largeOffsets: true);
            int largeTable = 1032 + (28 * 3);
            data.Index.AsSpan(largeTable, 8).Fill(exceedsSignedLength ? (byte)255 : (byte)0);
            PackTestData.Resign(data.Index);
            using MemoryStream pack = new MemoryStream(data.Pack);
            using MemoryStream index = new MemoryStream(data.Index);
            Assert.That(PackIndexValidator.Validate(index, expectedPack: PackFileValidator.ReadMetadata(pack).Metadata).Status,
                Is.EqualTo(PackValidationStatus.Malformed));
        }

        [Test]
        public void EnvelopeDoesNotClaimStructuralOrChecksumAssurance()
        {
            PackTestData data = PackTestData.Create(50);
            data.Index[1032] = 255;
            using CountingStream stream = new CountingStream(data.Index);
            PackIndexValidationResult envelope = PackIndexValidator.Validate(stream, PackIndexValidationLevel.Envelope);
            Assert.That(envelope.Status, Is.EqualTo(PackValidationStatus.Valid));
            Assert.That(envelope.Level, Is.EqualTo(PackIndexValidationLevel.Envelope));
            Assert.That(stream.BytesRead, Is.EqualTo(1072));
            Assert.That(PackIndexValidator.Validate(stream, PackIndexValidationLevel.Structural).Status, Is.EqualTo(PackValidationStatus.Malformed));
        }

        [Test]
        public void MetadataDoesNotClaimPackHashVerification()
        {
            byte[] bytes = PackTestData.Create().Pack;
            bytes[12] ^= 1;
            using CountingStream stream = new CountingStream(bytes);
            PackFileValidationResult metadata = PackFileValidator.ReadMetadata(stream);
            Assert.That(metadata.Status, Is.EqualTo(PackValidationStatus.Valid));
            Assert.That(metadata.Metadata.ChecksumVerified, Is.False);
            Assert.That(stream.BytesRead, Is.EqualTo(32));
            Assert.That(PackFileValidator.Validate(stream).Status, Is.EqualTo(PackValidationStatus.Malformed));
        }

        [Test]
        public void StandaloneIndexChecksDoNotRequireAPack()
        {
            using MemoryStream stream = new MemoryStream(PackTestData.Create().Index);
            Assert.That(PackIndexValidator.Validate(stream).Status, Is.EqualTo(PackValidationStatus.Valid));
        }

        [Test]
        public void IndexResultKeepsPackHashAssuranceSeparate()
        {
            PackTestData data = PackTestData.Create();
            using MemoryStream pack = new MemoryStream(data.Pack);
            using MemoryStream index = new MemoryStream(data.Index);
            PackIndexValidationResult result = PackIndexValidator.Validate(index, expectedPack: PackFileValidator.ReadMetadata(pack).Metadata);
            Assert.That(result.Status, Is.EqualTo(PackValidationStatus.Valid));
            Assert.That(result.Level, Is.EqualTo(PackIndexValidationLevel.Checksum));
            Assert.That(result.ExpectedPackChecksumVerified, Is.False);
            Assert.That(PackIndexValidator.Validate(index, expectedPack: PackFileValidator.Validate(pack).Metadata).ExpectedPackChecksumVerified, Is.True);
            Assert.That(PackIndexValidator.Validate(index).ExpectedPackChecksumVerified, Is.Null);
        }

        [Test]
        public void IoAndCancellationRemainDistinctFromInvalidData()
        {
            using CountingStream stream = new CountingStream(PackTestData.Create().Index) { FailReads = true };
            Assert.Throws<IOException>(() => PackIndexValidator.Validate(stream));
            Assert.Throws<IOException>(() => PackFileValidator.Validate(stream));
            Assert.Throws<OperationCanceledException>(() => PackIndexValidator.Validate(stream, cancellationToken: new CancellationToken(true)));
            Assert.Throws<OperationCanceledException>(() => PackFileValidator.Validate(stream, cancellationToken: new CancellationToken(true)));
        }

        private sealed class CountingStream : MemoryStream
        {
            public CountingStream(byte[] bytes) : base(bytes) { }
            public int BytesRead { get; private set; }
            public bool FailReads { get; set; }

            public override int Read(Span<byte> buffer)
            {
                if (this.FailReads) throw new IOException("injected read failure");
                int received = base.Read(buffer);
                this.BytesRead += received;
                return received;
            }
        }

        private sealed class SparseIndexStream : Stream
            {
                private readonly byte[] header = new byte[1032];
                private long position;

                public SparseIndexStream(uint count, long largeCount)
                {
                    PackTestData.SetUInt32(this.header, 0, 0xff744f63);
                    PackTestData.SetUInt32(this.header, 4, 2);
                    for (int i = 0; i < 256; i++) PackTestData.SetUInt32(this.header, 8 + (i * 4), count);
                    this.Length = checked(1072 + (28L * count) + (8 * largeCount));
                }

                public int BytesRead { get; private set; }
                public override bool CanRead => true;
                public override bool CanSeek => true;
                public override bool CanWrite => false;
                public override long Length { get; }
                public override long Position
                {
                    get => this.position;
                    set
                    {
                        if (value < 0 || value > this.Length) throw new ArgumentOutOfRangeException(nameof(value));
                        this.position = value;
                    }
                }

                public override int Read(Span<byte> buffer)
                {
                    int count = (int)Math.Min(buffer.Length, this.Length - this.position);
                    buffer.Slice(0, count).Clear();
                    if (this.position < this.header.Length)
                    {
                        int fromHeader = Math.Min(count, this.header.Length - (int)this.position);
                        this.header.AsSpan((int)this.position, fromHeader).CopyTo(buffer);
                    }
                    this.position += count;
                    this.BytesRead += count;
                    return count;
                }

                public override int Read(byte[] buffer, int offset, int count) => this.Read(buffer.AsSpan(offset, count));
                public override long Seek(long offset, SeekOrigin origin)
                {
                    this.Position = origin switch
                    {
                        SeekOrigin.Begin => offset,
                        SeekOrigin.Current => checked(this.Position + offset),
                        SeekOrigin.End => checked(this.Length + offset),
                        _ => throw new ArgumentOutOfRangeException(nameof(origin)),
                    };
                    return this.Position;
                }
                public override void Flush() => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
