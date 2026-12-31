using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Starry.Store;

public sealed record PageIndexReport(GenerationId Generation, int Pages, int SharedPages, int RewrittenPages, bool Incremental);
public sealed record IndexedChildren(IReadOnlyList<TreeEntry> Entries, string? NextAfter);

public sealed partial class SnapshotStore
{
    // manifest.bin = FFPG4 | root length | SHA256(root) | local leaves | directory hashes | root.
    // A fence owns (previous, Last] and identifies an immutable byte range in this generation or
    // one of its storage ancestors. Only locally rewritten delta leaves have an update bitmap.
    private const int LeafCount = 256;
    private const int HeaderLength = 5 + 4 + 32;
    private const int MaxPageBytes = 64 * 1024 * 1024;
    private const int MaxExpandedPathBytes = MaxPageBytes * 4;
    private sealed record Fence(string Last, string Digest, int Count, GenerationId Owner, long Offset, int Length, byte[]? Updates);
    private sealed record PageRoot(Revision Header, ManifestStamp[] Chain, long Count, long FileCount, long LogicalBytes,
        string TreeHash, string DirsDigest, long DirsOffset, int DirsLength, Fence[] Pages,
        string? ForkIdsDigest = null, long ForkIdsOffset = 0, int ForkIdsLength = 0);

