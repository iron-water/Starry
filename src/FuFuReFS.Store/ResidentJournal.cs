namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    internal volatile ResidentJournal? JournalTracker;

    /// <summary>Track owned workspaces and verified idle trees on this store's volume. Start before
    /// creating the pool and dispose after the pool. Unavailable windows use ordinary journal reads.</summary>
    public ResidentJournal EnableJournalTracking(int maxTrackedIds = 1_000_000, int maxBufferedRecords = 65_536,
        int pollMilliseconds = 50)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTrackedIds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBufferedRecords, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pollMilliseconds, 1);
        lock (spareGate)
        {
            if (JournalTracker != null) throw new InvalidOperationException("Journal tracking is already enabled.");
            return JournalTracker = new ResidentJournal(this, maxTrackedIds, maxBufferedRecords, pollMilliseconds);
        }
    }

    internal void StopTracking(ResidentJournal tracker)
    {
        lock (spareGate) if (JournalTracker == tracker) JournalTracker = null;
    }
}

/// <summary>Aggregate counters only. No journal names, paths or file IDs are exposed.</summary>
public readonly record struct JournalTrackingStatistics(long Polls, long ActiveWindows, long IdleWindows,
    long ReplayedRecords, long Invalidations, int TrackedRoots, int BufferedRecords, bool HasNames)
{
    /// <summary>Idle trees with a journaled child mutation observed by the poller.</summary>
    public long IdleViolations { get; init; }
}

/// <summary>One polling thread owns one read-only volume handle. Readers request a fresh fence
/// and receive an immutable projection of the same V3 window as a synchronous store scan.</summary>
public sealed class ResidentJournal : IDisposable
{
    private const int MaxRoots = 32, MaxRecordsPerPoll = 262_144;
    private readonly SnapshotStore store;
    private readonly VolumeCapabilities volume;
    private readonly int idLimit, recordLimit, interval;
    private readonly Thread worker;
    private readonly object gate = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly List<Watch> watches = [];
    private ChangeJournal? journal;
    private int totalIds, buffered, disposed;
    private long polls, activeWindows, idleWindows, replayed, invalidations, idleViolations;
    private bool requested;

    // The proof retains this one-way latch even after LRU eviction, disposal or a failed poll.
    internal sealed class IdleGuard
    {
        internal volatile bool Changed;
        internal void Check()
        {
            if (Changed) throw new InvalidDataException("Private recycled tree changed before delivery.");
        }
    }

    private sealed class Watch(DirectoryIndex index, Guid root, UsnCursor from, IdleGuard? idle, HashSet<Guid>? existing)
    {
        // Never consult a mutable directory index from the polling thread. Keep only the
        // baseline identities used by Frontier.Read and VerifyIdle, including the root.
        internal readonly WeakReference<DirectoryIndex> Index = new(index);
        internal readonly HashSet<Guid> Ids = existing ?? new HashSet<Guid>(index.Names.Keys) { root };
        internal readonly Guid Root = root;
        internal readonly IdleGuard? Idle = idle;
        internal bool Delivered;
        internal readonly UsnCursor From = from;
        internal UsnCursor Through = from;
        internal int VolumeRecords;
        internal readonly List<PositionedChange> Matches = [];
        private long version = index.IdentityVersion;

        // The workspace owner calls this under its lease. A rewind can change the ID set in
        // place without changing its count. Recheck every ID after a mutation before reuse.
        internal bool CoversIndex(DirectoryIndex current)
        {
            if (Ids.Count != current.Names.Count + 1 || current.Names.ContainsKey(Root)) return false;
            if (version == current.IdentityVersion) return true;
            if (!Ids.IsSupersetOf(current.Names.Keys)) return false;
            version = current.IdentityVersion;
            return true;
        }
    }

    internal ResidentJournal(SnapshotStore store, int idLimit, int recordLimit, int interval)
    {
        this.store = store;
        this.idLimit = idLimit;
        this.recordLimit = recordLimit;
        this.interval = interval;
        volume = ReFS.Probe(store.Root);
        worker = new Thread(Run) { IsBackground = true, Name = "FuFuReFS USN" };
        worker.Start();
    }

