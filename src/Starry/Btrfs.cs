using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Starry;

// Internal capability, not a general subvolume manager. Store must own the names and
// serialize all changes to their parents, and stop workspace writers before retirement.
// In particular Linux has no atomic compare-UUID-and-unlink operation.
internal static partial class Btrfs
{
    internal static bool TryProbe(string path, out BtrfsInfo info) => Inspect(path, true, out info);

    // No capability discovery (notably no parsing of /proc for each stored payload).
    internal static bool TryInspect(string path, out BtrfsInfo info) => Inspect(path, false, out info);

    private static bool Inspect(string path, bool probeCapabilities, out BtrfsInfo info)
    {
        info = default;
        if (!Supported || !ValidPath(path)) return false;
        using var dir = Open(path);
        // A file probe must give the same FSID as its directory. Never open a device/FIFO;
        // use the directory's ioctls only after proving the named entry lives in this tree.
        using var parent = dir == null && Path.GetDirectoryName(path) is string p ? Open(p) : null;
        var fd = dir ?? parent;
        if (fd == null || !ReadInfo(fd, out var found)) return false;
        if (dir == null)
        {
            if (!Stat(fd, Path.GetFileName(path), out var file) || file.Type != Regular ||
                file.Mount != found.MountId || file.Device != found.Device) return false;
            found = found with { IsRoot = false, Inode = file.Inode, Mode = file.Mode, Owner = file.Owner };
        }
        if (!probeCapabilities) { info = found; return true; }
        bool admin = HasAdmin();
        info = found with
        {
            HasSysAdmin = admin,
            CanTreeSearch = admin && ProbeSearch(fd, found.Inode),
            UserSubvolRmAllowed = Mount(found, null, out bool allowed) && allowed
        };
        return true;
    }

    private static bool SameMount(BtrfsInfo a, BtrfsInfo b) => a.FileSystemId != Guid.Empty &&
        a.FileSystemId == b.FileSystemId && a.MountId != 0 && a.MountId == b.MountId && a.MountSequence == b.MountSequence;

    private static bool SameDirectory(BtrfsInfo a, BtrfsInfo b) => SameMount(a, b) && a.Device == b.Device &&
        a.Inode == b.Inode && a.Owner == b.Owner && a.TreeId == b.TreeId && a.Uuid == b.Uuid;

    private static bool OwnedRoot(BtrfsInfo info) => info.IsRoot && info.TreeId >= 256 && info.Uuid != Guid.Empty &&
        info.ParentTreeId != 0 && info.Owner == EffectiveUid();

    private static bool Matches(BtrfsInfo actual, BtrfsInfo expected) => expected.IsRoot &&
        OwnedRoot(actual) && SameDirectory(actual, expected);

    internal static bool IsSameRoot(string path, BtrfsInfo expected)
    {
        using var fd = Open(path);
        return ReadInfo(fd, out var current) && Matches(current, expected);
    }

    private static bool OwnedParent(string path, out string parent, out string name)
    {
        parent = name = "";
        if (!Supported || !ValidPath(path) || Path.GetDirectoryName(path) is not { Length: > 1 } p) return false;
        parent = p;
        name = Path.GetFileName(path);
        return true;
    }

    private static bool PrivateParent(BtrfsInfo info) => info.Owner == EffectiveUid() && !info.ReadOnly &&
        (info.Mode & 0x12) == 0; // no group/other writers who could swap a name between check and ioctl

    private static bool DirectChild(BtrfsInfo parent, BtrfsInfo child) => SameMount(parent, child) &&
        child.ParentTreeId == parent.TreeId && child.ParentDirectoryId == parent.Inode && OwnedRoot(child);

    internal static bool TryCreate(string destination, out BtrfsInfo created, BtrfsInfo? expectedVolume = null) =>
        Create(destination, null, expectedVolume, false, out created);

    internal static bool TrySnapshot(string source, string destination, bool readOnly, out BtrfsInfo created,
        BtrfsInfo? expectedSource = null)
    {
        created = default;
        using var fd = Open(source);
        if (fd == null || !ReadInfo(fd, out var current) || !OwnedRoot(current) ||
            expectedSource is { } expected && (!Matches(current, expected) || current.ReadOnly != expected.ReadOnly) ||
            !NoChildren(fd) || !Mount(current, source, out _)) return false;
        // Reject unsupported topology before creating a candidate we might not be able to
        // clear as an ordinary user (e.g. a foreign directory or an inode-2 remnant).
        if (!Walk(fd, current, WalkMode.Simple, default) || !IsSameRoot(source, current) ||
            !Create(destination, fd, current, readOnly, out var candidate)) return false;
        // ROOTREF covers nested subvolumes, not their empty inode-2 placeholders in a
        // snapshot or a new mount. Check the result itself before handing it to Store.
        if (NoChildren(fd) && IsSameRoot(source, current) && Mount(current, source, out _) &&
            IsSimpleTree(destination, candidate))
        {
            created = candidate;
            return true;
        }
        if (!TryDestroy(destination, candidate) && !TryClearAndRemove(destination, candidate))
            throw new IOException("Could not safely retire a rejected btrfs snapshot: " + destination);
        return false;
    }

