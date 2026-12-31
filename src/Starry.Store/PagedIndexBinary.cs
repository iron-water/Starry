using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Starry.Store;

public sealed partial class SnapshotStore
{
    // FFPG is the generation header. FFPL records and FFPD directory hashes precede the
    // authenticated root at the end of the file, so the writer can stream leaves once.
    private static class PagedIndexBinary
    {
        internal static ReadOnlySpan<byte> RootMagic => "FFPG\x04"u8;
        internal static ReadOnlySpan<byte> LeafMagic => "FFPL\x04"u8;
        internal static ReadOnlySpan<byte> DirsMagic => "FFPD\x04"u8;
        internal static ReadOnlySpan<byte> ForkIdsMagic => "FFPI\x04"u8;

        internal static byte[] EncodeRoot(PageRoot root)
        {
            var writer = new BufferWriter(root.Pages.Length * 80 + 256);
            var tip = root.Header;
            writer.WriteGuid(Guid.ParseExact(tip.Id.Key, "N"));
            writer.WriteInt64(tip.CreatedUtc.Ticks);
            writer.WriteString(tip.PolicyVersion);
            writer.WriteByte((byte)tip.LogicalParents.Length);
            foreach (var parent in tip.LogicalParents) writer.WriteGuid(Guid.ParseExact(parent.Key, "N"));
            // The first stamp is the digest of this root, held in the fixed header.
            writer.WriteInt32(tip.Depth);
            foreach (var stamp in root.Chain.AsSpan(1))
            {
                writer.WriteGuid(Guid.ParseExact(stamp.Id.Key, "N"));
                writer.WriteBytes(stamp.Digest);
            }
            byte flags = 0;
            if (tip.HistoryTruncated) flags |= 1;
            if (tip.RootId.HasValue) flags |= 2;
            if (tip.Cursor.HasValue) flags |= 4;
            if (tip.Fork != null) flags |= 8;
            if (tip.Fork?.Cursor != null) flags |= 16;
            if (tip.Fork?.ParentIds != null) flags |= 32;
            if (tip.Commit != null) flags |= 64;
            if (root.ForkIdsLength > 0) flags |= 128;
            writer.WriteByte(flags);
            if (tip.RootId is { } rootId) writer.WriteGuid(rootId);
            if (tip.Cursor is { } cursor) WriteCursor(writer, cursor);
            if (tip.Fork is { } fork)
            {
                writer.WriteGuid(fork.RootId);
                if (fork.Cursor is { } next) WriteCursor(writer, next);
                // Rebound IDs are already materialized in the leaves. The flag keeps the
                // delta comparison boundary without a second copy of the identity vector.
            }
            if (tip.Commit is { } audit)
            {
                byte fields = 0;
                if (audit.Caller != null) fields |= 1;
                if (audit.Message != null) fields |= 2;
                if (audit.Origin != null) fields |= 4;
                if (audit.CorrelationId != null) fields |= 8;
                writer.WriteByte(fields);
                if (audit.Caller != null) writer.WriteString(audit.Caller);
                if (audit.Message != null) writer.WriteString(audit.Message);
                if (audit.Origin != null) writer.WriteString(audit.Origin);
                if (audit.CorrelationId != null) writer.WriteString(audit.CorrelationId);
            }
            if (tip.Removed.Length > 1_000_000) throw new InvalidDataException("Oversized removal list.");
            writer.WriteInt32(tip.Removed.Length);
            byte[] previous = [];
            foreach (var path in tip.Removed) previous = writer.WritePrefixedString(path, previous);
            writer.WriteInt64(root.Count);
            writer.WriteInt64(root.FileCount);
            writer.WriteInt64(root.LogicalBytes);
            writer.WriteDigest(root.TreeHash);
            writer.WriteDigest(root.DirsDigest);
            writer.WriteInt32(root.DirsLength);
            if (root.ForkIdsLength > 0)
            {
                writer.WriteDigest(root.ForkIdsDigest!);
                writer.WriteInt32(root.ForkIdsLength);
            }
            writer.WriteInt32(root.Pages.Length);
            previous = [];
            foreach (var fence in root.Pages)
            {
                previous = writer.WritePrefixedString(fence.Last, previous);
                writer.WriteDigest(fence.Digest);
                writer.WriteInt32(fence.Count);
                writer.WriteGuid(Guid.ParseExact(fence.Owner.Key, "N"));
                writer.WriteInt64(fence.Offset);
                writer.WriteInt32(fence.Length);
                if (fence.Updates != null) writer.WriteBytes(fence.Updates);
            }
            return writer.ToArray();
        }