    private static ReadOnlySpan<char> ParentSpan(string path)
    {
        int slash = path.LastIndexOf(Path.DirectorySeparatorChar);
        return slash <= 0 ? ReadOnlySpan<char>.Empty : path.AsSpan(0, slash);
    }
    private static int CompareNames(string x, string y)
    {
        int parent = ParentSpan(x).CompareTo(ParentSpan(y),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return parent != 0 ? parent : Trees.PathComparer.Compare(x, y);
    }
    private static int FindLeaf(Fence[] pages, string name)
    {
        int lo = 0, hi = pages.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (CompareNames(pages[mid].Last, name) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
    private static int FindParentStart(Fence[] pages, string parent)
    {
        int lo = 0, hi = pages.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Trees.PathComparer.Compare(Path.GetDirectoryName(pages[mid].Last), parent) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
    private static bool IsCanonicalPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { return Trees.CheckedRelative(path) == path; }
        catch (ArgumentException) { return false; }
    }

    private FileStream OpenManifest(GenerationId id)
    {
        string path = ManifestPath(id);
        Trees.NoLinks(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    private static byte[] RootBytes(FileStream file, out byte[] digest, out long offset)
    {
        Span<byte> header = stackalloc byte[HeaderLength];
        if (file.Length < header.Length) throw new InvalidDataException("Truncated Store v4 manifest.");
        file.ReadExactly(header);
        if (!header[..5].SequenceEqual(PagedIndexBinary.RootMagic))
            throw new InvalidDataException("Incompatible manifest. Expected an FFPG Store v4 root.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[5..]);
        offset = file.Length - length;
        if (length is < 1 or > MaxPageBytes || offset < HeaderLength) throw new InvalidDataException("Invalid root size.");
        file.Position = offset;
        byte[] body = GC.AllocateUninitializedArray<byte>(length);
        file.ReadExactly(body);
        digest = SHA256.HashData(body);
        if (!digest.AsSpan().SequenceEqual(header[9..])) throw new InvalidDataException("Damaged generation root.");
        return body;
    }

    private PageRoot ReadLocalRoot(GenerationId id)
    {
        using var file = OpenManifest(id);
        var body = RootBytes(file, out var digest, out long offset);
        var root = PagedIndexBinary.DecodeRoot(body, digest, offset);
        ValidateRoot(root, id);
        return root;
    }

    private static void ValidateRoot(PageRoot root, GenerationId id)
    {
        ValidateRevision(root.Header, id);
        if (root.DirsLength is < 1 or > MaxPageBytes || root.Count is < 0 or > int.MaxValue ||
            root.FileCount < 0 || root.FileCount > root.Count || root.LogicalBytes < 0 || root.Chain.Length != root.Header.Depth + 1)
            throw new InvalidDataException("Invalid page totals.");
        if (root.ForkIdsLength < 0 || root.ForkIdsLength > MaxPageBytes ||
            (root.ForkIdsLength > 0 && (root.Header.Depth == 0 || root.ForkIdsDigest == null ||
                root.ForkIdsLength != 9 + root.Count * 16 || root.ForkIdsOffset != root.DirsOffset - root.ForkIdsLength)))
            throw new InvalidDataException("Invalid fork identity table.");
        var owners = new HashSet<GenerationId>();
        foreach (var stamp in root.Chain)
            if (!owners.Add(stamp.Id)) throw new InvalidDataException("Cyclic storage chain.");
        long count = 0, offset = HeaderLength;
        string? last = null;
        foreach (var fence in root.Pages)
        {
            if (!IsCanonicalPath(fence.Last) || (last != null && CompareNames(last, fence.Last) >= 0) ||
                fence.Count is < 1 or > LeafCount || fence.Length is < 1 or > MaxPageBytes ||
                fence.Offset < HeaderLength || !owners.Contains(fence.Owner)) throw new InvalidDataException("Invalid page fence.");
            if (fence.Owner == id)
            {
                if (fence.Offset != offset) throw new InvalidDataException("Non-contiguous local page.");
                offset += fence.Length;
                if (fence.Updates is { } bits && fence.Count % 8 != 0 && (bits[^1] >> (fence.Count % 8)) != 0)
                    throw new InvalidDataException("Invalid update mask.");
            }
            else if (root.Header.Fork?.ParentIds != null && root.ForkIdsLength == 0)
                throw new InvalidDataException("Incomplete identity rebind.");
            count += fence.Count;
            last = fence.Last;
        }
        long expectedEnd = root.ForkIdsLength > 0 ? root.ForkIdsOffset : root.DirsOffset;
        if (count != root.Count || offset != expectedEnd) throw new InvalidDataException("Incomplete page index.");
    }

    private PageRoot ReadRoot(GenerationId id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = ReadLocalRoot(id);
        VerifyAncestors(root, ct);
        return root;
    }

    // The directory pins ancestor roots. Point reads need only those roots and the selected leaves.
    private void VerifyAncestors(PageRoot root, CancellationToken ct)
    {
        for (int i = 1; i < root.Chain.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var stamp = root.Chain[i];
            using var file = OpenManifest(stamp.Id);
            var body = RootBytes(file, out byte[] actual, out _);
            if (!actual.AsSpan().SequenceEqual(stamp.Digest)) throw new InvalidDataException("Storage ancestor changed.");
            PagedIndexBinary.CheckAncestor(body, root.Chain.AsSpan(i));
        }
    }

    // A scan reuses a bounded number of owner handles and one buffer. No decoded row aliases it.
    private sealed class PageReader(SnapshotStore store) : IDisposable
    {
        private readonly Dictionary<GenerationId, FileStream> files = [];
        private byte[]? buffer;

        internal ReadOnlySpan<byte> Read(GenerationId owner, long offset, int length, string digest)
        {
            if (!files.TryGetValue(owner, out var file))
            {
                if (files.Count == 32) CloseFiles();
                files.Add(owner, file = store.OpenManifest(owner));
            }
            if (offset < HeaderLength || length is < 1 or > MaxPageBytes || offset > file.Length - length)
                throw new InvalidDataException("Invalid page range.");
            if (buffer == null || buffer.Length < length)
            {
                var next = ArrayPool<byte>.Shared.Rent(length);
                if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
                buffer = next;
            }
            var bytes = buffer.AsSpan(0, length);
            if (file.Position != offset) file.Position = offset;
            file.ReadExactly(bytes);
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(bytes, hash);
            if (Convert.ToHexString(hash) != digest) throw new InvalidDataException("Damaged manifest page.");
            return bytes;
        }

        private void CloseFiles()
        {
            foreach (var file in files.Values) file.Dispose();
            files.Clear();
        }
        public void Dispose()
        {
            if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
            buffer = null;
            CloseFiles();
        }
    }

    // Only resident sessions retain decoded leaves. Every hit still reads and authenticates
    // the complete on-disk page against the current root and checks both neighboring fences.
    private readonly Dictionary<string, LinkedListNode<(string Digest, Item[] Rows)>> decoded = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Digest, Item[] Rows)> recent = new();

    private Item[] ReadLeaf(Fence fence, string? before, PageReader? scan = null)
    {
        using var single = scan == null ? new PageReader(this) : null;
        var bytes = (scan ?? single!).Read(fence.Owner, fence.Offset, fence.Length, fence.Digest);
        int limit = Math.Min(Options.CachedLeafPages, Options.ReadIndexCacheEntries / LeafCount);
        if (limit > 0)
        {
            lock (decoded)
            {
                if (decoded.TryGetValue(fence.Digest, out var hit))
                {
                    var found = hit.Value.Rows;
                    if (found.Length != fence.Count || found[^1].Path != fence.Last ||
                        before != null && CompareNames(before, found[0].Path) >= 0)
                        throw new InvalidDataException("Invalid cached leaf fence.");
                    recent.Remove(hit);
                    recent.AddFirst(hit);
                    return found;
                }
            }
        }
        var rows = PagedIndexBinary.DecodeLeaf(bytes);
        if (rows.Length != fence.Count) throw new InvalidDataException("Incorrect leaf size.");
        foreach (var row in rows)
        {
            ValidateItem(row);
            TreeManifest.ValidateMetadata(row.Entry, hashContents: true);
            if (before != null && CompareNames(before, row.Path) >= 0) throw new InvalidDataException("Unordered leaf.");
            before = row.Path;
        }
        if (rows[^1].Path != fence.Last) throw new InvalidDataException("Truncated leaf.");
        if (limit > 0 && bytes.Length <= 128 * 1024 &&
            rows.Sum(row => (long)row.Path.Length + (row.OwnerPath?.Length ?? 0) + (row.Entry.LinkTarget?.Length ?? 0)) <= 65536)
        {
            lock (decoded)
            {
                if (!decoded.ContainsKey(fence.Digest))
                {
                    if (decoded.Count >= limit)
                    {
                        decoded.Remove(recent.Last!.Value.Digest);
                        recent.RemoveLast();
                    }
                    decoded.Add(fence.Digest, recent.AddFirst((fence.Digest, rows)));
                }
            }
        }
        return rows;
    }

    private static Dictionary<string, byte[]> ReadDirHashes(PageRoot root, PageReader scan)
    {
        var hashes = PagedIndexBinary.DecodeDirHashes(scan.Read(root.Header.Id, root.DirsOffset, root.DirsLength, root.DirsDigest));
        if (Convert.ToHexString(hashes[""]) != root.TreeHash) throw new InvalidDataException("Directory root mismatch.");
        return hashes;
    }

    private static byte[]? ReadForkIds(PageRoot root, PageReader scan)
    {
        if (root.ForkIdsLength == 0) return null;
        var body = scan.Read(root.Header.Id, root.ForkIdsOffset, root.ForkIdsLength, root.ForkIdsDigest!);
        if (body.Length != 9 + root.Count * 16 || !body[..5].SequenceEqual(PagedIndexBinary.ForkIdsMagic) ||
            BinaryPrimitives.ReadInt32LittleEndian(body[5..]) != root.Count)
            throw new InvalidDataException("Damaged fork identity table.");
        return body[9..].ToArray();
    }

    private Revision ReadRows(PageRoot root, PageReader scan, bool includeInherited, Action<Item>? visit, CancellationToken ct)
    {
        byte[]? forkIds = includeInherited ? ReadForkIds(root, scan) : null;
        string[]? leafOrder = includeInherited && Options.ReadIndexCacheEntries > 0 &&
            root.Count is > 0 && root.Count <= Options.ReadIndexCacheEntries ? new string[root.Count] : null;
        var updates = new List<Item>();
        string? before = null;
        int rowOffset = 0;
        foreach (var page in root.Pages)
        {
            ct.ThrowIfCancellationRequested();
            bool local = page.Owner == root.Header.Id;
            if (local || includeInherited)
            {
                var rows = ReadLeaf(page, before, scan);
                for (int i = 0; i < rows.Length; i++)
                {
                    var item = rows[i];
                    if (leafOrder != null) leafOrder[rowOffset + i] = item.Path;
                    if (forkIds != null)
                    {
                        var fid = new Guid(forkIds.AsSpan((rowOffset + i) * 16, 16));
                        Guid? bound = fid == Guid.Empty ? null : fid;
                        if (item.Entry.FileId != bound) item = item with { Entry = item.Entry with { FileId = bound } };
                    }
                    visit?.Invoke(item);
                    if (local && (page.Updates == null || (page.Updates[i / 8] & (1 << (i % 8))) != 0)) updates.Add(item);
                }
            }
            rowOffset += page.Count;
            before = page.Last;
        }
        if (leafOrder != null && rowOffset == leafOrder.Length)
            leafOrderCache = new(root.Header.Id, root.Chain[0].Digest, leafOrder);
        updates.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        return root.Header with { Updates = [.. updates] };
    }

    private static void ValidateTotals(PageRoot root, TreeManifest tree)
    {
        if (tree.Entries.Count != root.Count || tree.FileCount != root.FileCount || tree.LogicalBytes != root.LogicalBytes)
            throw new InvalidDataException("Generation totals do not match its leaves.");
    }

    /// <summary>Report the page layout recorded at publication without modifying the generation.</summary>
    public PageIndexReport GetPageIndexReport(GenerationId generation, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        var root = ReadRoot(generation, ct);
        int shared = root.Pages.Count(page => page.Owner != generation);
        return new(generation, root.Pages.Length, shared, root.Pages.Length - shared,
            root.Header.StorageParent != null && (root.Header.Fork?.ParentIds == null || shared > 0));
    }

    private byte[] WritePages(FileStream file, Revision tip, CancellationToken ct, long? entryCount, DirectoryIndex? liveIndex = null)
    {
        ValidateRevision(tip, tip.Id);
        var parent = tip.StorageParent is { } prior ? ReadRoot(prior, ct) : null;
        if (parent != null && parent.Header.Depth + 1 != tip.Depth) throw new InvalidDataException("Broken generation chain.");
        var updates = parent == null ? null : new HashSet<string>(Trees.PathComparer);
        foreach (var item in tip.Updates)
        {
            ValidateItem(item);
            if (updates != null && !updates.Add(item.Path)) throw new InvalidDataException("Duplicate generation update.");
        }
        file.Position = HeaderLength;
        using var scan = new PageReader(this);
        var pages = new List<Fence>();
        long files, bytes;
        Dictionary<string, byte[]> hashes;
        byte[]? forkIdsPayload = null;
        List<Item[]>? fullLeaves = null;
        if (parent == null)
        {
            var tree = new TreeManifest(tip.Updates.Select(item => item.Entry).ToArray(), true);
            files = tree.FileCount;
            bytes = tree.LogicalBytes;
            hashes = tree.DirectoryHashes;
            if (Options.ReadIndexCacheEntries > 0 && tip.Updates.Length is > 0 && tip.Updates.Length <= Options.ReadIndexCacheEntries)
                fullLeaves = [];
            SaveLeaves(tip.Updates, null, fullLeaves);
        }
        else
        {
            byte[]? parentForkIds = null;
            if (tip.Fork is { ParentIds: { } ids } fork)
            {
                if (fork.RootId == Guid.Empty || ids.Length != 16L * parent.Count)
                    throw new InvalidDataException("Invalid fork identity vector.");
                if (liveIndex == null)
                {
                    var rebuilt = new DirectoryIndex();
                    _ = ReadDirHashes(parent, scan);
                    _ = ReadRows(parent, scan, true, item => rebuilt.Set(item.Path, item), ct);
                    ValidateTotals(parent, rebuilt.Tree());
                    if (!rebuilt.BindIdentities(ids, fork.RootId)) throw new InvalidDataException("Invalid fork identity vector.");
                    foreach (var name in tip.Removed) rebuilt.Set(name, null);
                    foreach (var item in tip.Updates) rebuilt.Set(item.Path, item);
                    liveIndex = rebuilt;
                }
                else
                {
                    var seen = new HashSet<Guid>((int)parent.Count);
                    var guids = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Guid>(ids);
                    for (int i = 0; i < guids.Length; i++)
                    {
                        Guid g = guids[i];
                        if (g == Guid.Empty || g == fork.RootId || !seen.Add(g))
                            throw new InvalidDataException("Invalid fork identity vector.");
                    }
                }
            }
            else if (parent.ForkIdsLength > 0)
            {
                parentForkIds = ReadForkIds(parent, scan);
            }

            hashes = ReadDirHashes(parent, scan);
            files = parent.FileCount;
            bytes = parent.LogicalBytes;
            var dirty = new HashSet<string>(Trees.PathComparer);
            var removed = new HashSet<string>(Trees.PathComparer);
            var groups = new Dictionary<int, Dictionary<string, Item?>>();
            foreach (var name in tip.Removed) Group(name, null);
            foreach (var item in tip.Updates) Group(item.Path, item);
            void Group(string name, Item? item)
            {
                int bucket = Math.Min(FindLeaf(parent.Pages, name), Math.Max(0, parent.Pages.Length - 1));
                if (!groups.TryGetValue(bucket, out var group)) groups.Add(bucket, group = new(Trees.PathComparer));
                group[name] = item;
            }
            var written = new Dictionary<string, Item[]>(StringComparer.Ordinal);
            List<(int Bucket, Item[]? OldRows, List<Item[]> NewLeaves)>? bucketTrack =
                parentForkIds != null || tip.Fork?.ParentIds != null ? [] : null;
            for (int i = 0; i < Math.Max(1, parent.Pages.Length); i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!groups.TryGetValue(i, out var edits))
                {
                    if (i < parent.Pages.Length)
                    {
                        pages.Add(parent.Pages[i] with { Updates = null });
                        bucketTrack?.Add((i, null, []));
                    }
                    continue;
                }
                Item[]? oldRows = parent.Pages.Length == 0 ? null :
                    ReadLeaf(parent.Pages[i], i == 0 ? null : parent.Pages[i - 1].Last, scan);
                var map = oldRows == null ? new Dictionary<string, Item>(Trees.PathComparer) :
                    oldRows.ToDictionary(item => item.Path, Trees.PathComparer);
                foreach (var (name, item) in edits)
                {
                    map.Remove(name, out var old);
                    if (old?.Entry.Kind == EntryKind.File) { files--; bytes = checked(bytes - old.Entry.Length); }
                    if (item?.Entry.Kind == EntryKind.File) { files++; bytes = checked(bytes + item.Entry.Length); }
                    if (old?.Entry.Kind == EntryKind.Directory && item?.Entry.Kind != EntryKind.Directory) removed.Add(name);
                    if (item?.Entry.Kind == EntryKind.Directory) dirty.Add(item.Path);
                    for (string? p = Path.GetDirectoryName(name); p != null; p = p.Length == 0 ? null : Path.GetDirectoryName(p))
                        dirty.Add(p);
                    if (item != null)
                    {
                        TreeManifest.ValidateMetadata(item.Entry, hashContents: true);
                        map.Add(item.Path, item);
                    }
                }
                List<Item[]>? emitted = bucketTrack != null ? [] : null;
                SaveLeaves(map.Values, written, emitted);
                bucketTrack?.Add((i, oldRows, emitted!));
            }
            foreach (string gone in removed) hashes.Remove(gone);
            var fences = pages.ToArray();
            foreach (var dir in dirty.OrderByDescending(static p => p.Length))
            {
                if (removed.Contains(dir)) continue;
                ct.ThrowIfCancellationRequested();
                var children = CollectDirectChildren(fences, dir, written, ct, scan);
                children.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
                hashes[dir] = TreeManifest.HashDirectory(children, child => hashes.TryGetValue(child, out var hash)
                    ? hash : throw new InvalidDataException("Missing directory hash."));
            }

            long totalCount = pages.Sum(static page => (long)page.Count);
            if (bucketTrack != null && totalCount > 0)
            {
                if (totalCount > (MaxPageBytes - 9) / 16) throw new InvalidDataException("Oversized fork identity table.");
                forkIdsPayload = GC.AllocateUninitializedArray<byte>(9 + (int)totalCount * 16);
                PagedIndexBinary.ForkIdsMagic.CopyTo(forkIdsPayload);
                BinaryPrimitives.WriteInt32LittleEndian(forkIdsPayload.AsSpan(5), (int)totalCount);
                if (tip.Fork?.ParentIds != null)
                {
                    var forkRoot = tip.Fork.RootId;
                    if (liveIndex!.Items.Count != totalCount)
                        throw new InvalidDataException("Fork identity count mismatch.");
                    string[]? cachedOrder = null;
                    var cached = leafOrderCache;
                    if (cached != null && cached.Id == parent.Header.Id &&
                        cached.Digest.AsSpan().SequenceEqual(parent.Chain[0].Digest) &&
                        cached.Order.Length == parent.Count)
                    {
                        cachedOrder = cached.Order;
                    }
                    if (cachedOrder != null && cachedOrder.Length == parent.Count)
                    {
                        int parentRow = 0, outRow = 0;
                        foreach (var (bucket, oldRows, newLeaves) in bucketTrack)
                        {
                            int parentBucketCount = bucket < parent.Pages.Length ? parent.Pages[bucket].Count : 0;
                            if (oldRows == null && newLeaves.Count == 0)
                            {
                                if (cachedOrder[parentRow + parentBucketCount - 1] != parent.Pages[bucket].Last)
                                    throw new InvalidDataException("Cached leaf order mismatch.");
                                for (int k = 0; k < parentBucketCount; k++)
                                {
                                    var fid = liveIndex.Items[cachedOrder[parentRow + k]].Entry.FileId ?? Guid.Empty;
                                    if (fid == Guid.Empty || fid == forkRoot)
                                        throw new InvalidDataException("Invalid fork identity vector.");
                                    fid.TryWriteBytes(forkIdsPayload.AsSpan(9 + outRow * 16));
                                    outRow++;
                                }
                            }
                            else
                            {
                                foreach (var leaf in newLeaves)
                                    for (int k = 0; k < leaf.Length; k++)
                                    {
                                        var fid = liveIndex.Items[leaf[k].Path].Entry.FileId ?? Guid.Empty;
                                        if (fid == forkRoot)
                                            throw new InvalidDataException("Invalid fork identity vector.");
                                        fid.TryWriteBytes(forkIdsPayload.AsSpan(9 + outRow * 16));
                                        outRow++;
                                    }
                            }
                            parentRow += parentBucketCount;
                        }
                        if (outRow != totalCount) throw new InvalidDataException("Fork identity write mismatch.");
                    }
                    else
                    {
                        var sorted = liveIndex.Items.Values.ToArray();
                        Array.Sort(sorted, static (a, b) => CompareNames(a.Path, b.Path));
                        for (int k = 0; k < sorted.Length; k++)
                        {
                            var fid = sorted[k].Entry.FileId ?? Guid.Empty;
                            if (fid == forkRoot)
                                throw new InvalidDataException("Invalid fork identity vector.");
                            fid.TryWriteBytes(forkIdsPayload.AsSpan(9 + k * 16));
                        }
                    }
                }
                else
                {
                    int parentRow = 0, outRow = 0;
                    foreach (var (bucket, oldRows, newLeaves) in bucketTrack)
                    {
                        int parentBucketCount = bucket < parent.Pages.Length ? parent.Pages[bucket].Count : 0;
                        if (oldRows == null && newLeaves.Count == 0)
                        {
                            Buffer.BlockCopy(parentForkIds!, parentRow * 16, forkIdsPayload, 9 + outRow * 16, parentBucketCount * 16);
                            outRow += parentBucketCount;
                        }
                        else
                        {
                            var edits = groups[bucket];
                            Dictionary<string, int>? oldPos = null;
                            if (oldRows != null)
                            {
                                oldPos = new(oldRows.Length, Trees.PathComparer);
                                for (int k = 0; k < oldRows.Length; k++) oldPos.Add(oldRows[k].Path, parentRow + k);
                            }
                            foreach (var leaf in newLeaves)
                                for (int k = 0; k < leaf.Length; k++)
                                {
                                    var row = leaf[k];
                                    if (edits.TryGetValue(row.Path, out var edited))
                                        (edited?.Entry.FileId ?? Guid.Empty).TryWriteBytes(forkIdsPayload.AsSpan(9 + outRow * 16));
                                    else if (oldPos != null && oldPos.TryGetValue(row.Path, out int prevIdx))
                                        Buffer.BlockCopy(parentForkIds!, prevIdx * 16, forkIdsPayload, 9 + outRow * 16, 16);
                                    else
                                        (row.Entry.FileId ?? Guid.Empty).TryWriteBytes(forkIdsPayload.AsSpan(9 + outRow * 16));
                                    outRow++;
                                }
                        }
                        parentRow += parentBucketCount;
                    }
                    if (outRow != totalCount) throw new InvalidDataException("Fork identity splice mismatch.");
                }
            }
        }
        long count = pages.Sum(static page => (long)page.Count);
        if (entryCount.HasValue && count != entryCount) throw new InvalidDataException("Generation entry count mismatch.");
        long forkIdsOffset = 0;
        int forkIdsLength = 0;
        string? forkIdsDigest = null;
        if (forkIdsPayload != null)
        {
            forkIdsOffset = file.Position;
            forkIdsLength = forkIdsPayload.Length;
            forkIdsDigest = WriteBlock(forkIdsPayload);
        }
        long dirsOffset = file.Position;
        byte[] dirs = PagedIndexBinary.EncodeDirHashes(hashes);
        string dirsDigest = WriteBlock(dirs);
        ManifestStamp[] chain = [new(tip.Id, []), .. parent?.Chain ?? []];
        var root = new PageRoot(tip, chain, count, files, bytes, Convert.ToHexString(hashes[""]),
            dirsDigest, dirsOffset, dirs.Length, [.. pages], forkIdsDigest, forkIdsOffset, forkIdsLength);
        ValidateRoot(root, tip.Id);
        byte[] body = PagedIndexBinary.EncodeRoot(root);
        if (body.Length > MaxPageBytes) throw new InvalidDataException("Oversized generation root.");
        ct.ThrowIfCancellationRequested();
        byte[] digest = SHA256.HashData(body);
        file.Write(body);
        file.Position = 0;
        file.Write(PagedIndexBinary.RootMagic);
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, body.Length);
        file.Write(size);
        file.Write(digest);
        if (fullLeaves != null && count > 0)
        {
            var order = new string[(int)count];
            int pos = 0;
            foreach (var leaf in fullLeaves)
                for (int k = 0; k < leaf.Length; k++) order[pos++] = leaf[k].Path;
            leafOrderCache = new(tip.Id, digest, order);
        }
        return digest;

        string WriteBlock(byte[] payload)
        {
            if (payload.Length > MaxPageBytes) throw new InvalidDataException("Oversized manifest page.");
            file.Write(payload);
            return Convert.ToHexString(SHA256.HashData(payload));
        }
        void SaveLeaves(IEnumerable<Item> values, Dictionary<string, Item[]>? cache, List<Item[]>? emitted = null)
        {
            foreach (var leaf in values.OrderBy(x => x.Path, Comparer<string>.Create(CompareNames)).Chunk(LeafCount))
            {
                ct.ThrowIfCancellationRequested();
                byte[]? mask = null;
                if (updates != null)
                {
                    mask = new byte[(leaf.Length + 7) / 8];
                    for (int i = 0; i < leaf.Length; i++)
                        if (updates.Contains(leaf[i].Path)) mask[i / 8] |= (byte)(1 << (i % 8));
                }
                var payload = PagedIndexBinary.EncodeLeaf(leaf);
                long offset = file.Position;
                string hash = WriteBlock(payload);
                pages.Add(new(leaf[^1].Path, hash, leaf.Length, tip.Id, offset, payload.Length, mask));
                cache?.TryAdd(hash, leaf);
                emitted?.Add(leaf);
            }
        }
    }

    private List<TreeEntry> CollectDirectChildren(Fence[] pages, string directory, Dictionary<string, Item[]>? cache,
        CancellationToken ct, PageReader? reader = null, byte[]? forkIds = null)
    {
        using var local = reader == null ? new PageReader(this) : null;
        var list = new List<TreeEntry>();
        int start = FindParentStart(pages, directory);
        int rowOffset = 0;
        if (forkIds != null)
            for (int k = 0; k < start; k++) rowOffset += pages[k].Count;
        for (int i = start; i < pages.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rows = cache != null && cache.TryGetValue(pages[i].Digest, out var cached)
                ? cached
                : ReadLeaf(pages[i], i == 0 ? null : pages[i - 1].Last, reader ?? local);
            for (int j = 0; j < rows.Length; j++)
            {
                var row = rows[j];
                int c = Trees.PathComparer.Compare(Path.GetDirectoryName(row.Path), directory);
                if (c > 0) return list;
                if (c == 0)
                {
                    var entry = row.Entry;
                    if (forkIds != null)
                    {
                        var fid = new Guid(forkIds.AsSpan((rowOffset + j) * 16, 16));
                        Guid? bound = fid == Guid.Empty ? null : fid;
                        if (entry.FileId != bound) entry = entry with { FileId = bound };
                    }
                    list.Add(entry);
                }
            }
            rowOffset += rows.Length;
        }
        return list;
    }

    private Item? ReadRow(PageRoot root, string path, Dictionary<int, Item[]>? leafCache = null, bool applyForkIds = true, byte[]? forkIds = null)
    {
        int bucket = FindLeaf(root.Pages, path);
        if (bucket >= root.Pages.Length) return null;
        if (leafCache == null || !leafCache.TryGetValue(bucket, out var rows))
        {
            rows = ReadLeaf(root.Pages[bucket], bucket == 0 ? null : root.Pages[bucket - 1].Last);
            leafCache?.Add(bucket, rows);
        }
        int lo = 0, hi = rows.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int cmp = CompareNames(rows[mid].Path, path);
            if (cmp == 0)
            {
                var found = rows[mid];
                if (applyForkIds && root.ForkIdsLength > 0)
                {
                    if (forkIds == null)
                    {
                        using var scan = new PageReader(this);
                        forkIds = ReadForkIds(root, scan)!;
                    }
                    int rowIndex = mid;
                    for (int k = 0; k < bucket; k++) rowIndex += root.Pages[k].Count;
                    var fid = new Guid(forkIds.AsSpan(rowIndex * 16, 16));
                    Guid? bound = fid == Guid.Empty ? null : fid;
                    if (found.Entry.FileId != bound) found = found with { Entry = found.Entry with { FileId = bound } };
                }
                return found;
            }
            if (cmp < 0) lo = mid + 1; else hi = mid - 1;
        }
        return null;
    }

    private Item? ReadOne(GenerationId id, string path, CancellationToken ct) => ReadRow(ReadRoot(id, ct), path);

    /// <summary>List direct children in platform name order. Pass the last returned relative path for the next page.</summary>
    public IndexedChildren ReadDirectoryPage(GenerationId generation, string directory = "", string? after = null,
        int count = 256, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 65536);
        using var access = Enter(ct);
        var root = ReadRoot(generation, ct);
        if (directory != "")
        {
            directory = Trees.CheckedRelative(directory);
            if (ReadRow(root, directory, applyForkIds: false)?.Entry.Kind != EntryKind.Directory) throw new DirectoryNotFoundException(directory);
        }
        if (after != null)
        {
            after = Trees.CheckedRelative(after);
            if (!Trees.PathComparer.Equals(Path.GetDirectoryName(after), directory))
                throw new ArgumentException("The cursor is not a child of this directory.", nameof(after));
        }
        var rows = new List<TreeEntry>();
        using var scan = new PageReader(this);
        byte[]? forkIds = ReadForkIds(root, scan);
        int start = after == null ? FindParentStart(root.Pages, directory) : FindLeaf(root.Pages, after);
        int rowOffset = 0;
        if (forkIds != null)
            for (int k = 0; k < start; k++) rowOffset += root.Pages[k].Count;
        for (int i = start; i < root.Pages.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var leaf = ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last, scan);
            for (int j = 0; j < leaf.Length; j++)
            {
                var row = leaf[j];
                int c = Trees.PathComparer.Compare(Path.GetDirectoryName(row.Path), directory);
                if (c > 0) return Finish();
                if (c == 0 && Trees.PathComparer.Compare(row.Path, after) > 0)
                {
                    var entry = row.Entry;
                    if (forkIds != null)
                    {
                        var fid = new Guid(forkIds.AsSpan((rowOffset + j) * 16, 16));
                        Guid? bound = fid == Guid.Empty ? null : fid;
                        if (entry.FileId != bound) entry = entry with { FileId = bound };
                    }
                    rows.Add(entry);
                }
                if (rows.Count > count) return Finish();
            }
            rowOffset += leaf.Length;
        }
        return Finish();

        IndexedChildren Finish()
        {
            bool more = rows.Count > count;
            if (more) rows.RemoveAt(count);
            return new(rows.AsReadOnly(), more ? rows[^1].RelativePath : null);
        }
    }

