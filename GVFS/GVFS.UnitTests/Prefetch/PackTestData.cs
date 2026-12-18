using ICSharpCode.SharpZipLib.Checksum;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace GVFS.UnitTests.Prefetch
{
    internal sealed class PackTestData
    {
        internal PackTestData(byte[] pack, byte[] index)
        {
            this.Pack = pack;
            this.Index = index;
        }

        public byte[] Pack { get; }
        public byte[] Index { get; }

        public static PackTestData Create(int count = 3, bool largeOffsets = false, bool duplicateObjects = false)
        {
            using MemoryStream pack = new MemoryStream();
            pack.Write("PACK"u8);
            WriteUInt32(pack, 2);
            WriteUInt32(pack, (uint)count);
            List<(byte[] Oid, uint Offset, uint Crc)> entries = new List<(byte[], uint, uint)>();
            for (int i = 0; i < count; i++)
            {
                byte[] content = Encoding.ASCII.GetBytes("test object " + (duplicateObjects ? 0 : i));
                byte[] objectHeader = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
                byte[] oid = SHA1.HashData(objectHeader.Concat(content).ToArray());
                uint offset = (uint)pack.Position;
                using MemoryStream packedObject = new MemoryStream();
                int remainingSize = content.Length >> 4;
                byte objectTypeAndSize = (byte)(0x30 | (content.Length & 15));
                while (remainingSize > 0)
                {
                    packedObject.WriteByte((byte)(objectTypeAndSize | 0x80));
                    objectTypeAndSize = (byte)(remainingSize & 127);
                    remainingSize >>= 7;
                }

                packedObject.WriteByte(objectTypeAndSize);
                using (ZLibStream compressor = new ZLibStream(packedObject, CompressionLevel.SmallestSize, leaveOpen: true))
                {
                    compressor.Write(content);
                }

                byte[] data = packedObject.ToArray();
                Crc32 crc = new Crc32();
                crc.Update(data);
                entries.Add((oid, offset, (uint)crc.Value));
                pack.Write(data);
            }

            byte[] packHash = SHA1.HashData(pack.ToArray());
            pack.Write(packHash);
            entries.Sort((left, right) => left.Oid.AsSpan().SequenceCompareTo(right.Oid));
            using MemoryStream index = new MemoryStream();
            WriteUInt32(index, 0xff744f63);
            WriteUInt32(index, 2);
            for (int bucket = 0; bucket < 256; bucket++)
            {
                WriteUInt32(index, (uint)entries.Count(entry => entry.Oid[0] <= bucket));
            }

            foreach ((byte[] oid, uint _, uint _) in entries)
            {
                index.Write(oid);
            }

            foreach ((byte[] _, uint _, uint crc) in entries)
            {
                WriteUInt32(index, crc);
            }

            for (int i = 0; i < entries.Count; i++)
            {
                WriteUInt32(index, largeOffsets ? 0x80000000 | (uint)i : entries[i].Offset);
            }

            if (largeOffsets)
            {
                Span<byte> bytes = stackalloc byte[8];
                foreach ((byte[] _, uint offset, uint _) in entries)
                {
                    BinaryPrimitives.WriteUInt64BigEndian(bytes, offset);
                    index.Write(bytes);
                }
            }

            index.Write(packHash);
            index.Write(SHA1.HashData(index.ToArray()));
            return new PackTestData(pack.ToArray(), index.ToArray());
        }

        public static void Resign(byte[] bytes)
        {
            SHA1.HashData(bytes.AsSpan(0, bytes.Length - 20)).CopyTo(bytes, bytes.Length - 20);
        }

        public static void SetUInt32(byte[] bytes, int offset, uint value)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset), value);
        }

        private static void WriteUInt32(Stream stream, uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            stream.Write(bytes);
        }
    }
}