        private static void WriteCursor(BufferWriter writer, UsnCursor cursor)
        {
            writer.WriteString(cursor.VolumeId);
            writer.WriteInt64(unchecked((long)cursor.JournalId));
            writer.WriteInt64(cursor.NextUsn);
            writer.WriteInt64(unchecked((long)cursor.MaximumSize));
        }

        private static UsnCursor ReadCursor(ref BufferReader reader) =>
            new(reader.ReadString(), unchecked((ulong)reader.ReadInt64()), reader.ReadInt64())
                { MaximumSize = unchecked((ulong)reader.ReadInt64()) };

        // Validate each storage link using only the prefix, without allocating ancestor fence tables.
        internal static void CheckAncestor(ReadOnlySpan<byte> body, ReadOnlySpan<ManifestStamp> chain)
        {
            var reader = new BufferReader(body);
            if (reader.ReadGuid() != Guid.ParseExact(chain[0].Id.Key, "N")) throw new InvalidDataException("Foreign storage ancestor.");
            _ = reader.ReadInt64();
            _ = reader.ReadString();
            int parents = reader.ReadByte();
            if (parents > 2) throw new InvalidDataException("Invalid logical parent count.");
            _ = reader.ReadSpan(parents * 16);
            if (reader.ReadInt32() != chain.Length - 1 || (chain.Length > 1 &&
                (reader.ReadGuid() != Guid.ParseExact(chain[1].Id.Key, "N") || !reader.ReadSpan(32).SequenceEqual(chain[1].Digest))))
                throw new InvalidDataException("Broken generation chain.");
        }

