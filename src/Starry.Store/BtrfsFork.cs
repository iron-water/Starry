namespace Starry.Store;

public sealed partial class SnapshotStore
{
    // Whole-tree operations cannot apply a filter or rewrite absolute symlinks. PhysicalCopy is
    // an explicit request, not just a fallback preference. The capability is never a proof of
    // either endpoint's current identity, permissions, topology or contents.
    private bool CanSnapshotTree()
    {
        if (!OperatingSystem.IsLinux() || !Options.UseTreeSnapshots || Options.CloneOptions.Mode == CloneMode.PhysicalCopy ||
            Options.Policy != null || Options.OwnerCapacity != 0 || Options.CrossLineageStore != null) return false;
        try { return Trees.Probe(Root).Has(VolumeFeatures.TreeSnapshot); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    private BtrfsInfo? TryForkBtrfs(string root, Revision basis, DirectoryIndex target, CancellationToken ct,
        out bool verifyFallback)
    {
        verifyFallback = false;
        if (!OperatingSystem.IsLinux() || Options.Policy != null || target.LinkCount != 0 ||
            basis.PolicyVersion != Options.PolicyVersion) return null;
        // A v3 restore can contain the same manifest over an ordinary directory.
        if (!Options.UseTreeSnapshots && basis.RootId?.ToString("N") != basis.Id.Key) return null;
        ct.ThrowIfCancellationRequested();
        if (target.Items.Values.Any(i => i.Policy != EntryPolicy.Track)) return null;
        verifyFallback = true;
        string source = Path.Combine(Generation(basis.Id), "files");
        if (!Btrfs.TryInspect(source, out var original) || !original.IsRoot) return null;
        if (!original.ReadOnly || original.Uuid == Guid.Empty || original.Uuid != basis.RootId ||
            original.Uuid.ToString("N") != basis.Id.Key)
            throw new InvalidDataException("Unsealed or replaced generation subvolume: " + source);
        if (!CanSnapshotTree() || !Btrfs.TryInspect(Root, out var store) || original.MountId != store.MountId ||
            original.FileSystemId != store.FileSystemId || original.ParentTreeId != store.TreeId) return null;
        using var meter = Measure(StorePhase.Apply);
        if (!Trees.TrySnapshot(source, root, false, out var fork, original)) return null;
        try
        {
            if (fork.ReadOnly || fork.ParentUuid != original.Uuid || !Btrfs.IsSameRoot(source, original))
                throw new IOException("Invalid writable snapshot lineage.");
            VerifyBtrfsFork(root, target, ct);
            if (!Btrfs.IsSameRoot(root, fork) || !Btrfs.TryInspect(root, out var current) ||
                current.Uuid != fork.Uuid || current.ReadOnly)
                throw new IOException("Snapshot changed during fork.");
            return fork;
        }
        catch
        {
            DeleteBtrfsRoot(root, fork, default);
            throw;
        }
    }

    private void VerifyBtrfsFork(string root, DirectoryIndex target, CancellationToken ct)
    {
        // Start with no prior IDs, cursor or index. Compare every path, mode, timestamp, length and
        // v3 digest. An unavailable or stale proof must not turn a bad source into a valid cold fork.
        var actual = Scan(root, null, new(), ct);
        if (actual.Updates.Count != target.Items.Count || actual.HashedFiles != target.FileCount ||
            actual.Updates.Any(item => !item.Same(target.Items.GetValueOrDefault(item.Path))))
            throw new InvalidDataException("Fork does not match the verified generation manifest.");
    }
}
