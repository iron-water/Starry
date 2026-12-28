using System.Security.Cryptography;
using FuFuReFS;
using FuFuReFS.Store;

internal static class MerkleSpliceChecks
{
    private const int Block = 1 << 20;

    internal static void Run(string root, bool native)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var caps = ReFS.Probe(source);
        bool clone = native || OperatingSystem.IsLinux() && caps.SupportsBlockCloning && caps.ClusterBytes > 0;
        int cluster = clone ? checked((int)caps.ClusterBytes) : 4096;
        var store = SnapshotStore.Open(Path.Combine(root, "store"), new()
        {
            CollectTimings = true,
            CloneOptions = new() { Mode = clone ? CloneMode.RequireBlockClone : CloneMode.PhysicalCopy }
        });
        byte[] data = new byte[5 * Block + 13];
        new Random(20261228).NextBytes(data);
        byte[] original = data.ToArray();
        File.WriteAllBytes(Path.Combine(source, "file"), original);
        var seed = store.Initialize("main", source);
        var head = seed;

        void Commit(Action<ChangeSet> edit, int dirtyClusters = 0)
        {
            store.TakeTimings();
            using var batch = store.BeginChanges("main", head);
            edit(batch);
            var result = batch.Commit();
            Check(result.Published && result.Head != head, "expected a new generation");
            head = result.Head;
            if (dirtyClusters == 0) return;
            var save = store.TakeTimings().Single(t => t.Phase == StorePhase.Save);
            long copied = clone ? dirtyClusters * cluster + 13 : data.Length;
            Check(save.CopiedBytes == copied && save.ClonedBytes == data.Length - copied, "dirty clusters and EOF tail");
        }

        void Verify(string name, byte[] expected)
        {
            var reopened = SnapshotStore.Open(store.Root);
            var entry = reopened.Manifest(head).GetEntry(name)!;
            using (var file = reopened.OpenRead(head, name))
            {
                byte[] actual = new byte[expected.Length];
                file.ReadExactly(actual);
                Check(file.ReadByte() == -1 && actual.AsSpan().SequenceEqual(expected), "wrong staged bytes for " + name);
            }
            string flat = Convert.ToHexString(SHA256.HashData(expected));
            Check(entry.Length == expected.Length && (entry.Sha256 == flat) == (expected.Length < Block), "digest threshold");
            using var unchanged = reopened.BeginChanges("main", head);
            unchanged.Write(name, expected);
            using var shortReads = new Fragments(expected);
            unchanged.WriteStream(name, shortReads);
            Check(unchanged.Commit() == new PublishResult(true, head), "literal and stream agree with the stored digest");
        }

        data[Block - 1] ^= 1;
        data[Block] ^= 2;
        data[2 * Block + 17] ^= 4;
        Commit(batch =>
        {
            batch.ReplaceRange("file", Block - 1, 2, data.AsSpan(Block - 1, 2));
            // The caller replaces a whole leaf, but only one of its clusters differs.
            batch.ReplaceRange("file", 2 * Block, Block, data.AsSpan(2 * Block, Block));
        }, 3);
        Verify("file", data);
        data[17] ^= 8;
        Commit(batch => batch.Write("file", data), 1);
        data[3 * Block + 31] ^= 16;
        Commit(batch => { using var stream = new Fragments(data); batch.WriteStream("file", stream); }, 1);
        Verify("file", data);

        byte[] changed = [.. data.AsSpan(0, Block - 7), 7, 8, 9, .. data.AsSpan(Block + 5), 11, 12];
        Commit(batch =>
        {
            using var stream = new Fragments(data);
            batch.WriteStream("stream", stream);
            batch.Copy("stream", "sibling");
            batch.ReplaceRange("stream", Block - 7, 12, [7, 8, 9]);
            using var append = new MemoryStream([11, 12]);
            batch.AppendStream("stream", append);
            batch.ReplaceRange("file", Block - 1, data.Length - Block + 1, []);
        });
        Verify("stream", changed);
        Verify("sibling", data);
        Verify("file", data[..(Block - 1)]);
        Commit(batch => batch.ReplaceRange("file", Block - 1, 0, data.AsSpan(Block - 1, 1)));
        Verify("file", data[..Block]);
        Commit(batch =>
        {
            batch.ReplaceRange("file", 0, Block, []);
            batch.ReplaceRange("stream", Block, 0, [1]);
            batch.ReplaceRange("stream", Block + 3, 1, []);
        });
        Verify("file", []);
        Verify("stream", [.. changed.AsSpan(0, Block), 1, .. changed.AsSpan(Block, 2), .. changed.AsSpan(Block + 3)]);

        // Extent receipts stay flat while the imported basis and republished file use Store roots.
        var draft = store.OpenCompactWorkspace("main", head, Path.Combine(root, "compact"));
        var compactBytes = data.ToArray();
        compactBytes[Block - 1] ^= 32;
        compactBytes[Block] ^= 64;
        using (var patch = new MemoryStream(compactBytes, Block - 1, 2, writable: false))
        {
            var next = draft.ReplaceRange(draft.Head().Revision, "sibling", Block - 1, 2, patch);
            Check(next.Changes.Single().Sha256 == Convert.ToHexString(SHA256.HashData(compactBytes)), "extent receipt");
            var published = draft.Publish(next.Revision);
            Check(published.Published && published.Head != head, "extent publication");
            head = published.Head;
        }
        Verify("sibling", compactBytes);

