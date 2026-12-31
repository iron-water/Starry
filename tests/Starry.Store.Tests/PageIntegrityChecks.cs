using System.Buffers.Binary;
using System.Security.Cryptography;
using Starry.Store;

internal static class PageIntegrityChecks
{
    private const int FirstPage = 41;
    private static string Manifest(SnapshotStore store, GenerationId id) =>
        Path.Combine(store.Root, "generations", id.Value, "manifest.bin");
    private static int RootOffset(byte[] file) => file.Length - BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(5));
    private static void Seal(byte[] file) => SHA256.HashData(file.AsSpan(RootOffset(file)), file.AsSpan(9, 32));

    private static void Replace(string path, byte[] bytes)
    {
        var attrs = File.GetAttributes(path);
        File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        try { File.WriteAllBytes(path, bytes); }
        finally { File.SetAttributes(path, attrs); }
    }

    // Rewrite one real page, updating both digests. The reader must validate structure independently.
    internal static void RewriteLeaf(SnapshotStore store, GenerationId id, Action<byte[]> mutate)
    {
        string path = Manifest(store, id);
        byte[] file = File.ReadAllBytes(path);
        var body = file.AsSpan(RootOffset(file));
        int next = file.AsSpan(FirstPage + 5).IndexOf("FFPL\x04"u8);
        int end = next < 0 ? file.AsSpan().IndexOf("FFPD\x04"u8) : FirstPage + 5 + next;
        var leaf = file[FirstPage..end];
        int digest = body.IndexOf(SHA256.HashData(leaf));
        if (digest < 0) throw new InvalidOperationException("Fixture leaf digest not found.");
        mutate(leaf);
        leaf.CopyTo(file, FirstPage);
        SHA256.HashData(leaf, body.Slice(digest, 32));
        Seal(file);
        Replace(path, file);
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS " + label); return; }
        throw new InvalidOperationException("Accepted " + label);
    }

    internal static void Run(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var empty = store.Initialize("empty", source);
        Check(store.GetPageIndexReport(empty).Pages == 0 && store.ReadDirectoryPage(empty).Entries.Count == 0,
            "empty root has no artificial leaf");
        using (var add = store.BeginChanges("empty", empty))
        {
            add.Write("last", "payload"u8);
            var single = add.Commit().Head;
            Check(store.GetPageIndexReport(single).Pages == 1 && store.Manifest(single).FileCount == 1,
                "insert into an empty manifest creates one page");
            using var remove = store.BeginChanges("empty", single);
            remove.Delete("last");
            var gone = remove.Commit().Head;
            Check(store.GetPageIndexReport(gone).Pages == 0 && store.Manifest(gone).RootHash == store.Manifest(empty).RootHash,
                "deleting the only entry restores an empty root");
        }

        const int count = 300;
        Directory.CreateDirectory(Path.Combine(source, "rows"));
        File.WriteAllText(Path.Combine(source, "aaa.txt"), "alpha");
        for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(source, "rows", $"f{i:D4}"), "v" + i);
        var built = store.Initialize("main", source);
        var report = store.GetPageIndexReport(built);
        Check(report is { Incremental: false, Pages: 2, SharedPages: 0, RewrittenPages: 2 } && report.Generation == built,
            "the primary manifest holds two leaves");
        var paths = Enumerable.Range(0, count).Select(i => Path.Combine("rows", $"f{i:D4}"));
        Check(store.ReadDirectoryPage(built, "rows", count: 65536).Entries.Select(e => e.RelativePath).SequenceEqual(paths),
            "the full listing crosses a fence exactly once");
        string file = Manifest(store, built);
        byte[] original = File.ReadAllBytes(file);
        int offset = RootOffset(original);
        int second = FirstPage + 5 + original.AsSpan(FirstPage + 5).IndexOf("FFPL\x04"u8);
        int dirs = original.AsSpan().IndexOf("FFPD\x04"u8);
        int fence = offset + original.AsSpan(offset).IndexOf(SHA256.HashData(original.AsSpan(FirstPage, second - FirstPage)));
        Check(original.AsSpan().StartsWith("FFPG\x04"u8) && second > FirstPage && dirs > second && offset > dirs && fence >= offset,
            "the root names the exact FFPL bytes before the FFPD block");

        void RejectBytes(byte[] bytes, string label)
        {
            Replace(file, bytes);
            try { Reject<InvalidDataException>(() => SnapshotStore.Open(store.Root).Manifest(built), label); }
            finally { Replace(file, original); }
        }
        void RejectRoot(Action<byte[]> edit, string label)
        {
            var bytes = original.ToArray();
            edit(bytes);
            Seal(bytes);
            RejectBytes(bytes, label);
        }
        void RejectLeaf(Action<byte[]> edit, string label)
        {
            RewriteLeaf(store, built, edit);
            try { Reject<InvalidDataException>(() => store.OpenRead(built, "aaa.txt").Dispose(), label); }
            finally { Replace(file, original); }
        }
        var cached = SnapshotStore.Open(store.Root, new() { CachedLeafPages = 1 });
        Check(cached.Stat(built, "aaa.txt")?.Length == 5 && cached.Stat(built, "aaa.txt")?.Length == 5,
            "resident leaf lookup uses the same generation");
        var corrupted = original.ToArray();
        corrupted[FirstPage + 8] ^= 1;
        Replace(file, corrupted);
        try { Reject<InvalidDataException>(() => cached.Stat(built, "aaa.txt"), "cached leaf must authenticate on every lookup"); }
        finally { Replace(file, original); }
        Check(cached.Stat(built, Path.Combine("rows", "f0299")) != null && cached.Stat(built, "aaa.txt") != null,
            "resident leaf evicts and reloads under a one-page limit");
        RejectBytes([], "empty manifest");
        RejectBytes(original[..20], "truncated header");
        RejectBytes(original[..^1], "cut root");
        RejectBytes([.. original, 0], "trailing data");
        RejectBytes([.. "FFGEN\x01"u8, .. original[6..]], "v1 generation in v4 store");
        RejectBytes([.. "FFGEN\x02"u8, .. original[6..]], "v2 generation in v4 store");
        RejectBytes([.. "FFPG\x03"u8, .. original[5..]], "v3 generation in v4 store");
        var oversized = original.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(5), int.MaxValue);
        RejectBytes(oversized, "oversized root before allocation");
        RejectRoot(data => data[offset] ^= 1, "foreign generation ID");
        RejectRoot(data => data.AsSpan(offset + 16, 8).Fill(255), "invalid generation timestamp");
        RejectRoot(data => data[fence + 36] ^= 1, "leaf owner outside the storage chain");
        RejectRoot(data => data[fence + 52] ^= 1, "non-contiguous leaf offsets");
        RejectRoot(data => data.AsSpan(fence + 60, 4).Fill(255), "negative leaf length");
        RejectRoot(data => data.AsSpan(fence + 32, 4).Clear(), "empty leaf fence");
        RejectRoot(data => data[fence - 1] ^= 1, "leaf fence disagrees with final row");
        RejectRoot(data => data[fence] ^= 1, "incorrect page digest under a valid root digest");
        RejectLeaf(leaf => leaf[4] ^= 1, "foreign leaf version");
        RejectLeaf(leaf => leaf.AsSpan(5, 4).Fill(255), "invalid row count");
        RejectLeaf(leaf => leaf[9] = 1, "invalid prefix on first path");
        RejectLeaf(leaf => leaf[11] = 255, "invalid UTF-8 path");
        RejectLeaf(leaf => leaf[11] = 0, "invalid stored path");
        // The first path is aaa.txt. It starts at 11 immediately after the two one-byte prefix lengths.
        RejectLeaf(leaf => leaf[18] |= 7, "invalid entry kind");
        RejectLeaf(leaf => leaf[19] = 255, "invalid tracking policy");
        RejectLeaf(leaf => leaf.AsSpan(24, 8).Fill(255), "negative file length");
        RejectLeaf(leaf => leaf.AsSpan(32, 8).Fill(255), "negative timestamp");
        var badDirs = original.ToArray();
        badDirs[dirs + 5] ^= 1;
        RejectBytes(badDirs, "damaged directory hashes");

        var late = original.ToArray();
        late[second] ^= 1;
        Replace(file, late);
        try
        {
            using var reader = new StreamReader(store.OpenRead(built, "rows/f0008"));
            var limited = store.ReadDirectoryPage(built, "rows", count: 100);
            Check(reader.ReadToEnd() == "v8" && limited.Entries.Count == 100 && limited.NextAfter == Path.Combine("rows", "f0099"),
                "point lookup and a bounded listing do not touch a later damaged page");
            Reject<InvalidDataException>(() => store.OpenRead(built, "rows/f0299").Dispose(), "access to the damaged page");
            Reject<InvalidDataException>(() => store.Manifest(built), "whole-tree access with a damaged page");
            using var edit = store.BeginChanges("main", built);
            edit.Write("rows/f0299", "changed"u8);
            Reject<InvalidDataException>(() => edit.Commit(), "write against a damaged page");
            Check(store.Head("main") == built, "failed page update leaves the old branch intact");
        }
        finally { Replace(file, original); }

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Reject<OperationCanceledException>(() => store.GetPageIndexReport(built, canceled.Token), "canceled page inspection");
        Reject<OperationCanceledException>(() => store.ReadDirectoryPage(built, "rows", ct: canceled.Token), "canceled listing");
        using var change = store.BeginChanges("main", built);
        change.Write("rows/f0005", "changed"u8);
        var next = change.Commit().Head;
        Check(store.GetPageIndexReport(next) is { Incremental: true, SharedPages: 1, RewrittenPages: 1 } &&
            new FileInfo(Manifest(store, next)).Length < original.Length, "one dirty page is stored once");
        _ = store.Manifest(next);
        Replace(file, late);
        try
        {
            Reject<InvalidDataException>(() => store.Manifest(next), "warm cache revalidates inherited pages");
            Reject<InvalidDataException>(() => store.OpenRead(next, "rows/f0299").Dispose(), "inherited leaf damage");
        }
        finally { Replace(file, original); }
        var beforeCut = store.Manifest(next).RootHash;
        store.CollectGarbage(new() { CurrentOnly = true });
        Check(!File.Exists(file) && store.GetPageIndexReport(next) is { Incremental: false, SharedPages: 0 } &&
            SnapshotStore.Open(store.Root).Manifest(next).RootHash == beforeCut, "history cut materializes all inherited pages before retirement");

        // Fork identity overlay (FFPI\x04): shares unchanged leaves while rebinding FileIds across Stat, List, Manifest, G2, and GC.
        if (OperatingSystem.IsWindows())
        {
            string forkDir = Path.Combine(root, "ffpi-fork");
            using var ws = store.Fork("main", forkDir);
            File.WriteAllText(Path.Combine(forkDir, "rows", "f0005"), "fork-edit-1");
            var cp1 = ws.Checkpoint();
            var untouched = Path.Combine("rows", "f0299");
            if (cp1.Incremental)
            {
                var rep1 = store.GetPageIndexReport(cp1.Id);
                Check(rep1 is { Incremental: true, SharedPages: >= 1, RewrittenPages: >= 1 },
                    "fork first checkpoint shares unchanged leaves via FFPI");
                string cp1File = Manifest(store, cp1.Id);
                byte[] cp1Bytes = File.ReadAllBytes(cp1File);
                int ffpiPos = cp1Bytes.AsSpan().IndexOf("FFPI\x04"u8);
                Check(ffpiPos > FirstPage, "fork first checkpoint writes FFPI table");

                var parentEntry = store.Stat(next, untouched);
                var statEntry = store.Stat(cp1.Id, untouched);
                var manifestEntry = SnapshotStore.Open(store.Root).Manifest(cp1.Id).GetEntry(untouched);
                var pageEntry = store.ReadDirectoryPage(cp1.Id, "rows", count: 65536).Entries.Single(e => e.RelativePath == untouched);
                Check(statEntry?.FileId is Guid, "FFPI Stat returns non-null FileId");
                Guid rebound = statEntry!.FileId!.Value;
                Check(rebound != parentEntry?.FileId && manifestEntry?.FileId == rebound && pageEntry.FileId == rebound,
                    "FFPI rebinds FileId consistently across Stat, Manifest and ReadDirectoryPage");

                var badFfpi = cp1Bytes.ToArray();
                badFfpi[ffpiPos + 10] ^= 1;
                Replace(cp1File, badFfpi);
                try
                {
                    Reject<InvalidDataException>(() => SnapshotStore.Open(store.Root).Manifest(cp1.Id), "damaged FFPI rejected by Manifest");
                    Reject<InvalidDataException>(() => SnapshotStore.Open(store.Root).Stat(cp1.Id, untouched), "damaged FFPI rejected by Stat");
                    Reject<InvalidDataException>(() => SnapshotStore.Open(store.Root).ReadDirectoryPage(cp1.Id, "rows", count: 65536), "damaged FFPI rejected by ReadDirectoryPage");
                }
                finally { Replace(cp1File, cp1Bytes); }

                File.WriteAllText(Path.Combine(forkDir, "rows", "f0006"), "fork-edit-2");
                var cp2 = ws.Checkpoint();
                var rep2 = store.GetPageIndexReport(cp2.Id);
                Check(rep2 is { Incremental: true, SharedPages: >= 1 } &&
                    store.Stat(cp2.Id, untouched)?.FileId == rebound &&
                    SnapshotStore.Open(store.Root).Manifest(cp2.Id).GetEntry(untouched)?.FileId == rebound,
                    "second checkpoint above fork splices FFPI and preserves inherited FileId");

                Check(store.Publish(ws, "main", next).Published, "publish fork checkpoint with FFPI");
                ws.Destroy();
                var beforeFfpiCut = store.Manifest(cp2.Id).RootHash;
                store.CollectGarbage(new() { CurrentOnly = true });
                byte[] compacted = File.ReadAllBytes(Manifest(store, cp2.Id));
                Check(compacted.AsSpan().IndexOf("FFPI\x04"u8) < 0 &&
                    store.GetPageIndexReport(cp2.Id) is { Incremental: false, SharedPages: 0 } &&
                    SnapshotStore.Open(store.Root).Manifest(cp2.Id).RootHash == beforeFfpiCut &&
                    SnapshotStore.Open(store.Root).Stat(cp2.Id, untouched)?.FileId == rebound,
                    "CurrentOnly compaction folds FFPI into leaves and preserves FileId");
            }
            else
            {
                Check(store.Stat(cp1.Id, untouched)?.Sha256 == store.Stat(next, untouched)?.Sha256,
                    "non-incremental fork checkpoint preserves untouched entries");
                ws.Destroy();
            }
        }
    }
}
