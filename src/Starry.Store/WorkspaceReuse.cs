using System.Collections.Concurrent;

namespace Starry.Store;

public sealed partial class SnapshotStore
{
    private readonly ConcurrentDictionary<string, WarmPool> reusePools = new(StringComparer.Ordinal);

    /// <summary>Enable synchronous, journal-verified recycling for subsequent Fork(branch, ...) / Destroy()
    /// pairs on this store instance. Dispose the returned pool to unregister and remove its idle trees.</summary>
    /// <remarks>Only for trusted writers that stop all processes and close every handle before Destroy.
    /// No speculative refill unless a <see cref="WarmPoolOptions.RefillBudget"/> is supplied. The first fork
    /// and misses still materialize a complete tree. Keep the pool
    /// private, on the same ReFS volume as destinations. No disk cache is trusted on process restart.
    /// Exact-generation, deferred, attached and reopened workspaces do not participate. Dispose on a
    /// workspace still only releases its lease. This is not an isolation boundary.</remarks>
    public WarmPool EnableWorkspaceReuse(string branch, WarmPoolOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        options ??= new() { Capacity = 1 };
        if (!options.Enabled || options.Capacity < 1)
            throw new ArgumentException("Workspace reuse needs an enabled pool with positive capacity.", nameof(options));
        var pool = new WarmPool(this, branch, options.ForRegistration(), registered: true);
        if (reusePools.TryAdd(branch, pool)) return pool;
        pool.Dispose();
        throw new InvalidOperationException("Workspace reuse is already enabled for this branch.");
    }

    internal void StopReusing(string branch, WarmPool pool) => reusePools.TryRemove(new KeyValuePair<string, WarmPool>(branch, pool));
}

public sealed partial class WarmPool
{
    private readonly bool registered;
    private long recycled, recycleMisses, repairedFiles, removedFiles, retainedFiles, rescannedDirectories;

    private readonly Guid? registeredRootId;

    internal WarmPool(SnapshotStore store, string branch, WarmPoolOptions options, bool registered)
        : this(store, branch, options)
    {
        this.registered = registered;
        if (registered && poolRoot != null && OperatingSystem.IsWindows()) registeredRootId = SnapshotStore.Identity(poolRoot);
    }

    // A Btrfs UUID identifies a whole subvolume for the snapshot backend. It cannot prove a
    // directory rename, supply a USN window or be consumed as a private restart-pool file ID.
    private bool CanPark => !registered || OperatingSystem.IsWindows() && registeredRootId is Guid id &&
        id != Guid.Empty && (!restartManaged || restartOwner != null);

    private void CheckPoolRoot()
    {
        EnsureRealDirectory(poolRoot!);
        if (registeredRootId != null && SnapshotStore.Identity(poolRoot!) != registeredRootId ||
            registeredRootId == null && refill != null && RefillIdentity(poolRoot!) != refill.RootId)
            throw new IOException("Private pool root was replaced.");
    }

    private bool StillOwned(string path, WarmEntry? entry)
    {
        if (!registered && refill == null) return true;
        try
        {
            CheckPoolRoot();
            EnsureRealDirectory(path);
            if (entry != null && !store.IsUnbound(path)) return false;
            if (entry?.CopyId is { } copy) return RefillIdentity(path) == copy;
            var expected = entry?.Recycled?.RootId ?? entry?.Tracking?.RootId;
            return expected == null || SnapshotStore.Identity(path) == expected;
        }
        catch (Exception ex) when (Trees.JournalUnavailable(ex)) { return false; }
    }

    internal Workspace ForkReusable(string destination, CancellationToken ct) => ForkReusable(destination, out _, ct);

    // This result belongs to the workspace, not to a sample of the branch-wide adoption counter.
    internal Workspace ForkReusable(string destination, out bool hit, CancellationToken ct = default,
        Func<IDisposable>? enterCold = null)
    {
        // A registration can be removed between the lookup and acquiring the pool's operation lease.
        try { return RentCore(store.CheckRoot(destination), true, ct, out hit, enterCold); }
        catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref disposed) != 0) { }
        hit = false;
        if (restartManaged) CheckManagedDestination(store.CheckRoot(destination));
        using var guard = enterCold?.Invoke();
        return store.ForkDirect(branch, destination, ct);
    }

    private WarmEntry? RepairReturned(RecycleProof proof, string path, CancellationToken ct, out RecycleWork work)
    {
        proof.Rewind(ct);
        using var access = store.Enter(ct);
        var head = store.Head(branch);
        if (!store.ReconcileRecycled(path, proof, head, options.AdvanceRatio, options.RepairByteRatio, idle: false, ct, out work)) return null;
        return new WarmEntry(path, head, proof.Index, null, proof, NextEpoch());
    }
}

internal readonly record struct RecycleWork(int Repaired, int Removed, int Retained, int Scanned, int Incremental = 0);

public sealed partial class Workspace
{
    private WarmPool? recyclePool;
    private RecycleProof? recycleProof;
    private GenerationId? fullRewrite;

    // Admission hint only. Never use it to accept a tree. A same-ID rewrite of every payload
    // followed by discard normally costs a complete verified rebuild in addition to deletion.
    internal bool PreferCold(string branch, RecycleProof proof)
    {
        if (fullRewrite != Current || Current == proof.Basis.Id) return false;
        try { return Store.TryHead(branch, out var head) && head == proof.Basis.Id; }
        catch (Exception e) when (Trees.JournalUnavailable(e)) { return false; }
    }

    internal void ArmRecycle(WarmPool pool, RecycleProof? previous)
    {
        recyclePool = pool;
        if (!OperatingSystem.IsWindows() || !binding.Owned || binding.Incomplete ||
            (binding.ForkSeed == null && previous?.InheritsIdentities != true) || binding.Identity is not Guid id ||
            id == Guid.Empty || previous != null && previous.RootId != id || revision?.Cursor == null ||
            index?.PendingIds == null || index.Ambiguous || index.LinkCount != 0) return;
        recycleProof = previous ?? new RecycleProof(revision, index, Store.Options);
        index.BeginLease();
    }

    // As with Destroy, a failed proof retires the workspace synchronously. Only this operation's
    // successful transfer into the idle queue reports true, even when another return races it.
    internal bool DestroyForReuse(CancellationToken ct = default)
    {
        lock (Gate)
        {
            if (recyclePool != null) return Recycle(recyclePool, binding, ct);
            DestroyPermanently(ct);
            return false;
        }
    }

    internal bool Recycle(WarmPool pool, Binding initial, CancellationToken ct)
    {
        lock (Gate)
        {
            CheckIdentity();
            ct.ThrowIfCancellationRequested();
            return pool.Return(this, initial, ct, recycleProof);
        }
    }
}
