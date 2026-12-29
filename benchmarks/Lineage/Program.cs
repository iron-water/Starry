using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Starry;
using Starry.Store;

internal static class Program
{
    private static readonly (int Bytes, int Count)[] Cases = [(1023, 256), (65536 + 17, 64), ((2 << 20) + 17, 16)];

    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        int rounds = 3;
        if (args.Length is < 1 or > 2 || args.Length == 2 && (!int.TryParse(args[1], out rounds) || rounds is < 1 or > 20))
        {
            Console.Error.WriteLine(@"Usage: Lineage R:\ff-dev-<32hex> [rounds:1..20]");
            return 2;
        }
        int sequence = 0;
        try
        {
            for (int round = 1; round <= rounds; round++)
            foreach (var (size, count) in Cases)
            foreach (int percent in new[] { 0, 50, 100 })
            for (int arm = 0; arm < 2; arm++)
            {
                bool pooled = ((round + arm) & 1) == 0; // AB, BA, AB, ...
                long start = Stopwatch.GetTimestamp();
                var row = new Dictionary<string, object?>
                {
                    ["sequence"] = ++sequence, ["round"] = round, ["mode"] = pooled ? "cache" : "baseline",
                    ["size_b"] = size, ["files_per_tree"] = count, ["same_pct"] = percent
                };
                Sandbox.Run(args[0], (path, caps) => Measure(row, path, caps, size, count, count * percent / 100, pooled));
                row.Add("sample_including_verify_cleanup_ms", Elapsed(start));
                if (sequence == 1) Console.WriteLine(string.Join(',', row.Keys));
                // All fields are numbers, hex receipts or fixed ASCII labels. Empty means not applicable.
                Console.WriteLine(string.Join(',', row.Values.Select(x => x is double ms ? ms.ToString("F6") : x?.ToString())));
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Lineage sample {sequence} failed; no successful row for this sample. {e}");
            return 1;
        }
    }

