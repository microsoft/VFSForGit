using GVFS.Common.Sparse;
using GVFS.Tests.Should;
using NUnit.Framework;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace GVFS.UnitTests.Common.Sparse
{
    [TestFixture]
    public class GitIndexSummaryTests
    {
        internal const uint FileMode = 0x81A4;
        internal const uint DirectoryMode = 0x4000;

        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        public void ReadsTheHeaderCountAndTheTopLevelDirectories(int version)
        {
            byte[] index = BuildIndex(version, ("A/x.txt", FileMode, false), ("A/y/z.txt", FileMode, false), ("B/w.txt", FileMode, false), ("a.txt", FileMode, false));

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
            // The last entry removes 206 bytes of the previous path, which needs a varint of two bytes.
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

        [TestCase(2)]
        [TestCase(4)]
        public void ReadsThePathAndTheTreeOfEachSparseDirectoryEntry(int version)
        {
            byte[] index = BuildIndex(version, ("A/x.txt", FileMode, false), ("B/C/", DirectoryMode, false));

            GitIndexSummary.SparseDirectory directory = Read(index, collectTopLevelDirectories: false).SparseDirectories.ShouldContainSingle(entry => true);

            directory.Path.ShouldEqual("B/C/");
            directory.TreeId.ShouldEqual(TreeIdHex("B/C/"));
        }

        [TestCase]
        public void ReplacesBytesThatAreNotUtf8InATopLevelDirectory()
        {
            byte[] index = BuildIndex(2, ("Xx/a.txt", FileMode, false));
            index[12 + 62 + 1] = 0xFF;

            Read(index, collectTopLevelDirectories: true).TopLevelDirectories.ShouldMatchInOrder("X\uFFFD");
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

            byte[] noChecksum = new byte[index.Length - 20];
            System.Array.Copy(index, noChecksum, noChecksum.Length);
            ShouldFail(noChecksum, "ends before its checksum");

            ShouldFail(BuildIndex(2, ("/A/x.txt", FileMode, false)), "starts with '/'");
            ShouldFail(BuildIndex(2, ("A/", FileMode, false)), "but not both");
            ShouldFail(BuildIndex(2, ("A", DirectoryMode, false)), "but not both");

            // The name length in the flags of a version 4 entry must match the path.
            byte[] badNameLength = BuildIndex(4, ("A/x.txt", FileMode, false));
            badNameLength[12 + 61] = 3;
            ShouldFail(badNameLength, "does not match its flags");
        }

        [TestCase]
        public void ReadsAnIndexWithExtensionsAndRejectsOneWithoutItsChecksum()
        {
            byte[] entries = BuildIndex(2, ("A/x.txt", FileMode, false));
            byte[] withoutChecksum = entries.Take(entries.Length - 20).ToArray();
            byte[] extension = Encoding.ASCII.GetBytes("TREE").Concat(new byte[] { 0, 0, 0, 24 }).Concat(new byte[24]).ToArray();

            Read(withoutChecksum.Concat(extension).Concat(new byte[20]).ToArray(), collectTopLevelDirectories: false).EntryCount.ShouldEqual(1u);

            // Without the checksum, the 20 bytes at the end are part of the extension.
            ShouldFail(withoutChecksum.Concat(extension).ToArray(), "ends after the start of its checksum");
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

        internal static byte[] BuildIndex(int version, params (string Path, uint Mode, bool Extended)[] entries)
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
                bytes.AddRange(new byte[12]);
                bytes.AddRange(TreeId(path));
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

        // A tree id that is different for each path, so that a test can check that the reader
        // takes the id of the right entry.
        private static byte[] TreeId(string path)
        {
            byte[] id = new byte[20];
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            for (int i = 0; i < id.Length; i++)
            {
                id[i] = (byte)(pathBytes[i % pathBytes.Length] + i);
            }

            return id;
        }

        private static string TreeIdHex(string path)
        {
            return System.Convert.ToHexString(TreeId(path)).ToLowerInvariant();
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
