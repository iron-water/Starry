using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Starry;

/// <summary>A private, local SHA-256 store. Each published manifest is one GC root. The caller owns its lifetime.</summary>
public sealed class ContentStore
{
    private readonly string root, objects, manifests, counters;
    private readonly int threshold;
    private const string Version = "Starry/1/SHA256";
    public ContentStore(string directory, int rotateAfter = 8000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rotateAfter);
        threshold = rotateAfter;
        root = Trees.PrivateDirectory(directory);
        string marker = Path.Combine(root, "format");
        // Do not leave a bootstrap lock behind in a snapshot store, workspace or unrelated directory.
        if (File.Exists(marker)) RequireFormat(marker);
        else if (Directory.EnumerateFileSystemEntries(root).Any() && !File.Exists(Path.Combine(root, ".store.lock")))
            throw new IOException("Initialize a content store in an empty directory.");
        string lockPath = Path.Combine(root, ".store.lock");
        if (File.Exists(lockPath)) Trees.NoLinks(lockPath);
        using var guard = Enter(default);
        if (!File.Exists(marker))
        {
            if (Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != ".store.lock"))
                throw new IOException("Initialize a content store in an empty directory.");
            AtomicFiles.Write(marker, stream => stream.Write(System.Text.Encoding.ASCII.GetBytes(Version)), overwrite: false);
        }
        RequireFormat(marker);
        objects = Trees.PrivateDirectory(Path.Combine(root, "objects"));
        manifests = Trees.PrivateDirectory(Path.Combine(root, "manifests"));
        counters = Path.Combine(root, "uses.json");
    }

    private static void RequireFormat(string marker)
    {
        Trees.NoLinks(marker);
        if (File.ReadAllText(marker) != Version) throw new InvalidDataException("Unsupported store format.");
    }

    internal void RequireDisjoint(string directory)
    {
        string path = Path.GetFullPath(directory);
        if (Trees.Within(path, root) || Trees.Within(root, path)) throw new IOException("Content store overlaps a snapshot store or workspace.");
        if (!OperatingSystem.IsWindows() || !Directory.Exists(root)) return;
        // Resolve short names and alternate volume spellings before creating a new destination.
        string? parent = path;
        while (parent != null && !Directory.Exists(parent)) parent = Path.GetDirectoryName(parent);
        if (parent != null && (Native.ParentInsideSource(root, parent) || parent == path && Native.ParentInsideSource(path, root)))
            throw new IOException("Content store overlaps a snapshot store or workspace.");
    }

    private FileStream Enter(CancellationToken ct) => AtomicFiles.Lock(Path.Combine(root, ".store.lock"), ct);
    private string Blob(string hash) => Path.Combine(objects, hash[..2], hash);
    private string ManifestPath(string id) => Trees.IsDigest(id) ? Path.Combine(manifests, id + ".json")
        : throw new ArgumentException("Invalid manifest ID.", nameof(id));

    // A capture borrows immutable clone sources, never content-store ownership. No synthetic
    // manifests: GC is free to unlink these blobs as soon as this short-lived lease is released.
    internal uint CloneCluster(string destination) => Directory.Exists(objects)
        ? Trees.ClusterForTree(objects, destination, CloneMode.Auto) : 0;

    internal CloneSources? TryOpenCloneSources(CancellationToken ct)
    {
        FileStream? guard = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            // A capture may outlive the cache. Open only an existing lock so a removed cache
            // cannot create a file in a replacement directory. A busy cache is also a miss.
            string path = Path.Combine(root, ".store.lock");
            Trees.NoLinks(path);
            guard = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            RequireFormat(Path.Combine(root, "format"));
            Trees.NoLinks(objects);
            Trees.NoLinks(manifests);
            if (!Directory.Exists(objects) || !Directory.Exists(manifests)) throw new InvalidDataException("Invalid content store layout.");
            return new(this, guard, ReadUses(), ct);
        }
        catch (Exception e) when (Trees.JournalUnavailable(e) || e is JsonException)
        {
            guard?.Dispose();
            return null;
        }
        catch { guard?.Dispose(); throw; }
    }

    internal sealed class CloneSources(ContentStore store, FileStream guard,
        ConcurrentDictionary<string, int> uses, CancellationToken ct) : IDisposable
    {
        private bool updated;

        // The caller verifies the actual clone against the independent Store payload digest.
        // Verify the flat key here too, before trusting an existing blob or promoting a replica.
        internal string? Reserve(string hash, long length)
        {
            if (!Trees.IsDigest(hash)) throw new InvalidDataException("Invalid content key.");
            string blob = store.Blob(hash), replica = blob + ".replica";
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(blob)) return null;
                Trees.NoLinks(blob);
                if (new FileInfo(blob).Length != length) return null;
                int count = uses.GetValueOrDefault(hash);
                bool hasReplica = File.Exists(replica);
                if (hasReplica) Trees.NoLinks(replica);
                string check = count < store.threshold && hasReplica ? replica : blob;
                if (check != blob && new FileInfo(check).Length != length) return null;
                if (Trees.HashFile(check, ct, out long bytes) != hash || bytes != length) return null;
                var selected = RotatingCloneSource.Select(blob, replica, count, store.threshold, ct);
                uses[hash] = selected.NextUses;
                updated = true;
                return selected.Path;
            }
            catch (Exception e) when (Trees.JournalUnavailable(e)) { return null; }
        }

        internal void Exhausted(string hash) => uses[hash] = store.threshold;

        // Only accept a verified private generation file. Never copy a live workspace into
        // this cache, overwrite an existing object, or retain a bytewise fallback as a seed.
        internal void Seed(string hash, string staged)
        {
            if (!Trees.IsDigest(hash)) throw new InvalidDataException("Invalid content key.");
            string blob = store.Blob(hash);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(blob)) return;
                Trees.NoLinks(store.objects);
                Trees.PrivateDirectory(Path.GetDirectoryName(blob)!);
                string pending = blob + "." + Guid.NewGuid().ToString("N") + ".pending";
                var copy = Trees.CloneFile(staged, pending, new() { Mode = CloneMode.RequireBlockClone, PreserveTimestamps = false }, ct);
                try
                {
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(pending, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    if (!copy.UsedBlockCloning || Trees.HashFile(pending, ct) != hash) return;
                    ct.ThrowIfCancellationRequested();
                    File.Move(pending, blob, overwrite: false);
                }
                finally { File.Delete(pending); }
            }
            catch (Exception e) when (Trees.JournalUnavailable(e)) { } // Optional hint; the staged owner is independent.
        }

        public void Dispose()
        {
            try
            {
                if (updated)
                {
                    RequireFormat(Path.Combine(store.root, "format"));
                    store.SaveUses(uses);
                }
            }
            catch (Exception e) when (Trees.JournalUnavailable(e)) { } // Counts are scheduling hints, not GC roots.
            finally { guard.Dispose(); }
        }
    }

    /// <summary>Reads a stable tree and publishes its manifest only after all referenced blobs are available.</summary>
    public string Import(string directory, CancellationToken cancellationToken = default)
    {
        string source = Path.GetFullPath(directory);
        Trees.NoLinks(source);
        Trees.ValidateNonOverlapping(root, source);
        Trees.ValidateNonOverlapping(source, root);
        using var guard = Enter(cancellationToken);
        var tree = Trees.CaptureManifest(source, hashContents: true, cancellationToken);
        Trees.PublishBlobs(source, objects, tree, Blob, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        string path = ManifestPath(tree.RootHash);
        if (!File.Exists(path)) AtomicFiles.Write(path, tree.Save, overwrite: false);
        else ReadManifest(tree.RootHash);
        return tree.RootHash;
    }

    /// <summary>Creates an independent tree. An exclusive store lock prevents GC during materialization.</summary>
    public CloneReport Materialize(string id, string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var guard = Enter(cancellationToken);
        return Restore(ReadManifest(id), destination, options, cancellationToken);
    }

    private CloneReport Restore(TreeManifest manifest, string destination, CloneOptions? options, CancellationToken cancellationToken)
    {
        var uses = ReadUses();
        return Trees.RestoreManifest(root, destination, manifest, Blob, options, uses, threshold,
            () => SaveUses(uses), cancellationToken);
    }

    /// <summary>Opens a verified manifest once for repeated reads and filtered materializations. Retain the ID while using the view.</summary>
    public TreeView OpenTree(string id, CancellationToken cancellationToken = default)
    {
        using var guard = Enter(cancellationToken);
        return new TreeView(this, ReadManifest(id));
    }

    public sealed class TreeView
    {
        private readonly ContentStore store;
        public TreeManifest Manifest { get; }
        internal TreeView(ContentStore store, TreeManifest tree) => (this.store, Manifest) = (store, tree);

        private void CheckRetained()
        {
            if (!File.Exists(store.ManifestPath(Manifest.RootHash))) throw new FileNotFoundException("The manifest was retired.");
        }

        /// <summary>Reads regular files directly. Links are metadata and are never followed.</summary>
        public Stream OpenRead(string relativePath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = Manifest.GetEntry(relativePath);
            if (entry is not { Kind: EntryKind.File }) throw new FileNotFoundException("Expected a regular file in this manifest.", relativePath);
            CheckRetained();
            string path = store.Blob(entry.Sha256!);
            Trees.NoLinks(path);
            // A concurrent GC may unlink the name. The open handle still owns the bytes until disposal.
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }

        public CloneReport Materialize(string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
        {
            using var guard = store.Enter(cancellationToken);
            CheckRetained();
            return store.Restore(Manifest, destination, options, cancellationToken);
        }
    }

    /// <summary>Revalidates the manifest and hashes each referenced blob and any live rotation replica.</summary>
    public long Verify(string id, CancellationToken cancellationToken = default)
    {
        using var guard = Enter(cancellationToken);
        var tree = ReadManifest(id);
        long verified = 0;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8), CancellationToken = cancellationToken };
        var unique = tree.Entries.Where(x => x.Kind == EntryKind.File).DistinctBy(x => x.Sha256);
        try
        {
            Parallel.ForEach(unique.GroupBy(e => e.Sha256![..2]), parallel, shard =>
            {
                Trees.NoLinks(Path.Combine(objects, shard.Key));
                foreach (var item in shard)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string path = Blob(item.Sha256!);
                    Check(path);
                    if (File.Exists(path + ".replica")) Check(path + ".replica");
                    Interlocked.Increment(ref verified);
                    void Check(string file)
                    {
                        var info = new FileInfo(file);
                        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length != item.Length ||
                            Trees.HashFile(file, cancellationToken) != item.Sha256)
                            throw new InvalidDataException("Blob failed integrity check: " + item.Sha256);
                    }
                }
            });
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
        }
        return verified;
    }

    public void Remove(string id, CancellationToken cancellationToken = default)
    {
        using var guard = Enter(cancellationToken);
        File.Delete(ManifestPath(id));
    }

    /// <summary>Counts references from every published manifest, including duplicate files within a tree.</summary>
    public IReadOnlyDictionary<string, long> GetReferenceCounts(CancellationToken cancellationToken = default)
    {
        using var guard = Enter(cancellationToken);
        return Mark(cancellationToken);
    }

    /// <summary>Returns the number of unreferenced primary blobs removed. Aborts before deletion on unreadable manifests.</summary>
    public long CollectGarbage(CancellationToken cancellationToken = default)
    {
        using var guard = Enter(cancellationToken);
        var live = Mark(cancellationToken);
        var uses = ReadUses();
        long removed = 0;
        Trees.NoLinks(objects);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8), CancellationToken = cancellationToken };
        Parallel.ForEach(Directory.EnumerateDirectories(objects), parallel, shard =>
        {
            Trees.NoLinks(shard);
            foreach (string path in Directory.EnumerateFiles(shard))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if (name.EndsWith(".pending", StringComparison.Ordinal)) { File.Delete(path); continue; }
                if (!Trees.IsDigest(name) || live.ContainsKey(name)) continue;
                if (File.Exists(path + ".replica")) File.Delete(path + ".replica");
                File.Delete(path);
                uses.TryRemove(name, out _);
                Interlocked.Increment(ref removed);
            }
        });
        if (removed != 0) SaveUses(uses);
        return removed;
    }

    private Dictionary<string, long> Mark(CancellationToken ct)
    {
        Trees.NoLinks(manifests);
        var live = new Dictionary<string, long>();
        foreach (string path in Directory.EnumerateFiles(manifests, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in ReadManifest(Path.GetFileNameWithoutExtension(path)).Entries)
                if (item.Kind == EntryKind.File) live[item.Sha256!] = live.GetValueOrDefault(item.Sha256!) + 1;
        }
        return live;
    }

    private TreeManifest ReadManifest(string id)
    {
        string path = ManifestPath(id);
        Trees.NoLinks(path);
        using var input = File.OpenRead(path);
        var tree = TreeManifest.Load(input);
        if (!tree.HashContents || tree.RootHash != id) throw new InvalidDataException("Manifest failed integrity check.");
        return tree;
    }

    private ConcurrentDictionary<string, int> ReadUses()
    {
        if (!File.Exists(counters)) return new();
        Trees.NoLinks(counters);
        using var stream = File.OpenRead(counters);
        var values = JsonSerializer.Deserialize(stream, StarryJsonContext.Default.ConcurrentDictionaryStringInt32);
        if (values == null || values.Any(p => p.Value < 0 || !Trees.IsDigest(p.Key)))
            throw new InvalidDataException("Invalid rotation counters.");
        return values;
    }
    private void SaveUses(ConcurrentDictionary<string, int> values) => AtomicFiles.Write(counters, s => JsonSerializer.Serialize(s, values, StarryJsonContext.Default.ConcurrentDictionaryStringInt32));
}

