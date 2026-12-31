using System.Text.Json;

namespace Starry.Store;

public sealed partial class WarmLease
{
    private readonly WarmPool pool;
    private readonly Binding initial;

    /// <summary>
    /// Consume this lease and discard local changes. Only for trusted callers after every writer and handle has exited.
    /// Returns false if the directory was discarded instead of reused. Use AutoRefill=false to reserve room.
    /// Dispose alone never returns a directory. This is not an isolation boundary for untrusted processes.
    /// </summary>
    public bool ReturnForReuse(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var current = Interlocked.Exchange(ref workspace, null) ?? throw new ObjectDisposedException(nameof(WarmLease));
        using (current) return current.Recycle(pool, initial, ct);
    }
}

public sealed partial class Workspace
{
    internal Binding InitialBinding => binding;

    internal void MoveToPool(string target, CancellationToken ct)
    {
        lock (Gate)
        {
            CheckOpen(ct);
            using var access = Store.Enter(ct);
            if (!OperatingSystem.IsWindows() || !binding.Owned || binding.Incomplete || binding.Identity is not Guid root ||
                root == Guid.Empty || !Store.IsUnbound(target)) throw new IOException("Cannot recycle this directory.");
            // A live object alone is not a durable binding. Never rename an untracked tree or
            // consume a replacement marker. The path lease is held through the complete transfer.
            string state = Store.WorkspaceFile(Root, ".json");
            Guid marker;
            try
            {
                using var file = Native.OpenStoreFile(Native.LongPath(state));
                marker = Native.TryFileIdentity(file) ?? throw new IOException("No workspace binding identity.");
                using var stream = new FileStream(file, FileAccess.Read, 1);
                if (JsonSerializer.Deserialize(stream, StoreJsonContext.TypeInfo<Binding>()) != binding)
                    throw new InvalidOperationException("The workspace binding changed before return.");
            }
            catch (Exception e) when (e is JsonException or InvalidDataException)
            {
                throw new InvalidOperationException("Cannot verify the workspace binding before return.", e);
            }
            ct.ThrowIfCancellationRequested();
            Store.MovePoolTree(Root, target, StorePhase.MoveToPool);
            try
            {
                if (SnapshotStore.Identity(target) != root) throw new InvalidOperationException("Returned workspace was replaced.");
                Native.DeleteVerified(state, marker, directory: false);
            }
            catch (Exception e)
            {
                // A conflict must not fall through to DestroyPermanently, which deletes by name.
                if (SnapshotStore.Identity(target) != root)
                    throw new InvalidOperationException("Cannot roll back a substituted workspace.", e);
                Directory.Move(target, Root);
                if (PoolRestartKey.FileId(state) != marker)
                    throw new InvalidOperationException("The workspace binding changed during return.", e);
                throw;
            }
            DetachProof();
            Dispose();
        }
    }

    // Transfer the original bound index exclusively. Dispose must not publish it to the spare cache.
    private void DetachProof()
    {
        if (recycleProof == null) return;
        if (ReferenceEquals(index, recycleProof.Index))
        {
            if (!Store.Options.TrustMetadataOnRescan) recycleProof.NoteCheckpoint(revision, checkpointDigest);
            index = null;
        }
        recycleProof = null;
    }
}

public sealed partial class WarmPool
{
    internal bool Return(Workspace workspace, Binding initial, CancellationToken ct, RecycleProof? proof)
    {
        var baseline = proof?.Basis.Id ?? initial.Current;
        try { Enter(); }
        catch (ObjectDisposedException) when (registered)
        {
            workspace.DestroyPermanently(ct);
            return false;
        }
        bool reserved = false, retained = false;
        try
        {
            // Reserve the vacancy as well as the worker. Concurrent rents, builds and returns must not
            // all spend time repairing a tree for the same last vacancy.
            if (OperatingSystem.IsWindows() && CanPark && poolRoot != null && ReferenceEquals(workspace.Store, store) &&
                initial.Owned && !initial.Incomplete && initial.Identity is Guid id && id != Guid.Empty &&
                (registered ? proof != null && proof.RootId == id && !workspace.PreferCold(branch, proof) : initial.ForkSeed != null)
                && TryEnterBuildSlot())
            {
                lock (gate)
                {
                    if (disposed == 0 && ready.Count + advancing < options.Capacity)
                    {
                        advancing++;
                        reserved = true;
                    }
                }
                if (!reserved) ReleaseBuildSlot();
            }
            if (!reserved)
            {
                workspace.DestroyPermanently(ct);
                return false;
            }
            string path = "";
            bool moved = false;
            try
            {
                CheckPoolRoot();
                if (restartManaged)
                {
                    if (!initial.Owned || proof == null || initial.Identity != proof.RootId)
                        throw new IOException("Invalid managed workspace.");
                    CheckManagedDestination(workspace.Root);
                    path = ManagedEntryPath(proof.RootId);
                }
                else path = Path.Combine(poolRoot!, "entry-" + Guid.NewGuid().ToString("N"));
                workspace.MoveToPool(path, ct);
                moved = true;
                using var linked = LinkCancellation(ct, out var token);
                RecycleWork work = default;
                var reset = proof == null ? ResetReturned(initial, path, token) : RepairReturned(proof, path, token, out work);
                if (reset == null) return false;
                var result = RollForward(reset.Value, token);
                token.ThrowIfCancellationRequested();
                if (result.Outcome != RollOutcome.Rolled || store.Head(branch) != result.Entry.Baseline) return false;
                lock (gate)
                {
                    if (disposed != 0) return false;
                    advancing--;
                    ready.Enqueue(result.Entry);
                    retained = true;
                    if (result.Entry.Baseline != baseline) Interlocked.Increment(ref advanced);
                    if (proof != null)
                    {
                        recycled++;
                        RecordWork(work);
                    }
                    return true;
                }
            }
            catch (OperationCanceledException) when (moved && registered && !ct.IsCancellationRequested && lifetime.IsCancellationRequested)
            {
                return false; // Pool disposal must not cancel a caller's synchronous Destroy.
            }
            catch (Exception e) when (CanDiscard(e))
            {
                if (!moved) workspace.DestroyPermanently(ct);
                return false;
            }
            finally
            {
                if (moved && !retained)
                {
                    // MoveToPool detached this proof from the workspace. A failed return may
                    // already have registered an idle watch while following a new head.
                    if (proof != null) store.JournalTracker?.Forget(proof.Index);
                    CheckPoolRoot();
                    EnsureRealDirectory(path);
                    if (SnapshotStore.Identity(path) != initial.Identity) throw new IOException("Returned workspace was replaced.");
                    if (restartManaged) CheckEntry(restartOwner!, path, initial.Identity!.Value);
                    Trees.DeleteDirectory(path);
                    Interlocked.Increment(ref evicted);
                }
            }
        }
        finally
        {
            lock (gate)
            {
                if (reserved && !retained) advancing--;
                if (registered && !retained) recycleMisses++;
            }
            if (reserved) ReleaseBuildSlot();
            Exit();
        }
    }