        internal static PageRoot DecodeRoot(ReadOnlySpan<byte> body, byte[] digest, long rootOffset)
        {
            var reader = new BufferReader(body);
            var id = new GenerationId(reader.ReadGuid().ToString("N"));
            long ticks = reader.ReadInt64();
            if ((ulong)ticks > (ulong)DateTime.MaxValue.Ticks) throw new InvalidDataException("Invalid generation time.");
            string policy = reader.ReadString();
            int parentCount = reader.ReadByte();
            if (parentCount > 2) throw new InvalidDataException("Invalid logical parent count.");
            var parents = new GenerationId[parentCount];
            for (int i = 0; i < parents.Length; i++) parents[i] = new(reader.ReadGuid().ToString("N"));
            int depth = reader.ReadInt32();
            if (depth < 0 || depth > reader.Remaining / 48) throw new InvalidDataException("Invalid storage depth.");
            var chain = new ManifestStamp[depth + 1];
            chain[0] = new(id, digest);
            for (int i = 1; i < chain.Length; i++)
                chain[i] = new(new(reader.ReadGuid().ToString("N")), reader.ReadSpan(32).ToArray());
            byte flags = reader.ReadByte();
            if (((flags & 8) == 0 && (flags & 48) != 0) || (depth == 0 && (flags & 128) != 0))
                throw new InvalidDataException("Invalid generation flags.");
            Guid? rootId = (flags & 2) != 0 ? reader.ReadGuid() : null;
            UsnCursor? cursor = (flags & 4) != 0 ? ReadCursor(ref reader) : null;
            ForkTracking? fork = null;
            if ((flags & 8) != 0)
                fork = new(reader.ReadGuid(), (flags & 16) != 0 ? ReadCursor(ref reader) : null, (flags & 32) != 0 ? [] : null);
            CommitMetadata? commit = null;
            if ((flags & 64) != 0)
            {
                byte fields = reader.ReadByte();
                if (fields is 0 or > 15) throw new InvalidDataException("Invalid commit metadata flags.");
                commit = new()
                {
                    Caller = (fields & 1) != 0 ? reader.ReadString() : null,
                    Message = (fields & 2) != 0 ? reader.ReadString() : null,
                    Origin = (fields & 4) != 0 ? reader.ReadString() : null,
                    CorrelationId = (fields & 8) != 0 ? reader.ReadString() : null
                };
            }
            int removedCount = reader.ReadInt32();
            if (removedCount < 0 || removedCount > reader.Remaining / 2 || removedCount > 1_000_000)
                throw new InvalidDataException("Invalid removed name count.");
            var removed = new string[removedCount];
            byte[] scratch = new byte[512];
            int prevLen = 0;
            for (int i = 0; i < removedCount; i++) removed[i] = reader.ReadPrefixedString(ref scratch, ref prevLen);
            var header = new Revision(id, depth > 0 ? chain[1].Id : null, depth, cursor, rootId, policy, [], removed,
                parents, new DateTime(ticks, DateTimeKind.Utc), (flags & 1) != 0) { Fork = fork, Commit = commit };
            long count = reader.ReadInt64(), files = reader.ReadInt64(), bytes = reader.ReadInt64();
            string treeHash = reader.ReadDigest(), dirsDigest = reader.ReadDigest();
            int dirsLength = reader.ReadInt32();
            string? forkIdsDigest = (flags & 128) != 0 ? reader.ReadDigest() : null;
            int forkIdsLength = (flags & 128) != 0 ? reader.ReadInt32() : 0;
            int pageCount = reader.ReadInt32();
            if (pageCount < 0 || pageCount > reader.Remaining / 66) throw new InvalidDataException("Invalid page count.");
            var pages = new Fence[pageCount];
            prevLen = 0;
            for (int i = 0; i < pageCount; i++)
            {
                string last = reader.ReadPrefixedString(ref scratch, ref prevLen);
                string hash = reader.ReadDigest();
                int rows = reader.ReadInt32();
                if (rows is < 1 or > LeafCount) throw new InvalidDataException("Invalid fence row count.");
                var owner = new GenerationId(reader.ReadGuid().ToString("N"));
                long offset = reader.ReadInt64();
                int length = reader.ReadInt32();
                byte[]? updates = depth > 0 && owner == id ? reader.ReadSpan((rows + 7) / 8).ToArray() : null;
                pages[i] = new(last, hash, rows, owner, offset, length, updates);
            }
            reader.EnsureEnd();
            long dirsOffset = rootOffset - dirsLength;
            long forkIdsOffset = forkIdsLength > 0 ? dirsOffset - forkIdsLength : 0;
            return new(header, chain, count, files, bytes, treeHash, dirsDigest, dirsOffset, dirsLength, pages,
                forkIdsDigest, forkIdsOffset, forkIdsLength);
        }
        internal static byte[] EncodeLeaf(Item[] rows)
        {
            var writer = new BufferWriter(rows.Length * 112 + 16);
            writer.WriteBytes(LeafMagic);
            writer.WriteInt32(rows.Length);
            byte[] prevPath = [];
            foreach (var row in rows)
            {
                var entry = row.Entry;
                prevPath = writer.WritePrefixedString(entry.RelativePath, prevPath);
                byte flags = (byte)((int)entry.Kind & 0x07);
                bool hasSha = entry.Sha256 != null;
                bool hasOwner = row.Owner.HasValue;
                bool hasOwnerPath = row.OwnerPath != null;
                bool hasLogicalId = row.LogicalId != Guid.Empty;
                bool hasExtras = entry.FileId.HasValue || entry.LinkTarget != null || entry.InternalAbsolute ||
                    entry.Mode.HasValue || entry.SnapshotOnly;
                if (hasSha) flags |= 0x08;
                if (hasOwner) flags |= 0x10;
                if (hasOwnerPath) flags |= 0x20;
                if (hasLogicalId) flags |= 0x40;
                if (hasExtras) flags |= 0x80;
                writer.WriteByte(flags);
                writer.WriteByte((byte)row.Policy);
                writer.WriteInt32((int)row.Attributes);
                writer.WriteInt64(entry.Length);
                writer.WriteInt64(entry.LastWriteUtcTicks);
                if (hasSha) writer.WriteDigest(entry.Sha256!);
                if (hasOwner) writer.WriteGuid(Guid.ParseExact(row.Owner!.Value.Value, "N"));
                if (hasOwnerPath) writer.WriteString(row.OwnerPath!);
                if (hasLogicalId) writer.WriteGuid(row.LogicalId);
                if (hasExtras)
                {
                    byte extra = 0;
                    if (entry.FileId.HasValue) extra |= 0x01;
                    if (entry.LinkTarget != null) extra |= 0x02;
                    if (entry.InternalAbsolute) extra |= 0x04;
                    if (entry.Mode.HasValue) extra |= 0x08;
                    if (entry.SnapshotOnly) extra |= 0x10;
                    writer.WriteByte(extra);
                    if (entry.FileId is { } fid) writer.WriteGuid(fid);
                    if (entry.LinkTarget != null) writer.WriteString(entry.LinkTarget);
                    if (entry.Mode is { } mode) writer.WriteInt32((int)mode);
                }
            }
            return writer.ToArray();
        }