    private static bool Create(string destination, SafeFileHandle? source, BtrfsInfo? expected, bool readOnly,
        out BtrfsInfo created)
    {
        created = default;
        if (!OwnedParent(destination, out string path, out string name)) return false;
        using var parent = Open(path);
        if (parent == null || !ReadInfo(parent, out var folder) || !PrivateParent(folder) ||
            expected is { } input && (!SameMount(input, folder) || source != null && input.TreeId == folder.TreeId) ||
            !Mount(folder, destination, out _)) return false;
        Span<byte> args = stackalloc byte[4096]; // ioctl_vol_args_v2: fd, transid, flags, unused[4], name
        args.Clear();
        if (source != null) WriteInt64LittleEndian(args, source.DangerousGetHandle().ToInt64());
        if (readOnly) WriteUInt64LittleEndian(args[16..], SubvolReadOnly);
        Utf8.GetBytes(name, args[56..]);
        bool ok = Control(parent, source == null ? SubvolCreateV2 : SnapCreateV2, args);
        GC.KeepAlive(source);
        if (!ok) return false; // including EEXIST: no ownership, never clean up by name
        using var child = Open(name, parent);
        if (!ReadInfo(child, out var actual) || !DirectChild(folder, actual) || actual.ReadOnly != readOnly ||
            actual.ParentUuid != (source == null ? Guid.Empty : expected!.Value.Uuid) ||
            !TryProbe(destination, out var verified) || !Matches(verified, actual) ||
            verified.ReadOnly != readOnly)
            throw new IOException($"Cannot verify the newly created btrfs subvolume '{destination}' " +
                $"(parent tree {folder.TreeId}/{folder.Inode}, mount {folder.MountId}/{folder.MountSequence}, " +
                $"opened {child != null}, child tree {actual.TreeId}/{actual.Inode}, " +
                $"parent reference {actual.ParentTreeId}/{actual.ParentDirectoryId}, owner {actual.Owner}, " +
                $"mount {actual.MountId}/{actual.MountSequence}, read-only {actual.ReadOnly}, " +
                $"source uuid {actual.ParentUuid}, id {actual.Uuid}, expected parent {expected?.Uuid}).");
        created = verified;
        return true;
    }

    internal static bool TrySetReadOnly(string path, BtrfsInfo expected, bool readOnly)
    {
        if (!OwnedParent(path, out string container, out string name)) return false;
        using var parent = Open(container);
        if (parent == null || !ReadInfo(parent, out var folder) || !PrivateParent(folder)) return false;
        using var fd = Open(name, parent);
        return fd != null && ReadInfo(fd, out var current) && Matches(current, expected) && DirectChild(folder, current) &&
            NoChildren(fd) && Mount(current, path, out _) && SetReadOnly(fd, current, readOnly) && IsSameRoot(path, current);
    }

    private static bool SetReadOnly(SafeFileHandle fd, BtrfsInfo current, bool readOnly)
    {
        if (current.ReadOnly == readOnly) return true;
        Span<byte> flags = stackalloc byte[8];
        WriteUInt64LittleEndian(flags, readOnly ? SubvolReadOnly : 0);
        return Control(fd, SubvolSetFlags, flags) && ReadInfo(fd, out var after) &&
            Matches(after, current) && after.ReadOnly == readOnly;
    }

    internal static bool TryDestroy(string path, BtrfsInfo expected) =>
        Retire(path, expected, direct: true, default);

    // Synchronous primitive for the Store's durable background reclaim queue. Cancellation
    // can leave a partially emptied tree, but never transfers ownership away from its UUID.
    internal static bool TryClearAndRemove(string path, BtrfsInfo expected, CancellationToken ct = default) =>
        Retire(path, expected, direct: false, ct);

    private static bool Retire(string path, BtrfsInfo expected, bool direct, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OwnedParent(path, out string container, out string name)) return false;
        using var parent = Open(container);
        if (parent == null || !ReadInfo(parent, out var folder) || !PrivateParent(folder)) return false;
        using var fd = Open(name, parent);
        if (fd == null || !ReadInfo(fd, out var current) || !Matches(current, expected) ||
            !DirectChild(folder, current) || !NoChildren(fd) || !Mount(current, path, out bool userRemoval)) return false;
        if (!direct)
        {
            if (!Walk(fd, current, WalkMode.Flat, ct) || !IsSameRoot(path, current) || !SetReadOnly(fd, current, false))
                return false;
            using var clear = Open(name, parent); // fresh directory stream starting at offset zero
            if (clear == null || !ReadInfo(clear, out var verified) || !Matches(verified, current) ||
                !Walk(clear, current, WalkMode.Delete, ct)) return false;
        }
        else if (!userRemoval && !HasAdmin()) return false;
        ct.ThrowIfCancellationRequested();
        using var check = Open(name, parent);
        if (!ReadInfo(check, out var last) || !Matches(last, current) || !IsSameRoot(path, current) ||
            !NoChildren(fd) || !Mount(current, path, out _)) return false;
        if (!direct) return UnlinkAt(parent, name, RemoveDirectory) == 0;
        // NEVER use SPEC_BY_ID: Linux may resolve it outside our parent (even outside
        // the mount). Give the kernel just one name relative to the held private parent.
        Span<byte> args = stackalloc byte[4096];
        args.Clear();
        Utf8.GetBytes(name, args[8..]); // ioctl_vol_args (v1)
        return Control(parent, SnapDestroy, args);
    }
}
