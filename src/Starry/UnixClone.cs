using System.ComponentModel;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Starry;

// Native copy-on-write for regular files on Linux (FICLONE) and macOS (clonefile).
// Folder scheduling and the generation store's range edits keep their existing paths; the
// per-file copy path upgrades automatically once the volume probe reports a capable filesystem.
public static partial class Trees
{
    // EPERM, EINTR, EACCES, EEXIST, EXDEV, EINVAL, ENOTTY, ETXTBSY and EROFS share values across
    // Linux and Darwin; ENOTSUP and ENOSYS do not, so those are spelled per platform below.
    private const int UnixEperm = 1, UnixEintr = 4, UnixEacces = 13, UnixEexist = 17, UnixExdev = 18,
        UnixEinval = 22, UnixEnotty = 25, UnixEtxtbsy = 26, UnixErofs = 30,
        LinuxEnosys = 38, DarwinEnotsup = 45, DarwinEnosys = 78, LinuxEopnotsupp = 95, DarwinEopnotsupp = 102;

    private static VolumeCapabilities ProbeLinux(string path)
    {
        if (!Native.TryGetLinuxStatFs(path, out ulong magic, out long blockSize, out long fragmentSize,
                out ulong fsid, out int errno))
            return new(null, null, 0, false, null, new Win32Exception(errno).Message);

        string fileSystem = LinuxFileSystemName(magic);
        long reported = fragmentSize > 0 ? fragmentSize : blockSize;
        uint cluster = reported > 0 && reported <= uint.MaxValue ? (uint)reported : 0;
        string? volumeId = Native.TryGetLinuxDeviceId(path, out ulong device) && device != 0
            ? $"linux:{fileSystem}:{device:x}"
            : fsid != 0 ? $"linux:{fileSystem}:fsid:{fsid:x}" : null;
        var features = VolumeFeatures.None;
        if (magic == 0x9123683E)
        {
            // A btrfs subvolume has its own st_dev. FICLONE can cross subvolumes on one filesystem;
            // the filesystem UUID, not the subvolume ID or its generation, identifies that pair.
            if (Btrfs.TryProbe(path, out var info))
            {
                if (info.FileSystemId != Guid.Empty) volumeId = $"linux:{fileSystem}:{info.FileSystemId:N}";
                // An ordinary store directory can host subvolumes. Only the snapshot operation
                // can prove the particular source is a root, owned and free of nested mounts.
                features |= VolumeFeatures.ChangeStamp | VolumeFeatures.TreeSnapshot;
                if (info.CanTreeSearch) features |= VolumeFeatures.ChangeJournal;
            }
        }
        string? reason = cluster == 0 ? "The volume reports no usable block size."
            : volumeId == null ? "Cannot establish the volume identity."
            : !IsLinuxCopyOnWriteFileSystem(magic) ? $"The volume uses {fileSystem}, which does not support FICLONE."
            : null;
        if (reason == null && magic == 0x58465342)
        {
            if (!Native.TryGetXfsReflink(path, out bool reflink)) reason = "Cannot verify the XFS reflink setting.";
            else if (!reflink) reason = "The XFS volume was created without reflink support.";
        }
        if (reason == null) features |= VolumeFeatures.FileClone | VolumeFeatures.RangeClone;
        return new(fileSystem, volumeId, cluster, reason == null, null, reason) { Features = features };
    }

    private static VolumeCapabilities ProbeDarwin(string path)
    {
        if (!Native.TryGetDarwinStatFs(path, out uint blockSize, out string fileSystem, out string mountPoint,
                out string mountFrom, out int errno))
            return new(null, null, 0, false, null, new Win32Exception(errno).Message);

        return DarwinCapabilities(blockSize, fileSystem, mountPoint, mountFrom);
    }

