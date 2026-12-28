using System.Security.Cryptography;
using FuFuReFS;
using FuFuReFS.Store;

internal static class BatchReadStoreChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("BatchReadStore test failed: " + label);
        Console.WriteLine("PASS store-batch-read " + label);
    }

    internal static void Run(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var rng = new Random(20261229);
        var expected = new Dictionary<string, byte[]>(ReFS.PathComparer);

        void Add(string rel, int len)
        {
            byte[] bytes = new byte[len];
            if (len > 0) rng.NextBytes(bytes);
            string full = Path.Combine(source, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
            expected[rel.Replace('/', Path.DirectorySeparatorChar)] = bytes;
        }

        Add("empty.bin", 0);
        for (int i = 0; i < 40; i++) Add($"small/s{i:D2}.bin", 1024 + i * 7);
        for (int i = 0; i < 20; i++) Add($"blocks/b{i:D2}.bin", 8192);
        // >= 1 MiB file exercises Merkle root digest verification in VisitFilesBatch.
        Add("large/merkle.bin", (1 << 20) + 12345);

        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var g1 = store.Initialize("main", source);

        // Second generation modifies one file so VisitFilesBatch spans multiple owners.
        using var cs = store.BeginChanges("main", g1);
        byte[] updated = new byte[8192];
        rng.NextBytes(updated);
        cs.Write("blocks/b00.bin", updated);
        var g2 = cs.Commit().Head;
        expected[Path.Combine("blocks", "b00.bin")] = updated;

        var seen = new Dictionary<string, byte[]>(ReFS.PathComparer);
        store.VisitFilesBatch(g2, (entry, bytes) =>
        {
            seen.Add(entry.RelativePath, bytes.ToArray());
        }, options: new BatchReadOptions { QueueDepth = 32 });
        Check(seen.Count == expected.Count && expected.All(kv => seen.TryGetValue(kv.Key, out var actual) && actual.AsSpan().SequenceEqual(kv.Value)),
            "VisitFilesBatch reads and verifies multi-owner small, 8 KiB, empty and >1 MiB Merkle files");

        // Filter predicate.
        int blocksOnly = 0;
        store.VisitFilesBatch(g2, (entry, bytes) =>
        {
            if (!entry.RelativePath.StartsWith("blocks" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || bytes.Length != 8192)
                throw new InvalidDataException("Unexpected filtered entry: " + entry.RelativePath);
            blocksOnly++;
        }, include: e => e.RelativePath.StartsWith("blocks", StringComparison.OrdinalIgnoreCase),
           options: new BatchReadOptions { QueueDepth = 16, NoBuffering = true });
        Check(blocksOnly == 20, "VisitFilesBatch honors include filter and NoBuffering");

        // Tamper with one stored file and confirm verifyContents=true fails closed.
        string tampered = Path.Combine(store.Root, "generations", g2.Value, "files", "blocks", "b00.bin");
        var attrs = File.GetAttributes(tampered);
        File.SetAttributes(tampered, attrs & ~FileAttributes.ReadOnly);
        byte[] bad = updated.ToArray();
        bad[0] ^= 0xFF;
        File.WriteAllBytes(tampered, bad);
        File.SetAttributes(tampered, attrs);
        bool rejected = false;
        try { store.VisitFilesBatch(g2, (_, _) => { }, options: new BatchReadOptions { QueueDepth = 16 }); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "VisitFilesBatch rejects corrupted payload by default");
    }
}
