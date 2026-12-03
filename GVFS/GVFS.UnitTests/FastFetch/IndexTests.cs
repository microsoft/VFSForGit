using GVFS.Common.Tracing;
using GVFS.UnitTests.Category;
using NUnit.Framework;
using System;
using System.IO;
using System.Text;

namespace GVFS.UnitTests.FastFetch
{
    [TestFixture]
    public class IndexTests
    {
        [TestCase(2, 0)]
        [TestCase(3, 0)]
        [TestCase(4, 0)]
        [TestCase(2, 12)]
        [TestCase(3, 12)]
        [TestCase(4, 12)]
        public void ParseIndexReadsCompleteFieldsAfterShortReads(int version, int shortReadStart)
        {
            global::FastFetch.Index index = CreateParser();
            using (ShortReadStream stream = new ShortReadStream(CreateIndex(version), shortReadStart))
            {
                index.ParseIndex(stream);

                Assert.That(stream.Position, Is.EqualTo(stream.Length), "The parser must consume every path byte and its terminator or padding.");
                Assert.That(index.IndexVersion, Is.EqualTo(version));
            }
        }

        [Test]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ParseIndexRejectsTruncatedSignature()
        {
            global::FastFetch.Index index = CreateParser();
            using (MemoryStream stream = new MemoryStream(Encoding.ASCII.GetBytes("DIR")))
            {
                Assert.Throws<EndOfStreamException>(() => index.ParseIndex(stream));
            }
        }

        [TestCase(2, 1)]
        [TestCase(3, 1)]
        [TestCase(4, 1)]
        [TestCase(2, 8)]
        [TestCase(3, 8)]
        [TestCase(4, 8)]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ParseIndexRejectsTruncatedPathField(int version, int missingByteCount)
        {
            global::FastFetch.Index index = CreateParser();
            byte[] data = CreateIndex(version);
            using (MemoryStream stream = new MemoryStream(data, 0, data.Length - missingByteCount))
            {
                Assert.Throws<EndOfStreamException>(() => index.ParseIndex(stream));
            }
        }

        private static global::FastFetch.Index CreateParser()
        {
            return new global::FastFetch.Index("mock:\\repo", NullTracer.Instance, "mock:\\repo\\.git\\index", readOnly: true);
        }

        private static byte[] CreateIndex(int version)
        {
            using (MemoryStream stream = new MemoryStream())
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                writer.Write(new byte[] { (byte)'D', (byte)'I', (byte)'R', (byte)'C', 0, 0, 0, (byte)version, 0, 0, 0, 2 });

                int previousPathLength = 0;
                foreach (string path in new[] { "folder/alpha.txt", "folder/beta.txt" })
                {
                    // The parser skips the stat data and SHA before the two-byte path flags.
                    writer.Write(new byte[60]);
                    byte[] pathBytes = Encoding.UTF8.GetBytes(path);
                    writer.Write((byte)(pathBytes.Length >> 8));
                    writer.Write((byte)pathBytes.Length);

                    if (version == 4)
                    {
                        int prefixLength = previousPathLength == 0 ? 0 : "folder/".Length;
                        writer.Write((byte)(previousPathLength - prefixLength));
                        writer.Write(pathBytes, prefixLength, pathBytes.Length - prefixLength);
                        writer.Write((byte)0);
                    }
                    else
                    {
                        writer.Write(pathBytes);
                        writer.Write(new byte[8 - ((62 + pathBytes.Length) % 8)]);
                    }

                    previousPathLength = pathBytes.Length;
                }

                return stream.ToArray();
            }
        }

        private sealed class ShortReadStream : MemoryStream
        {
            private readonly int shortReadStart;

            public ShortReadStream(byte[] data, int shortReadStart)
                : base(data)
            {
                this.shortReadStart = shortReadStart;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return base.Read(buffer, offset, this.GetReadSize(count));
            }

            public override int Read(Span<byte> buffer)
            {
                return base.Read(buffer.Slice(0, this.GetReadSize(buffer.Length)));
            }

            private int GetReadSize(int count)
            {
                return this.Position >= this.shortReadStart ? Math.Min(count, 1) : count;
            }
        }
    }
}
