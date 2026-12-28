using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuReFS.Store;

internal static class V3ConsumerChecks
{
    private const int Block = 1 << 20;

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Store v3 consumers: " + label);
        Console.WriteLine("PASS Store v3 consumers: " + label);
    }

    private static void Reject(Action action, string label)
    {
        try { action(); }
        catch (InvalidDataException) { Check(true, label); return; }
        throw new InvalidOperationException("Expected a payload rejection: " + label);
    }

    private static string Flat(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string Table(string root, GenerationId owner, string path) =>
        Path.Combine(root, "generations", owner.Value, "merkle", Flat(Encoding.UTF8.GetBytes(path)) + ".bin");

    public static void Run(string root)
    {
        string P(string path) => Path.Combine(root, path);
        string source = Directory.CreateDirectory(P("source")).FullName;
        const string text = "text.txt";
        string suffix = new string('x', Block - 8) + "\n";
        byte[] before = Encoding.UTF8.GetBytes("before\n" + suffix);
        byte[] after = Encoding.UTF8.GetBytes("after!\n" + suffix);
        byte[] small = before[..^1];
        var multi = new byte[2 * Block + 53];
        new Random(49).NextBytes(multi);
        File.WriteAllBytes(Path.Combine(source, text), before);
        File.WriteAllBytes(P("source/copy.txt"), before);
        File.WriteAllBytes(P("source/small.txt"), small);
        File.WriteAllBytes(P("source/data.bin"), multi);
        var store = SnapshotStore.Open(P("store"), new() { ShareWholeFiles = true });
        var seed = store.Initialize("main", source);
        var original = store.Manifest(seed);
        var originalRoot = original.GetEntry(text)!.Sha256;
        var multiRoot = original.GetEntry("data.bin")!.Sha256;
        Check(original.GetEntry("small.txt")!.Sha256 == Flat(small) && originalRoot != Flat(before) &&
            multiRoot != Flat(multi) && store.MeasurePayloads(seed) is { Files: 4, UniquePayloads: 3, StoredSources: 3 },
            "the 1 MiB boundary and whole-file sharing agree with payload accounting");
        using (var view = store.OpenLogicalWorkspace("main"))
        {
            var request = new WorkspaceGrepRequest { Include = [text], Pattern = "before" };
            Check(view.Grep(request).Hits.Single().Line == 1, "logical search verifies a full block");
            var live = view.GetExecutionRoot(P("work"));
            File.WriteAllBytes(Path.Combine(live, text), after);
            Check(view.Grep(request with { Pattern = "after!" }).Hits.Single().Line == 1,
                "live search verifies the updated working bytes");
            view.DiscardExecution();
        }

        using var changes = store.BeginChanges("main", seed);
        changes.Write("alias.bin", multi);
        var alias = changes.Commit();
        Check(alias.Published && store.GetFileContents(alias.Head, "alias.bin").Versions.Single().Owner == seed &&
            !File.Exists(Table(store.Root, alias.Head, "alias.bin")), "a ChangeSet validates and reuses a multi-block owner");
        store.CreateBranch("side", alias.Head);
        const string patch = "--- a/text.txt\n+++ b/text.txt\n@@ -1 +1 @@\n-before\n+after!\n";
        var preview = store.PreviewUnifiedPatch("main", alias.Head, patch).Files.Single();
        var patched = store.ApplyUnifiedPatch("main", alias.Head, patch);
        Check(preview.OldSha256 == Flat(before) && preview.NewSha256 == Flat(after) && patched.Published &&
            patched.Files.Single() == preview && store.Manifest(patched.Head).GetEntry(text)!.Sha256 != preview.NewSha256,
            "patch receipts expose flat SHA-256 while the manifest records the Store root");
        Check(store.DiffFile(seed, patched.Head, text).Status == FileDiffStatus.Ok &&
            store.ExportUnifiedPatch(seed, patched.Head, text, new() { ContextLines = 0 }).Contains("+after!", StringComparison.Ordinal) &&
            store.GetFileContents(patched.Head, text).Versions.Last().Sha256 == originalRoot,
            "file history and patch export authenticate large text files");

        using var other = store.BeginChanges("side", alias.Head);
        other.Write(text, "side\n"u8);
        var side = other.Commit();
        store.CreateBranch("stream", patched.Head);
        var rules = new MergeRules().Add(text, MergeStrategy.ContentMerge);
        rules.ContentMerger = input =>
        {
            input.Ours.CopyTo(input.Output);
            input.Theirs.CopyTo(input.Output);
            return MergeOutput.Written;
        };
        var streamed = store.MergeBranches("side", "stream", patched.Head, rules);
        using (var result = store.OpenRead(streamed.Head, text))
            Check(streamed.Published && Flat([.. after, .. "side\n"u8]) == Convert.ToHexString(SHA256.HashData(result)) &&
                File.Exists(Table(store.Root, streamed.Head, text)), "streamed merge verifies its inputs and saves a partial final block");
        var session = MergeSession.Open(store, "side", "main", patched.Head, side.Head);
        session.ResolveContent(text, multi);
        Check(session.Resolutions.Single().Sha256 == Flat(multi), "explicit merge resolutions retain a flat hash");
        var merged = session.Apply();
        Check(merged.Published && store.Manifest(merged.Head).GetEntry(text)!.Sha256 == multiRoot &&
            File.Exists(Table(store.Root, merged.Head, text)) && store.CheckIntegrity().Healthy,
            "merge readback produces the same Store root and a sealed leaf table");

        var plan = store.PlanBackup();
        string multiFlat = Flat(multi), beforeFlat = Flat(before), afterFlat = Flat(after);
        var data = plan.Files.Single(f => f.Sha256 == multiFlat);
        var initial = plan.Files.Single(f => f.Sha256 == beforeFlat);
        Check(data.RestorePaths.Count == 2 && initial.RestorePaths.Count == 1 && plan.Rebuildable.Contains("generations/*/merkle/"),
            "backup reports flat hashes and tracks every physical copy");
        string backup = P("backup");
        var first = store.BackupTo(backup);
        var repeat = store.BackupTo(backup, LocalBackupOptions.Incremental);
        Check(repeat.ReadObjects == 0 && repeat.ReusedObjects == first.ReadObjects && repeat.ReusedBytes == first.PayloadBytes,
            "incremental replay validates fixed blocks across content-defined chunk boundaries");
        LocalBackup.Collect(backup, [repeat.SnapshotId]);
        var snapshot = LocalBackup.List(backup).Single();
        Check(snapshot.Files.Count(f => f.Receipt.Sha256 == multiFlat) == 2 &&
            LocalBackup.Verify(backup, repeat.SnapshotId).Objects > 0, "flat chunk receipts survive collection");
        string restoredRoot = P("restored");
        LocalBackup.Restore(backup, repeat.SnapshotId, restoredRoot);
        var restored = SnapshotStore.Open(restoredRoot);
        Check(restored.CheckIntegrity().Healthy && restored.Head("main") == merged.Head &&
            File.Exists(Table(restoredRoot, merged.Head, text)) && File.Exists(Table(restoredRoot, seed, "data.bin")) &&
            File.ReadAllBytes(Path.Combine(restoredRoot, data.RestorePaths[0])).AsSpan().SequenceEqual(multi),
            "restore verifies both physical owners and rebuilds their leaf tables");
        restored.CollectGarbage(new() { CurrentOnly = true });
        Check(File.Exists(Table(restoredRoot, seed, "data.bin")) && !File.Exists(Table(restoredRoot, patched.Head, text)) &&
            restored.CheckIntegrity().Healthy, "collection keeps referenced tables across owner manifest retirement");

        // Substitute a perfectly valid chunk receipt for a different file of the same size. The surrounding
        // snapshot checksum is valid too, so only the Store manifest can detect this substitution.
        string originalPath = initial.RestorePaths.Single();
        var replacement = snapshot.Files.Single(f => f.Receipt.Sha256 == afterFlat).Receipt;
        var wrong = snapshot with { Files = snapshot.Files.Select(f => f.Path == originalPath ? f with { Receipt = replacement } : f).ToArray() };
        wrong = wrong with { Digest = Checksum(wrong) };
        File.WriteAllBytes(Path.Combine(backup, "snapshots", wrong.Id + ".json"), JsonSerializer.SerializeToUtf8Bytes(wrong));
        Check(LocalBackup.Verify(backup, wrong.Id).Objects > 0, "the substituted object passes independent chunk verification");
        Reject(() => LocalBackup.Restore(backup, wrong.Id, P("invalid")), "restore rejects a valid object under the wrong manifest root");
        Check(!Directory.Exists(P("invalid")) && !Directory.EnumerateDirectories(root, ".invalid.restore-*").Any(),
            "a rejected restore leaves no destination or staging directory");
        var fallback = store.BackupTo(backup, LocalBackupOptions.Incremental);
        Check(fallback.RejectedObjects == 1 && fallback.ReadObjects == 1,
            "incremental export rereads the source when the verified object's Store root differs");

        var flags = File.GetAttributes(initial.Source);
        File.SetAttributes(initial.Source, flags & ~FileAttributes.ReadOnly);
        try { File.WriteAllBytes(initial.Source, after); }
        finally { File.SetAttributes(initial.Source, flags); }
        Check(store.CheckIntegrity().Generations.Any(g => g.Issues.Any(i => i.Code == "payload-hash")),
            "integrity inspection detects same-size owner damage despite a saved leaf table");
        Reject(() => store.PlanBackup(), "planning checks the actual payload");
        Reject(() => store.BackupTo(backup), "strict backup checks the bytes consumed by the chunk store");
        Reject(() => store.DiffFile(seed, patched.Head, text), "history rejects a damaged full block");
        using var current = store.OpenLogicalWorkspace("main");
        Reject(() => current.Grep(new WorkspaceGrepRequest { Include = ["copy.txt"], Pattern = "before" }),
            "logical search rejects damage to a shared owner");
        string fresh = Directory.CreateDirectory(P("fresh")).FullName;
        File.WriteAllBytes(Path.Combine(fresh, text), before);
        var newOwner = store.Initialize("fresh", fresh);
        Check(store.GetFileContents(newOwner, text).Versions.Single().Owner == newOwner,
            "whole-file sharing discards an owner hint when its payload was modified");
    }

    // Independent encoder for the LocalBackup/1 semantic checksum used by the substitution fixture.
    private static string Checksum(LocalBackupSnapshot snapshot)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        void Text(string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            writer.Write(utf8.Length);
            writer.Write(utf8);
        }
        writer.Write(snapshot.Version);
        Text(snapshot.Id);
        writer.Write(snapshot.CreatedUtc.Ticks);
        Text(snapshot.StoreRoot);
        foreach (var entries in new[] { snapshot.Metadata, snapshot.Files })
        {
            writer.Write(entries.Length);
            foreach (var entry in entries)
            {
                Text(entry.Path);
                Text(entry.Receipt.Sha256);
                writer.Write(entry.Receipt.Length);
                Text(entry.Receipt.MerkleRoot);
                writer.Write(entry.Receipt.NewBytes);
                writer.Write(entry.Receipt.ChunkCount);
                writer.Write(entry.LastWriteUtcTicks);
                writer.Write((int)entry.Attributes);
            }
        }
        writer.Flush();
        return Flat(bytes.ToArray());
    }
}
