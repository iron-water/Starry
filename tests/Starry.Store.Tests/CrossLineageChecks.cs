using System.Security.Cryptography;
using Starry;
using Starry.Store;

internal static class CrossLineageChecks
{
    internal static void Run(string root)
    {
        string Dir(string name) => Path.Combine(root, name);
        string first = Directory.CreateDirectory(Dir("first")).FullName;
        string second = Directory.CreateDirectory(Dir("second")).FullName;
        byte[] large = new byte[(1 << 20) + 17], middle = new byte[131_079];
        new Random(431).NextBytes(large);
        new Random(991).NextBytes(middle);
        string flat = Convert.ToHexString(SHA256.HashData(large));
        string digest = SnapshotStore.ContentDigest(large);
        File.WriteAllBytes(Path.Combine(first, "one"), large);
        File.WriteAllBytes(Path.Combine(first, "medium"), middle);
        File.WriteAllBytes(Path.Combine(first, "ignored"), new byte[131_079]);
        File.WriteAllText(Path.Combine(first, "tiny"), "tiny");
        string other = Path.Combine(second, "other");
        File.WriteAllBytes(other, large);
        File.WriteAllBytes(Path.Combine(second, "different-name"), middle);
        File.SetLastWriteTimeUtc(other, new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(other, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.UserWrite);

        ExpectIOException(() => new ContentStore(first));
        Check(!File.Exists(Path.Combine(first, ".store.lock")), "a foreign directory never gets a bootstrap lock");
        string cache = Dir("content"), db = Dir("db");
        var pool = new ContentStore(cache, rotateAfter: 1);
        var options = new StoreOptions { CrossLineageStore = pool, Policy = path => path == "ignored" ? EntryPolicy.Exclude : EntryPolicy.Track };
        string nested = Path.Combine(cache, "nested");
        ExpectIOException(() => SnapshotStore.Open(nested, options));
        var store = SnapshotStore.Open(db, options);
        ExpectIOException(() => store.Initialize("overlap", root));
        ExpectIOException(() => store.Initialize("overlap", cache));
        Check(!Directory.Exists(nested) && !store.TryHead("overlap", out _), "cache, source and store must be disjoint before writes");

        var explicitCopy = SnapshotStore.Open(Dir("copy"), options with { CloneOptions = new() { Mode = CloneMode.PhysicalCopy } });
        explicitCopy.Initialize("physical", first);
        string objects = Path.Combine(cache, "objects");
        bool Empty() => !Directory.EnumerateFileSystemEntries(objects).Any();
        Check(Empty(), "physical copy bypasses the cache");
        var limited = SnapshotStore.Open(db, options with { MaxFiles = 1 });
        try { limited.Initialize("over-quota", first); throw new Exception("Accepted over-quota snapshot."); }
        catch (NotSupportedException) { }
        Check(Empty() && !limited.TryHead("over-quota", out _), "quotas precede any cache population");

        GenerationId a = store.Initialize("a", first);
        store = SnapshotStore.Open(db, options with { CrossLineageStore = new ContentStore(cache, 1) });
        GenerationId b = store.Initialize("b", second);
        var left = store.Load(a).Items["one"];
        var right = store.Load(b).Items["other"];
        Check(left.Identity != right.Identity && left.Owner == a && right.Owner == b && right.OwnerPath == null &&
            right.Entry.LastWriteUtcTicks == File.GetLastWriteTimeUtc(other).Ticks && right.Entry.Sha256 == digest && digest != flat &&
            (!OperatingSystem.IsWindows() || left.Entry.FileId != right.Entry.FileId), "distinct identities and timestamps, v3 Merkle digest");

        string blob = Path.Combine(objects, flat[..2], flat);
        uint cluster = Trees.ClusterForTree(first, db, CloneMode.Auto);
        bool capable = cluster > 0 && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
            Trees.CloneFile(Path.Combine(first, "one"), Dir("clone-probe")).UsedBlockCloning;
        if (capable)
        {
            Check(File.Exists(blob) && Directory.GetFiles(objects, "*", SearchOption.AllDirectories).Length == 2 &&
                File.ReadAllBytes(blob).SequenceEqual(large), "flat cache keys, no excluded or sub-cluster files");
            if (OperatingSystem.IsWindows() && Trees.InspectSharedExtents(Path.Combine(first, "one"), Dir("clone-probe")).SharedBytes > 0)
                Check(Trees.InspectSharedExtents(store.Source(left), store.Source(right)).SharedBytes >= cluster,
                    "independent imports share allocated clusters");
        }
        else Check(Empty(), "no CoW capability leaves the cache untouched");

        using (var work = store.Fork("b", Dir("work")))
        using (var peer = store.Fork("b", Dir("peer")))
        {
            if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(Path.Combine(work.Root, "other")) == File.GetUnixFileMode(other), "fork keeps live mode");
            File.WriteAllBytes(Path.Combine(work.Root, "new"), large);
            var checkpoint = work.Checkpoint();
            Check(capable ? checkpoint.CrossLineageClonedBytes > 0 && File.Exists(blob + ".replica") : checkpoint.CrossLineageClonedBytes == 0,
                "a checkpoint shares through a rotated source only on eligible volumes");
            File.WriteAllText(Path.Combine(peer.Root, "other"), "peer");
            peer.Checkpoint();
            Check(store.Publish(work, "b", b).Published && !store.Publish(peer, "b", b).Published &&
                File.ReadAllBytes(Path.Combine(work.Root, "other")).SequenceEqual(large) && File.ReadAllBytes(other).SequenceEqual(large),
                "independent writable forks and stale publication rejection");
            b = checkpoint.Id;
            work.Destroy();
            peer.Destroy();
        }
        Check(pool.GetReferenceCounts().Count == 0 && !Directory.EnumerateFiles(Path.Combine(cache, "manifests")).Any(), "no hidden GC roots");
        if (capable)
        {
            // A same-size corrupt cache object cannot contaminate another capture or be overwritten.
            byte[] damaged = (byte[])large.Clone();
            damaged[^1] ^= 1;
            File.WriteAllBytes(blob, damaged);
            var fresh = store.Initialize("corrupt-cache", first);
            Check(File.ReadAllBytes(store.Source(store.Load(fresh).Items["one"])).SequenceEqual(large) &&
                File.ReadAllBytes(blob).SequenceEqual(damaged), "corrupt key is only a miss");
        }
        pool.CollectGarbage();
        Check(!File.Exists(blob) && !File.Exists(blob + ".replica") && store.DeleteBranch("a", a), "cache GC is independent of generation lifetimes");
        store.CollectGarbage(new() { CurrentOnly = true });
        store = SnapshotStore.Open(db);
        using var restored = store.Fork(b, Dir("restore"));
        Check(File.ReadAllBytes(Path.Combine(restored.Root, "new")).SequenceEqual(large) &&
            File.ReadAllBytes(Path.Combine(restored.Root, "different-name")).SequenceEqual(middle) &&
            store.CheckIntegrity().Healthy, "retire a lineage and reopen the other without a cache after both collections");
        restored.Destroy();

        // Exercise selection and the shared rotation counters even where native cloning is
        // unavailable. A regular ContentStore manifest must survive the cache's use and GC.
        string retained = pool.Import(second);
        using (var sources = pool.TryOpenCloneSources(default) ?? throw new Exception("Could not borrow cache."))
        {
            Check(sources.Reserve(flat, large.Length - 1) == null && sources.Reserve(flat, large.Length) == blob,
                "reservation checks length and reuses an ordinary imported blob");
            Check(sources.Reserve(flat, large.Length) == blob + ".replica" && File.ReadAllBytes(blob + ".replica").SequenceEqual(large),
                "the next reservation rotates the hot object");
        }
        Check(pool.CollectGarbage() == 0 && pool.Verify(retained) == 2, "ordinary content manifest still owns both objects");
        byte[] wrong = (byte[])large.Clone();
        wrong[^1] ^= 1;
        File.WriteAllBytes(blob + ".replica", wrong);
        using (var sources = new ContentStore(cache, 10).TryOpenCloneSources(default)!)
            Check(sources.Reserve(flat, large.Length) == null, "equal-size corrupt active replicas are ignored");
        pool.Remove(retained);
        Check(pool.CollectGarbage() == 2 && !File.Exists(blob + ".replica"), "retiring a manifest frees originals and replicas");

        using (var busy = pool.TryOpenCloneSources(default) ?? throw new Exception("Could not lock cache."))
        {
            using var miss = pool.TryOpenCloneSources(default);
            Check(miss == null, "a busy cache does not obstruct a capture");
        }
        string counters = Path.Combine(cache, "uses.json");
        File.WriteAllText(counters, "{");
        using (var broken = pool.TryOpenCloneSources(default))
            Check(broken == null && File.ReadAllText(counters) == "{", "malformed rotation state is left untouched");

        // Reopening an existing snapshot with stale options must not recreate a removed
        // cache, nor bootstrap files when another application has since claimed its path.
        Trees.DeleteDirectory(cache);
        store = SnapshotStore.Open(db, options);
        using (var work = store.Fork("b", Dir("missing-cache")))
        {
            File.WriteAllBytes(Path.Combine(work.Root, "after-restart"), large);
            var next = work.Checkpoint();
            Check(next.CrossLineageClonedBytes == 0 && !Directory.Exists(cache) &&
                File.ReadAllBytes(store.Source(store.Load(next.Id).Items["after-restart"])).SequenceEqual(large),
                "a missing cache after restart falls back without resurrection");
            work.Destroy();
        }
        Directory.CreateDirectory(objects);
        File.WriteAllText(Path.Combine(cache, "unrelated"), "keep");
        using (var replaced = pool.TryOpenCloneSources(default))
            Check(replaced == null, "the replacement is not a cache");
        var uncached = SnapshotStore.Open(db, options).Initialize("replaced-cache", first);
        Check(!File.Exists(Path.Combine(cache, ".store.lock")) && Empty() && File.ReadAllText(Path.Combine(cache, "unrelated")) == "keep" &&
            SnapshotStore.Open(db).Manifest(uncached).GetEntry("one")?.Sha256 == digest,
            "a foreign replacement directory remains untouched on the next import");
    }

    private static void ExpectIOException(Action action)
    {
        try { action(); throw new Exception("Expected private directory rejection."); }
        catch (IOException) { }
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Cross-lineage: " + label);
        Console.WriteLine("PASS cross-lineage: " + label);
    }
}