        internal static Item[] DecodeLeaf(ReadOnlySpan<byte> body)
        {
            var reader = new BufferReader(body);
            if (!reader.ReadSpan(5).SequenceEqual(LeafMagic)) throw new InvalidDataException("Invalid binary leaf magic.");
            int count = reader.ReadInt32();
            if (count is < 1 or > LeafCount) throw new InvalidDataException("Invalid binary leaf row count.");
            var rows = new Item[count];
            byte[] scratch = new byte[512];
            int prevLen = 0;
            for (int i = 0; i < count; i++)
            {
                string path = reader.ReadPrefixedString(ref scratch, ref prevLen);
                byte flags = reader.ReadByte();
                var kind = (EntryKind)(flags & 0x07);
                var policy = (EntryPolicy)reader.ReadByte();
                var attrs = (FileAttributes)reader.ReadInt32();
                long length = reader.ReadInt64();
                long ticks = reader.ReadInt64();
                string? sha = (flags & 0x08) != 0 ? reader.ReadDigest() : null;
                GenerationId? owner = (flags & 0x10) != 0 ? new GenerationId(reader.ReadGuid().ToString("N")) : null;
                string? ownerPath = (flags & 0x20) != 0 ? reader.ReadString() : null;
                Guid logicalId = (flags & 0x40) != 0 ? reader.ReadGuid() : Guid.Empty;
                Guid? fileId = null;
                string? linkTarget = null;
                bool internalAbs = false;
                UnixFileMode? mode = null;
                bool snapshotOnly = false;
                if ((flags & 0x80) != 0)
                {
                    byte extra = reader.ReadByte();
                    if ((extra & ~0x1F) != 0) throw new InvalidDataException("Invalid binary leaf extra flags.");
                    if ((extra & 0x01) != 0) fileId = reader.ReadGuid();
                    if ((extra & 0x02) != 0) linkTarget = reader.ReadString();
                    internalAbs = (extra & 0x04) != 0;
                    if ((extra & 0x08) != 0) mode = (UnixFileMode)reader.ReadInt32();
                    snapshotOnly = (extra & 0x10) != 0;
                }
                var entry = new TreeEntry(path, kind, length, ticks, fileId, sha, linkTarget, internalAbs, mode)
                {
                    SnapshotOnly = snapshotOnly
                };
                rows[i] = new Item(entry, owner, attrs, policy)
                {
                    LogicalId = logicalId,
                    OwnerPath = ownerPath
                };
            }
            reader.EnsureEnd();
            return rows;
        }

        internal static byte[] EncodeDirHashes(Dictionary<string, byte[]> hashes)
        {
            var ordered = hashes.Keys.Order(StringComparer.Ordinal).ToArray();
            var writer = new BufferWriter(ordered.Length * 48 + 16);
            writer.WriteBytes(DirsMagic);
            writer.WriteInt32(ordered.Length);
            byte[] prev = [];
            foreach (string dir in ordered)
            {
                prev = writer.WritePrefixedString(dir, prev);
                var digest = hashes[dir];
                if (digest is not { Length: 32 }) throw new InvalidDataException("Invalid directory hash.");
                writer.WriteBytes(digest);
            }
            return writer.ToArray();
        }

        internal static Dictionary<string, byte[]> DecodeDirHashes(ReadOnlySpan<byte> body)
        {
            var reader = new BufferReader(body);
            if (!reader.ReadSpan(5).SequenceEqual(DirsMagic)) throw new InvalidDataException("Invalid binary dir-hashes magic.");
            int count = reader.ReadInt32();
            if (count < 1 || count > reader.Remaining / 34) throw new InvalidDataException("Invalid binary dir-hashes count.");
            var result = new Dictionary<string, byte[]>(count, Trees.PathComparer);
            byte[] scratch = new byte[512];
            int prevLen = 0;
            for (int i = 0; i < count; i++)
            {
                string dir = reader.ReadPrefixedString(ref scratch, ref prevLen);
                byte[] digest = reader.ReadSpan(32).ToArray();
                if ((i == 0 ? dir != "" : !IsCanonicalPath(dir)) || !result.TryAdd(dir, digest))
                    throw new InvalidDataException("Invalid directory hash path.");
            }
            reader.EnsureEnd();
            return result;
        }

        private sealed class BufferWriter(int initialCapacity)
        {
            private readonly ArrayBufferWriter<byte> buffer = new(initialCapacity);
            private int expanded;

            internal void WriteByte(byte value)
            {
                var span = buffer.GetSpan(1);
                span[0] = value;
                buffer.Advance(1);
            }

            internal void WriteBytes(ReadOnlySpan<byte> bytes) => buffer.Write(bytes);

            internal void WriteInt32(int value)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(4), value);
                buffer.Advance(4);
            }

            internal void WriteInt64(long value)
            {
                BinaryPrimitives.WriteInt64LittleEndian(buffer.GetSpan(8), value);
                buffer.Advance(8);
            }