    internal bool TryValidateIndexedGeneration(GenerationId id, CancellationToken ct)
    {
        EnsureAvailable(id);
        var root = ReadRoot(id, ct);
        if (root.Pages.Length <= 1) return false; // Let a one-page branch seed the shared read cache.
        VerifyPageBytes(root, ct);
        return true;
    }

    private void VerifyPageBytes(PageRoot root, CancellationToken ct)
    {
        using var scan = new PageReader(this);
        foreach (var page in root.Pages)
        {
            ct.ThrowIfCancellationRequested();
            _ = scan.Read(page.Owner, page.Offset, page.Length, page.Digest);
        }
        if (root.ForkIdsLength > 0)
            _ = scan.Read(root.Header.Id, root.ForkIdsOffset, root.ForkIdsLength, root.ForkIdsDigest!);
        _ = scan.Read(root.Header.Id, root.DirsOffset, root.DirsLength, root.DirsDigest);
    }

    internal WorkspaceQuerySnapshot? TryPagedSnapshot(GenerationId id, string branch, CancellationToken ct)
    {
        using var access = Enter(ct);
        EnsureAvailable(id);
        return new(id, branch, WorkspaceQuerySource.Logical, ReadRoot(id, ct).TreeHash, true);
    }

    // Pin one generation for the whole batch. Revalidate each distinct page and its
    // ancestor directories exactly once, including when several input paths are identical.
    internal TResult WithPagedFiles<TResult>(GenerationId id, string[] paths,
        Func<TreeEntry[], Func<int, FileStream>, TResult> visit)
    {
        using var access = Enter(default);
        EnsureAvailable(id);
        var root = ReadRoot(id, default);
        byte[]? forkIds = null;
        if (root.ForkIdsLength > 0)
        {
            using var scan = new PageReader(this);
            forkIds = ReadForkIds(root, scan);
        }
        var pages = new Dictionary<int, Item[]>();
        var items = new Item[paths.Length];
        var entries = new TreeEntry[paths.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            string path = Trees.CheckedRelative(paths[i]);
            if (ReadRow(root, path, pages, applyForkIds: true, forkIds) is not { Entry.Kind: EntryKind.File, Owner: not null } item ||
                !IsDirectory(root, Path.GetDirectoryName(path)!, pages))
                throw new FileNotFoundException("Expected regular file under a real directory.", path);
            entries[i] = item.Entry;
            items[i] = item;
        }
        return visit(entries, i => OpenOwner(items[i]));
    }

