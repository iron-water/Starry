using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FuFuReFS.Store;

public sealed record PageIndexReport(GenerationId Generation, int Pages, int SharedPages, int RewrittenPages, bool Incremental);
public sealed record IndexedChildren(IReadOnlyList<TreeEntry> Entries, string? NextAfter);

public sealed partial class SnapshotStore
{
    // manifest.bin = FFPG3 | root length | SHA256(root) | local leaves | directory hashes | root.
    // A fence owns (previous, Last] and identifies an immutable byte range in this generation or
    // one of its storage ancestors. Only locally rewritten delta leaves have an update bitmap.
    private const int LeafCount = 256;
    private const int HeaderLength = 5 + 4 + 32;
    private const int MaxPageBytes = 64 * 1024 * 1024;
    private const int MaxExpandedPathBytes = MaxPageBytes * 4;
    private sealed record Fence(string Last, string Digest, int Count, GenerationId Owner, long Offset, int Length, byte[]? Updates);
    private sealed record PageRoot(Revision Header, ManifestStamp[] Chain, long Count, long FileCount, long LogicalBytes,
        string TreeHash, string DirsDigest, long DirsOffset, int DirsLength, Fence[] Pages);

    private static int CompareNames(string x, string y)
    {
        int parent = Path.GetDirectoryName(x.AsSpan()).CompareTo(Path.GetDirectoryName(y.AsSpan()),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return parent != 0 ? parent : ReFS.PathComparer.Compare(x, y);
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
            if (ReFS.PathComparer.Compare(Path.GetDirectoryName(pages[mid].Last), parent) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
    private static bool IsCanonicalPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { return ReFS.CheckedRelative(path) == path; }
        catch (ArgumentException) { return false; }
    }

    private FileStream OpenManifest(GenerationId id)
    {
        string path = ManifestPath(id);
        ReFS.NoLinks(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    private static byte[] RootBytes(FileStream file, out byte[] digest, out long offset)
    {
        Span<byte> header = stackalloc byte[HeaderLength];
        if (file.Length < header.Length) throw new InvalidDataException("Truncated Store v3 manifest.");
        file.ReadExactly(header);
        if (!header[..5].SequenceEqual(PagedIndexBinary.RootMagic))
            throw new InvalidDataException("Incompatible manifest. Expected an FFPG Store v3 root.");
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
            else if (root.Header.Fork?.ParentIds != null) throw new InvalidDataException("Incomplete identity rebind.");
            count += fence.Count;
            last = fence.Last;
        }
        if (count != root.Count || offset != root.DirsOffset) throw new InvalidDataException("Incomplete page index.");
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

    private Revision ReadRows(PageRoot root, PageReader scan, bool includeInherited, Action<Item>? visit, CancellationToken ct)
    {
        var updates = new List<Item>();
        string? before = null;
        foreach (var page in root.Pages)
        {
            ct.ThrowIfCancellationRequested();
            bool local = page.Owner == root.Header.Id;
            if (local || includeInherited)
            {
                var rows = ReadLeaf(page, before, scan);
                for (int i = 0; i < rows.Length; i++)
                {
                    visit?.Invoke(rows[i]);
                    if (local && (page.Updates == null || (page.Updates[i / 8] & (1 << (i % 8))) != 0)) updates.Add(rows[i]);
                }
            }
            before = page.Last;
        }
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
            root.Header.StorageParent != null && root.Header.Fork?.ParentIds == null);
    }

    private byte[] WritePages(FileStream file, Revision tip, CancellationToken ct, long? entryCount)
    {
        ValidateRevision(tip, tip.Id);
        var parent = tip.StorageParent is { } prior ? ReadRoot(prior, ct) : null;
        if (parent != null && parent.Header.Depth + 1 != tip.Depth) throw new InvalidDataException("Broken generation chain.");
        var updates = parent == null ? null : new HashSet<string>(ReFS.PathComparer);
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
        if (parent == null || tip.Fork?.ParentIds != null)
        {
            // A fork's first identity vector replaces all physical IDs once. Later generations
            // share its leaves normally. The logical update mask remains sparse even here.
            IEnumerable<Item> effective = tip.Updates;
            if (parent != null && tip.Fork is { ParentIds: { } ids } fork)
            {
                // The parent is immutable and its rows are already in canonical ordinal order
                // in a validated snapshot. Avoid creating a second mutable directory/child index.
                var cached = readView?.State;
                if (cached?.Proof is { Length: > 0 } proof && proof[0].Id == parent.Header.Id &&
                    proof[0].Digest.AsSpan().SequenceEqual(parent.Chain[0].Digest))
                {
                    VerifyPageBytes(parent, ct);
                    ValidateTotals(parent, cached.Tree);
                    var entries = cached.Tree.Entries;
                    if (fork.RootId == Guid.Empty || ids.Length != 16L * entries.Count)
                        throw new InvalidDataException("Invalid fork identity vector.");
                    var seen = new HashSet<Guid>(entries.Count);
                    var bound = new Dictionary<string, Item>(entries.Count, ReFS.PathComparer);
                    for (int i = 0; i < entries.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        Guid id = new(ids.AsSpan(i * 16, 16));
                        if (id == Guid.Empty || id == fork.RootId || !seen.Add(id))
                            throw new InvalidDataException("Invalid fork identity vector.");
                        var old = cached.Items.Get(entries[i].RelativePath)!;
                        bound.Add(old.Path, old with { Entry = old.Entry with { FileId = id } });
                    }
                    foreach (var name in tip.Removed) bound.Remove(name);
                    foreach (var item in tip.Updates) bound[item.Path] = item;
                    effective = bound.Values;
                }
                else
                {
                    var index = new DirectoryIndex();
                    _ = ReadDirHashes(parent, scan);
                    _ = ReadRows(parent, scan, true, item => index.Set(item.Path, item), ct);
                    ValidateTotals(parent, index.Tree());
                    if (!index.BindIdentities(ids, fork.RootId)) throw new InvalidDataException("Invalid fork identity vector.");
                    foreach (var name in tip.Removed) index.Set(name, null);
                    foreach (var item in tip.Updates) index.Set(item.Path, item);
                    effective = index.Items.Values;
                }
            }
            var tree = new TreeManifest(effective.Select(item => item.Entry).ToArray(), true);
            files = tree.FileCount;
            bytes = tree.LogicalBytes;
            hashes = tree.DirectoryHashes;
            SaveLeaves(effective, null);
        }
        else
        {
            hashes = ReadDirHashes(parent, scan);
            files = parent.FileCount;
            bytes = parent.LogicalBytes;
            var dirty = new HashSet<string>(ReFS.PathComparer);
            var removed = new HashSet<string>(ReFS.PathComparer);
            var groups = new Dictionary<int, Dictionary<string, Item?>>();
            foreach (var name in tip.Removed) Group(name, null);
            foreach (var item in tip.Updates) Group(item.Path, item);
            void Group(string name, Item? item)
            {
                int bucket = Math.Min(FindLeaf(parent.Pages, name), Math.Max(0, parent.Pages.Length - 1));
                if (!groups.TryGetValue(bucket, out var group)) groups.Add(bucket, group = new(ReFS.PathComparer));
                group[name] = item;
            }
            var written = new Dictionary<string, Item[]>(StringComparer.Ordinal);
            for (int i = 0; i < Math.Max(1, parent.Pages.Length); i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!groups.TryGetValue(i, out var edits))
                {
                    if (i < parent.Pages.Length) pages.Add(parent.Pages[i] with { Updates = null });
                    continue;
                }
                var map = parent.Pages.Length == 0 ? new Dictionary<string, Item>(ReFS.PathComparer) :
                    ReadLeaf(parent.Pages[i], i == 0 ? null : parent.Pages[i - 1].Last, scan).ToDictionary(item => item.Path, ReFS.PathComparer);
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
                SaveLeaves(map.Values, written);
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
        }
        long count = pages.Sum(static page => (long)page.Count);
        if (entryCount.HasValue && count != entryCount) throw new InvalidDataException("Generation entry count mismatch.");
        long dirsOffset = file.Position;
        byte[] dirs = PagedIndexBinary.EncodeDirHashes(hashes);
        string dirsDigest = WriteBlock(dirs);
        ManifestStamp[] chain = [new(tip.Id, []), .. parent?.Chain ?? []];
        var root = new PageRoot(tip, chain, count, files, bytes, Convert.ToHexString(hashes[""]),
            dirsDigest, dirsOffset, dirs.Length, [.. pages]);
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
        return digest;

        string WriteBlock(byte[] payload)
        {
            if (payload.Length > MaxPageBytes) throw new InvalidDataException("Oversized manifest page.");
            file.Write(payload);
            return Convert.ToHexString(SHA256.HashData(payload));
        }
        void SaveLeaves(IEnumerable<Item> values, Dictionary<string, Item[]>? cache)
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
            }
        }
    }

    private List<TreeEntry> CollectDirectChildren(Fence[] pages, string directory, Dictionary<string, Item[]>? cache, CancellationToken ct, PageReader? reader = null)
    {
        using var local = reader == null ? new PageReader(this) : null;
        var list = new List<TreeEntry>();
        int start = FindParentStart(pages, directory);
        for (int i = start; i < pages.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rows = cache != null && cache.TryGetValue(pages[i].Digest, out var cached)
                ? cached
                : ReadLeaf(pages[i], i == 0 ? null : pages[i - 1].Last, reader ?? local);
            foreach (var row in rows)
            {
                int c = ReFS.PathComparer.Compare(Path.GetDirectoryName(row.Path), directory);
                if (c > 0) return list;
                if (c == 0) list.Add(row.Entry);
            }
        }
        return list;
    }

    private Item? ReadRow(PageRoot root, string path, Dictionary<int, Item[]>? leafCache = null)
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
            if (cmp == 0) return rows[mid];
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
            directory = ReFS.CheckedRelative(directory);
            if (ReadRow(root, directory)?.Entry.Kind != EntryKind.Directory) throw new DirectoryNotFoundException(directory);
        }
        if (after != null)
        {
            after = ReFS.CheckedRelative(after);
            if (!ReFS.PathComparer.Equals(Path.GetDirectoryName(after), directory))
                throw new ArgumentException("The cursor is not a child of this directory.", nameof(after));
        }
        var rows = new List<TreeEntry>();
        using var scan = new PageReader(this);
        int start = after == null ? FindParentStart(root.Pages, directory) : FindLeaf(root.Pages, after);
        for (int i = start; i < root.Pages.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var row in ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last, scan))
            {
                int c = ReFS.PathComparer.Compare(Path.GetDirectoryName(row.Path), directory);
                if (c > 0) return Finish();
                if (c == 0 && ReFS.PathComparer.Compare(row.Path, after) > 0) rows.Add(row.Entry);
                if (rows.Count > count) return Finish();
            }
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
        var pages = new Dictionary<int, Item[]>();
        var items = new Item[paths.Length];
        var entries = new TreeEntry[paths.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            string path = ReFS.CheckedRelative(paths[i]);
            if (ReadRow(root, path, pages) is not { Entry.Kind: EntryKind.File, Owner: not null } item ||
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
        string relative = ReFS.CheckedRelative(path);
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
            if (ReadRow(root, path, cache)?.Entry.Kind != EntryKind.Directory) return false;
        return true;
    }

    internal bool TryPagedListDirectory(GenerationId id, string directory, CancellationToken ct, out IReadOnlyList<TreeEntry> entries)
    {
        string normalized = directory == "" ? "" : ReFS.CheckedRelative(directory);
        using var access = Enter(ct);
        EnsureAvailable(id);
        var root = ReadRoot(id, ct);
        if (!IsDirectory(root, normalized)) throw new DirectoryNotFoundException(directory);
        var list = CollectDirectChildren(root.Pages, normalized, null, ct);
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
        var list = CollectDirectChildren(root.Pages, directory, null, ct);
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
        var seenPaths = new HashSet<string>(ReFS.PathComparer);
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
        if (fullScan)
        {
            for (int i = 0; i < root.Pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var row in ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last, scan))
                    if (predicate(row.Entry)) found.Add(row.Entry);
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
                var ancItem = ReadRow(root, anc, leafCache);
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
                foreach (var row in rows)
                {
                    int c = ReFS.PathComparer.Compare(Path.GetDirectoryName(row.Path), dir);
                    if (c > 0) goto DoneDirect;
                    if (c == 0) Consider(row.Entry);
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
                foreach (var row in rows)
                {
                    string parent = Path.GetDirectoryName(row.Path)!;
                    if (ReFS.PathComparer.Compare(parent, subEnd) >= 0) return;
                    if (ReFS.PathComparer.Compare(parent, subStart) >= 0) Consider(row.Entry);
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