    // Only reuse a proven fork whose namespace has stayed intact. Unsupported USN reasons,
    // including alternate streams, hard links and security changes, force disposal.
    private WarmEntry? ResetReturned(Binding initial, string path, CancellationToken ct)
    {
        using var access = store.Enter(ct);
        if (initial.Identity is not Guid root || SnapshotStore.Identity(path) != root) return null;
        var (basis, index) = store.AcquireIndex(initial.Current, forFork: true, ct);
        var bound = ForkBaseline.Restore(initial, basis, index, store.Options.PolicyVersion);
        if (index.PendingIds == null || bound.Cursor is not UsnCursor cursor || index.Ambiguous ||
            index.Items.Values.Any(i => i.Entry.Kind is not (EntryKind.File or EntryKind.Directory))) return null;
        // The frozen cursor starts where this tree was verified. Later records must belong to another directory, or be
        // content and attribute changes of an indexed file: a new, removed, renamed or linked entry is unexplained.
        var replace = new DirectoryIndex();
        using var journal = store.Options.OpenJournal(path);
        journal.Read(cursor, (change, _) =>
        {
            const uint close = 0x80000000, rename = 0x3000, basic = 0x8000, content = 7;
            if (change.FileId == root)
            {
                if ((change.Reason & ~(rename | close)) != 0) throw new InvalidDataException("Root metadata changed.");
                return;
            }
            if (!index.Names.TryGetValue(change.FileId, out var name))
            {
                if (change.ParentId == root || index.Names.ContainsKey(change.ParentId))
                    throw new InvalidDataException("Unknown workspace entry.");
                return;
            }
            var item = index.Items[name];
            if (item.Entry.Kind != EntryKind.File || (change.Reason & ~(content | basic | close)) != 0)
                throw new InvalidDataException("Unsupported workspace change.");
            replace.Set(name, item);
        }, ct);
        foreach (var item in replace.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            string file = Path.Combine(path, item.Path);
            Trees.NoLinks(file);
            if (SnapshotStore.Identity(file) != item.Entry.FileId) return null;
            Trees.DeleteSingleEntry(file, false);
        }
        if (replace.FileCount > 0)
        {
            store.Apply(path, new(), replace, ct, privateCopy: true);
            foreach (var item in replace.Items.Values) index.Set(item.Path, item);
        }
        var tracking = ForkBaseline.Begin(path, basis, index, store.Options);
        if (tracking == null) return null;
        // The identity vector was verified when this tree was adopted and the journal above explained every later
        // record, so unchanged files reuse their verified identity instead of walking the tree a second time. Adoption
        // still verifies the whole tree, including every identity, length and timestamp, before the entry is handed out.
        foreach (var item in index.Items.Values)
        {
            if (item.Entry.Kind != EntryKind.File || replace.Items.ContainsKey(item.Path)) continue;
            if (item.Entry.FileId is not Guid id) return null;
            tracking.Recycled(item.Path, id);
        }
        // Restored files are new directory entries: read their identity and content back from the live tree.
        foreach (var item in replace.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            string file = Path.Combine(path, item.Path);
            Trees.NoLinks(file);
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            if (Native.TryFileIdentity(input.SafeFileHandle) is not Guid id || id == Guid.Empty || id == root) return null;
            if (PayloadHash.Digest(input, ct, out _) != item.Entry.Sha256) throw new InvalidDataException("Restored content mismatch.");
            tracking.Recycled(item.Path, id);
        }
        // With no files, Recycled was never called. The returned directory still needs strict adoption,
        // even when the generation only contains empty directories.
        if (index.FileCount == 0) tracking = tracking.Advance(path, basis, replace, ct);
        return new WarmEntry(path, initial.Current, index, tracking, Epoch: NextEpoch());
    }
}
