using System.Buffers.Binary;
using System.Runtime.Versioning;
using Starry.Store;

namespace Starry.Client;

internal interface ILocalSession : IDisposable
{
    object? Execute(Verb verb, string operand, Guid client, uint pid = 0);
}

internal sealed record SessionOptions(bool Parallel = false, int ColdSlots = 1, int CopyWorkers = 0,
    int PoolSlots = 1, WarmRefillBudget? Refill = null);

// Lock order: optional serial admission -> individual lease -> Workspace.Gate -> store access
// -> branch/admission lock. State is a leaf: only reservations, lifetime checks and counters.
// Never wait for a lease, disk, pool, timer or a client while holding the state lock.
[SupportedOSPlatform("windows")]
internal sealed partial class StoreSession : ILocalSession
{
    internal delegate WarmPool Register(SnapshotStore store, string branch, WarmPoolOptions options, out int restored);
    private readonly object state = new(), lifecycle = new();
    private readonly SemaphoreSlim? serial;
    private readonly SemaphoreSlim shortReads = new(8, 8), longReads = new(2, 2), cold;
    private readonly PrivateDirectories directories;
    private readonly SnapshotStore store;
    private readonly string branch;
    private readonly WarmPool pool;
    private readonly ResidentJournal? tracker;
    private readonly int restored;
    private readonly Timer drain;
    private readonly SessionLog? diagnostics;
    private readonly bool local;
    private int drainErrors, pending, inFlight, foreground;
    private long lastRequest;
    private bool stopping, disposed;

