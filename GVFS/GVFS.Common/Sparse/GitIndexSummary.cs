using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GVFS.Common.Sparse
{
    /// <summary>
    /// The facts about an index file on disk that the <c>gvfs sparse-index</c> verb needs: the
    /// entry count of the header, the sparse-directory entries, and the top-level directories of
    /// the entries.
    /// </summary>
    /// <remarks>
    /// With <c>index.sparse=true</c>, Git collapses a full index in memory when it reads it. So
    /// <c>git ls-files --sparse</c> can show sparse-directory entries while the file on disk is
    /// full. This reader reads the file itself. It supports index versions 2, 3, and 4 with
    /// SHA-1 object ids. It does not read the extensions, but it requires the space for the
    /// trailing checksum, so that a file that ends after the entries is not valid.
    /// </remarks>
    public sealed class GitIndexSummary
    {
        private const int HeaderLength = 12;
        private const int ObjectIdLength = 20;

        // ctime, mtime, dev, ino, mode, uid, gid, size, then the object id and the flags.
        private const int StatDataLength = 40;
        private const int FlagsOffset = StatDataLength + ObjectIdLength;
        private const int FixedEntryLength = FlagsOffset + 2;
        private const int ExtendedFlagsLength = 2;
        private const ushort ExtendedFlag = 0x4000;
        private const ushort NameLengthMask = 0x0FFF;
        private const uint DirectoryModeType = 0x4000;
        private const uint ModeTypeMask = 0xF000;
        private const int MaxPathBytes = 64 * 1024;

        private static readonly byte[] Signature = Encoding.ASCII.GetBytes("DIRC");

        private GitIndexSummary(int version, uint entryCount, IReadOnlyList<SparseDirectory> sparseDirectories, IReadOnlyList<string> topLevelDirectories)
        {
            this.Version = version;
            this.EntryCount = entryCount;
            this.SparseDirectories = sparseDirectories;
            this.TopLevelDirectories = topLevelDirectories;
        }

        /// <summary>The index format version (2, 3, or 4).</summary>
        public int Version { get; }

        /// <summary>The entry count of the index header.</summary>
        public uint EntryCount { get; }

        /// <summary>The sparse-directory entries (mode 040000, a path that ends in '/').</summary>
        public IReadOnlyList<SparseDirectory> SparseDirectories { get; }

        /// <summary>The number of sparse-directory entries.</summary>
        public int SparseDirectoryCount => this.SparseDirectories.Count;

        /// <summary>
        /// The first path segment of every entry that is in a directory, without duplicates,
        /// sorted ordinally. Empty when the caller did not ask for them. A segment that is not
        /// valid UTF-8 has U+FFFD in place of the bytes that are not valid.
        /// </summary>
        public IReadOnlyList<string> TopLevelDirectories { get; }

        /// <summary>True when the index has at least one sparse-directory entry.</summary>
        public bool IsSparse => this.SparseDirectories.Count > 0;

        /// <summary>Read the index file at <paramref name="indexPath"/>.</summary>
        public static bool TryRead(string indexPath, bool collectTopLevelDirectories, out GitIndexSummary summary, out string error)
        {
            ArgumentNullException.ThrowIfNull(indexPath);

            try
            {
                using (FileStream stream = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1024 * 1024))
                {
                    return TryRead(stream, collectTopLevelDirectories, out summary, out error);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                summary = null;
                error = $"Cannot read '{indexPath}': {e.Message}";
                return false;
            }
        }

        /// <summary>Read an index from <paramref name="stream"/>, from its start.</summary>
        public static bool TryRead(Stream stream, bool collectTopLevelDirectories, out GitIndexSummary summary, out string error)
        {
            ArgumentNullException.ThrowIfNull(stream);
            summary = null;

            byte[] header = new byte[HeaderLength];
            if (!TryReadExactly(stream, header, HeaderLength))
            {
                error = "The index is shorter than its header.";
                return false;
            }

            if (!header.AsSpan(0, Signature.Length).SequenceEqual(Signature))
            {
                error = "The index does not start with the 'DIRC' signature.";
                return false;
            }

            int version = (int)ReadUInt32(header, 4);
            if (version < 2 || version > 4)
            {
                error = $"The index has version {version}. Only versions 2, 3, and 4 are supported.";
                return false;
            }

            uint entryCount = ReadUInt32(header, 8);
            List<SparseDirectory> sparseDirectories = new List<SparseDirectory>();
            SortedSet<string> topLevelDirectories = collectTopLevelDirectories ? new SortedSet<string>(StringComparer.Ordinal) : null;
            byte[] fixedPart = new byte[FixedEntryLength + ExtendedFlagsLength];
            byte[] previousPath = new byte[0];
            int previousPathLength = 0;
            byte[] pathBuffer = new byte[256];
            byte[] lastTopLevel = new byte[256];
            int lastTopLevelLength = -1;

            for (uint i = 0; i < entryCount; i++)
            {
                if (!TryReadExactly(stream, fixedPart, FixedEntryLength))
                {
                    error = $"The index ends inside entry {i} of {entryCount}.";
                    return false;
                }

                uint mode = ReadUInt32(fixedPart, 24);
                ushort flags = (ushort)((fixedPart[FlagsOffset] << 8) | fixedPart[FlagsOffset + 1]);
                int entryLength = FixedEntryLength;
                if ((flags & ExtendedFlag) != 0)
                {
                    if (version < 3)
                    {
                        error = $"Entry {i} has extended flags in a version {version} index.";
                        return false;
                    }

                    if (!TryReadExactly(stream, fixedPart.AsSpan(FixedEntryLength, ExtendedFlagsLength)))
                    {
                        error = $"The index ends inside entry {i} of {entryCount}.";
                        return false;
                    }

                    entryLength += ExtendedFlagsLength;
                }

                int pathLength;
                if (version == 4)
                {
                    if (!TryReadVarInt(stream, out long stripLength) || stripLength > previousPathLength)
                    {
                        error = $"Entry {i} has a path prefix that is not valid.";
                        return false;
                    }

                    int keep = previousPathLength - (int)stripLength;
                    EnsureCapacity(ref pathBuffer, keep);
                    Buffer.BlockCopy(previousPath, 0, pathBuffer, 0, keep);
                    pathLength = keep;
                    if (!TryReadNulTerminated(stream, ref pathBuffer, ref pathLength))
                    {
                        error = $"The path of entry {i} does not end.";
                        return false;
                    }
                }
                else
                {
                    pathLength = 0;
                    if (!TryReadNulTerminated(stream, ref pathBuffer, ref pathLength))
                    {
                        error = $"The path of entry {i} does not end.";
                        return false;
                    }

                    // An entry is padded with 1 to 8 NUL bytes to a multiple of 8 bytes. The
                    // path reader already consumed the first NUL.
                    int padded = (entryLength + pathLength + 8) & ~7;
                    int padding = padded - entryLength - pathLength - 1;
                    if (padding > 0 && !TrySkip(stream, padding))
                    {
                        error = $"The index ends inside entry {i} of {entryCount}.";
                        return false;
                    }
                }

                int nameLength = flags & NameLengthMask;
                if (nameLength != NameLengthMask && nameLength != pathLength)
                {
                    error = $"Entry {i} has a path length that does not match its flags.";
                    return false;
                }

                if (pathLength == 0 || pathBuffer[0] == (byte)'/')
                {
                    error = $"Entry {i} has a path that is empty or starts with '/'.";
                    return false;
                }

                bool endsInSlash = pathBuffer[pathLength - 1] == (byte)'/';
                bool hasDirectoryMode = (mode & ModeTypeMask) == DirectoryModeType;
                if (endsInSlash != hasDirectoryMode)
                {
                    error = $"Entry {i} has a path that ends in '/' or the directory mode, but not both.";
                    return false;
                }

                if (endsInSlash)
                {
                    sparseDirectories.Add(new SparseDirectory(
                        Encoding.UTF8.GetString(pathBuffer, 0, pathLength),
                        Convert.ToHexString(fixedPart, StatDataLength, ObjectIdLength).ToLowerInvariant()));
                }

                if (topLevelDirectories != null)
                {
                    // Entries are sorted, so the entries of one directory are next to each other.
                    int separator = Array.IndexOf(pathBuffer, (byte)'/', 0, pathLength);
                    if (separator > 0 &&
                        (separator != lastTopLevelLength || !pathBuffer.AsSpan(0, separator).SequenceEqual(lastTopLevel.AsSpan(0, separator))))
                    {
                        EnsureCapacity(ref lastTopLevel, separator);
                        Buffer.BlockCopy(pathBuffer, 0, lastTopLevel, 0, separator);
                        lastTopLevelLength = separator;
                        topLevelDirectories.Add(Encoding.UTF8.GetString(pathBuffer, 0, separator));
                    }
                }

                if (version == 4)
                {
                    EnsureCapacity(ref previousPath, pathLength);
                    Buffer.BlockCopy(pathBuffer, 0, previousPath, 0, pathLength);
                    previousPathLength = pathLength;
                }
            }

            // The extensions, if any, and the checksum follow the entries. Each extension has a
            // 4-byte signature and a 4-byte size, so the checksum is at the end of the last one.
            if (stream.CanSeek)
            {
                long remaining = stream.Length - stream.Position;
                byte[] extensionHeader = new byte[8];
                while (remaining > ObjectIdLength)
                {
                    if (remaining < ObjectIdLength + extensionHeader.Length || !TryReadExactly(stream, extensionHeader, extensionHeader.Length))
                    {
                        error = "The index has bytes after its entries that are not an extension.";
                        return false;
                    }

                    long extensionSize = ReadUInt32(extensionHeader, 4);
                    remaining -= extensionHeader.Length;
                    if (extensionSize > remaining - ObjectIdLength)
                    {
                        error = "An extension of the index ends after the start of its checksum.";
                        return false;
                    }

                    stream.Seek(extensionSize, SeekOrigin.Current);
                    remaining -= extensionSize;
                }

                if (remaining != ObjectIdLength)
                {
                    error = "The index ends before its checksum.";
                    return false;
                }
            }
            else
            {
                byte[] checksum = new byte[ObjectIdLength];
                if (!TryReadExactly(stream, checksum, ObjectIdLength))
                {
                    error = "The index ends before its checksum.";
                    return false;
                }
            }

            summary = new GitIndexSummary(
                version,
                entryCount,
                sparseDirectories,
                topLevelDirectories != null ? new List<string>(topLevelDirectories) : new List<string>());
            error = null;
            return true;
        }

        private static uint ReadUInt32(byte[] buffer, int offset)
        {
            return ((uint)buffer[offset] << 24) | ((uint)buffer[offset + 1] << 16) | ((uint)buffer[offset + 2] << 8) | buffer[offset + 3];
        }

        private static void EnsureCapacity(ref byte[] buffer, int length)
        {
            if (buffer.Length < length)
            {
                Array.Resize(ref buffer, Math.Max(length, buffer.Length * 2));
            }
        }

        private static bool TryReadExactly(Stream stream, byte[] buffer, int count)
        {
            return TryReadExactly(stream, buffer.AsSpan(0, count));
        }

        private static bool TryReadExactly(Stream stream, Span<byte> buffer)
        {
            return stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) == buffer.Length;
        }

        private static bool TrySkip(Stream stream, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (stream.ReadByte() < 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryReadNulTerminated(Stream stream, ref byte[] buffer, ref int length)
        {
            while (true)
            {
                int value = stream.ReadByte();
                if (value < 0 || length >= MaxPathBytes)
                {
                    return false;
                }

                if (value == 0)
                {
                    return true;
                }

                EnsureCapacity(ref buffer, length + 1);
                buffer[length++] = (byte)value;
            }
        }

        // Git's offset varint (varint.c decode_varint): each continuation adds one before the shift.
        private static bool TryReadVarInt(Stream stream, out long value)
        {
            value = 0;
            int next = stream.ReadByte();
            if (next < 0)
            {
                return false;
            }

            value = next & 0x7F;
            while ((next & 0x80) != 0)
            {
                next = stream.ReadByte();
                if (next < 0 || value > (long.MaxValue >> 8))
                {
                    return false;
                }

                value = ((value + 1) << 7) | (long)(next & 0x7F);
            }

            return true;
        }

        /// <summary>A sparse-directory entry: its path (with the trailing '/') and its tree id.</summary>
        public sealed class SparseDirectory
        {
            public SparseDirectory(string path, string treeId)
            {
                this.Path = path;
                this.TreeId = treeId;
            }

            public string Path { get; }

            public string TreeId { get; }
        }
    }
}