    public JournalTrackingStatistics Statistics
    {
        get
        {
            lock (gate) return new(polls, activeWindows, idleWindows, Interlocked.Read(ref replayed),
                invalidations, watches.Count, buffered, journal?.HasNames == true) { IdleViolations = idleViolations };
        }
    }

    internal void Track(DirectoryIndex index, Guid root, UsnCursor from, IdleGuard? idle = null)
    {
        lock (gate)
        {
            if (disposed != 0) return;
            HashSet<Guid>? existing = null;
            for (int i = watches.Count - 1; i >= 0; i--)
            {
                var w = watches[i];
                if (w.Index.TryGetTarget(out var target) && w.Root != root && target != index) continue;
                if (w.Root == root && target == index && w.CoversIndex(index)) existing = w.Ids;
                Remove(i);
            }
            if (root == Guid.Empty || from.VolumeId != volume.VolumeId || from.MaximumSize == 0 || index.Ambiguous ||
                index.Names.Count != index.Items.Count || index.Names.ContainsKey(root) || index.Names.ContainsKey(Guid.Empty) ||
                index.Names.Count >= idLimit) return;
            while (watches.Count >= MaxRoots || totalIds >= idLimit - index.Names.Count) Remove(0, invalid: true);
            var watch = new Watch(index, root, from, idle, existing);
            watches.Add(watch);
            totalIds += watch.Ids.Count;
            if (watches.Count == 1) Monitor.PulseAll(gate);
        }
    }

    internal void Forget(DirectoryIndex index)
    {
        lock (gate)
            for (int i = watches.Count - 1; i >= 0; i--)
                if (watches[i].Index.TryGetTarget(out var target) && target == index) Remove(i);
    }

    private void Remove(int i, bool invalid = false)
    {
        totalIds -= watches[i].Ids.Count;
        buffered -= watches[i].Matches.Count;
        watches.RemoveAt(i);
        if (invalid) invalidations++;
    }

    // InspectChanges can read repeatedly, and Checkpoint can fail after the read. Only a new
    // verified baseline (Track) retires the old projection. Never advance it on a failed save.
    internal JournalWindow? TryOpen(string path, Guid root, DirectoryIndex index, UsnCursor from, CancellationToken ct)
    {
        if (from.VolumeId != volume.VolumeId || ReFS.Probe(path).VolumeId != from.VolumeId) return null;
        lock (gate)
        {
            var watch = watches.Find(w => w.Root == root && w.From == from && w.Index.TryGetTarget(out var owner) && owner == index);
            if (watch == null || watch.Delivered || disposed != 0 || index.Ambiguous || !watch.CoversIndex(index)) return null;
            long before = polls;
            requested = true;
            Monitor.PulseAll(gate);
            while (polls == before && disposed == 0)
            {
                ct.ThrowIfCancellationRequested();
                Monitor.Wait(gate, 50);
            }
            ct.ThrowIfCancellationRequested();
            if (disposed != 0 || !watches.Remove(watch)) return null;
            watches.Add(watch); // Evict the least recently used projection first.
            if (watch.Idle != null)
            {
                watch.Idle.Check();
                watch.Delivered = true; // Do not classify the ensuing verified repair as an external edit.
                idleWindows++;
            }
            else activeWindows++;
            return new JournalWindow(this, from, watch.Through, watch.VolumeRecords, watch.Matches.ToArray());
        }
    }

    internal void CountReplay(int count) => Interlocked.Add(ref replayed, count);

    private void Run()
    {
        lock (gate)
        {
            try
            {
                while (disposed == 0)
                {
                    if (!requested) Monitor.Wait(gate, watches.Count == 0 ? Timeout.Infinite : interval);
                    if (disposed != 0) break;
                    requested = false;
                    try { Poll(); }
                    catch (Exception ex) when (ReFS.JournalUnavailable(ex) || ex is OperationCanceledException)
                    {
                        // Even records collected before the failing page are no longer evidence.
                        Reset();
                    }
                    polls++;
                    Monitor.PulseAll(gate);
                }
            }
            finally
            {
                Reset();
                Monitor.PulseAll(gate);
            }
        }
    }

    private void Reset()
    {
        invalidations += watches.Count;
        watches.Clear();
        totalIds = buffered = 0;
        journal?.Dispose();
        journal = null;
    }

