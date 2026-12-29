namespace Starry.Store;

public sealed partial class SnapshotStore
{
    // One slot per store. A reader retains the entire immutable view even if another generation replaces it.
    // Cache reuse always verifies the stored page digests, including across history cuts.
    private readonly record struct ManifestStamp(GenerationId Id, byte[] Digest);
    private sealed record ReadView(ManifestStamp[] Chain, Revision? Tip, ReadState? State = null);
    // A transaction shares the verified flat base, never a mutable workspace. Keep a single cumulative
    // overlay across revisions. It cannot retain predecessor trees, edit buffers or an unbounded chain.
    private sealed class SnapshotItems(Dictionary<string, Item> root)
    {
        internal Dictionary<string, Item> Base { get; } = root;
        private readonly Dictionary<string, Item?> changes = new(Trees.PathComparer);
        internal int Count { get; private set; } = root.Count;
        internal IEnumerable<string> ChangedNames => changes.Keys;

        internal SnapshotItems(SnapshotItems source) : this(source.Base)
        {
            Count = source.Count;
            changes = new(source.changes, Trees.PathComparer);
        }

        internal Item? Get(string path) => changes.TryGetValue(path, out var value) ? value : Base.GetValueOrDefault(path);

        // Only the owning plan mutates this overlay, before publication.
        internal void Set(string path, Item? value)
        {
            if (Get(path) != null) Count--;
            if (value != null) Count++;
            if (value == null && !Base.ContainsKey(path)) changes.Remove(path);
            else changes[path] = value;
        }

        internal IEnumerable<Item> Values => changes.Count == 0 ? Base.Values : Merged();
        private IEnumerable<Item> Merged()
        {
            foreach (var item in Base.Values)
                if (!changes.ContainsKey(item.Path)) yield return item;
            foreach (var item in changes.Values)
                if (item != null) yield return item;
        }

        internal SnapshotItems ForCache(int limit, Revision tip)
        {
            if (tip.StorageParent == null) return new(tip.Updates.ToDictionary(i => i.Path, Trees.PathComparer));
            if (Base.Count > limit - changes.Count || changes.EnsureCapacity(0) > limit)
                return new(Values.ToDictionary(i => i.Path, Trees.PathComparer));
            return this;
        }
    }

    private sealed record ReadState(SnapshotItems Items, Lazy<TreeManifest> Manifest,
        long FileCount, long Bytes, int Depth, string PolicyVersion, ManifestStamp[]? Proof, GenerationId[] Parents, ReadState? Origin = null)
    {
        public TreeManifest Tree => Manifest.Value;

        // A sibling branch can use the flat table already backing this overlay. Carry only the flat
        // origin, never an intermediate delta. Flattening or compaction releases the old base.
        internal ReadState? SharedOrigin(SnapshotItems next) =>
            ReferenceEquals(Items.Base, next.Base) ? Origin ?? this : null;
    }
    private sealed record LeafOrderEntry(GenerationId Id, byte[] Digest, string[] Order);
    private volatile LeafOrderEntry? leafOrderCache;
    private volatile ReadView? readView;
    private readonly object readLoadGate = new();

    private void RememberInitial(Revision initial, byte[] digest)
    {
        if (Options.ReadIndexCacheEntries > 0 && initial.Updates.Length <= Options.ReadIndexCacheEntries)
            readView = new([new(initial.Id, digest)], initial);
    }

    private ReadState RememberIndex(DirectoryIndex index, Revision tip, List<ManifestStamp>? chain, bool sharedWithWriter) =>
        RememberIndex(index.Items, index.Tree(), tip, chain, sharedWithWriter);

    private ReadState RememberIndex(Dictionary<string, Item> items, TreeManifest tree, Revision tip,
        List<ManifestStamp>? chain, bool sharedWithWriter)
    {
        bool cache = chain != null && items.Count <= Options.ReadIndexCacheEntries && chain.Count <= Options.ReadIndexCacheEntries;
        // A small delta tip may have removed most of a very large base. Don't retain the oversized table.
        // Items are immutable. A workspace must never be able to mutate the reader's dictionary.
        if (cache && (sharedWithWriter || items.EnsureCapacity(0) > Options.ReadIndexCacheEntries))
            items = new Dictionary<string, Item>(items, Trees.PathComparer);
        var state = new ReadState(new(items), new(() => tree), tree.FileCount, tree.LogicalBytes, tip.Depth, tip.PolicyVersion,
            cache ? chain!.ToArray() : null, tip.LogicalParents);
        if (state.Proof != null)
        {
            readView = new(state.Proof, CacheableTip(tip, Options.ReadIndexCacheEntries), state);
        }
        return state;
    }

