using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Starry;

internal static partial class Btrfs
{
    // TREE_SEARCH_V2: 104-byte key, 8-byte capacity, then packed header/item pairs.
    // tree_id = 0 always scopes the search to the subvolume of the supplied fd.
    private const int SearchPrefix = 112;
    private const ulong LastInode = ulong.MaxValue - 255;
    private const uint ExtentData = 108;
    internal readonly record struct SearchKey(ulong ObjectId, uint Type, ulong Offset);

    private static void PrepareSearch(Span<byte> buffer, SearchKey min, SearchKey max, ulong since, uint count)
    {
        buffer[..SearchPrefix].Clear();
        WriteUInt64LittleEndian(buffer[8..], min.ObjectId);
        WriteUInt64LittleEndian(buffer[16..], max.ObjectId);
        WriteUInt64LittleEndian(buffer[24..], min.Offset);
        WriteUInt64LittleEndian(buffer[32..], max.Offset);
        WriteUInt64LittleEndian(buffer[40..], since);
        WriteUInt64LittleEndian(buffer[48..], ulong.MaxValue);
        WriteUInt32LittleEndian(buffer[56..], min.Type);
        WriteUInt32LittleEndian(buffer[60..], max.Type);
        WriteUInt32LittleEndian(buffer[64..], count);
        WriteUInt64LittleEndian(buffer[104..], (ulong)(buffer.Length - SearchPrefix));
    }

    // An effective capability in a child user namespace doesn't necessarily authorize the
    // ioctl. Probe only the exact inode requested by the caller, with no volume-wide scan.
    private static bool ProbeSearch(SafeFileHandle fd, ulong objectId)
    {
        Span<byte> buffer = stackalloc byte[SearchPrefix + 256];
        var inode = new SearchKey(objectId, 1, 0);
        PrepareSearch(buffer, inode, inode, 0, 1);
        return Control(fd, TreeSearchV2, buffer) && ReadUInt32LittleEndian(buffer[64..]) == 1;
    }

    // find-new hints only. Neither an empty result nor an unchanged root generation proves
    // the absence of writes, unlinks, renames, hole punches, truncation or metadata changes.
    // Store must still enumerate and hash this *same* frozen candidate in full.
    internal static bool TryFindNew(string path, BtrfsInfo expected, ulong sinceGeneration, out ulong[] inodeCandidates)
    {
        inodeCandidates = [];
        using var fd = Open(path);
        if (fd == null || !expected.CanTreeSearch || !expected.ReadOnly || !ReadInfo(fd, out var info) || !Matches(info, expected) ||
            !info.ReadOnly || info.Generation != expected.Generation || sinceGeneration > info.Generation ||
            !HasAdmin() || !NoChildren(fd) || !Mount(info, path, out _)) return false;
        var min = new SearchKey(256, 0, 0);
        var max = new SearchKey(LastInode, 255, ulong.MaxValue);
        var ids = new List<ulong>();
        Span<byte> buffer = new byte[SearchPrefix + 128 * 1024];
        // Bound even a privileged request. Never export partial results on overflow,
        // permission loss, a malformed page, changed root, or an exhausted budget.
        for (int page = 0; page < 2048; page++)
        {
            PrepareSearch(buffer, min, max, sinceGeneration, 4096);
            if (!Control(fd, TreeSearchV2, buffer)) return false;
            uint count = ReadUInt32LittleEndian(buffer[64..]);
            if (count == 0)
            {
                if (!ReadInfo(fd, out var after) || !Matches(after, info) || !after.ReadOnly ||
                    after.Generation != info.Generation || !IsSameRoot(path, info)) return false;
                inodeCandidates = ids.ToArray();
                return true;
            }
            if (!CollectExtents(buffer[SearchPrefix..], count, sinceGeneration, ref min, ids)) return false;
        }
        return false;
    }

    internal static bool CollectExtents(ReadOnlySpan<byte> items, uint count, ulong since,
        ref SearchKey min, List<ulong> ids)
    {
        if (count > 4096) return false;
        for (uint i = 0; i < count; i++)
        {
            if (items.Length < 32) return false;
            ulong id = ReadUInt64LittleEndian(items[8..]);
            ulong offset = ReadUInt64LittleEndian(items[16..]);
            uint type = ReadUInt32LittleEndian(items[24..]);
            uint length = ReadUInt32LittleEndian(items[28..]);
            if (length > items.Length - 32 || type > 255 || id > LastInode || id < min.ObjectId ||
                id == min.ObjectId && (type < min.Type || type == min.Type && offset < min.Offset)) return false;
            // Header.transid dates a metadata *leaf*. Inspect the individual little-endian
            // btrfs_file_extent_item.generation instead (include inline and prealloc data).
            if (type == ExtentData)
            {
                if (length < 21) return false;
                if (ReadUInt64LittleEndian(items[32..]) >= since && (ids.Count == 0 || ids[^1] != id))
                {
                    if (ids.Count >= 1_000_000) return false;
                    ids.Add(id);
                }
            }
            items = items[(32 + (int)length)..];
            // Search keys are one lexicographic 136-bit interval, NOT independent filters.
            min = offset != ulong.MaxValue ? new(id, type, offset + 1) :
                type < 255 ? new(id, type + 1, 0) : new(id + 1, 0, 0);
            if (min.ObjectId > LastInode) return false;
        }
        return true;
    }
}