        // Insert and then remove a cluster inside a leaf. All old allocated clusters must
        // remain mapped at their new offsets on ReFS. Compare bytes independently of LCNs.
        byte[] aligned = data[..(4 * Block)];
        byte[] extra = data[..cluster];
        int split = Block + cluster;
        Commit(batch => batch.Write("aligned", aligned));
        var before = head;
        Commit(batch => batch.ReplaceRange("aligned", split, 0, extra));
        var inserted = head;
        Verify("aligned", [.. aligned.AsSpan(0, split), .. extra, .. aligned.AsSpan(split)]);
        Commit(batch => batch.ReplaceRange("aligned", split, cluster, []));
        Verify("aligned", aligned);
        string AlignedPath(GenerationId id) => Path.Combine(store.Root, "generations", id.Value, "files", "aligned");
        using (var stream = File.OpenRead(AlignedPath(head)))
        {
            stream.Position = 37;
            Check(SnapshotStore.ContentDigest(stream) == SnapshotStore.ContentDigest(aligned) && stream.Position == 37,
                "streaming digest preserves position");
        }
        if (native && OperatingSystem.IsWindows())
        {
            long[] Layout(GenerationId id, int size)
            {
                using var file = File.OpenHandle(AlignedPath(id));
                Check(Native.TryGetRetrievalPointers(file, out var runs), "allocated extents");
                long[] lcns = Enumerable.Repeat(-1L, size / cluster).ToArray();
                foreach (var run in runs)
                    for (long v = run.StartVcn; v < Math.Min(lcns.Length, run.NextVcn); v++)
                        if (run.Lcn >= 0) lcns[v] = run.Lcn + v - run.StartVcn;
                Check(lcns.All(c => c >= 0), "all extents allocated");
                return lcns;
            }
            var initial = Layout(before, aligned.Length);
            var longer = Layout(inserted, aligned.Length + cluster);
            var restored = Layout(head, aligned.Length);
            for (int i = 0; i < initial.Length; i++)
                Check(initial[i] == longer[i < split / cluster ? i : i + 1] && initial[i] == restored[i],
                    "shifted cluster sharing");
            Console.WriteLine("PASS ReFS aligned insertion and deletion preserve every shifted LCN");
        }

        string generation = Path.Combine(store.Root, "generations", seed.Value);
        string table = PayloadHash.Table(generation, "file");
        byte[] saved = File.ReadAllBytes(table);
        foreach (byte[] bad in new[] { saved[..^1], new byte[saved.Length] })
        {
            File.WriteAllBytes(table, bad);
            using var handle = File.OpenHandle(Path.Combine(generation, "files", "file"));
            var item = new Item(store.Manifest(seed).GetEntry("file")!, seed, FileAttributes.Normal, EntryPolicy.Track);
            for (int i = 0; i < 2; i++)
            {
                var rebuilt = PayloadHash.Authenticate(generation, item, handle, default, out long read);
                Check(read == original.Length && rebuilt.AsSpan().SequenceEqual(saved), "bad leaf table forces full owner authentication");
            }
            Check(File.ReadAllBytes(table).AsSpan().SequenceEqual(bad), "published hints remain immutable");
        }
        File.WriteAllBytes(table, saved);
        Console.WriteLine("PASS damaged leaf hints trigger full authenticated owner read on every access");

        // Keep length, mtime and the seal intact. Check corruption inside the removed span
        // as well as in a leaf which a one-byte edit would otherwise reuse verbatim.
        store.CreateBranch("damaged", seed);
        string path = Path.Combine(store.Root, "generations", seed.Value, "files", "file");
        var flags = File.GetAttributes(path);
        var time = File.GetLastWriteTimeUtc(path);
        File.SetAttributes(path, flags & ~FileAttributes.ReadOnly);
        using (var file = File.OpenWrite(path))
        {
            file.Position = 4 * Block;
            file.WriteByte((byte)~data[4 * Block]);
        }
        File.SetLastWriteTimeUtc(path, time);
        File.SetAttributes(path, flags);
        Action<ChangeSet>[] attacks = [
            batch => batch.ReplaceRange("file", 0, 1, [99]),
            batch => batch.ReplaceRange("file", 4 * Block, 1, [99]),
            batch => batch.Write("file", original),
            batch => { using var stream = new Fragments(data); batch.WriteStream("file", stream); }
        ];
        foreach (var edit in attacks)
        {
            using var batch = store.BeginChanges("damaged", seed);
            edit(batch);
            try { batch.Commit(); throw new InvalidOperationException("Tampered owner accepted"); }
            catch (InvalidDataException) { Check(store.Head("damaged") == seed, "damaged owner advanced head"); }
        }
        Check(!Directory.EnumerateDirectories(Path.Combine(store.Root, "generations"), "*.building").Any(), "staging cleanup");
        Console.WriteLine("PASS Merkle splices, frozen inputs, threshold transitions, unchanged writes and damaged owners");
    }

    private sealed class Fragments(byte[] data) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 8179));
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("Merkle splice checks failed for " + message);
    }
}