    private void Poll()
    {
        if (watches.Count == 0) return;
        if (journal == null) journal = new ChangeJournal(volume, store.Options.UseJournalNames, decodeNames: false);
        else journal.Refresh();
        var horizon = journal.Cursor;
        var start = horizon;
        for (int i = watches.Count - 1; i >= 0; i--)
        {
            var w = watches[i];
            if (!w.Index.TryGetTarget(out _)) Remove(i);
            else if (w.Delivered || w.Idle?.Changed == true) continue;
            else if (!journal.Covers(w.From) || !journal.Covers(w.Through)) Remove(i, invalid: true);
            else if (w.Through.NextUsn < start.NextUsn) start = w.Through;
        }
        if (start == horizon) return;
        journal.ReadPositioned(start, Route, stopping.Token, MaxRecordsPerPoll);
        // Recheck the original floor too. A wrap or resize during a multi-page read cannot
        // turn a partial prefix into an empty, trusted window. New writes belong to the next poll.
        journal.Refresh();
        if (!journal.Covers(horizon)) throw new JournalGapException("USN horizon lost continuity.");
        for (int i = watches.Count - 1; i >= 0; i--)
        {
            var w = watches[i];
            if (w.Delivered || w.Idle?.Changed == true) continue;
            if (!journal.Covers(w.From)) Remove(i, invalid: true);
            else w.Through = horizon;
        }
    }

    private void Route(long position, UsnChange change)
    {
        for (int i = watches.Count - 1; i >= 0; i--)
        {
            var w = watches[i];
            if (w.Delivered || w.Idle?.Changed == true || position < w.Through.NextUsn) continue;
            // Preserve the ordinary scan's volume-wide limit and report, even when no ID matches.
            if (w.VolumeRecords == store.Options.JournalScanLimit) { Remove(i, invalid: true); continue; }
            w.VolumeRecords++;
            if (!w.Ids.Contains(change.FileId) && !w.Ids.Contains(change.ParentId)) continue;
            // A root rename can be our own handoff. VerifyIdle must still inspect those records.
            // Any child event is already decisive and can never produce a replayable window.
            if (w.Idle != null && change.FileId != w.Root)
            {
                w.Idle.Changed = true;
                idleViolations++;
                continue;
            }
            if (buffered == recordLimit) { Remove(i, invalid: true); continue; }
            w.Matches.Add(new(position, change));
            buffered++;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopping.Cancel();
        lock (gate) Monitor.PulseAll(gate);
        worker.Join();
        stopping.Dispose();
        store.StopTracking(this);
    }
}

internal readonly record struct PositionedChange(long Position, UsnChange Change);

// Both paths feed exactly the same synchronous visitors. A second read may request only the
// post-checkpoint suffix to invalidate hashes while recycling a non-summarized lease.
internal readonly struct JournalWindow : IDisposable
{
    private readonly ChangeJournal? direct;
    private readonly ResidentJournal? tracker;
    private readonly UsnCursor from;
    private readonly int volumeRecords;
    private readonly PositionedChange[]? changes;
    internal UsnCursor Cursor { get; }

    internal JournalWindow(ChangeJournal direct) => (this.direct, Cursor) = (direct, direct.Cursor);
    internal JournalWindow(ResidentJournal tracker, UsnCursor from, UsnCursor to, int volumeRecords, PositionedChange[] changes) =>
        (this.tracker, this.from, Cursor, this.volumeRecords, this.changes) = (tracker, from, to, volumeRecords, changes);

    internal int Read(UsnCursor since, Action<UsnChange, string?> visit, CancellationToken ct, int limit)
    {
        if (direct != null) return direct.Read(since, visit, ct, limit);
        ct.ThrowIfCancellationRequested();
        if (since.VolumeId != from.VolumeId || since.JournalId != from.JournalId || since.MaximumSize != from.MaximumSize ||
            since.NextUsn < from.NextUsn || since.NextUsn > Cursor.NextUsn || volumeRecords > limit)
            throw new JournalGapException("Uncovered USN projection.");
        int count = 0;
        foreach (var entry in changes!)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Position < since.NextUsn) continue;
            visit(entry.Change, null);
            count++;
        }
        tracker!.CountReplay(count);
        return volumeRecords;
    }

    public void Dispose() => direct?.Dispose();
}
