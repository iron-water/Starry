using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Starry;

// st_dev is per subvolume. It is NOT an FS identity (siblings can be snapshotted), but
// it must stay constant while descending inside one subvolume. MountId catches bind mounts.
internal readonly record struct BtrfsInfo(Guid FileSystemId, Guid Uuid, Guid ParentUuid, ulong TreeId,
    ulong Generation, ulong MountId, bool IsRoot, bool ReadOnly, bool UserSubvolRmAllowed,
    bool HasSysAdmin, bool CanTreeSearch, Version KernelVersion)
{
    internal ulong MountSequence { get; init; }
    internal ulong Device { get; init; }
    internal ulong Inode { get; init; }
    internal uint Owner { get; init; }
    internal ushort Mode { get; init; }
    internal ulong ParentTreeId { get; init; }
    internal ulong ParentDirectoryId { get; init; }
}

internal static unsafe partial class Btrfs
{
    // Linux v6.12 include/uapi/linux/{btrfs.h,btrfs_tree.h,stat.h,openat2.h}.
    // Only these LP64 little-endian ABIs use the syscall numbers/layouts below.
    private const uint FsInfo = 0x8400941f, GetSubvolInfo = 0x81f8943c, GetRootRefs = 0xd000943d,
        SnapCreateV2 = 0x50009417, SubvolCreateV2 = 0x50009418, SnapDestroy = 0x5000940f,
        SubvolSetFlags = 0x4008941a, TreeSearchV2 = 0xc0709411;
    private const ulong RootReadOnly = 1, SubvolReadOnly = 2; // root_item.flags vs ioctl flags!
    private const int Directory = 0x4000, Regular = 0x8000, TypeMask = 0xf000, RemoveDirectory = 0x200;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static bool Supported => OperatingSystem.IsLinux() && BitConverter.IsLittleEndian &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    [DllImport("libc", EntryPoint = "syscall")]
    private static extern long OpenAt2(long syscall, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        ulong* how, nuint size);
    [DllImport("libc", EntryPoint = "syscall")]
    private static extern long GetDents64(long syscall, SafeFileHandle dir, byte* buffer, nuint bytes);
    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(SafeFileHandle dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int flags, uint mask, byte* buffer);
    [DllImport("libc", EntryPoint = "fstatfs")]
    private static extern int Fstatfs(SafeFileHandle fd, byte* stat);
    [DllImport("libc", EntryPoint = "ioctl")]
    private static extern int Ioctl(SafeFileHandle fd, nuint request, byte* data);
    [DllImport("libc", EntryPoint = "unlinkat")]
    private static extern int UnlinkAt(SafeFileHandle dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUid();
    [DllImport("libc", EntryPoint = "fchmod")]
    private static extern int ChangeMode(SafeFileHandle fd, uint mode);

    private static bool Control(SafeFileHandle fd, uint request, Span<byte> data)
    {
        if (data.Length < ((request >> 16) & 0x3fff)) return false; // _IOC_SIZE
        fixed (byte* bytes = data)
        {
            int rc = Ioctl(fd, request, bytes);
            // GET_SUBVOL_INFO can propagate the root-backref search's positive slot
            // result even after copying a valid record (Linux fs/btrfs/ioctl.c).
            // ReadInfo still validates identity; no other ioctl accepts this result.
            return rc == 0 || request == GetSubvolInfo && rc == 1;
        }
    }

    // No lossy encoding, dot segments or lexical normalization through a link. An absolute
    // path may reach the btrfs mount; all subsequent fd-relative opens forbid crossing mounts.
    internal static bool ValidPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Contains('\0')) return false;
        if (path == "/") return true;
        try
        {
            foreach (Range range in path.AsSpan(1).Split('/'))
            {
                var part = path.AsSpan(1)[range];
                if (part is "" or "." or ".." || Utf8.GetByteCount(part) > 255) return false;
            }
            return true;
        }
        catch (EncoderFallbackException) { return false; }
    }

    private static SafeFileHandle? Open(string path, SafeFileHandle? parent = null)
    {
        if (!Supported || (parent == null ? !ValidPath(path) : path is "" or "." or ".." || path.Contains('/')))
            return null;
        // O_CLOEXEC | O_DIRECTORY | O_NOFOLLOW. Do not fall back to path-based open on ENOSYS.
        ulong flags = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 0xb0000UL : 0x8c000UL;
        ulong* how = stackalloc ulong[3] { flags, 0, parent == null ? 6UL : 7UL }; // NO_SYMLINKS | NO_MAGICLINKS [| NO_XDEV]
        long fd = OpenAt2(437, parent?.DangerousGetHandle().ToInt32() ?? -100, path, how, 24);
        GC.KeepAlive(parent);
        return fd < 0 ? null : new SafeFileHandle((nint)fd, ownsHandle: true);
    }

    private readonly record struct Node(ulong Inode, ulong Device, ulong Mount, uint Owner, ushort Mode, uint Links)
    {
        internal int Type => Mode & TypeMask;
    }

    private static bool Stat(SafeFileHandle fd, string name, out Node node, bool unique = false)
    {
        node = default;
        uint mountMask = unique ? 0x4000U : 0x1000U;
        const uint fields = 0x10f; // STATX_INO | UID | NLINK | MODE | TYPE
        byte* raw = stackalloc byte[256];
        try
        {
            // AT_NO_AUTOMOUNT | AT_SYMLINK_NOFOLLOW | AT_EMPTY_PATH
            if (Statx(fd, name, 0x1900, fields | mountMask, raw) != 0) return false;
        }
        catch (EntryPointNotFoundException) { return false; }
        var data = new ReadOnlySpan<byte>(raw, 256);
        if ((ReadUInt32LittleEndian(data) & (fields | mountMask)) != (fields | mountMask)) return false;
        node = new(ReadUInt64LittleEndian(data[32..]), ReadUInt64LittleEndian(data[136..]),
            ReadUInt64LittleEndian(data[144..]), ReadUInt32LittleEndian(data[20..]),
            ReadUInt16LittleEndian(data[28..]), ReadUInt32LittleEndian(data[16..]));
        return node.Mount != 0 && node.Inode != 0;
    }

    private static bool ReadInfo(SafeFileHandle? fd, out BtrfsInfo info)
    {
        info = default;
        if (fd == null || !Stat(fd, "", out var node) || node.Type != Directory) return false;
        byte* stat = stackalloc byte[256];
        if (Fstatfs(fd, stat) != 0 || *(uint*)stat != 0x9123683e) return false;
        Span<byte> fs = stackalloc byte[1024];
        Span<byte> sub = stackalloc byte[504]; // btrfs_ioctl_get_subvol_info_args (LP64)
        fs.Clear();
        sub.Clear();
        if (!Control(fd, FsInfo, fs) || !Control(fd, GetSubvolInfo, sub)) return false;
        Guid fsid = new(fs.Slice(16, 16), bigEndian: true);
        ulong tree = ReadUInt64LittleEndian(sub);
        if (fsid == Guid.Empty || tree == 0) return false;
        info = new(fsid, new Guid(sub.Slice(296, 16), bigEndian: true), new Guid(sub.Slice(312, 16), bigEndian: true),
            tree, ReadUInt64LittleEndian(sub[280..]), node.Mount, node.Inode == 256,
            (ReadUInt64LittleEndian(sub[288..]) & RootReadOnly) != 0, false, false, false, Environment.OSVersion.Version)
        {
            MountSequence = Stat(fd, "", out var unique, unique: true) ? unique.Mount : 0,
            Device = node.Device, Inode = node.Inode, Owner = node.Owner, Mode = node.Mode,
            ParentTreeId = ReadUInt64LittleEndian(sub[264..]), ParentDirectoryId = ReadUInt64LittleEndian(sub[272..])
        };
        return true;
    }

    // GET_SUBVOL_ROOTREF is unprivileged. EOVERFLOW means *many* children, not no children.
    private static bool NoChildren(SafeFileHandle fd)
    {
        Span<byte> refs = stackalloc byte[4096];
        refs.Clear();
        return Control(fd, GetRootRefs, refs) && refs[4088] == 0;
    }

    private static bool HasAdmin()
    {
        try
        {
            foreach (string line in File.ReadLines("/proc/thread-self/status"))
                if (line.StartsWith("CapEff:", StringComparison.Ordinal))
                    return ulong.TryParse(line.AsSpan(7).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                        out ulong caps) && (caps & (1UL << 21)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    // A bind of even a single file below the source would silently disappear in a snapshot.
    // Match the descriptor's mount ID, never simply the longest textual prefix or /etc/mtab.
    internal static bool ReadMount(IEnumerable<string> lines, ulong id, string? rejectBelow, out bool userRemoval)
    {
        userRemoval = false;
        bool found = false;
        foreach (string line in lines)
        {
            string[] fields = line.Split(' ');
            if (fields.Length < 10 || !ulong.TryParse(fields[0], CultureInfo.InvariantCulture, out ulong current))
                return false;
            if (rejectBelow != null)
            {
                string point = fields[4].Replace("\\040", " ").Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");
                if (point.StartsWith(rejectBelow, StringComparison.Ordinal) &&
                    (point.Length == rejectBelow.Length || point[rejectBelow.Length] == '/')) return false;
            }
            if (id != current) continue;
            int sep = Array.IndexOf(fields, "-", 6);
            if (found || sep < 0 || sep + 3 >= fields.Length || fields[sep + 1] != "btrfs") return false;
            found = true;
            userRemoval = fields[sep + 3].Split(',').Contains("user_subvol_rm_allowed");
        }
        return found;
    }

    private static bool Mount(BtrfsInfo info, string? rejectBelow, out bool userRemoval)
    {
        try { return ReadMount(File.ReadLines("/proc/thread-self/mountinfo", Utf8), info.MountId, rejectBelow, out userRemoval); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            userRemoval = false;
            return false;
        }
    }
}
