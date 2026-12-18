using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace GVFS.Common.NetworkStreams
{
    /// <summary>
    /// Deserializer for packs and indexes for prefetch packs.
    /// </summary>
    public class PrefetchPacksDeserializer
    {
        private const int NumPackHeaderBytes = 3 * sizeof(long);

        private static readonly byte[] PrefetchPackExpectedHeader =
            new byte[]
            {
                (byte)'G', (byte)'P', (byte)'R', (byte)'E', (byte)' ', // Magic
                1 // Version
            };

        private readonly Stream source;

        public PrefetchPacksDeserializer(Stream source)
        {
            this.source = source;
        }

        /// <summary>
        /// Read all the packs and indexes from the source stream and return a <see cref="PackAndIndex"/> for each pack
        /// and index. Caller must consume pack stream fully before the index stream.
        /// </summary>
        public IEnumerable<PackAndIndex> EnumeratePacks()
        {
            this.ValidateHeader();

            byte[] buffer = new byte[NumPackHeaderBytes];

            int packCount = this.ReadPackCount(buffer);
            long? previousTimestamp = null;
            long declaredLength = PrefetchPackExpectedHeader.Length + sizeof(ushort);

            for (int i = 0; i < packCount; i++)
            {
                long timestamp;
                long packLength;
                long indexLength;
                this.ReadPackHeader(buffer, out timestamp, out packLength, out indexLength);
                if (previousTimestamp.HasValue && timestamp <= previousTimestamp.Value)
                {
                    throw new PrefetchFramingException("Prefetch timestamps must increase.", invalidatesResponsePrefix: true);
                }

                if (packLength <= 0 || indexLength < -1 || packLength > long.MaxValue - Math.Max(indexLength, 0))
                {
                    throw new PrefetchFramingException("Invalid prefetch pack or index length.");
                }

                bool readPackToEnd = packLength == long.MaxValue;
                if (readPackToEnd && i != packCount - 1)
                {
                    throw new PrefetchFramingException("An EOF-delimited prefetch pack must be last.");
                }

                try
                {
                    declaredLength = checked(declaredLength + NumPackHeaderBytes + (readPackToEnd ? 0 : packLength) + Math.Max(indexLength, 0));
                }
                catch (OverflowException)
                {
                    throw new PrefetchFramingException(
                        $"The declared prefetch response length exceeds the supported range " +
                        $"(pack {i + 1}/{packCount}, timestamp={timestamp}, packLength={packLength}, indexLength={indexLength}, priorLength={declaredLength}).");
                }

                if (timestamp < 0 || timestamp > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                {
                    throw new PrefetchFramingException("The prefetch timestamp is outside the supported UTC range.");
                }

                previousTimestamp = timestamp;

                using (Stream packData = readPackToEnd
                    ? new EndOfResponseStream(this.source)
                    : new RestrictedStream(this.source, packLength, requireExactLength: true))
                using (Stream indexData = indexLength > 0 ? new RestrictedStream(this.source, indexLength, requireExactLength: true) : null)
                {
                    PackAndIndex pair = new PackAndIndex(packData, indexData, timestamp)
                    {
                        ValidateEndOfResponse = i == packCount - 1 && !readPackToEnd ? this.ValidateEndOfResponse : null,
                    };
                    yield return pair;
                    pair.VerifyPayloadsConsumed();
                }
            }

            if (packCount == 0)
            {
                this.ValidateEndOfResponse();
            }
        }

        /// <summary>
        /// Read the ushort pack count
        /// </summary>
        private ushort ReadPackCount(byte[] buffer)
        {
            this.ReadExactly(buffer, sizeof(ushort));
            return BinaryPrimitives.ReadUInt16LittleEndian(buffer);
        }

        /// <summary>
        /// Parse the current pack header
        /// </summary>
        private void ReadPackHeader(
            byte[] buffer,
            out long timestamp,
            out long packLength,
            out long indexLength)
        {
            this.ReadExactly(buffer, NumPackHeaderBytes);
            timestamp = BinaryPrimitives.ReadInt64LittleEndian(buffer);
            packLength = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(8));
            indexLength = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(16));
        }

        private void ValidateHeader()
        {
            byte[] headerBuf = new byte[PrefetchPackExpectedHeader.Length];
            this.ReadExactly(headerBuf, headerBuf.Length);
            if (!headerBuf.AsSpan().SequenceEqual(PrefetchPackExpectedHeader))
            {
                throw new PrefetchFramingException("Unsupported prefetch response header.");
            }
        }

        private void ReadExactly(byte[] buffer, int count)
        {
            int received = StreamUtil.TryReadGreedy(this.source, buffer, 0, count);
            if (received != count)
            {
                throw new PrefetchFramingException($"Incomplete prefetch header: expected {count} bytes, received {received}.");
            }
        }

        private void ValidateEndOfResponse()
        {
            if (StreamUtil.TryReadGreedy(this.source, new byte[1], 0, 1) != 0)
            {
                throw new PrefetchFramingException("Unexpected bytes after the declared prefetch packs.");
            }
        }

        private sealed class EndOfResponseStream : RestrictedStream
        {
            public EndOfResponseStream(Stream source)
                : base(source, long.MaxValue)
            {
            }

            public bool ReachedEndOfResponse { get; private set; }
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count > 0 && this.Position == long.MaxValue)
                {
                    throw new PrefetchFramingException("The EOF-delimited prefetch pack exceeds the supported range.");
                }

                int received = base.Read(buffer, offset, count);
                if (count > 0 && received == 0)
                {
                    this.ReachedEndOfResponse = true;
                }

                return received;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        }

        public class PackAndIndex
        {
            private bool payloadsVerified;

            public PackAndIndex(Stream packStream, Stream idxStream, long timestamp)
            {
                this.PackStream = packStream;
                this.IndexStream = idxStream;
                this.Timestamp = timestamp;
                this.UniqueId = Guid.NewGuid().ToString("N");
            }

            public Stream PackStream { get; }
            public long? DeclaredPackLength => this.PackStream is EndOfResponseStream ? null : this.PackStream.Length;
            public Stream IndexStream { get; }
            public long Timestamp { get; }
            public string UniqueId { get; }
            internal Action ValidateEndOfResponse { get; set; }

            public void VerifyPayloadsConsumed()
            {
                if (this.payloadsVerified)
                {
                    return;
                }

                bool packConsumed = this.PackStream is EndOfResponseStream responseStream
                    ? responseStream.ReachedEndOfResponse
                    : this.PackStream.Position == this.PackStream.Length;
                if (!packConsumed
                    || (this.IndexStream != null && this.IndexStream.Position != this.IndexStream.Length))
                {
                    throw new PrefetchFramingException("The declared pack and index payloads must be fully consumed.");
                }

                this.ValidateEndOfResponse?.Invoke();
                this.payloadsVerified = true;
            }
        }
    }
}
