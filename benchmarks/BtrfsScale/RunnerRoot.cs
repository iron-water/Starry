using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Starry;

// Only the loopback test runner can supply this shape. No mount, chown, sudo or caller-chosen
// output path. On any identity mismatch leave removal to its verified whole-image cleanup.
[SupportedOSPlatform("linux")]
internal sealed class RunnerRoot
{
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUid();

    [StructLayout(LayoutKind.Sequential)]
    private struct Passwd
    {
        internal nint Name, Password;
        internal uint Uid, Gid;
        internal nint Gecos, Home, Shell;
    }

    [DllImport("libc", EntryPoint = "getpwuid_r")]
    private static extern unsafe int GetPasswd(uint uid, out Passwd row, byte* buffer, nuint length, out nint result);

    [DllImport("libc", EntryPoint = "realpath")]
    private static extern unsafe nint RealPath(nint path, byte* resolved);

    // The launcher redirects HOME into the disposable root. Resolve the account independently,
    // as the launcher does with getent passwd and realpath, before reading the runner marker.
    private static unsafe string AccountHome(uint uid)
    {
        byte* buffer = stackalloc byte[32 * 1024];
        byte* resolved = stackalloc byte[4096]; // Linux PATH_MAX
        if (GetPasswd(uid, out var row, buffer, 32 * 1024, out var result) == 0 && result != 0 &&
            row.Uid == uid && row.Home != 0 && RealPath(row.Home, resolved) != 0 &&
            Marshal.PtrToStringUTF8((nint)resolved) is { Length: > 1 } home && Btrfs.ValidPath(home)) return home;
        throw new IOException("Could not resolve the canonical home directory of the current uid.");
    }

    private readonly string mount;
    private readonly BtrfsInfo root;
    internal readonly BtrfsInfo Volume;
    internal readonly string PathName;

    internal RunnerRoot(string[] args)
    {
        uint uid = EffectiveUid();
        if (uid == 0 || args is not ["--btrfs", var path] || !Btrfs.ValidPath(path) || Path.GetFileName(path) != "mnt" ||
            Path.GetDirectoryName(path) is not { } sandbox || !Regex.IsMatch(Path.GetFileName(sandbox), @"\Aff-grand-[0-9a-f]{32}\z") ||
            Path.GetDirectoryName(sandbox) != AccountHome(uid))
            throw new ArgumentException("Use Run-BtrfsTests.sh --projects benchmarks/BtrfsScale.");
        mount = path;
        string marker = Path.Combine(sandbox, ".ff-grand-identity");
        Trees.NoLinks(marker);
        if (Directory.GetCurrentDirectory() != sandbox || Environment.GetEnvironmentVariable("HOME") != Path.Combine(sandbox, "home") ||
            File.GetUnixFileMode(sandbox) != (UnixFileMode)0x1c0 || File.GetUnixFileMode(marker) != (UnixFileMode)0x180 ||
            new FileInfo(marker).Length is <= 0 or > 4096)
            throw new IOException("Expected an unprivileged invocation from the runner's private directory.");
        var lines = File.ReadAllLines(marker);
        if (!lines.Contains("module=starry-btrfs") || !lines.Contains("root=" + sandbox) || !lines.Contains("uid=" + uid) ||
            !lines.Contains("guid=" + Path.GetFileName(sandbox)["ff-grand-".Length..]))
            throw new IOException("Runner identity mismatch.");
        if (!Btrfs.TryProbe(path, out Volume) || !Volume.IsRoot || Volume.TreeId != 5 || Volume.Owner != uid ||
            Volume.ReadOnly || Volume.HasSysAdmin || !Trees.Probe(path).Has(VolumeFeatures.TreeSnapshot | VolumeFeatures.FileClone))
            throw new IOException("A private writable top-level btrfs mount with snapshot and file-clone support is required.");
        VerifyMount();
        PathName = Path.Combine(path, "starry-scale-" + Guid.NewGuid().ToString("N"));
        Native.NewDirectory(PathName); // exclusive mkdir; never adopt an existing path
        root = Inspect(PathName);
        if (root.IsRoot || root.TreeId != Volume.TreeId || (root.Mode & 0x1ff) != 0x1c0)
            throw new IOException("Expected a new private (0700) benchmark directory.");
    }

    private void VerifyMount()
    {
        if (!Btrfs.TryInspect(mount, out var now) || !SameVolume(now) || !now.IsRoot || now.TreeId != Volume.TreeId)
            throw new IOException("Benchmark mount changed.");
        var rows = File.ReadLines("/proc/self/mountinfo").Select(line => line.Split(' ')).ToArray();
        var escaped = mount.Replace("\\", "\\134").Replace(" ", "\\040").Replace("\t", "\\011").Replace("\n", "\\012");
        var entry = rows.Single(row => row[4] == escaped);
        int sep = Array.IndexOf(entry, "-");
        if (entry[0] != Volume.MountId.ToString() || entry[3] != "/" || sep < 6 || entry[sep + 1] != "btrfs" ||
            !Regex.IsMatch(entry[sep + 2], @"\A/dev/loop[0-9]+\z") ||
            rows.Any(row => row[4].StartsWith(escaped + "/", StringComparison.Ordinal)))
            throw new IOException("Not the isolated btrfs loop mount.");
    }

    private bool SameVolume(BtrfsInfo info) => info.MountId == Volume.MountId && info.MountSequence == Volume.MountSequence &&
        info.FileSystemId == Volume.FileSystemId && info.Owner == Volume.Owner;

    internal BtrfsInfo Inspect(string path)
    {
        if ((path == PathName || path.StartsWith(PathName + "/", StringComparison.Ordinal)) &&
            Btrfs.TryInspect(path, out var info) && SameVolume(info)) return info;
        throw new IOException("Unverified benchmark path: " + path);
    }

    internal void CheckRoot()
    {
        VerifyMount();
        var now = Inspect(PathName);
        if (now.Inode != root.Inode || now.TreeId != root.TreeId || now.Mode != root.Mode)
            throw new IOException("Benchmark directory changed.");
    }

    internal void RemoveOrdinary(string path, BtrfsInfo expected)
    {
        CheckRoot();
        var now = Inspect(path);
        if (now.IsRoot || now.TreeId != root.TreeId || now.Inode != expected.Inode || !Btrfs.IsSimpleDirectory(path, expected))
            throw new IOException("Refusing cleanup of an unverified tree: " + path);
        Trees.DeleteDirectory(path);
        RequireAbsent(path);
    }

    internal static void RequireAbsent(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        throw new IOException("Expected removal of " + path);
    }
}
