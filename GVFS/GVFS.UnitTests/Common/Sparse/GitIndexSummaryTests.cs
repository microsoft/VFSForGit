using GVFS.Common.Sparse;
using GVFS.Tests.Should;
using NUnit.Framework;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GVFS.UnitTests.Common.Sparse
{
    [TestFixture]
    public class GitIndexSummaryTests
    {
        private const uint FileMode = 0x81A4;
        private const uint DirectoryMode = 0x4000;

        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        public void ReadsTheHeaderCountAndTheTopLevelDirectories(int version)
        {
            byte[] index = BuildIndex(version, ("a.txt", FileMode, false), ("A/x.txt", FileMode, false), ("A/y/z.txt", FileMode, false), ("B/w.txt", FileMode, false));

            GitIndexSummary summary = Read(index, collectTopLevelDirectories: true);

            summary.Version.ShouldEqual(version);
            summary.EntryCount.ShouldEqual(4u);
            summary.SparseDirectoryCount.ShouldEqual(0);
            summary.IsSparse.ShouldBeFalse();
            summary.TopLevelDirectories.ShouldMatchInOrder("A", "B");
        }

        [TestCase(3)]
        [TestCase(4)]
        public void CountsSparseDirectoryEntriesAndReadsExtendedFlags(int version)
        {
            byte[] index = BuildIndex(version, ("A/x.txt", FileMode, true), ("C/", DirectoryMode, false), ("D/E/", DirectoryMode, true), ("root.txt", FileMode, false));

            GitIndexSummary summary = Read(index, collectTopLevelDirectories: true);

            summary.EntryCount.ShouldEqual(4u);
            summary.SparseDirectoryCount.ShouldEqual(2);
            summary.IsSparse.ShouldBeTrue();
            summary.TopLevelDirectories.ShouldMatchInOrder("A", "C", "D");
        }

        [TestCase]
        public void ReadsVersion4PathsWithLongSharedPrefixes()
        {
            // A prefix of 200 bytes needs a varint of two bytes.
            string longDirectory = new string('d', 200);
            byte[] index = BuildIndex(4, ($"{longDirectory}/a.txt", FileMode, false), ($"{longDirectory}/b.txt", FileMode, false), ("e/", DirectoryMode, false));

            GitIndexSummary summary = Read(index, collectTopLevelDirectories: true);

            summary.EntryCount.ShouldEqual(3u);
            summary.SparseDirectoryCount.ShouldEqual(1);
            summary.TopLevelDirectories.ShouldMatchInOrder(longDirectory, "e");
        }

        [TestCase]
        public void DoesNotCollectTheTopLevelDirectoriesUnlessAsked()
        {
            byte[] index = BuildIndex(2, ("A/x.txt", FileMode, false));

            Read(index, collectTopLevelDirectories: false).TopLevelDirectories.ShouldBeEmpty();
        }

        [TestCase]
        public void RejectsAnIndexThatIsNotValid()
        {
            byte[] index = BuildIndex(2, ("A/x.txt", FileMode, false), ("B/y.txt", FileMode, false));

            byte[] badSignature = (byte[])index.Clone();
            badSignature[0] = (byte)'X';
            ShouldFail(badSignature, "signature");

            byte[] badVersion = (byte[])index.Clone();
            badVersion[7] = 5;
            ShouldFail(badVersion, "version 5");

            byte[] truncated = new byte[40];
            System.Array.Copy(index, truncated, truncated.Length);
            ShouldFail(truncated, "ends inside entry 0");

            ShouldFail(BuildIndex(2, ("A/x.txt", FileMode, true)), "extended flags in a version 2 index");
        }

        private static void ShouldFail(byte[] index, string expectedError)
        {
            using (MemoryStream stream = new MemoryStream(index))
            {
                GitIndexSummary.TryRead(stream, collectTopLevelDirectories: true, out GitIndexSummary summary, out string error).ShouldBeFalse();
                summary.ShouldBeNull();
                error.ShouldContain(expectedError);
            }
        }

        private static GitIndexSummary Read(byte[] index, bool collectTopLevelDirectories)
        {
            using (MemoryStream stream = new MemoryStream(index))
            {
                GitIndexSummary.TryRead(stream, collectTopLevelDirectories, out GitIndexSummary summary, out string error).ShouldBeTrue(error);
                return summary;
            }
        }

        private static byte[] BuildIndex(int version, params (string Path, uint Mode, bool Extended)[] entries)
        {
            List<byte> bytes = new List<byte>();
            bytes.AddRange(Encoding.ASCII.GetBytes("DIRC"));
            AddUInt32(bytes, (uint)version);
            AddUInt32(bytes, (uint)entries.Length);

            byte[] previousPath = new byte[0];
            foreach ((string path, uint mode, bool extended) in entries)
            {
                byte[] pathBytes = Encoding.UTF8.GetBytes(path);
                int start = bytes.Count;
                bytes.AddRange(new byte[24]);
                AddUInt32(bytes, mode);
                bytes.AddRange(new byte[12 + 20]);
                ushort flags = (ushort)((extended ? 0x4000 : 0) | System.Math.Min(pathBytes.Length, 0xFFF));
                bytes.Add((byte)(flags >> 8));
                bytes.Add((byte)flags);
                if (extended)
                {
                    bytes.Add(0);
                    bytes.Add(0);
                }

                if (version == 4)
                {
                    int common = 0;
                    while (common < previousPath.Length && common < pathBytes.Length && previousPath[common] == pathBytes[common])
                    {
                        common++;
                    }

                    bytes.AddRange(EncodeVarInt(previousPath.Length - common));
                    for (int i = common; i < pathBytes.Length; i++)
                    {
                        bytes.Add(pathBytes[i]);
                    }

                    bytes.Add(0);
                    previousPath = pathBytes;
                }
                else
                {
                    int fixedLength = bytes.Count - start;
                    bytes.AddRange(pathBytes);
                    int padded = (fixedLength + pathBytes.Length + 8) & ~7;
                    bytes.AddRange(new byte[padded - fixedLength - pathBytes.Length]);
                }
            }

            // The checksum, which the reader does not read.
            bytes.AddRange(new byte[20]);
            return bytes.ToArray();
        }

        // Git's encode_varint (varint.c).
        private static byte[] EncodeVarInt(int value)
        {
            List<byte> reversed = new List<byte> { (byte)(value & 0x7F) };
            while ((value >>= 7) != 0)
            {
                value--;
                reversed.Add((byte)(0x80 | (value & 0x7F)));
            }

            reversed.Reverse();
            return reversed.ToArray();
        }

        private static void AddUInt32(List<byte> bytes, uint value)
        {
            bytes.Add((byte)(value >> 24));
            bytes.Add((byte)(value >> 16));
            bytes.Add((byte)(value >> 8));
            bytes.Add((byte)value);
        }
    }
}