    private static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    private static void Measure(Dictionary<string, object?> row, string root, VolumeCapabilities volume,
        int size, int count, int same, bool pooled)
    {
        uint cluster = volume.ClusterBytes;
        string db = Path.Combine(root, "db");
        string? cache = pooled ? Path.Combine(root, "cache") : null;
        row.Add("cluster_b", cluster);
        row.Add("same_files", same);
        row.Add("pair_input_logical_b", 2L * count * size);
        row.Add("same_aligned_prefix_b", same * (size / (long)cluster) * cluster);
        long start = Stopwatch.GetTimestamp();
        var a = new Fixture(root, "a", size, count, same);
        var b = new Fixture(root, "b", size, count, same);
        row.Add("inputs_write_flush_ms", Elapsed(start));
        row.Add("a_tree_sha256", a.Receipt);
        row.Add("b_tree_sha256", b.Receipt);
        start = Stopwatch.GetTimestamp();
        var shared = a.Hashes.Values.Intersect(b.Hashes.Values).ToHashSet();
        if (shared.Count != same) throw new InvalidDataException("Unexpected input overlap.");
        a.VerifyInput();
        b.VerifyInput();
        row.Add("pre_sha_ms", Elapsed(start));

        start = Stopwatch.GetTimestamp();
        ContentStore? pool = cache == null ? null : new ContentStore(cache);
        var store = SnapshotStore.Open(db, new() { CrossLineageStore = pool, CollectTimings = true });
        row.Add("open_ms", Elapsed(start));
        row.Add("max_parallelism", store.Options.CloneOptions.MaxParallelism);
        GenerationId Import(Fixture input)
        {
            long timer = Stopwatch.GetTimestamp();
            var id = store.Initialize(input.Branch, input.Root);
            row.Add(input.Branch + "_initialize_ms", Elapsed(timer));
            var phase = store.TakeTimings().SingleOrDefault(t => t.Phase == StorePhase.Save);
            row.Add(input.Branch + "_save_phase_ms", phase?.WallTime.TotalMilliseconds);
            row.Add(input.Branch + "_save_cloned_b", phase?.ClonedBytes);
            row.Add(input.Branch + "_save_copied_b", phase?.CopiedBytes);
            return id;
        }
        var left = Import(a);
        var right = Import(b);
        start = Stopwatch.GetTimestamp();
        a.VerifyInput();
        b.VerifyInput();
        a.VerifyHead(store, left);
        b.VerifyHead(store, right);
        RequireIntegrity(store, 2);
        row.Add("post_inputs_and_heads_sha_integrity_ms", Elapsed(start));
        ProbeReservations(row, cache, shared);

        // Otherwise an import's source can keep the retired clusters alive independently of the store.
        start = Stopwatch.GetTimestamp();
        Trees.DeleteDirectory(a.Root);
        Trees.DeleteDirectory(b.Root);
        if (Path.Exists(a.Root) || Path.Exists(b.Root)) throw new IOException("Input deletion incomplete.");
        row.Add("remove_inputs_ms", Elapsed(start));
        Inventory Observe(string prefix, GenerationId? first)
        {
            long timer = Stopwatch.GetTimestamp();
            var inventory = Inventory.Measure(db, cache, first, right, count, cluster);
            inventory.Report(row, prefix);
            row.Add(prefix + "_inventory_ms", Elapsed(timer));
            return inventory;
        }
        var pair = Observe("pair", left);
        start = Stopwatch.GetTimestamp();
        if (!store.DeleteBranch("a", left)) throw new IOException("Head changed.");
        row.Add("delete_a_head_ms", Elapsed(start));
        start = Stopwatch.GetTimestamp();
        var gc = store.CollectGarbage(new() { DeferredRetire = false });
        row.Add("store_gc_ms", Elapsed(start));
        row.Add("store_gc_logical_b", gc.ReclaimedBytes);
        if (gc.PendingDeletes != 0 || gc.PendingRetentionSteps != 0 || gc.DeferredRetires != 0 ||
            Directory.Exists(Path.Combine(db, "generations", left.Value)) || store.TryHead("a", out _))
            throw new IOException("Retired generation not fully swept.");
        start = Stopwatch.GetTimestamp();
        b.VerifyHead(store, right);
        RequireIntegrity(store, 1);
        row.Add("after_store_gc_sha_integrity_ms", Elapsed(start));
        var after = Observe("after_store_gc", null);
        start = Stopwatch.GetTimestamp();
        long? blobs = pool?.CollectGarbage();
        row.Add("cache_gc_ms", pool == null ? null : Elapsed(start));
        row.Add("cache_gc_blobs", blobs);
        if (cache != null && Directory.EnumerateFiles(Path.Combine(cache, "objects"), "*", SearchOption.AllDirectories).Any())
            throw new IOException("Unowned cache data survived collection.");
        start = Stopwatch.GetTimestamp();
        var reopened = SnapshotStore.Open(db); // No cache: B must not depend on A or the GC'd objects.
        b.VerifyHead(reopened, right);
        RequireIntegrity(reopened, 1);
        row.Add("reopen_without_cache_sha_integrity_ms", Elapsed(start));
        var final = Observe("final", null);
        row.Add("store_gc_net_visible_b", pair.Total - after.Total);
        row.Add("cache_gc_net_visible_b", after.Total - final.Total);
        row.Add("both_gc_net_visible_b", pair.Total - final.Total);
        row.Add("verification", "full_sha256_and_store_integrity");
    }

    private static void RequireIntegrity(SnapshotStore store, int generations)
    {
        var integrity = store.CheckIntegrity();
        if (!integrity.Healthy || integrity.Generations.Count != generations)
            throw new InvalidDataException("Snapshot integrity or generation count mismatch.");
    }

    // Separate, post-import known-key probe. The internal reservation+hash+clone cost belongs
    // to B.Initialize; timing a fresh verified lookup is not a decomposition of that call.
    private static void ProbeReservations(Dictionary<string, object?> row, string? cache, HashSet<string> shared)
    {
        int? reservations = null;
        double? elapsed = null;
        if (cache != null)
        {
            string file = Path.Combine(cache, "uses.json");
            Dictionary<string, int> counters = File.Exists(file)
                ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllBytes(file)) ?? throw new InvalidDataException()
                : [];
            if (counters.Any(p => p.Value != 1 || !shared.Contains(p.Key))) throw new InvalidDataException("Unexpected reservation.");
            reservations = counters.Count;
            if (reservations != 0)
            {
                long start = Stopwatch.GetTimestamp();
                foreach (string key in counters.Keys)
                {
                    using var blob = File.OpenRead(Path.Combine(cache, "objects", key[..2], key));
                    if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(blob)) != key)
                        throw new InvalidDataException("Cache key verification failed.");
                }
                elapsed = Elapsed(start);
            }
        }
        row.Add("reservation_keys", reservations);
        row.Add("post_reserved_key_open_sha_ms", elapsed);
    }
}
