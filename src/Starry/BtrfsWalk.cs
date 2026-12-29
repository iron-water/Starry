using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Starry;

internal static partial class Btrfs
{
    internal static bool IsFlatDirectory(string path, BtrfsInfo expected, CancellationToken ct = default) =>
        !expected.IsRoot && CheckTree(path, expected, WalkMode.Flat, ct);

    internal static bool IsSimpleDirectory(string path, BtrfsInfo expected, CancellationToken ct = default) =>
        !expected.IsRoot && CheckTree(path, expected, WalkMode.Simple, ct);

    internal static bool IsFlatTree(string path, BtrfsInfo expected, CancellationToken ct = default) =>
        expected.IsRoot && CheckTree(path, expected, WalkMode.Flat, ct);

    internal static bool IsSimpleTree(string path, BtrfsInfo expected, CancellationToken ct = default) =>
        CheckTree(path, expected, WalkMode.Simple, ct);

    private static bool CheckTree(string path, BtrfsInfo expected, WalkMode mode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var fd = Open(path);
        if (fd == null || !ReadInfo(fd, out var root) || root.IsRoot != expected.IsRoot) return false;
        if (!root.IsRoot)
        {
            // Baseline import can start below the root. Other subvolumes elsewhere in
            // this tree are unrelated. Check just the requested subtree and its mount.
            return root.Inode != 2 && root.Owner == EffectiveUid() && SameDirectory(root, expected) &&
                Mount(root, path, out _) && Walk(fd, root, mode, ct) &&
                TryInspect(path, out var now) && SameDirectory(now, root) && Mount(now, path, out _);
        }
        return Matches(root, expected) && NoChildren(fd) && Mount(root, path, out _) &&
            Walk(fd, root, mode, ct) && IsSameRoot(path, root);
    }

    private enum WalkMode { Flat, Simple, Delete }

    // Never enumerate through a pathname after checking it. Use getdents64 + statx(AT_SYMLINK_NOFOLLOW)
    // on the same fd and recheck the descriptor before descending. A mount over a regular file
    // matters just as much as a mount over a directory. All unknowns abandon the fast path.
    private static unsafe bool Walk(SafeFileHandle fd, BtrfsInfo root, WalkMode mode, CancellationToken ct, int depth = 0)
    {
        if (depth >= 256) return false;
        if (mode == WalkMode.Delete)
        {
            // Only the already verified and retired directory fd, never a file/link or
            // an inherited path. A snapshot may contain legitimate mode-0555 directories.
            const uint ownerOnly = 0x1c0; // 0700
            if (!Stat(fd, "", out var dir) || dir.Type != Directory || dir.Device != root.Device ||
                dir.Mount != root.MountId || dir.Owner != root.Owner ||
                (dir.Mode & ownerOnly) != ownerOnly && ChangeMode(fd, ownerOnly) != 0) return false;
        }
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long n;
                fixed (byte* p = buffer)
                    n = GetDents64(RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 217 : 61, fd, p,
                        (nuint)buffer.Length);
                if (n == 0) return true;
                if (n < 0 || n > buffer.Length) return false;
                var entries = buffer.AsSpan(0, (int)n);
                while (!entries.IsEmpty)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entries.Length < 20) return false;
                    int bytes = ReadUInt16LittleEndian(entries[16..]);
                    if (bytes < 20 || bytes > entries.Length) return false;
                    var nameBytes = entries[19..bytes];
                    entries = entries[bytes..];
                    int end = nameBytes.IndexOf((byte)0);
                    if (end is <= 0 or > 255 || nameBytes[..end].Contains((byte)'/')) return false;
                    string name = Utf8.GetString(nameBytes[..end]);
                    if (name is "." or "..") continue;
                    if (!Stat(fd, name, out var entry) || entry.Mount != root.MountId || entry.Device != root.Device)
                        return false;
                    if (entry.Type == Directory)
                    {
                        // 256: nested root; 2: empty stand-in for a nested root in a snapshot.
                        if (entry.Inode is 256 or 2 || entry.Owner != root.Owner) return false;
                        using var child = Open(name, fd);
                        if (child == null || !Stat(child, "", out var opened) || entry != opened ||
                            !Walk(child, root, mode, ct, depth + 1)) return false;
                    }
                    else if (mode == WalkMode.Simple && (entry.Type != Regular || entry.Links != 1)) return false;
                    if (mode != WalkMode.Delete) continue;
                    // Links are removed as leaf names, never opened. In particular no chmod
                    // on a possibly hard-linked file with another name outside the workspace.
                    if (!Stat(fd, name, out var last) || entry.Inode != last.Inode || entry.Device != last.Device ||
                        entry.Mount != last.Mount || entry.Type != last.Type ||
                        UnlinkAt(fd, name, entry.Type == Directory ? RemoveDirectory : 0) != 0) return false;
                }
            }
        }
        catch (DecoderFallbackException) { return false; }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