public static partial class Trees
{
    internal static void PublishBlobs(string source, string objects, TreeManifest tree, Func<string, string> blobPath, CancellationToken ct)
    {
        var options = new CloneOptions { PreserveTimestamps = false };
        uint cluster = Cluster(source, Path.Combine(objects, "blob"), options.Mode);
        var unique = tree.Entries.Where(e => e.Kind == EntryKind.File).DistinctBy(e => e.Sha256);
        var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = options.MaxParallelism };
        // A single writer owns each shard. Check all ancestors once, then use create-new on each staged object.
        Parallel.ForEach(unique.GroupBy(e => e.Sha256![..2]), parallel, shard =>
        {
            PrivateDirectory(Path.Combine(objects, shard.Key));
            byte[]? buffer = null;
            var local = new Totals();
            try
            {
                foreach (var item in shard)
                {
                    ct.ThrowIfCancellationRequested();
                    string blob = blobPath(item.Sha256!);
                    var existing = new FileInfo(blob);
                    if (existing.Exists)
                    {
                        if (existing.Attributes.HasFlag(FileAttributes.ReparsePoint) || existing.Length != item.Length)
                            throw new InvalidDataException("Corrupt blob: " + item.Sha256);
                        continue;
                    }
                    string from = Path.Combine(source, item.RelativePath), stage = blob + ".pending";
                    if (File.Exists(stage)) File.Delete(stage);
                    bool win = OperatingSystem.IsWindows();
                    var meta = new FileMeta(win ? Native.LongPath(from) : from, win ? Native.LongPath(stage) : stage,
                        item.Length, 0, default, win && File.GetAttributes(from).HasFlag(FileAttributes.SparseFile));
                    CopyEntry(meta, cluster, options, ref buffer, local, ct);
                    try
                    {
                        if (HashFile(stage, ct) != item.Sha256) throw new IOException("Source changed during import.");
                        File.Move(stage, blob);
                    }
                    catch { File.Delete(stage); throw; }
                }
            }
            finally { if (buffer != null) ArrayPool<byte>.Shared.Return(buffer); }
        });
    }

    internal static CloneReport RestoreManifest(string root, string destination, TreeManifest tree, Func<string, string> blobPath,
        CloneOptions? options, ConcurrentDictionary<string, int> uses, int threshold, Action saveUses, CancellationToken ct)
    {
        var meter = options?.CollectTimings == true ? new Meter() : null;
        var (src, dest, o) = Prepare(root, destination, options, ct);
        ValidateNonOverlapping(src, dest);
        if (o.Links != null || o.Tracker != null) throw new ArgumentException("Materialize uses the manifest's link mapping and does not accept a tracker.", nameof(options));
        var entries = tree.SelectEntries(o);
        uint cluster = Cluster(src, dest, o.Mode);
        var totals = new Totals();
        long dirs = 1, rotations = 0, rotationBytes = 0;
        int updated = 0;
        using (meter?.Time(Phase.Creation)) Native.NewDirectory(dest);
        try
        {
            // Manifest validation guarantees that every parent is an actual directory. Publish links last.
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Kind != EntryKind.Directory) continue;
                using (meter?.Time(Phase.Creation)) Native.NewDirectory(Path.Combine(dest, entry.RelativePath));
                dirs++;
            }
            var groups = entries.Where(x => x.Kind == EntryKind.File).GroupBy(x => x.Sha256!).ToArray();
            foreach (var shard in groups.Select(g => g.Key).DistinctBy(hash => hash[..2]))
                NoLinks(Path.GetDirectoryName(blobPath(shard))!);
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = o.MaxParallelism, CancellationToken = ct };
            // A popular blob can dominate the tree. Reserve each replica's remaining budget in one batch,
            // then join every reader before rotating. Avoid nested parallelism and keep MaxParallelism global.
            int popular = Math.Max(64, entries.Count / Math.Max(1, o.MaxParallelism));
            foreach (var group in groups.Where(g => g.Count() >= popular))
            {
                string hash = group.Key, blob = blobPath(hash);
                var info = CheckBlob(blob, hash, group.First().Length);
                bool share = cluster > 0 && info.Length >= Math.Max((long)cluster, o.SmallFileBytes);
                int count = uses.GetValueOrDefault(hash);
                var items = group.ToArray();
                for (int start = 0; start < items.Length; )
                {
                    ct.ThrowIfCancellationRequested();
                    int take = items.Length - start;
                    string from = blob;
                    if (share)
                    {
                        var selected = RotatingCloneSource.Select(blob, blob + ".replica", count, threshold, ct);
                        from = selected.Path;
                        count = selected.NextUses - 1;
                        take = Math.Min(take, threshold - count);
                        if (selected.Rotated) { rotations++; rotationBytes += selected.Bytes; }
                        if (from != blob) CheckBlob(from, hash, info.Length);
                    }
                    int exhausted = 0;
                    bool sparse = info.Attributes.HasFlag(FileAttributes.SparseFile);
                    Parallel.For(start, start + take, parallel, () => (Stats: NewTotals(), Buffer: (byte[]?)null),
                        (i, _, state) =>
                        {
                            RestoreFile(items[i], from, sparse, state.Stats, ref state.Buffer);
                            return state;
                        }, state =>
                        {
                            if (state.Buffer != null) ArrayPool<byte>.Shared.Return(state.Buffer);
                            if (state.Stats.Limit != 0) Interlocked.Exchange(ref exhausted, 1);
                            Merge(state.Stats);
                        });
                    if (share) count = exhausted != 0 ? threshold : count + take;
                    start += take;
                }
                if (share) { uses[hash] = count; updated = 1; }
            }
            Parallel.ForEach(groups.Where(g => g.Count() < popular), parallel, NewTotals,
                (group, _, local) =>
                {
                    string hash = group.Key, blob = blobPath(hash);
                    var info = CheckBlob(blob, hash, group.First().Length);
                    bool canShare = cluster > 0 && info.Length >= Math.Max((long)cluster, o.SmallFileBytes);
                    bool sparse = info.Attributes.HasFlag(FileAttributes.SparseFile);
                    int count = uses.GetValueOrDefault(hash);
                    string? verified = null;
                    byte[]? buffer = null;
                    try
                    {
                        foreach (var item in group)
                        {
                            ct.ThrowIfCancellationRequested();
                            string from = blob;
                            if (canShare)
                            {
                                var selected = RotatingCloneSource.Select(blob, blob + ".replica", count, threshold, ct);
                                from = selected.Path;
                                count = selected.NextUses;
                                if (selected.Rotated)
                                {
                                    Interlocked.Increment(ref rotations);
                                    Interlocked.Add(ref rotationBytes, selected.Bytes);
                                }
                                if (from != blob && verified != from)
                                {
                                    NoLinks(from);
                                    if (o.VerifyContents && HashFile(from, ct) != hash) throw new InvalidDataException("Invalid replica.");
                                    verified = from;
                                }
                            }
                            long previous = local.Limit;
                            RestoreFile(item, from, sparse, local, ref buffer);
                            if (local.Limit != previous) count = threshold;
                        }
                    }
                    finally { if (buffer != null) ArrayPool<byte>.Shared.Return(buffer); }
                    if (canShare)
                    {
                        uses[hash] = count;
                        Interlocked.Exchange(ref updated, 1);
                    }
                    return local;
                }, Merge);

            FileInfo CheckBlob(string path, string hash, long length)
            {
                var info = new FileInfo(path);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length != length || o.VerifyContents && HashFile(path, ct) != hash)
                    throw new InvalidDataException("Invalid blob: " + hash);
                return info;
            }
            Totals NewTotals() => new() { Clock = meter == null ? null : new Meter() };
            void Merge(Totals local)
            {
                lock (totals)
                {
                    totals.Add(local.Report(0));
                    meter?.Add(local.Clock!);
                }
            }
            void RestoreFile(TreeEntry item, string from, bool sparse, Totals local, ref byte[]? buffer)
            {
                string to = Path.Combine(dest, item.RelativePath);
                var stamp = new DateTime(item.LastWriteUtcTicks, DateTimeKind.Utc);
                bool win = OperatingSystem.IsWindows();
                var meta = new FileMeta(win ? Native.LongPath(from) : from, win ? Native.LongPath(to) : to,
                    item.Length, win ? stamp.ToFileTimeUtc() : 0, stamp, sparse);
                CopyEntry(meta, cluster, o, ref buffer, local, ct);
                if (!OperatingSystem.IsWindows() && item.Mode is { } mode) File.SetUnixFileMode(to, mode);
            }
            foreach (var entry in entries)
            {
                if (entry.Kind is EntryKind.File or EntryKind.Directory) continue;
                ct.ThrowIfCancellationRequested();
                using var time = meter?.Time(Phase.Links);
                var target = entry.InternalAbsolute ? Path.GetFullPath(entry.LinkTarget!, dest) : entry.LinkTarget!;
                CreateLink(Path.Combine(dest, entry.RelativePath), target, entry.Kind != EntryKind.FileLink, entry.Kind == EntryKind.Junction);
                totals.Links++;
            }
            ct.ThrowIfCancellationRequested();
            if (updated != 0) saveUses();
            return totals.Report(dirs) with { Timings = meter?.Finish(), Rotations = rotations, RotationBytes = rotationBytes };
        }
        catch
        {
            try { DeleteTreeCore(dest, o.MaxParallelism, CancellationToken.None); } catch { }
            throw;
        }
    }
}
