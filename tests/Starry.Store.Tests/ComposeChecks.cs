using System.Diagnostics;
using Starry.Store;

internal static class ComposeChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private static GenerationId Commit(SnapshotStore store, GenerationId parent, string name, Action<ChangeSet> edit)
    {
        if (!store.TryUpdateRef(new(name), null, parent)) throw new Exception("Expected a new test ref.");
        using var batch = store.BeginChanges(name, parent);
        edit(batch);
        var result = batch.Commit();
        return result.Published ? result.Head : throw new Exception("Unexpected writer race.");
    }

    private static string Read(SnapshotStore store, GenerationId id, string path)
    {
        using var reader = new StreamReader(store.OpenRead(id, path));
        return reader.ReadToEnd();
    }

    private static GenerationId Combined(SnapshotStore store, GenerationId target, params GenerationId[] incoming)
    {
        var value = store.Compose(target, incoming);
        if (value is not { Status: ComposeStatus.Composed, Head: { } result, State: { } state, Conflicts.Count: 0 } ||
            store.GetStateId(result) != state || store.Manifest(result).RootHash != state.Value)
            throw new Exception("Expected a complete composition with an authenticated state.");
        return result;
    }

    public static void Run(string root)
    {
        Check(!typeof(SnapshotStore).GetMethods().Any(m => m.Name == "PlanMerge" &&
            m.GetParameters().Count(p => p.ParameterType == typeof(GenerationId)) > 2), "merge plans cannot override ancestry");
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "src"));
        Directory.CreateDirectory(Path.Combine(source, "src2"));
        File.WriteAllText(Path.Combine(source, "src", "doc"), "alpha\r\nbeta\r\ngamma\r\n");
        File.WriteAllText(Path.Combine(source, "gone"), "old");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), new() { ReadIndexCacheEntries = 0 });
        var seed = store.Initialize("main", source);
        var ours = Commit(store, seed, "ours", b => b.EditText("src/doc", "alpha", "one"));
        var theirs = Commit(store, seed, "theirs", b =>
        {
            b.EditText("src/doc", "gamma", "three");
            b.Write("src/extra", "extra"u8);
            b.Write("src2/skip", "other"u8);
            b.Delete("gone");
        });
        var joined = Combined(store, ours, theirs);
        Check(Read(store, joined, "src/doc") == "one\r\nbeta\r\nthree\r\n" &&
            store.GetRevision(joined).LogicalParents.SequenceEqual([ours, theirs]) &&
            store.GetRevision(joined).StorageParent == ours && store.Head("ours") == ours && store.Head("theirs") == theirs,
            "disjoint line edits preserve CRLF, both parents and all refs");
        Check(Combined(store, seed, ours, theirs, ours) != ours && Combined(store, joined, theirs) == joined &&
            Combined(store, seed, theirs) == theirs && Combined(store, joined) == joined, "ordered candidates, fast-forward and no-op");
        var watch = new PathWatchQuery(["gone", "src/doc"], ["src/"]);
        Check(store.ChangedPaths(ours, joined, watch).SequenceEqual(["gone", Path.Combine("src", "doc"), Path.Combine("src", "extra")]) &&
            store.ChangedPaths(ours, joined, new([], ["."])).Count == 4 && store.ChangedPaths(ours, joined, new([], [])).Count == 0,
            "watch exact files, deleted paths and directory boundaries without duplicates");
        Check(store.ChangedPaths(ours, joined, new(["src/extra", "src/extra", "missing"], []))
            .SequenceEqual([Path.Combine("src", "extra")]), "point watches select only requested names");
        var line = store.DiffFile(ours, joined, "src/doc", new() { IncludeEqual = true });
        Check(line.Status == FileDiffStatus.Ok && line.Lines.Any(x => x is { Change: FileDiffChange.Equal, FromLine: 1, ToLine: 1 }) &&
            line.Lines.Any(x => x is { Change: FileDiffChange.Removed, FromLine: 3 }), "DiffFile locates the incoming edit");
        var overlap = Commit(store, seed, "overlap", b => b.EditText("src/doc", "alpha", "crossed"));
        var failed = store.Compose(ours, [theirs, overlap]);
        Check(failed is { Status: ComposeStatus.Conflicted, State: null, Head: null } &&
            failed.Conflicts.SequenceEqual([new ComposeConflict(overlap, Path.Combine("src", "doc"))]) && store.Head("ours") == ours,
            "overlapping line edits expose the offending candidate and no partial head");
        var bothLeft = Commit(store, ours, "both-left", b => b.Write("gone", "left"u8));
        var bothRight = Commit(store, overlap, "both-right", b => b.Write("gone", "right"u8));
        Check(store.Compose(bothLeft, [bothRight]).Conflicts.Select(c => c.Path)
            .SequenceEqual(["gone", Path.Combine("src", "doc")]), "all overlapping text files are reported together");
        var binary = Commit(store, seed, "binary", b => b.Write("src/doc", [0, 1]));
        var cutDir = Commit(store, seed, "cut-dir", b => b.Delete("src", recursive: true));
        var add = Commit(store, seed, "add", b => b.Write("src/new", "new"u8));
        Check(store.Compose(ours, [binary]).Status == ComposeStatus.Conflicted &&
            store.Compose(cutDir, [add]).Status == ComposeStatus.Conflicted && store.Compose(add, [cutDir]).Status == ComposeStatus.Conflicted,
            "binary content and directory deletion versus insertion fail closed");
        var reverted = Commit(store, ours, "reverted", b => b.EditText("src/doc", "one", "alpha"));
        var candidate = Commit(store, ours, "old-candidate", b => b.Write("additional", "ok"u8));
        var retained = Combined(store, reverted, candidate);
        Check(store.FindMergeBase(reverted, candidate) == ours && Read(store, retained, "src/doc") == Read(store, seed, "src/doc") &&
            Read(store, retained, "additional") == "ok" && store.ChangedPaths(seed, reverted, new([], [""])).Count == 0,
            "an inherited change revoked on the target is never resurrected");
        using (var live = store.Fork(ours, Path.Combine(root, "refresh")))
        {
            var move = Commit(store, ours, "move", b => b.Move("src", "relocated"));
            var refresh = live.RefreshFrom(move);
            Check(refresh.Conflicts.Count == 0 && !Directory.Exists(Path.Combine(live.Root, "src")) &&
                File.ReadAllText(Path.Combine(live.Root, "relocated", "doc")) == Read(store, ours, "src/doc") &&
                store.FindMergeBase(refresh.Current, move) == move, "physical refresh updates both sides of a move and joins ancestry");
            live.Destroy();
        }
        var reverse = Combined(store, theirs, ours);
        Check(store.Compose(joined, [reverse]) is { Status: ComposeStatus.BaseUnknown, State: null, Head: null } &&
            store.Compose(ours, [new(new string('0', 32))]).Status == ComposeStatus.BaseUnknown,
            "multiple best bases and missing history never select a guessed ancestor");
        Check(store.TryUpdateRef(new("main"), seed, ours) && !store.TryUpdateRef(new("main"), seed, joined) &&
            store.GetRef(new("main")) == ours && store.TryUpdateRef(new("main"), ours, joined), "only the accepted head passes CAS");
        try { store.Compose(ours, [theirs], new(true)); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { Check(true, "cancelled composition leaves refs alone"); }
        store.CollectGarbage(new() { CurrentOnly = true });
        Check(store.GetRevision(ours).HistoryTruncated && store.Compose(ours, [theirs]) is
            { Status: ComposeStatus.BaseUnknown, State: null, Head: null }, "truncated histories return BaseUnknown");

        var compact = SnapshotStore.Open(Path.Combine(root, "compact"), new() { CompactEvery = 1 });
        var initial = compact.Initialize("main", source);
        var a = Commit(compact, initial, "a", b => b.EditText("src/doc", "alpha", "one"));
        var b = Commit(compact, initial, "b", x => x.Write("src/added", "other"u8));
        var result = Combined(compact, a, b);
        Check(Read(compact, result, "src/added") == "other" && Read(compact, result, "src/doc").StartsWith("one", StringComparison.Ordinal),
            "compacted storage chains retain their logical merge base");
        var small = Measure(root, 512);
        var large = Measure(root, 5120);
        Console.WriteLine($"Compose median over 11 runs, 512 files {small:F3} ms, 5120 files {large:F3} ms, {large / small:F2}x");
    }

    private static double Measure(string root, int count)
    {
        var area = Path.Combine(root, "scale-" + count);
        var source = Directory.CreateDirectory(Path.Combine(area, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "template"), "a\nb\nc\n");
        var store = SnapshotStore.Open(Path.Combine(area, "store"), new() { CollectTimings = true, ReadIndexCacheEntries = 0 });
        var template = store.Initialize("main", source);
        // Logical copies give each file a distinct path and identity, without timing fixture I/O.
        var basis = Commit(store, template, "basis", batch =>
        {
            for (int i = 0; i < count; i++)
            {
                if (i % 64 == 0) batch.CreateDirectory($"d{i / 64:D3}");
                batch.Copy("template", $"d{i / 64:D3}/f{i % 64:D2}");
            }
            batch.Delete("template");
        });
        var left = Commit(store, basis, "left", batch => batch.EditText("d000/f00", "a", "left"));
        var right = Commit(store, basis, "right", batch => batch.EditText("d000/f00", "c", "right"));
        Check(store.Manifest(basis).FileCount == count, $"scale fixture contains {count} files");
        _ = store.TakeTimings();
        var samples = new double[11];
        StateComposeResult composed = null!;
        for (int i = -3; i < samples.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            composed = store.Compose(left, [right]);
            if (i >= 0) samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (composed.Status != ComposeStatus.Composed) throw new Exception("Scale merge failed");
        }
        var head = composed.Head!.Value;
        Check(!store.TakeTimings().Any(t => t.Phase == StorePhase.LoadIndex) &&
            store.GetPageIndexReport(head) is { SharedPages: > 0, RewrittenPages: 1 } &&
            Read(store, head, "d000/f00") == "left\nb\nright\n", $"{count} files, one leaf rewritten, no full index replay");
        Array.Sort(samples);
        return samples[samples.Length / 2];
    }
}
