using GVFS.Common;
using GVFS.Common.NetworkStreams;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GVFS.UnitTests.Prefetch
{
    [TestFixture]
    public class PrefetchPacksDeserializerTests
    {
        [Test]
        public void RejectsEofAtEveryHeaderAndPayloadByte()
        {
            using MemoryStream full = new MemoryStream();
            this.WriteToSpecs(full, new long[] { 1 }, withIndexes: true);
            byte[] response = full.ToArray();
            for (int length = 0; length < response.Length; length++)
            {
                using MemoryStream truncated = new MemoryStream(response, 0, length);
                Assert.Throws<PrefetchFramingException>(() => Consume(truncated), $"length={length}");
            }
        }

        [TestCase(-2L)]
        [TestCase(long.MinValue)]
        public void RejectsUnsupportedNegativeIndexLengths(long indexLength)
        {
            byte[] response = this.CreateResponse();
            BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(24), indexLength);
            using MemoryStream stream = new MemoryStream(response);
            Assert.Throws<PrefetchFramingException>(() => Consume(stream));
        }

        [TestCase(0L)]
        [TestCase(-1L)]
        [TestCase(long.MinValue)]
        [TestCase(long.MaxValue)]
        [TestCase(long.MaxValue - 50)]
        public void RejectsUnsupportedPackLengthsAndCombinedOverflow(long packLength)
        {
            byte[] response = this.CreateResponse();
            BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(16), packLength);
            using MemoryStream stream = new MemoryStream(response);
            Assert.Throws<PrefetchFramingException>(() => Consume(stream));
        }

        [Test]
        public void OverflowDiagnosticIdentifiesOnlyNumericFrameContext()
        {
            byte[] response = this.CreateResponse();
            BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(16), long.MaxValue - 50);
            using MemoryStream stream = new MemoryStream(response);
            PrefetchFramingException failure = Assert.Throws<PrefetchFramingException>(() => Consume(stream));
            Assert.That(failure.Message, Does.Contain("pack 1/1").And.Contain("timestamp=1")
                .And.Contain("packLength=9223372036854775757").And.Contain("indexLength=50").And.Contain("priorLength=8"));
        }

        [TestCase(-1L)]
        [TestCase(0L)]
        public void AbsentIndexEncodingsKeepMultiplePacksAligned(long absentLength)
        {
            using MemoryStream response = new MemoryStream();
            this.WriteToSpecs(response, new long[] { 1, 2 }, withIndexes: false);
            byte[] bytes = response.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), absentLength);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(148), absentLength);
            using ShortReadStream stream = new ShortReadStream(bytes);
            Assert.That(Consume(stream), Is.EqualTo(2));
        }

        [TestCase(1, -1L)]
        [TestCase(1, 0L)]
        [TestCase(2, -1L)]
        [TestCase(2, 0L)]
        public void TerminalStreamingPackKeepsFinitePredecessorsAligned(int packCount, long absentLength)
        {
            using MemoryStream response = new MemoryStream();
            this.WriteToSpecs(response, Enumerable.Range(1, packCount).Select(value => (long)value).ToArray(), withIndexes: false);
            byte[] bytes = response.ToArray();
            int lastHeader = 8 + ((packCount - 1) * 124);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(lastHeader + 8), long.MaxValue);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(lastHeader + 16), absentLength);
            using ShortReadStream stream = new ShortReadStream(bytes);
            int received = 0;
            foreach (PrefetchPacksDeserializer.PackAndIndex pair in new PrefetchPacksDeserializer(stream).EnumeratePacks())
            {
                Assert.That(pair.DeclaredPackLength, Is.EqualTo(received == packCount - 1 ? (long?)null : 100L));
                Assert.That(pair.IndexStream, Is.Null);
                using MemoryStream pack = new MemoryStream();
                pair.PackStream.CopyTo(pack);
                Assert.That(pack.ToArray(), Is.EqualTo(PackForTimestamp(pair.Timestamp)));
                pair.VerifyPayloadsConsumed();
                received++;
            }
            Assert.That(received, Is.EqualTo(packCount));
        }

        [TestCase(2, -1L)]
        [TestCase(2, 0L)]
        [TestCase(1, 1L)]
        public void RejectsStreamingLengthWithoutATerminalAbsentIndex(int packCount, long indexLength)
        {
            using MemoryStream response = new MemoryStream();
            this.WriteToSpecs(response, Enumerable.Range(1, packCount).Select(value => (long)value).ToArray(), withIndexes: false);
            byte[] bytes = response.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), long.MaxValue);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), indexLength);
            using MemoryStream stream = new MemoryStream(bytes);
            Assert.Throws<PrefetchFramingException>(() => Consume(stream));
            Assert.That(stream.Position, Is.EqualTo(32L));
        }

        [TestCase(long.MaxValue - 1, -1L, 32L)]
        [TestCase(long.MaxValue - 1, 0L, 32L)]
        [TestCase(long.MaxValue - 64, -1L, 132L)]
        [TestCase(long.MaxValue - 64, 0L, 132L)]
        public void NearSentinelFiniteLengthsDoNotUseStreamingMode(long packLength, long indexLength, long positionAtFailure)
        {
            using MemoryStream response = new MemoryStream();
            this.WriteToSpecs(response, new long[] { 1 }, withIndexes: false);
            byte[] bytes = response.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), packLength);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), indexLength);
            using MemoryStream stream = new MemoryStream(bytes);
            Assert.Throws<PrefetchFramingException>(() => Consume(stream));
            Assert.That(stream.Position, Is.EqualTo(positionAtFailure));
        }

        [Test]
        public void StreamingConsumptionRequiresAPositiveCountTransportEofRead()
        {
            using MemoryStream response = new MemoryStream();
            this.WriteToSpecs(response, new long[] { 1 }, withIndexes: false);
            byte[] bytes = response.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), long.MaxValue);
            using MemoryStream stream = new MemoryStream(bytes);
            using IEnumerator<PrefetchPacksDeserializer.PackAndIndex> packs = new PrefetchPacksDeserializer(stream).EnumeratePacks().GetEnumerator();
            Assert.That(packs.MoveNext(), Is.True);
            PrefetchPacksDeserializer.PackAndIndex pair = packs.Current;
            Assert.That(pair.PackStream.CanSeek, Is.False);
            Assert.Throws<NotSupportedException>(() => pair.PackStream.Seek(0, SeekOrigin.End));
            Assert.Throws<NotSupportedException>(() => pair.PackStream.Position = 100);
            Assert.That(pair.PackStream.Read(Array.Empty<byte>(), 0, 0), Is.Zero);
            Assert.Throws<PrefetchFramingException>(() => pair.VerifyPayloadsConsumed());

            pair.PackStream.ReadExactly(new byte[100]);
            Assert.That(pair.PackStream.Read(Array.Empty<byte>(), 0, 0), Is.Zero);
            Assert.Throws<PrefetchFramingException>(() => pair.VerifyPayloadsConsumed());
            Assert.That(pair.PackStream.Read(new byte[1], 0, 1), Is.Zero);
            pair.VerifyPayloadsConsumed();
            Assert.That(packs.MoveNext(), Is.False);
        }

        [Test]
        public void StreamingTransportFailureDoesNotEstablishEof()
        {
            using MemoryStream response = new MemoryStream();
            this.WriteToSpecs(response, new long[] { 1 }, withIndexes: false);
            byte[] bytes = response.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), long.MaxValue);
            using FailedEofReadStream stream = new FailedEofReadStream(bytes);
            using IEnumerator<PrefetchPacksDeserializer.PackAndIndex> packs = new PrefetchPacksDeserializer(stream).EnumeratePacks().GetEnumerator();
            Assert.That(packs.MoveNext(), Is.True);
            Assert.Throws<IOException>(() => packs.Current.PackStream.CopyTo(Stream.Null));
            Assert.Throws<PrefetchFramingException>(() => packs.Current.VerifyPayloadsConsumed());
        }

        [TestCase(1L)]
        [TestCase(0L)]
        public void RejectsDuplicateAndDecreasingTimestamps(long secondTimestamp)
        {
            using MemoryStream response = new MemoryStream();
            this.WriteToSpecs(response, new long[] { 1, secondTimestamp }, withIndexes: false);
            response.Position = 0;
            Assert.Throws<PrefetchFramingException>(() => Consume(response));
        }

        [TestCase(-1L)]
        [TestCase(253402300800L)]
        [TestCase(long.MaxValue)]
        public void RejectsTimestampsOutsideTheSupportedRange(long timestamp)
        {
            byte[] response = this.CreateResponse();
            BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(8), timestamp);
            using MemoryStream stream = new MemoryStream(response);
            Assert.Throws<PrefetchFramingException>(() => Consume(stream));
        }

        [TestCase(0)]
        [TestCase(1)]
        public void RejectsSurplusBytesAfterDeclaredPacks(int packCount)
        {
            using MemoryStream response = new MemoryStream();
            this.WriteToSpecs(response, Enumerable.Range(1, packCount).Select(value => (long)value).ToArray(), withIndexes: true);
            response.WriteByte(0);
            response.Position = 0;
            Assert.Throws<PrefetchFramingException>(() => Consume(response));
        }

        [Test]
        public void RequiresPayloadConsumptionAndPreventsSeekBypass()
        {
            using MemoryStream stream = new MemoryStream(this.CreateResponse());
            using IEnumerator<PrefetchPacksDeserializer.PackAndIndex> packs = new PrefetchPacksDeserializer(stream).EnumeratePacks().GetEnumerator();
            Assert.That(packs.MoveNext(), Is.True);
            Assert.That(packs.Current.PackStream.CanSeek, Is.False);
            Assert.Throws<NotSupportedException>(() => packs.Current.PackStream.Seek(0, SeekOrigin.End));
            Assert.Throws<PrefetchFramingException>(() => packs.MoveNext());
        }

        [TestCase(-1L)]
        [TestCase(long.MinValue)]
        [TestCase(-4294967296L)]
        [TestCase(-4294967295L)]
        public void SharedLooseObjectConsumerKeepsMalformedLengthsRetryable(long length)
        {
            using MemoryStream response = new MemoryStream();
            using (BinaryWriter writer = new BinaryWriter(response, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(new byte[] { (byte)'G', (byte)'V', (byte)'F', (byte)'S', (byte)' ', 1 });
                writer.Write(Enumerable.Repeat((byte)1, 20).ToArray());
                writer.Write(length);
            }
            response.Position = 0;
            BatchedLooseObjectDeserializer deserializer = new BatchedLooseObjectDeserializer(
                response, (stream, _) => StreamUtil.CopyToWithBuffer(stream, Stream.Null));
            Assert.Throws<RetryableException>(() => deserializer.ProcessObjects());
        }

        [Test]
        public void NonseekableViewsPreserveTheirModeSpecificException()
        {
            using NonseekableStream source = new NonseekableStream();
            using RestrictedStream shared = new RestrictedStream(source, 1);
            using RestrictedStream strict = new RestrictedStream(source, 1, requireExactLength: true);
            Assert.Throws<InvalidOperationException>(() => shared.Seek(0, SeekOrigin.End));
            Assert.Throws<NotSupportedException>(() => strict.Seek(0, SeekOrigin.End));
        }

        private sealed class NonseekableStream : MemoryStream
        {
            public override bool CanSeek => false;
        }

        private byte[] CreateResponse()
        {
            using MemoryStream response = new MemoryStream();
            this.WriteToSpecs(response, new long[] { 1 }, withIndexes: true);
            return response.ToArray();
        }

        private static int Consume(Stream stream)
        {
            int count = 0;
            foreach (PrefetchPacksDeserializer.PackAndIndex pair in new PrefetchPacksDeserializer(stream).EnumeratePacks())
            {
                pair.PackStream.CopyTo(Stream.Null);
                pair.IndexStream?.CopyTo(Stream.Null);
                pair.VerifyPayloadsConsumed();
                count++;
            }

            return count;
        }

        private sealed class ShortReadStream : MemoryStream
        {
            public ShortReadStream(byte[] data) : base(data) { }
            public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));
        }

        private sealed class FailedEofReadStream : MemoryStream
        {
            public FailedEofReadStream(byte[] data) : base(data) { }
            public override int Read(byte[] buffer, int offset, int count) => count > 0 && this.Position == this.Length
                ? throw new IOException("Transport failed before EOF.")
                : base.Read(buffer, offset, count);
        }

        private static readonly byte[] PrefetchPackExpectedHeader
            = new byte[]
            {
                (byte)'G', (byte)'P', (byte)'R', (byte)'E', (byte)' ',
                1 // Version
            };

        [TestCase]
        public void PrefetchPacksDeserializer_No_Packs_Succeeds()
        {
            this.RunPrefetchPacksDeserializerTest(0, false);
        }

        [TestCase]
        public void PrefetchPacksDeserializer_Single_Pack_With_Index_Receives_Both()
        {
            this.RunPrefetchPacksDeserializerTest(1, true);
        }

        [TestCase]
        public void PrefetchPacksDeserializer_Single_Pack_Without_Index_Receives_Only_Pack()
        {
            this.RunPrefetchPacksDeserializerTest(1, false);
        }

        [TestCase]
        public void PrefetchPacksDeserializer_Multiple_Packs_With_Indexes()
        {
            this.RunPrefetchPacksDeserializerTest(10, true);
        }

        [TestCase]
        public void PrefetchPacksDeserializer_Multiple_Packs_Without_Indexes()
        {
            this.RunPrefetchPacksDeserializerTest(10, false);
        }

        /// <summary>
        /// A deterministic way to create somewhat unique packs
        /// </summary>
        private static byte[] PackForTimestamp(long timestamp)
        {
            unchecked
            {
                Random rand = new Random((int)timestamp);
                byte[] data = new byte[100];
                rand.NextBytes(data);
                return data;
            }
        }

        /// <summary>
        /// A deterministic way to create somewhat unique indexes
        /// </summary>
        private static byte[] IndexForTimestamp(long timestamp)
        {
            unchecked
            {
                Random rand = new Random((int)-timestamp);
                byte[] data = new byte[50];
                rand.NextBytes(data);
                return data;
            }
        }

        /// <summary>
        /// Implementation of the PrefetchPack spec to generate data for tests
        /// </summary>
        private void WriteToSpecs(Stream stream, long[] packTimestamps, bool withIndexes)
        {
            // Header
            stream.Write(PrefetchPackExpectedHeader, 0, PrefetchPackExpectedHeader.Length);

            // PackCount
            stream.Write(BitConverter.GetBytes((ushort)packTimestamps.Length), 0, 2);

            for (int i = 0; i < packTimestamps.Length; i++)
            {
                byte[] packContents = PackForTimestamp(packTimestamps[i]);
                byte[] indexContents = IndexForTimestamp(packTimestamps[i]);

                // Pack Header
                // Timestamp
                stream.Write(BitConverter.GetBytes(packTimestamps[i]), 0, 8);

                // Pack length
                stream.Write(BitConverter.GetBytes((long)packContents.Length), 0, 8);

                // Pack index length
                if (withIndexes)
                {
                    stream.Write(BitConverter.GetBytes((long)indexContents.Length), 0, 8);
                }
                else
                {
                    stream.Write(BitConverter.GetBytes(-1L), 0, 8);
                }

                // Pack data
                stream.Write(packContents, 0, packContents.Length);

                if (withIndexes)
                {
                    stream.Write(indexContents, 0, indexContents.Length);
                }
            }
        }

        private void RunPrefetchPacksDeserializerTest(int packCount, bool withIndexes)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                long[] packTimestamps = Enumerable.Range(0, packCount).Select(x => (long)x).ToArray();

                // Write the data to the memory stream.
                this.WriteToSpecs(ms, packTimestamps, withIndexes);
                ms.Position = 0;

                Dictionary<string, List<Tuple<string, long>>> receivedPacksAndIndexes = new Dictionary<string, List<Tuple<string, long>>>();

                foreach (PrefetchPacksDeserializer.PackAndIndex pack in new PrefetchPacksDeserializer(ms).EnumeratePacks())
                {
                    List<Tuple<string, long>> packsAndIndexesByUniqueId;
                    if (!receivedPacksAndIndexes.TryGetValue(pack.UniqueId, out packsAndIndexesByUniqueId))
                    {
                        packsAndIndexesByUniqueId = new List<Tuple<string, long>>();
                        receivedPacksAndIndexes.Add(pack.UniqueId, packsAndIndexesByUniqueId);
                    }

                    using (MemoryStream packContent = new MemoryStream())
                    using (MemoryStream idxContent = new MemoryStream())
                    {
                        pack.PackStream.CopyTo(packContent);
                        byte[] packData = packContent.ToArray();
                        packData.ShouldMatchInOrder(PackForTimestamp(pack.Timestamp));
                        packsAndIndexesByUniqueId.Add(Tuple.Create("pack", pack.Timestamp));

                        if (pack.IndexStream != null)
                        {
                            pack.IndexStream.CopyTo(idxContent);
                            byte[] idxData = idxContent.ToArray();
                            idxData.ShouldMatchInOrder(IndexForTimestamp(pack.Timestamp));
                            packsAndIndexesByUniqueId.Add(Tuple.Create("idx", pack.Timestamp));
                        }
                    }
                }

                receivedPacksAndIndexes.Count.ShouldEqual(packCount, "UniqueId count");

                foreach (List<Tuple<string, long>> groupedByUniqueId in receivedPacksAndIndexes.Values)
                {
                    if (withIndexes)
                    {
                        groupedByUniqueId.Count.ShouldEqual(2, "Both Pack and Index for UniqueId");

                        // Should only contain 1 index file
                        groupedByUniqueId.ShouldContainSingle(x => x.Item1 == "idx");
                    }

                    // should only contain 1 pack file
                    groupedByUniqueId.ShouldContainSingle(x => x.Item1 == "pack");

                    groupedByUniqueId.Select(x => x.Item2).Distinct().Count().ShouldEqual(1, "Same timestamps for a uniqueId");
                }
            }
        }
    }
}