    internal StoreSession(string root, string branch, PipeIdentity owner, int capacity = 1, int maxPending = 16,
        long maxBytes = 8L << 30, Register? register = null, SessionOptions? scheduling = null, SessionLog? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        if (capacity is < 1 or > 16 || maxPending < 0 || maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        scheduling ??= new();
        if (scheduling.ColdSlots is not (1 or 2 or 4) || scheduling.CopyWorkers < 0 || scheduling.PoolSlots is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(scheduling));
        serial = scheduling.Parallel ? null : new(1, 1);
        // Every destination is on the single, pinned work volume of this daemon. Bound both
        // cold materializations and the aggregate number of copy tasks within those trees.
        cold = new(scheduling.ColdSlots, scheduling.ColdSlots);
        this.branch = branch;
        this.diagnostics = diagnostics;
        local = register == null;
        directories = new(root, owner, local);
        try
        {
            store = SnapshotStore.Open(directories.Root, new StoreOptions
            {
                ManualReclaimDrain = true, MaxPendingReclaims = maxPending, MaxPendingReclaimBytes = maxBytes,
                ReadIndexCacheEntries = 524_288, CachedLeafPages = 128,
                MaxCopyWorkers = scheduling.CopyWorkers == 0 && (scheduling.Parallel || scheduling.Refill != null)
                    ? new CloneOptions().MaxParallelism : scheduling.CopyWorkers
            });
            _ = store.Head(branch);
            var options = new WarmPoolOptions
            {
                Directory = directories.Pool, Capacity = capacity, MaxConcurrency = scheduling.PoolSlots,
                RefillBudget = scheduling.Refill
            };
            if (register == null) pool = store.EnableWorkspaceReuse(branch, options);
            else
            {
                tracker = store.EnableJournalTracking();
                pool = register(store, branch, options, out restored);
            }
            pending = CountPending();
            lastRequest = Environment.TickCount64;
            drain = new Timer(DrainIfIdle, null, 250, Timeout.Infinite);
        }
        catch
        {
            pool?.Dispose();
            tracker?.Dispose();
            directories.Dispose();
            throw;
        }
    }

    public object? Execute(Verb verb, string operand, Guid client, uint pid = 0)
    {
        using var trace = SessionTrace.BeginLocal(client, verb);
        try
        {
            var result = ExecuteRequest(verb, operand, client, pid, default, trace);
            trace?.ServingDone(result, false);
            return result;
        }
        catch { trace?.ServingDone(null, true); throw; }
    }

    internal object? ExecuteRequest(Verb verb, string operand, Guid client, uint pid, CancellationToken ct,
        SessionTrace? trace = null, Func<bool>? connected = null)
    {
        if (client == Guid.Empty || (!local && pid == 0)) throw new UnauthorizedAccessException();
        if (verb is Verb.Fork or Verb.Status or Verb.Shutdown or Verb.Release or Verb.Capabilities && operand.Length != 0)
            throw new InvalidDataException("Unexpected operand.");
        // Status polling must not starve the idle drain. All calls (including Status and
        // waiting operations) keep session pins alive until they leave their finally.
        bool busy = verb is not (Verb.Status or Verb.Capabilities);
        ct.ThrowIfCancellationRequested();
        var reservation = Admit(verb, client, pid, busy, trace);
        try
        {
            using var priority = busy ? pool.EnterForeground() : null;
            using var turn = serial == null ? null : Take(serial, ct, trace);
            if (verb is Verb.Stat or Verb.List or Verb.ReadFile or Verb.ReadFiles)
            {
                using var slot = Take(verb is Verb.List or Verb.ReadFiles ? longReads : shortReads, ct, trace);
                // Protect *before* resolving head. The store readers' own inner leases alone
                // cannot cover a head change + exclusive GC between Head and the first lookup.
                long acquiring = SessionTrace.Timestamp(trace);
                using var access = store.Enter(ct);
                trace?.Waited(acquiring);
                trace?.StartWork();
                using var view = store.OpenLogicalWorkspace(branch);
                return verb switch
                {
                    Verb.ReadFile => ReadFile(view.Head, operand),
                    Verb.ReadFiles => store.WithPagedFiles(view.Head, Protocol.BatchPaths(operand), ReadBatch),
                    Verb.Stat => view.Stat(operand),
                    _ => view.ListDirectory(operand)
                };
            }
            if (verb == Verb.Status)
            {
                int count;
                lock (state) count = leases.Count;
                var stats = pool.Snapshot();
                return new DaemonStatus(count, stats.Ready, stats.Adopted, stats.Recycled, restored,
                    CountPending(), local, Volatile.Read(ref drainErrors), stats.ColdRents, stats.Evicted,
                    tracker?.Statistics ?? default);
            }
            if (verb == Verb.Capabilities) return publications.Capabilities(store, branch);
            directories.Verify();
            switch (verb)
            {
                case Verb.Fork:
                    return Fork(reservation!, ct, trace, connected);
                case Verb.Checkpoint:
                case Verb.CheckpointAndPublish:
                case Verb.Return:
                case Verb.Destroy:
                    return Mutate(verb, operand, client, pid, trace);
                case Verb.Release:
                    ReleaseWhere(lease => lease.Client == client && lease.Pid == pid);
                    return true;
                case Verb.Shutdown:
                    ReleaseExitedClients();
                    lock (state)
                    {
                        if (leases.Count != 0) throw new InvalidOperationException("Release active workspaces before shutdown.");
                        ObjectDisposedException.ThrowIf(stopping, this);
                        stopping = true; // atomic with the last reservation check, before the pipe reply
                    }
                    return true;
                default: throw new InvalidDataException("Unsupported operation.");
            }
        }
        catch
        {
            if (reservation != null)
                lock (reservation.Execution) Close(reservation);
            throw;
        }
        finally
        {
            try { if (trace != null) trace.Refill = pool.Snapshot().Refill; }
            finally
            {
                lock (state)
                {
                    if (verb == Verb.Release)
                    {
                        var key = (client, pid);
                        if (--releases[key] == 0) releases.Remove(key);
                    }
                    if (busy && --foreground == 0) lastRequest = Environment.TickCount64;
                    if (--inFlight == 0 && stopping) Monitor.PulseAll(state);
                }
            }
        }
    }

    private sealed class Slot(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }

    private static Slot Take(SemaphoreSlim semaphore, CancellationToken ct, SessionTrace? trace)
    {
        long start = SessionTrace.Timestamp(trace);
        try { semaphore.Wait(ct); }
        finally { trace?.Waited(start); }
        return new(semaphore);
    }

    // A point lookup needs only the authenticated root chain and the file and ancestor leaves.
    // Resolving Stat and opening the owner separately would walk the chain twice.
    private byte[] ReadFile(GenerationId head, string path)
    {
        using var file = store.TryPagedOpenFile(head, branch, path, null, null,
            static entry => { ValidateFile(entry, Protocol.MaxReply); return true; }, default, out _, out _)
            ?? throw new FileNotFoundException();
        byte[] data = GC.AllocateUninitializedArray<byte>((int)file.Entry.Length);
        ReadVerified(file.Stream, file.Entry, data);
        return data;
    }

    // Both transports check availability and the cached manifest chain once per batch. The GC
    // lease covers all no-follow owner opens, never the pipe write or idle time. Resolve all names
    // and bound the complete reply, including duplicates and lengths, before opening any payload.
    private static byte[] ReadBatch(TreeEntry[] entries, Func<int, FileStream> open)
    {
        int offset = Protocol.TableSize(entries.Length);
        int total = offset;
        foreach (var entry in entries)
        {
            ValidateFile(entry, Protocol.MaxReply - total);
            total += (int)entry.Length;
        }

        byte[] reply = GC.AllocateUninitializedArray<byte>(total);
        BinaryPrimitives.WriteInt32LittleEndian(reply, entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            int length = (int)entry.Length;
            BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan((i + 1) * sizeof(int)), length);
            using var file = open(i);
            ReadVerified(file, entry, reply.AsSpan(offset, length));
            offset += length;
        }
        return reply;
    }

