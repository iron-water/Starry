using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Starry;

// Btrfs.TrySnapshot walks both trees. Timing that API would not isolate the actual ioctl.
// Keep the benchmark-only ABI surface to a no-follow directory open and a single create.
[SupportedOSPlatform("linux")]
internal static unsafe class RawSnapshot
{
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long OpenAt2(long syscall, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ulong* how, nuint size);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int Ioctl(int fd, nuint op, byte* args);

    private static SafeFileHandle OpenDirectory(string path)
    {
        // O_CLOEXEC | O_DIRECTORY | O_NOFOLLOW; RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS.
        ulong flags = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 0xb0000,
            Architecture.Arm64 => 0x8c000,
            _ => throw new PlatformNotSupportedException()
        };
        ulong* how = stackalloc ulong[3] { flags, 0, 6 };
        long fd = OpenAt2(437, -100, path, how, 24);
        if (fd < 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "openat2: " + path);
        return new((nint)fd, ownsHandle: true);
    }

    internal static (BtrfsInfo Child, double IoctlMs) Create(RunnerRoot runner, string source, BtrfsInfo basis,
        string parent, string destination)
    {
        var container = runner.Inspect(parent);
        string leaf = Path.GetFileName(destination);
        if (parent != Path.GetDirectoryName(destination) || !Guid.TryParseExact(leaf, "N", out _) ||
            container.IsRoot || (container.Mode & 0x1ff) != 0x1c0 || !basis.ReadOnly || !Btrfs.IsSimpleTree(source, basis))
            throw new IOException("Expected a private ordinary parent and a flat, sealed subvolume.");
        using var input = OpenDirectory(source);
        using var output = OpenDirectory(parent);
        if (!Btrfs.IsSameRoot(source, basis) || !runner.Inspect(source).ReadOnly || runner.Inspect(parent).Inode != container.Inode)
            throw new IOException("Source or destination changed before snapshot creation.");
        // include/uapi/linux/btrfs.h: btrfs_ioctl_vol_args_v2, writable, zero flags.
        Span<byte> args = stackalloc byte[4096];
        args.Clear();
        BinaryPrimitives.WriteInt64LittleEndian(args, input.DangerousGetHandle().ToInt64());
        Encoding.ASCII.GetBytes(leaf, args[56..]);
        int fd = output.DangerousGetHandle().ToInt32();
        double elapsed;
        fixed (byte* data = args)
        {
            long begin = Stopwatch.GetTimestamp();
            int status = Ioctl(fd, 0x50009417, data); // BTRFS_IOC_SNAP_CREATE_V2
            elapsed = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            if (status != 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "BTRFS_IOC_SNAP_CREATE_V2");
        }
        GC.KeepAlive(input);
        GC.KeepAlive(output);
        var child = runner.Inspect(destination);
        if (!child.IsRoot || child.ReadOnly || child.Uuid == Guid.Empty || child.Uuid == basis.Uuid ||
            child.ParentUuid != basis.Uuid || child.ParentDirectoryId != container.Inode || child.ParentTreeId != container.TreeId ||
            !Btrfs.IsSameRoot(source, basis) || !Btrfs.IsSameRoot(destination, child))
            throw new IOException("Unverified ioctl result; refusing to delete it by name.");
        return (child, elapsed);
    }

    internal static string Retire(string path, BtrfsInfo identity)
    {
        if (Btrfs.TryDestroy(path, identity)) return "subvolume-destroy";
        if (Btrfs.TryClearAndRemove(path, identity)) return "clear-rmdir";
        throw new IOException("Raw snapshot was not retired: " + path);
    }
}
