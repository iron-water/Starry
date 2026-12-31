namespace Starry.Store;

public sealed partial class SnapshotStore
{
    internal void WriteBinding(string path, Binding state, bool overwrite)
    {
        using var meter = Measure(StorePhase.WriteBinding);
        Write(path, state, overwrite);
    }

    private void ForFiles(int count, CancellationToken ct, Action<int> action)
    {
        int workers = Options.CloneOptions.MaxParallelism;
        if (count < 4 || workers == 1)
        {
            for (int i = 0; i < count; i++) { ct.ThrowIfCancellationRequested(); action(i); }
        }
        else Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct }, action);
    }
    // Resolve only the changed target rows. A live slot's IDs and mtimes belong to the
    // destination. The manifest's FileId describes another directory and cannot authorize a delete.
    internal RecycleProof PatchSlot(string root, RecycleProof live, GenerationId next,
        IReadOnlyList<TreeChange> changes, CancellationToken ct)
    {
        EnsureAvailable(next);
        var target = ReadRoot(next, ct);
        var leaves = new Dictionary<int, Item[]>();
        var remove = new DirectoryIndex();
        var add = new DirectoryIndex();
        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            var path = change.RelativePath;
            if (change.Before is { } before)
            {
                var old = live.Index.Items[path];
                if (!before.SameContent(old.Entry)) throw new InvalidDataException("Stale slot baseline: " + path);
                remove.Set(old.Path, old);
            }
            if (change.After is { } after)
            {
                var item = ReadRow(target, after.RelativePath, leaves, applyForkIds: false);
                if (item == null || !after.SameContent(item.Entry) || PolicyOf(item.Path) != item.Policy)
                    throw new InvalidDataException("Invalid slot target: " + path);
                add.Set(item.Path, item with { Entry = item.Entry with { FileId = null } });
            }
        }
        Apply(root, remove, add, ct, privateCopy: true);
        foreach (var path in remove.Items.Keys) live.Index.Set(path, null);
        foreach (var item in add.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            VerifyLive(root, item, ct, null);
            var id = OperatingSystem.IsWindows() ? Native.FileIdentity(Path.Combine(root, item.Path)) : (Guid?)null;
            live.Index.Set(item.Path, item with { Entry = item.Entry with { FileId = id } });
        }
        // Continue from the old cursor so an unexpected write during the patch cannot
        // hide in a gap between verification and rebinding. A gap forces a full hash scan.
        live.Index.PendingIds = null;
        live.Index.PendingMetadata = null;
        var basis = target.Header with { RootId = live.Basis.RootId, Cursor = live.Basis.Cursor, Fork = null };
        return VerifySlot(root, basis, live.Index, ct);
    }
}

public sealed partial class Workspace
{
    internal void SwitchSlot(GenerationId next, IReadOnlyList<TreeChange> changes, CancellationToken ct)
    {
        CheckOpen(ct);
        using var access = Store.Enter(ct);
        if (!slot || revision?.Id != Current || index == null) throw new InvalidOperationException("Unverified slot.");
        Store.JournalTracker?.Forget(index);
        var proof = Store.PatchSlot(Root, new(revision, index), next, changes, ct);
        revision = proof.Basis;
        index = proof.Index;
        Advance(next, next);
        TrackJournal();
    }
}
