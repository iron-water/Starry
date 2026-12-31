using System.Text.Json;
using Starry;
using Starry.Store;

internal static class HistoryChecks
{
    public static void Run(string root)
    {
        void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
        }
        string P(string name) => Path.Combine(root, name);
        Directory.CreateDirectory(P("source"));
        File.WriteAllText(P("source/a"), "v0");
        File.WriteAllText(P("source/b"), "original");
        File.WriteAllText(P("source/carried"), "shared");
        var s = SnapshotStore.Open(P("store"), new() { CompactEvery = 2 });
        var start = s.Initialize("trunk", P("source"));
        using var w = s.Fork("trunk", P("left"));
        File.WriteAllText(P("left/a"), "v1");
        var delta = w.Checkpoint().Id;
        File.WriteAllText(P("left/a"), "v2");
        var pivot = w.Checkpoint().Id;
        Check(s.GetRevision(pivot) is { StorageParent: null, Depth: 0 } p && p.LogicalParents.Single() == delta &&
            p.CreatedUtc.Kind == DateTimeKind.Utc, "compaction keeps logical history");
        Check(s.Publish(w, "trunk", start).Published, "compact head");
        using var other = s.Fork(pivot, P("right"));
        File.WriteAllText(P("left/a"), "v3");
        File.WriteAllText(P("right/b"), "right");
        var a = w.Checkpoint().Id;
        var b = other.Checkpoint().Id;
        s.Publish(w, "trunk", pivot);
        var result = s.Publish(other, "trunk", a, new());
        w.Destroy(); other.Destroy();
        s.CollectGarbage();
        var head = result.Head;
        Check(result.Published && s.GetRevision(head).LogicalParents.SequenceEqual([b, a]) &&
            s.GetRevision(delta).LogicalParents.Single() == start && s.FindMergeBase(a, b) == pivot &&
            s.FindMergeBase(head, a) == a && s.GetRevision(start).LogicalParents.Count == 0,
            "GC follows both parents across compacted generations");
        var dry = s.CollectGarbage(new() { KeepLast = 1, DryRun = true });
        Check(dry.ExpiredSnapshots == 5 && !s.GetRevision(start).DataReclaimed, "dry-run retention is non-mutating");
        s.CollectGarbage(new() { KeepLast = 1, RetentionWindow = TimeSpan.FromHours(1) });
        Check(!s.GetRevision(start).DataReclaimed, "retention window extends graph distance");
        s.Pin(delta);
        var expired = s.CollectGarbage(new() { KeepLast = 1 });
        long StoredBytes() => Directory.EnumerateFiles(P("store/generations"), "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        Check(expired.RemainingBytes == StoredBytes(), "retention accounting includes expiration markers");
        s.Unpin(delta);
        Check(s.GetRevision(start).DataReclaimed && !s.GetRevision(delta).DataReclaimed &&
            s.Manifest(start).FileCount == 3 && !File.Exists(P($"store/generations/{start}/files/a")) &&
            File.Exists(P($"store/generations/{start}/files/carried")), "expire old bytes independently of inherited files and pinned deltas");
        try { using var invalid = s.Fork(start, P("expired")); throw new Exception("expired fork"); }
        catch (InvalidOperationException) { Check(!Directory.Exists(P("expired")), "expired history cannot materialize a partial fork"); }
        Check(s.PlanBackup().Metadata.Any(x => x.EndsWith("data.reclaimed", StringComparison.Ordinal)), "backup includes reclamation state");
        using var open = s.Fork("trunk", P("open"));
        var next = open.Checkpoint().Id;
        Check(s.Publish(open, "trunk", head).Published, "publish delta before cutting history");
        var cut = s.CollectGarbage(new() { CurrentOnly = true });
        Check(cut.RemainingBytes == StoredBytes(), "retention accounting includes rewritten manifests");
        Check(s.GetRevision(next) is { HistoryTruncated: true, Depth: 0, LogicalParents.Count: 0 } &&
            Directory.GetFiles(P("store/generations"), "manifest.bin", SearchOption.AllDirectories).Length == 1,
            "current-only GC keeps just the live manifest");
        using (var content = new StreamReader(s.OpenRead(next, "carried"))) Check(content.ReadToEnd() == "shared", "owner data outlives its manifest");
        File.WriteAllText(P("open/a"), "after cut");
        var follow = open.Checkpoint().Id;
        Check(s.GetRevision(follow).Depth == 1 && s.Manifest(follow).FileCount == 3, "open writer rebases storage after truncation");
        var unrelated = s.Initialize("other", P("source"));
        try { s.FindMergeBase(unrelated, follow); throw new Exception("missing cut marker"); }
        catch (InvalidOperationException e) when (e.Message.Contains("truncated")) { Check(true, "truncated ancestry fails closed"); }
        open.Destroy();
        string platform = OperatingSystem.IsWindows() ? "Windows" : "Unix";
        foreach (string old in new[] { $"1/{platform}", $"2/{platform}", $"2/{platform}/migrating", $"3/{platform}", $"3/{platform}/migrating" })
        {
            var legacy = Directory.CreateDirectory(P("old-" + old.Replace('/', '-'))).FullName;
            string oldMarker = Path.Combine(legacy, "format");
            string oldFormat = JsonSerializer.Serialize("Starry.Store/" + old);
            File.WriteAllText(oldMarker, oldFormat);
            try { SnapshotStore.Open(legacy); throw new Exception("Accepted old store " + old); }
            catch (InvalidDataException e) when (e.Message.Contains("Starry.Store/4/")) { }
            Check(File.ReadAllText(oldMarker) == oldFormat && Directory.GetFileSystemEntries(legacy).Length == 1,
                "old and migrating stores are rejected without mutation " + old);
            using var busy = File.Open(Path.Combine(legacy, ".open.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            try { SnapshotStore.Open(legacy); throw new Exception("Accepted active old store " + old); }
            catch (InvalidDataException e) when (e.Message.Contains("Starry.Store/4/")) { }
            Check(File.ReadAllText(oldMarker) == oldFormat && busy.Length == 0 && Directory.GetFileSystemEntries(legacy).Length == 2,
                "refuse old format before attempting its active lock " + old);
        }
        // A 0.2.0 store already used v3. A version-only check must not admit the previous brand.
        var oldRoot = Directory.CreateDirectory(P("frozen-v3")).FullName;
        var oldHead = Directory.CreateDirectory(Path.Combine(oldRoot, "heads")).FullName;
        string foreign = Path.Combine(oldRoot, "format"), pointer = Path.Combine(oldHead, "main");
        string oldValue = JsonSerializer.Serialize($"FuFuReFS.Store/3/{platform}");
        File.WriteAllText(foreign, oldValue);
        File.WriteAllText(pointer, "unchanged head");
        try { SnapshotStore.Open(oldRoot); throw new Exception("Accepted a 0.2.0 v3 store."); }
        catch (InvalidDataException e) when (e.Message.Contains("Starry.Store/4/") && e.Message.Contains("FuFuReFS.Store/3/")) { }
        Check(File.ReadAllText(foreign) == oldValue && File.ReadAllText(pointer) == "unchanged head" &&
            Directory.EnumerateFileSystemEntries(oldRoot, "*", SearchOption.AllDirectories).Count() == 3,
            "0.2.0 v3 refused before locking or recovery without modifying the old store");
        var imported = SnapshotStore.Open(P("new-import"));
        var importedHead = imported.Initialize("main", P("source"));
        using (var carried = new StreamReader(SnapshotStore.Open(P("new-import")).OpenRead(importedHead, "carried")))
            Check(carried.ReadToEnd() == "shared", "a fresh import reopens after refusal of a foreign store");
        string marker = P("store/format");
        string format = JsonSerializer.Serialize("Starry.Store/4/" + platform);
        Check(File.ReadAllText(marker) == format && File.ReadAllText(P("store/locks/gc")) == "1",
            "bootstrap writes canonical v4 JSON");
        File.WriteAllText(marker, " " + format + "\n");
        Check(SnapshotStore.Open(P("store")).Head("trunk") == next, "noncanonical valid v4 marker reopens");
        File.WriteAllText(marker, format.Replace("/4/", "/9/"));
        try { SnapshotStore.Open(P("store")); throw new Exception("accepted unexpected version"); }
        catch (InvalidDataException) { Check(true, "same-length incompatible store format rejected"); }
        finally { File.WriteAllText(marker, format); }
    }
}
