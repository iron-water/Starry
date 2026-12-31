using Starry;
using Starry.Store;

// --refs only. All writes are to this run's private tree and its unique test restart profile.
// Journal fault injection changes cursor values in memory, never the volume configuration.
internal static class ResidentChecks
{
    internal static void Run(string root)
    {
        Active(Path.Combine(root, "active"));
        Fallback(Path.Combine(root, "fallback"));
        InvalidCursors(Path.Combine(root, "cursor"));
    }

    private static SnapshotStore Setup(string root, StoreOptions? options = null)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a"), "base");
        File.WriteAllText(Path.Combine(source, "b"), "seed");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), options);
        store.Initialize("main", source);
        return store;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Resident journal failed. " + message);
        Console.WriteLine("PASS resident journal " + message);
    }

    private static void WaitFor(ResidentJournal tracker, Func<JournalTrackingStatistics, bool> predicate)
    {
        if (!SpinWait.SpinUntil(() => predicate(tracker.Statistics), TimeSpan.FromSeconds(5)))
            throw new TimeoutException("Resident journal did not reach the expected state. " + tracker.Statistics);
    }

    private static void Replace(string path, string text)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, stamp);
    }

    private static string Read(SnapshotStore store, GenerationId id, string path)
    {
        using var input = new StreamReader(store.OpenRead(id, path));
        return input.ReadToEnd();
    }

    private static void Active(string root)
    {
        var store = Setup(root);
        using var tracker = store.EnableJournalTracking(pollMilliseconds: 10);
        using var first = store.Fork("main", Path.Combine(root, "first"));
        using var second = store.Fork("main", Path.Combine(root, "second"));
        File.WriteAllText(Path.Combine(root, "unmanaged"), "outside");
        Check(first.InspectChanges() is { Incremental: true, Changes.Count: 0 } &&
            tracker.Statistics is { TrackedRoots: 2, ActiveWindows: 1, BufferedRecords: 0 },
            "unrelated volume records are filtered before buffering");

        Replace(Path.Combine(first.Root, "a"), "edit");
        WaitFor(tracker, s => s.BufferedRecords > 0);
        Check(second.InspectChanges().Changes.Count == 0 && first.InspectChanges().Changes is [{ RelativePath: "a" }],
            "two roots share a reader without exchanging edits");
        var before = tracker.Statistics;
        // The first edit was polled already. The fence must include any later writes as well.
        Replace(Path.Combine(first.Root, "b"), "last");
        var checkpoint = first.Checkpoint();
        var after = tracker.Statistics;
        Check(checkpoint is { Incremental: true, ChangedPaths: 2, HashedFiles: 2, FallbackReason: null } &&
            after.ActiveWindows == before.ActiveWindows + 1 && after.ReplayedRecords >= before.ReplayedRecords + 2 &&
            Read(store, checkpoint.Id, "a") == "edit" && Read(store, checkpoint.Id, "b") == "last",
            "checkpoint consumes the buffered prefix and fresh suffix with unchanged size and mtime");
        Check(first.InspectChanges().Changes.Count == 0, "only a successful checkpoint advances the baseline");
        File.Move(Path.Combine(first.Root, "b"), Path.Combine(first.Root, "moved"));
        var structural = first.Checkpoint();
        Check(structural is { Incremental: true, ChangedPaths: 2 } &&
            Read(store, structural.Id, "moved") == "last" && store.Manifest(structural.Id).GetEntry("b") == null,
            "namespace changes use the same frontier and update the identity set");
        second.Destroy();
        first.Destroy();
        Check(tracker.Statistics.TrackedRoots == 0, "retiring owned workspaces releases their registrations");
    }

    private static void Fallback(string root)
    {
        var store = Setup(root, new() { UseJournalNames = false });
        using var tracker = store.EnableJournalTracking(maxBufferedRecords: 1, pollMilliseconds: 10);
        using var work = store.Fork("main", Path.Combine(root, "work"));
        Replace(Path.Combine(work.Root, "a"), "edit");
        Replace(Path.Combine(work.Root, "b"), "last");
        WaitFor(tracker, s => s.Invalidations > 0);
        Check(tracker.Statistics is { BufferedRecords: 0, TrackedRoots: 0, HasNames: false },
            "overflow discards the whole projection on the unprivileged reader");
        var saved = work.Checkpoint();
        Check(saved is { Incremental: true, ChangedPaths: 2, HashedFiles: 2 } && tracker.Statistics.ActiveWindows == 0 &&
            Read(store, saved.Id, "a") == "edit" && Read(store, saved.Id, "b") == "last",
            "ordinary replay after overflow preserves both edits");
        Check(work.InspectChanges().Changes.Count == 0 && tracker.Statistics.ActiveWindows == 1,
            "the next committed baseline can be watched again");
        tracker.Dispose();
        tracker.Dispose();
        Replace(Path.Combine(work.Root, "a"), "more");
        var offline = work.Checkpoint();
        Check(offline.Incremental && Read(store, offline.Id, "a") == "more" && store.JournalTracker == null,
            "disposing the reader twice leaves a live lease on the ordinary path");
        work.Destroy();
        using var tiny = store.EnableJournalTracking(maxTrackedIds: 1);
        using var untracked = store.Fork("main", Path.Combine(root, "tiny"));
        Replace(Path.Combine(untracked.Root, "a"), "full");
        Check(tiny.Statistics.TrackedRoots == 0 && Read(store, untracked.Checkpoint().Id, "a") == "full",
            "an undersized ID budget never admits a partial allowlist");
        untracked.Destroy();
    }

    private static void InvalidCursors(string root)
    {
        var store = Setup(root);
        var dir = Path.Combine(root, "private");
        var index = store.PrepareFork(store.Head("main"), dir, default, out var fork);
        var state = new Binding(dir, true, store.Head("main"), store.Head("main"), Native.FileIdentity(dir));
        store.FinishFork(state, fork, default, out var basis);
        var id = state.Identity!.Value;
        using var tracker = store.EnableJournalTracking();
        using var journal = store.Options.OpenJournal(dir);
        var cursor = journal.Cursor;
        tracker.Track(index, id, cursor);
        using (var valid = tracker.TryOpen(dir, id, index, cursor, default))
            Check(valid.HasValue, "a matching cursor opens a complete projected window");

        // Simulate loss of an old prefix and rollback of the high-water mark independently.
        // On a brand new journal with a zero floor, -1 is the only representable older cursor.
        Reject("journal replacement", cursor with { JournalId = cursor.JournalId == 1 ? 2UL : 1UL });
        Reject("capacity change", cursor with { MaximumSize = cursor.MaximumSize == 1 ? 2UL : 1UL });
        Reject("truncated prefix", cursor with { NextUsn = journal.OldestUsn - 1 });
        Reject("rolled-back horizon", cursor with { NextUsn = long.MaxValue });

        // An in-place replacement can preserve the index count. The old watch cannot cover the new ID.
        tracker.Track(index, id, cursor);
        var item = index.Items["a"];
        index.Set("a", item with { Entry = item.Entry with { FileId = Guid.NewGuid() } });
        using var stale = tracker.TryOpen(dir, id, index, cursor, default);
        Check(!stale.HasValue, "same-count identity replacement invalidates the captured allowlist");
        tracker.Forget(index);

        void Reject(string reason, UsnCursor bad)
        {
            long before = tracker.Statistics.Invalidations;
            tracker.Track(index, id, bad);
            using var projected = tracker.TryOpen(dir, id, index, bad, default);
            Check(!projected.HasValue && tracker.Statistics.Invalidations > before, reason + " invalidates tracking");
            try
            {
                journal.Read(bad, (_, _) => throw new InvalidOperationException("Delivered an unverified record."), default);
                throw new InvalidOperationException("Ordinary reader accepted " + reason);
            }
            catch (JournalGapException) { }
            var inspection = store.Inspect(dir, basis! with { Cursor = bad }, index, default);
            Check(inspection is { Incremental: false, Overflow: true, FallbackReason: not null },
                reason + " forces the workspace onto the full scan path");
        }
    }
}