    // This classifies only the existing per-file clonefile path. APFS alone is not evidence
    // for range clones or a safe recursive copyfile operation on an immutable generation.
    internal static VolumeCapabilities DarwinCapabilities(uint blockSize, string fileSystem, string mountPoint, string mountFrom)
    {
        string name = string.IsNullOrEmpty(fileSystem) ? "unknown" : fileSystem;
        string? volumeId = mountFrom.Length > 0 ? "darwin:" + mountFrom : mountPoint.Length > 0 ? "darwin:" + mountPoint : null;
        bool supported = volumeId != null && string.Equals(name, "apfs", StringComparison.OrdinalIgnoreCase) && blockSize > 0;
        string? reason = supported ? null
            : volumeId == null ? "Cannot establish the volume identity."
            : blockSize == 0 ? "The volume reports no usable block size."
            : $"The volume uses {name}, which does not support clonefile.";
        return new(name, volumeId, blockSize, supported, null, reason);
    }

    private static bool IsLinuxCopyOnWriteFileSystem(ulong magic) =>
        magic is 0x9123683E or 0x58465342 or 0xCA451A4E or 0x7461636F; // btrfs, xfs, bcachefs, ocfs2

    private static string LinuxFileSystemName(ulong magic) => magic switch
    {
        0x9123683E => "btrfs",
        0x58465342 => "xfs",
        0xCA451A4E => "bcachefs",
        0x7461636F => "ocfs2",
        0xEF53 => "ext4",
        0x01021994 => "tmpfs",
        0x794C7630 => "overlay",
        0x65735546 => "fuse",
        0x6969 => "nfs",
        0xFF534D42 => "cifs",
        0xFE534D42 => "smb3",
        0x2FC12FC1 => "zfs",
        0x52654973 => "reiserfs",
        0x3153464A => "jfs",
        0xF2F52010 => "f2fs",
        0xE0F5E1E2 => "erofs",
        0x2011BAB0 => "exfat",
        0x4D44 => "vfat",
        0x5346544E => "ntfs",
        0x15013346 => "udf",
        0x9660 => "iso9660",
        0x3434 => "nilfs2",
        0x01021997 => "9p",
        0x00C36400 => "ceph",
        0x24051905 => "ubifs",
        0x4244 => "hfs",
        0x482B => "hfsplus",
        0x9FA0 => "proc",
        0x62656572 => "sysfs",
        0x1CD1 => "devpts",
        0x0187 => "autofs",
        0x64626720 => "debugfs",
        0x74726163 => "tracefs",
        0x73636673 => "securityfs",
        0x858458F6 => "ramfs",
        0x958458F6 => "hugetlbfs",
        _ => "unknown"
    };