    // Called under Enter(). CurrentOnly can replace the tip and retire its old parents in another process.
    // Check newest first and stop on a changed digest before touching a potentially removed parent.
    private bool Matches(ManifestStamp[] chain, CancellationToken ct)
    {
        using var meter = Measure(StorePhase.ValidateReadIndex);
        ct.ThrowIfCancellationRequested();
        var root = ReadLocalRoot(chain[0].Id);
        if (!root.Chain[0].Digest.AsSpan().SequenceEqual(chain[0].Digest)) return false;
        // The tip commits to every ancestor digest and every effective leaf. Superseded leaves
        // are irrelevant to the cached tree, just as they are for a cold full scan.
        VerifyAncestors(root, ct);
        VerifyPageBytes(root, ct);
        return true;
    }

    private SnapshotItems ReadItems(GenerationId id, CancellationToken ct = default)
    {
        EnsureAvailable(id);
        return ReadSnapshot(id, ct).Items;
    }

    private ReadState LoadSnapshot(GenerationId id, List<ManifestStamp>? chain, CancellationToken ct)
    {
        using var meter = Measure(StorePhase.LoadIndex);
        var root = ReadRoot(id, ct);
        chain?.AddRange(root.Chain);
        using var scan = new PageReader(this);
        _ = ReadDirHashes(root, scan);
        // Size allocations by verified rows. A forged fence count must not force a large allocation.
        var items = new Dictionary<string, Item>(Trees.PathComparer);
        var tip = ReadRows(root, scan, true, item =>
        {
            if (!items.TryAdd(item.Path, item)) throw new InvalidDataException("Duplicate stored path: " + item.Path);
        }, ct);
        var tree = new TreeManifest(items.Values.Select(item => item.Entry).ToArray(), true, deferTreeHash: true);
        ValidateTotals(root, tree);
        return RememberIndex(items, tree, tip, chain, sharedWithWriter: false);
    }

    // Metadata remains accessible on a retained generation whose payloads expired. File readers
    // and forks check availability separately, even for an identical, fully validated chain.
    private ReadState ReadSnapshot(GenerationId id, CancellationToken ct)
    {
        if (Options.ReadIndexCacheEntries == 0) return LoadSnapshot(id, null, ct);
        ReadState? Lookup(ReadView? view)
        {
            if (view?.State is not { } tip) return null;
            // Each observation validates its own storage chain, including after a cross-process GC.
            // A sibling needs no access to a potentially retired child manifest.
            var state = view.Chain[0].Id == id ? tip : tip.Origin;
            return state?.Proof is { } proof && proof[0].Id == id && Matches(proof, ct) ? state : null;
        }
        var view = readView;
        if (Lookup(view) is { } hit) return hit;

        // Coalesce concurrent misses. Neither file consumers nor VisitFiles callbacks run under this lock.
        lock (readLoadGate)
        {
            ct.ThrowIfCancellationRequested();
            var current = readView;
            if (!ReferenceEquals(current, view) && Lookup(current) is { } shared) return shared;
            return LoadSnapshot(id, new List<ManifestStamp>(), ct);
        }
    }

    // A large deletion or a parent identity vector may dwarf the resulting namespace.
    private static Revision? CacheableTip(Revision tip, int limit) =>
        tip.Fork == null && tip.Updates.Length <= limit - tip.Removed.Length ? tip : null;

    // Materialize the validated overlay directly into private identity and child tables. A fork must
    // never mutate the cached table or assume that its flat base includes the cumulative changes.
    private (Revision, DirectoryIndex) LoadForkIndex(GenerationId id, CancellationToken ct)
    {
        ReadView? FindTip()
        {
            var view = readView;
            return view?.Tip?.Id == id && view.State != null && Matches(view.Chain, ct) ? view : null;
        }
        var hit = FindTip();
        if (hit == null)
        {
            lock (readLoadGate)
            {
                ct.ThrowIfCancellationRequested();
                hit = FindTip();
                if (hit == null)
                {
                    var chain = new List<ManifestStamp>();
                    var index = LoadIndex(id, requireAvailable: false, out var tip, chain);
                    if (CacheableTip(tip, Options.ReadIndexCacheEntries) != null)
                        RememberIndex(index, tip, chain, sharedWithWriter: true);
                    return (tip, index);
                }
            }
        }
        var state = hit.State!;
        return (hit.Tip!, DirectoryIndex.FromSnapshot(state.Items.Count, state.Items.Values, state.Tree, ct));
    }
}