    internal sealed class PagedFileLease : IDisposable
    {
        private readonly FileStream access;
        internal WorkspaceQuerySnapshot Snapshot { get; }
        internal TreeEntry Entry { get; }
        internal FileStream Stream { get; }

        internal PagedFileLease(FileStream access, WorkspaceQuerySnapshot snapshot, TreeEntry entry, FileStream stream) =>
            (this.access, Snapshot, Entry, Stream) = (access, snapshot, entry, stream);

        public void Dispose()
        {
            try { Stream.Dispose(); }
            finally { access.Dispose(); }
        }
    }

    // Resolves a single regular file through the verified page index, enforcing the exact same snapshot pin,
    // no-link ancestor checks and immutable payload checks as QueryReads.
    internal PagedFileLease? TryPagedOpenFile(GenerationId id, string branch, string path, WorkspaceQuerySnapshot? pinned,
        string? cursorKind, Func<TreeEntry, bool> shouldOpenStream, CancellationToken ct,
        out WorkspaceQuerySnapshot? resolvedSnapshot, out TreeEntry? resolvedEntry)
    {
        resolvedSnapshot = null;
        resolvedEntry = null;
        string relative = Trees.CheckedRelative(path);
        var access = Enter(ct);
        bool transfer = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            EnsureAvailable(id);
            var root = ReadRoot(id, ct);
            var leafCache = new Dictionary<int, Item[]>();
            var item = ReadRow(root, relative, leafCache);

            var snapshot = new WorkspaceQuerySnapshot(id, branch, WorkspaceQuerySource.Logical, root.TreeHash, true);
            if (pinned != null && pinned != snapshot)
                throw new InvalidOperationException($"The {cursorKind} cursor belongs to another observation: " +
                    $"{pinned.Branch} {pinned.Generation} {pinned.Source} {pinned.Stamp} instead of " +
                    $"{snapshot.Branch} {snapshot.Generation} {snapshot.Source} {snapshot.Stamp}. Restart the query from its first page.");
            if (item == null) throw new FileNotFoundException("No such file.", path);
            if (item.Entry.Kind != EntryKind.File)
            {
                if (item.Entry.Kind != EntryKind.Directory) throw new InvalidOperationException("Refusing to follow a link: " + path);
                throw new FileNotFoundException("A regular file was expected.", path);
            }
            if (!IsDirectory(root, Path.GetDirectoryName(relative)!, leafCache))
                throw new InvalidOperationException("Refusing to read through a link: " + path);
            resolvedSnapshot = snapshot;
            resolvedEntry = item.Entry;
            if (!shouldOpenStream(item.Entry)) return null;
            var stream = OpenOwner(item);
            transfer = true;
            return new(access, snapshot, item.Entry, stream);
        }
        finally { if (!transfer) access.Dispose(); }
    }

    private bool IsDirectory(PageRoot root, string directory, Dictionary<int, Item[]>? cache = null)
    {
        cache ??= [];
        for (string? path = directory; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
            if (ReadRow(root, path, cache, applyForkIds: false)?.Entry.Kind != EntryKind.Directory) return false;
        return true;
    }

    internal bool TryPagedListDirectory(GenerationId id, string directory, CancellationToken ct, out IReadOnlyList<TreeEntry> entries)
    {
        string normalized = directory == "" ? "" : Trees.CheckedRelative(directory);
        using var access = Enter(ct);
        EnsureAvailable(id);
        var root = ReadRoot(id, ct);
        if (!IsDirectory(root, normalized)) throw new DirectoryNotFoundException(directory);
        using var scan = new PageReader(this);
        byte[]? forkIds = ReadForkIds(root, scan);
        var list = CollectDirectChildren(root.Pages, normalized, null, ct, scan, forkIds);
        list.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        entries = list.ToArray();
        return true;
    }

    internal bool TryPagedListDirectoryPage(GenerationId id, string branch, string directory, int pageSize, string? afterPath,
        WorkspaceQuerySnapshot? pinned, string parameters, CancellationToken ct, out WorkspaceDirectoryPage? page)
    {
        using var access = Enter(ct);
        EnsureAvailable(id);
        var root = ReadRoot(id, ct);
        var snapshot = new WorkspaceQuerySnapshot(id, branch, WorkspaceQuerySource.Logical, root.TreeHash, true);
        if (pinned != null && pinned != snapshot)
            throw new InvalidOperationException($"The directory cursor belongs to another observation: " +
                $"{pinned.Branch} {pinned.Generation} {pinned.Source} {pinned.Stamp} instead of " +
                $"{snapshot.Branch} {snapshot.Generation} {snapshot.Source} {snapshot.Stamp}. Restart the query from its first page.");
        if (!IsDirectory(root, directory)) throw new DirectoryNotFoundException(directory.Length == 0 ? "/" : directory);
        using var scan = new PageReader(this);
        byte[]? forkIds = ReadForkIds(root, scan);
        var list = CollectDirectChildren(root.Pages, directory, null, ct, scan, forkIds);
        var ordered = list.ToArray();
        Array.Sort(ordered, static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        int start = 0;
        if (afterPath != null)
        {
            start = Array.FindIndex(ordered, entry => string.Equals(entry.RelativePath, afterPath, StringComparison.Ordinal)) + 1;
            if (start == 0) throw new InvalidOperationException("The directory cursor no longer names a listed entry: " + afterPath);
        }
        int take = Math.Min(pageSize, ordered.Length - start);
        TreeEntry[] entries = take > 0 ? ordered[start..(start + take)] : [];
        WorkspaceDirectoryCursor? next = start + take < ordered.Length
            ? new WorkspaceDirectoryCursor(snapshot, parameters, directory, pageSize, entries[^1].RelativePath) : null;
        page = new(directory, snapshot, entries, ordered.Length, next);
        return true;
    }

    private void CollectGlobMatches(PageRoot root, IReadOnlyList<string> include, Func<TreeEntry, bool> predicate,
        CancellationToken ct, out List<TreeEntry> matches)
    {
        var found = new List<TreeEntry>();
        matches = found;
        var leafCache = new Dictionary<int, Item[]>();
        var seenPaths = new HashSet<string>(Trees.PathComparer);
        bool fullScan = false;
        var scopes = new List<(string Prefix, bool DirectOnly)>();
        foreach (string raw in include)
        {
            var trimmed = raw.Length > 1 && (raw[^1] is '/' or '\\') ? raw[..^1] : raw;
            var segments = trimmed.Split(['/', '\\']);
            int lit = 0;
            while (lit < segments.Length && segments[lit] != "**" && segments[lit].AsSpan().IndexOfAny('*', '?') < 0) lit++;
            if (lit == 0) { fullScan = true; break; }
            string prefix = string.Join(Path.DirectorySeparatorChar, segments, 0, lit);
            bool directOnly = lit == segments.Length - 1 && segments[^1] != "**";
            scopes.Add((prefix, directOnly));
        }

        using var scan = new PageReader(this);
        byte[]? forkIds = ReadForkIds(root, scan);
        int[]? bucketOffsets = null;
        if (forkIds != null)
        {
            bucketOffsets = new int[root.Pages.Length];
            int acc = 0;
            for (int k = 0; k < root.Pages.Length; k++) { bucketOffsets[k] = acc; acc += root.Pages[k].Count; }
        }
        TreeEntry Overlay(TreeEntry entry, int bucket, int rowIdx)
        {
            if (forkIds == null) return entry;
            var fid = new Guid(forkIds.AsSpan((bucketOffsets![bucket] + rowIdx) * 16, 16));
            Guid? bound = fid == Guid.Empty ? null : fid;
            return entry.FileId == bound ? entry : entry with { FileId = bound };
        }
        if (fullScan)
        {
            for (int i = 0; i < root.Pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var rows = ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last, scan);
                for (int j = 0; j < rows.Length; j++)
                {
                    var entry = Overlay(rows[j].Entry, i, j);
                    if (predicate(entry)) found.Add(entry);
                }
            }
            return;
        }

        void Consider(TreeEntry entry)
        {
            if (seenPaths.Add(entry.RelativePath) && predicate(entry)) found.Add(entry);
        }

        foreach (var (prefix, directOnly) in scopes)
        {
            ct.ThrowIfCancellationRequested();
            // Check prefix itself and every ancestor directory (directories pass PathSelection when a descendant can match).
            for (string? anc = prefix; !string.IsNullOrEmpty(anc); anc = Path.GetDirectoryName(anc))
            {
                var ancItem = ReadRow(root, anc, leafCache, applyForkIds: forkIds != null, forkIds);
                if (ancItem != null) Consider(ancItem.Entry);
            }
            // Scan direct children (parent == prefix) and, when not directOnly, descendants (parent starts with prefix + sep).
            ScanParentPrefix(prefix, subtree: !directOnly);
        }

        void ScanParentPrefix(string dir, bool subtree)
        {
            int start = FindParentStart(root.Pages, dir);
            for (int i = start; i < root.Pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!leafCache.TryGetValue(i, out var rows))
                    leafCache[i] = rows = ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last, scan);
                for (int j = 0; j < rows.Length; j++)
                {
                    var row = rows[j];
                    int c = Trees.PathComparer.Compare(Path.GetDirectoryName(row.Path), dir);
                    if (c > 0) goto DoneDirect;
                    if (c == 0) Consider(Overlay(row.Entry, i, j));
                }
            }
        DoneDirect:
            if (!subtree) return;
            string subStart = dir + Path.DirectorySeparatorChar;
            string subEnd = dir + (char)(Path.DirectorySeparatorChar + 1);
            int subIdx = FindParentStart(root.Pages, subStart);
            for (int i = subIdx; i < root.Pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!leafCache.TryGetValue(i, out var rows))
                    leafCache[i] = rows = ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last, scan);
                for (int j = 0; j < rows.Length; j++)
                {
                    var row = rows[j];
                    string parent = Path.GetDirectoryName(row.Path)!;
                    if (Trees.PathComparer.Compare(parent, subEnd) >= 0) return;
                    if (Trees.PathComparer.Compare(parent, subStart) >= 0) Consider(Overlay(row.Entry, i, j));
                }
            }
        }
    }

    internal bool TryPagedGlob(GenerationId id, string pattern, PathSelection filter, CancellationToken ct, out IReadOnlyList<TreeEntry> matches)
    {
        using var access = Enter(ct);
        EnsureAvailable(id);
        var root = ReadRoot(id, ct);
        CollectGlobMatches(root, [pattern], e => e.Kind == EntryKind.File && filter.Allows(e.RelativePath, false), ct, out var list);
        list.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        matches = list;
        return true;
    }

    internal bool TryPagedGlobPage(GenerationId id, string branch, WorkspaceGlobRequest request, PathSelection filter,
        string? afterPath, WorkspaceQuerySnapshot? pinned, string parameters, Func<TreeEntry, bool> allows,
        CancellationToken ct, out WorkspaceGlobPage? page)
    {
        using var access = Enter(ct);
        EnsureAvailable(id);
        var root = ReadRoot(id, ct);
        CollectGlobMatches(root, request.Include, allows, ct, out var matched);

        var snapshot = new WorkspaceQuerySnapshot(id, branch, WorkspaceQuerySource.Logical, root.TreeHash, true);
        if (pinned != null && pinned != snapshot)
            throw new InvalidOperationException($"The glob cursor belongs to another observation: " +
                $"{pinned.Branch} {pinned.Generation} {pinned.Source} {pinned.Stamp} instead of " +
                $"{snapshot.Branch} {snapshot.Generation} {snapshot.Source} {snapshot.Stamp}. Restart the query from its first page.");
        matched.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        var entries = new List<TreeEntry>(Math.Min(request.PageSize, matched.Count));
        bool more = false;
        foreach (var entry in matched)
        {
            if (afterPath != null && string.CompareOrdinal(entry.RelativePath, afterPath) <= 0) continue;
            if (entries.Count < request.PageSize) entries.Add(entry);
            else { more = true; break; }
        }
        WorkspaceGlobCursor? next = more ? new WorkspaceGlobCursor(snapshot, parameters, request, entries[^1].RelativePath) : null;
        page = new(snapshot, entries, matched.Count, next);
        return true;
    }
}