    private static void ValidateFile(TreeEntry entry, int remaining)
    {
        if (entry.Kind != EntryKind.File || entry.Sha256 == null) throw new FileNotFoundException();
        if (entry.Length < 0 || entry.Length > remaining) throw new InvalidDataException("Files exceed the transfer limit.");
    }

    private static void ReadVerified(Stream file, TreeEntry entry, Span<byte> data)
    {
        if (file.Length != entry.Length) throw new InvalidDataException("Snapshot length mismatch.");
        file.ReadExactly(data);
        if (!string.Equals(SnapshotStore.ContentDigest(data), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Snapshot content mismatch.");
    }

    private int CountPending() => Directory.EnumerateFiles(directories.Trash, "*.json").Count();

    private int Drain(string phase)
    {
        using var trace = diagnostics?.Begin(Guid.Empty, Verb.Destroy, 0, phase);
        trace?.StartWork();
        directories.Verify();
        int errors = store.DrainReclaimsAsync().GetAwaiter().GetResult().Count;
        if (trace != null)
        {
            trace.Refill = pool.Snapshot().Refill;
            trace.ServingDone(null, errors != 0);
        }
        return errors;
    }

    private void DrainIfIdle(object? _)
    {
        try
        {
            ReleaseExitedClients();
            lock (state)
                if (stopping || foreground != 0 || Environment.TickCount64 - lastRequest < 200 ||
                    Interlocked.Exchange(ref pending, 0) == 0) return;
            int errors = Drain("idle-drain");
            Volatile.Write(ref drainErrors, errors);
            if (errors != 0) Volatile.Write(ref pending, 1);
            else
            {
                // Quiesce joins this callback. Leave the state lock before taking the pool gate.
                lock (state) if (stopping) return;
                pool.ReclaimsDrained();
            }
        }
        catch (Exception)
        {
            Volatile.Write(ref drainErrors, 1);
            Volatile.Write(ref pending, 1);
        }
        finally
        {
            try { drain.Change(Volatile.Read(ref drainErrors) == 0 ? 250 : 5000, Timeout.Infinite); }
            catch (ObjectDisposedException) { } // Shutdown waits for this callback before releasing the pins.
        }
    }

    private void Quiesce()
    {
        lock (state)
        {
            stopping = true;
            while (inFlight != 0) Monitor.Wait(state);
        }
        drain.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal int Seal(Func<WarmPool, int> save)
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Quiesce();
            directories.Verify();
            ReleaseExitedClients();
            return leases.Count == 0 ? save(pool) : 0;
        }
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            if (disposed) return;
            disposed = true;
            Quiesce();
            using (directories)
            using (tracker)
            using (pool)
            using (serial)
            using (shortReads)
            using (longReads)
            using (cold)
            {
                // Forced stop only releases handles; caller-owned changes remain recoverable.
                ReleaseWhere(static _ => true);
                if (Drain("shutdown-drain") != 0)
                    throw new IOException("Deferred reclamation has outstanding errors.");
            }
        }
    }
}
