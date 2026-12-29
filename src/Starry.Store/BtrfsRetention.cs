namespace Starry.Store;

public sealed partial class SnapshotStore
{
    // A subvolume's RO bit is independent of Unix mode bits. Probe the payload itself (not
    // just a presumed ancestor), including the no-follow file/device and mount checks.
    private static bool IsSnapshotPayload(string path, GenerationId owner) => OperatingSystem.IsLinux() &&
        Btrfs.TryInspect(path, out var info) && info.Uuid != Guid.Empty && info.ReadOnly && info.Uuid.ToString("N") == owner.Key;

    // Called only for a private staging directory created by this operation. If a failed ioctl
    // left an unverifiable name, don't guess at its ownership or fall through to recursive delete.
    private static void RollbackBtrfsStage(string stage, BtrfsInfo? candidate)
    {
        string files = Path.Combine(stage, "files");
        if (candidate is { } expected) DeleteBtrfsRoot(files, expected, default);
        else if (Directory.Exists(files)) throw new IOException("Unverified snapshot staging root: " + files);
        DeletePlainTree(stage);
    }

    // A snapshot can be read, backed up and collected by a store reopened with acceleration
    // disabled. Never issue unlink/chmod against an individual name in a sealed generation.
    private BtrfsInfo? GenerationSubvolume(string directory, GenerationId id, bool incomplete)
    {
        if (!OperatingSystem.IsLinux()) return null;
        bool inspected = Btrfs.TryInspect(directory, out var wrapper);
        if (inspected && (wrapper.IsRoot || !Btrfs.TryInspect(Root, out var store) ||
            wrapper.FileSystemId != store.FileSystemId || wrapper.MountId != store.MountId || wrapper.TreeId != store.TreeId))
            throw new IOException("Unexpected mount or subvolume at generation wrapper: " + directory);
        string files = Path.Combine(directory, "files");
        if (!Directory.Exists(files)) return null;
        Trees.NoLinks(files);
        if (!Btrfs.TryInspect(files, out var volume))
        {
            // If probe permissions were lost, a distinct st_dev is still sufficient to veto
            // generic recursive deletion. It never authorizes deletion or a snapshot.
            if (Native.TryGetLinuxDeviceId(directory, out var a) && Native.TryGetLinuxDeviceId(files, out var b) && a != b)
                throw new IOException("Unidentified mount or subvolume in generation: " + files);
            return null;
        }
        if (!inspected || volume.MountId != wrapper.MountId || volume.FileSystemId != wrapper.FileSystemId)
            throw new IOException("Foreign generation payload directory: " + files);
        if (!volume.IsRoot) return null;
        if (volume.Uuid.ToString("N") != id.Key ||
            !incomplete && File.Exists(ManifestPath(id)) && ReadRevision(id).RootId != volume.Uuid)
            throw new InvalidDataException("Generation subvolume was replaced or not registered: " + files);
        return RequireOwnedSubvolume(files, volume.Uuid);
    }
}