            internal void WriteVarUInt(uint value)
            {
                var span = buffer.GetSpan(5);
                int n = 0;
                while (value >= 0x80)
                {
                    span[n++] = (byte)(value | 0x80);
                    value >>= 7;
                }
                span[n++] = (byte)value;
                buffer.Advance(n);
            }

            internal void WriteGuid(Guid value)
            {
                value.TryWriteBytes(buffer.GetSpan(16));
                buffer.Advance(16);
            }

            internal void WriteDigest(string hex)
            {
                if (!Trees.IsDigest(hex)) throw new InvalidDataException("Invalid digest.");
                var dest = buffer.GetSpan(32);
                if (Convert.FromHexString(hex, dest, out _, out int written) != OperationStatus.Done || written != 32)
                    throw new InvalidDataException("Invalid digest.");
                buffer.Advance(32);
            }

            internal void WriteString(string text)
            {
                int count = StrictUtf8.GetByteCount(text);
                if (count > 65536) throw new InvalidDataException("Oversized string in binary page.");
                WriteVarUInt((uint)count);
                StrictUtf8.GetBytes(text, buffer.GetSpan(count));
                buffer.Advance(count);
            }

            internal byte[] WritePrefixedString(string text, byte[] previous)
            {
                byte[] current = StrictUtf8.GetBytes(text);
                if (current.Length > 65536 || (expanded += current.Length) > MaxExpandedPathBytes)
                    throw new InvalidDataException("Oversized paths in binary page.");
                int max = Math.Min(previous.Length, current.Length);
                int shared = 0;
                while (shared < max && previous[shared] == current[shared]) shared++;
                WriteVarUInt((uint)shared);
                WriteVarUInt((uint)(current.Length - shared));
                if (current.Length > shared) WriteBytes(current.AsSpan(shared));
                return current;
            }

            internal byte[] ToArray() => buffer.WrittenSpan.ToArray();
        }

        private ref struct BufferReader(ReadOnlySpan<byte> data)
        {
            private readonly ReadOnlySpan<byte> data = data;
            private int pos, expanded;
            internal int Remaining => data.Length - pos;

            internal byte ReadByte()
            {
                if (pos >= data.Length) throw new InvalidDataException("Truncated binary page.");
                return data[pos++];
            }

            internal ReadOnlySpan<byte> ReadSpan(int length)
            {
                if (length < 0 || length > data.Length - pos) throw new InvalidDataException("Truncated binary page.");
                var slice = data.Slice(pos, length);
                pos += length;
                return slice;
            }

            internal int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(ReadSpan(4));
            internal long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(ReadSpan(8));
            internal Guid ReadGuid() => new(ReadSpan(16));
            internal string ReadDigest() => Convert.ToHexString(ReadSpan(32));

            internal uint ReadVarUInt()
            {
                uint result = 0;
                int shift = 0;
                while (true)
                {
                    if (shift >= 35) throw new InvalidDataException("Invalid varint in binary page.");
                    byte b = ReadByte();
                    if ((shift == 28 && b > 15) || (shift > 0 && b == 0))
                        throw new InvalidDataException("Noncanonical varint in binary page.");
                    result |= (uint)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0) return result;
                    shift += 7;
                }
            }

            internal string ReadString()
            {
                uint len = ReadVarUInt();
                if (len > 65536) throw new InvalidDataException("Oversized string in binary page.");
                try { return StrictUtf8.GetString(ReadSpan((int)len)); }
                catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid UTF-8 in binary page.", e); }
            }

            internal string ReadPrefixedString(ref byte[] scratch, ref int prevLen)
            {
                uint sharedU = ReadVarUInt();
                uint suffixU = ReadVarUInt();
                if (sharedU > (uint)prevLen || suffixU > 65536) throw new InvalidDataException("Invalid prefix-compressed path.");
                int shared = (int)sharedU, suffix = (int)suffixU;
                int total = shared + suffix;
                // Bound total decompression even when many short suffixes reuse a very long prefix.
                if (total > 65536 || (expanded += total) > MaxExpandedPathBytes)
                    throw new InvalidDataException("Oversized paths in binary page.");
                if (total > scratch.Length) Array.Resize(ref scratch, Math.Max(total, scratch.Length * 2));
                if (suffix > 0) ReadSpan(suffix).CopyTo(scratch.AsSpan(shared));
                prevLen = total;
                try { return StrictUtf8.GetString(scratch, 0, total); }
                catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid UTF-8 path in binary page.", e); }
            }

            internal void EnsureEnd()
            {
                if (pos != data.Length) throw new InvalidDataException("Trailing bytes in binary page.");
            }
        }
    }
}
