namespace Starry.Store;

public sealed partial class SnapshotStore
{
    // A subvolume's inode (256) is shared by *every* subvolume root; never use it as a lease key.
    private static Guid? BtrfsIdentity(string path) =>
        OperatingSystem.IsLinux() && Btrfs.TryInspect(path, out var info) && info.IsRoot && info.Uuid != Guid.Empty
            ? info.Uuid : null;

    private BtrfsInfo RequireOwnedSubvolume(string path, Guid identity)
    {
        Trees.NoLinks(path);
        if (identity == Guid.Empty || !Btrfs.TryInspect(path, out var info) || !info.IsRoot || info.Uuid != identity ||
            !Btrfs.TryInspect(Root, out var store) || info.FileSystemId != store.FileSystemId || info.MountId != store.MountId)
            throw new IOException("Refusing to reclaim a replaced or foreign subvolume: " + path);
        return info;
    }

    // Even an ordinary cold fork may have acquired a nested subvolume or a bind mount
    // since delivery. Never let the generic directory remover descend through either one.
    internal static void DeletePlainTree(string path, CancellationToken ct = default)
    {
        if (OperatingSystem.IsLinux() && Btrfs.TryInspect(path, out var info) &&
            !Btrfs.IsFlatDirectory(path, info, ct))
            throw new IOException("Refusing to recursively delete an unverified btrfs tree: " + path);
        Trees.DeleteDirectory(path, cancellationToken: ct);
    }

    private static void DeleteBtrfsRoot(string path, BtrfsInfo expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expected.IsRoot && expected.Uuid != Guid.Empty && Btrfs.IsSameRoot(path, expected) &&
            (Btrfs.TryDestroy(path, expected) || Btrfs.TryClearAndRemove(path, expected, ct))) return;
        throw new IOException("Subvolume deletion failed or ownership could not be verified: " + path);
    }

    // The public Destroy contract frees the original name before returning. When non-empty subvolume
    // deletion isn't authorized, use the same bounded, durable rename and drain as DestroyDeferred.
    // If the queue is full (or disabled), finish synchronously instead of stranding an untracked tree.
    internal bool DestroyBtrfsWorkspace(Binding binding, Revision? revision, DirectoryIndex? index, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || binding.Identity is not { } identity) return false;
        var info = RequireOwnedSubvolume(binding.Root, identity);
        if (Btrfs.TryDestroy(binding.Root, info)) return true;
        if (TryRetire(binding, revision, index, ct).Queued) return true;
        DeleteBtrfsRoot(binding.Root, info, ct);
        return true;
    }
}
