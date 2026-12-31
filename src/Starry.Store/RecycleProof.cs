namespace Starry.Store;

// The index is local to this physical root. Never use a generation's source IDs as
// proof that an unrelated copy is clean, even when names, lengths and times match.
internal sealed record RecycleProof(Revision Basis, DirectoryIndex Index, ResidentJournal.IdleGuard? Guard = null)
{
    internal static bool IsFileEdit(UsnChange change) => (change.Reason & ~(0x7u | 0x8000u | 0x80000000u)) == 0 &&
        (change.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    internal static void CheckChange(UsnChange change)
    {
        const uint supported = 0x7u | 0x8000u | ChangeJournal.NamespaceChange | 0x80000000u;
        if ((change.Reason & ~supported) != 0 || change.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Unsupported slot mutation (stream, security, hard link or reparse data).");
    }
}

public sealed partial class SnapshotStore
{
    // ScanCore rechecks the IDs of stable parents and hashes touched files. Without
    // a continuous USN window (including on Linux), hash the whole projection.
    internal RecycleProof VerifySlot(string root, Revision basis, DirectoryIndex index, CancellationToken ct)
    {
        using var meter = Measure(StorePhase.RepairVerification);
        var delta = ScanCore(root, basis, index, ct, meter, null, slot: true);
        if (delta.Removed.Count != 0 || delta.Updates.Any(i => !i.SameContent(index.Items.GetValueOrDefault(i.Path))))
            throw new InvalidDataException("Slot source diverged from its current generation.");
        foreach (var item in delta.Updates) index.Set(item.Path, null);
        foreach (var item in delta.Updates)
        {
            index.Set(item.Path, item);
            (index.PendingMetadata ??= new(Trees.PathComparer)).Add(item.Path);
        }
        if (OperatingSystem.IsWindows() && (index.Ambiguous || index.Names.Count != index.Items.Count ||
            delta.RootId is not Guid id || index.Names.ContainsKey(id) || Native.FileIdentity(root) != id))
            throw new InvalidDataException("Missing, repeated or replaced slot identity.");
        return new(basis with { RootId = delta.RootId, Cursor = delta.Cursor, Fork = null }, index);
    }
}

public sealed partial class Workspace
{
    private bool slot;

    // Do not scan, clean or reuse a projection through a new mount or nested subvolume.
    // This covers ignored output directories too, before a policy could prune them.
    internal void CheckSlotTopology(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (!Btrfs.TryInspect(Root, out var info))
        {
            if (binding.Identity != null) throw new IOException("Slot subvolume unavailable.");
            return;
        }
        if (info.IsRoot ? info.Uuid != binding.Identity || info.ReadOnly || !Btrfs.IsFlatTree(Root, info, ct) :
            binding.Identity != null || !Btrfs.IsFlatDirectory(Root, info, ct))
            throw new IOException("Slot contains a foreign or inaccessible btrfs tree.");
    }

    internal void VerifySlot(CancellationToken ct, RecycleProof? cached = null)
    {
        CheckOpen(ct);
        CheckSlotTopology(ct);
        using var access = Store.Enter(ct);
        slot = true;
        if (cached != null && cached.Basis.Id == Current && cached.Basis.RootId == binding.Identity)
        {
            cached.Guard?.Check();
            (revision, index) = (cached.Basis, cached.Index);
        }
        EnsureIndex();
        var proof = Store.VerifySlot(Root, revision!, index!, ct);
        revision = proof.Basis;
        TrackJournal();
    }

    // Keep the live identity table separate from the store's immutable read cache.
    internal RecycleProof ReleaseSlot()
    {
        CheckOpen();
        var proof = new RecycleProof(revision!, index!);
        if (Store.JournalTracker is { } tracker && proof.Basis.RootId is { } id && proof.Basis.Cursor is { } cursor)
        {
            var guard = new ResidentJournal.IdleGuard();
            tracker.Track(proof.Index, id, cursor, guard);
            proof = proof with { Guard = guard };
        }
        else Store.JournalTracker?.Forget(index!);
        index = null;
        revision = null;
        Dispose();
        return proof;
    }
}