    [UnsupportedOSPlatform("windows")]
    private static CloneReport CopyFileLinux(string src, string dest, DateTime lastWriteUtc,
        CloneOptions options, uint cluster, byte[]? workerBuffer, Meter? meter, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        // Linux FICLONE accepts an entire nonempty file, including an inline extent.
        // A successful clone need not imply physically shared bytes. Auto keeps the
        // existing small-file policy; a caller-specified cutoff is always respected.
        long threshold = options.Mode == CloneMode.RequireBlockClone
            ? options.SmallFileBytes : Math.Max((long)cluster, options.SmallFileBytes);
        using var input = File.OpenHandle(src, FileMode.Open, FileAccess.Read, FileShare.Read);
        long size = RandomAccess.GetLength(input);
        SafeFileHandle output;
        using (meter?.Time(Phase.Creation))
            output = File.OpenHandle(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using (output)
            {
                if (size >= threshold && size > 0)
                {
                    bool cloned;
                    int errno;
                    using (meter?.Time(Phase.BlockClone))
                        cloned = Native.TryCloneFileLinux(input, output, out errno);
                    if (cloned)
                    {
                        // FICLONE includes the unaligned tail. Never publish a truncated result.
                        if (RandomAccess.GetLength(output) != size)
                            throw new IOException("The source file changed while it was being cloned.");
                        using (meter?.Time(Phase.Timestamps))
                        {
                            if (options.PreserveTimestamps) File.SetLastWriteTimeUtc(output, lastWriteUtc);
                            File.SetUnixFileMode(output, File.GetUnixFileMode(input));
                        }
                        return new(1, 0, 0, size, 0, 0);
                    }
                    if (options.Mode == CloneMode.RequireBlockClone || !IsLinuxCloneFallback(errno))
                        throw CloneFailure(errno, src, dest, linux: true);
                    // Keep both original handles. Drop any partial mapping before restarting at
                    // byte zero, without a delete/reopen race or another source path lookup.
                    RandomAccess.SetLength(output, 0);
                }
                return CopyPortableContents(input, output, size, lastWriteUtc, options, workerBuffer, meter, ct);
            }
        }
        catch
        {
            try { File.Delete(dest); } catch { }
            throw;
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static CloneReport CopyFileDarwin(string src, string dest, DateTime lastWriteUtc,
        CloneOptions options, uint cluster, byte[]? workerBuffer, Meter? meter, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        long threshold = Math.Max((long)cluster, options.SmallFileBytes);
        long size = new FileInfo(src).Length;
        if (size == 0 || size < threshold)
            return CopyFilePhysicalPortable(src, dest, lastWriteUtc, options, workerBuffer, meter, ct);

        UnixFileMode mode = File.GetUnixFileMode(src);
        bool cloned;
        int errno;
        using (meter?.Time(Phase.BlockClone))
            cloned = Native.TryCloneFileDarwin(src, dest, out errno);
        if (!cloned)
        {
            if (options.Mode == CloneMode.RequireBlockClone || !IsDarwinCloneFallback(errno))
                throw CloneFailure(errno, src, dest, linux: false);
            // clonefile failed; no destination belongs to us. Physical copy still uses CreateNew.
            return CopyFilePhysicalPortable(src, dest, lastWriteUtc, options, workerBuffer, meter, ct);
        }
        try
        {
            using (meter?.Time(Phase.Timestamps))
            {
                // clonefile copies the source metadata; honor PreserveTimestamps=false and the portable
                // path's mode/ownership contract explicitly instead of trusting version differences.
                File.SetLastWriteTimeUtc(dest, options.PreserveTimestamps ? lastWriteUtc : DateTime.UtcNow);
                File.SetUnixFileMode(dest, mode);
            }
            if (new FileInfo(dest).Length != size)
                throw new IOException("The source file changed while it was being cloned.");
            return new(1, 0, 0, size, 0, 0);
        }
        catch
        {
            try { File.Delete(dest); } catch { }
            throw;
        }
    }

    internal static bool IsLinuxCloneFallback(int errno) =>
        errno is UnixEperm or UnixEacces or UnixEintr or UnixExdev or UnixEinval or UnixEnotty or UnixEtxtbsy or LinuxEnosys or LinuxEopnotsupp;

    private static bool IsDarwinCloneFallback(int errno) =>
        errno is UnixEperm or UnixEacces or UnixEintr or UnixExdev or UnixEinval or UnixEnotty or DarwinEnotsup or DarwinEnosys or DarwinEopnotsupp;

    internal static Exception CloneFailure(int errno, string source, string destination, bool linux)
    {
        string detail = new Win32Exception(errno).Message;
        string message = $"Cannot clone '{source}' to '{destination}': {detail} (errno {errno}).";
        if (errno == UnixEexist) return new IOException(message, new Win32Exception(errno));
        if (errno is UnixEperm or UnixEacces or UnixErofs)
            return new UnauthorizedAccessException(message, new Win32Exception(errno));
        if (linux
            ? errno is UnixExdev or UnixEinval or UnixEnotty or UnixEtxtbsy or LinuxEnosys or LinuxEopnotsupp
            : errno is UnixExdev or UnixEinval or UnixEnotty or DarwinEnotsup or DarwinEnosys or DarwinEopnotsupp)
            return new NotSupportedException(message, new Win32Exception(errno));
        return new IOException(message, new Win32Exception(errno));
    }
}
