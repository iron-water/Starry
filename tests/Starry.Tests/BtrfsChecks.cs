using System.Runtime.InteropServices;
using Starry;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class BtrfsChecks
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("btrfs: " + message);
    }

    // No mount, shell, capability changes or volume-wide setup. A dedicated CI job supplies
    // an already writable btrfs fixture and sets STARRY_REQUIRE_BTRFS to disallow skips.
    internal static void Run(DirectoryInfo fixture, bool required = false)
    {
        ParserChecks();
        string root = fixture.FullName;
        string baseline = Path.Combine(root, "baseline");
        bool requiredSearch = Environment.GetEnvironmentVariable("STARRY_REQUIRE_TREE_SEARCH") == "1";
        required |= requiredSearch || Environment.GetEnvironmentVariable("STARRY_REQUIRE_BTRFS") == "1";
        if (!Btrfs.TryProbe(root, out var volume))
        {
            Check(!required, "required btrfs probe failed");
            Check(!Btrfs.TrySnapshot(root, baseline, true, out _) && !Directory.Exists(baseline),
                "unsupported filesystem cannot create a snapshot");
            Console.WriteLine("PASS btrfs parsers and unsupported fallback; SKIP native btrfs (fixture unavailable)");
            return;
        }
        Check(OperatingSystem.IsLinux() && !volume.IsRoot && volume.FileSystemId != Guid.Empty &&
            volume.MountId != 0 && volume.KernelVersion.Major > 0, "directory and filesystem probe");
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(root, owner);
        Check(Btrfs.IsSimpleTree(root, volume) && Btrfs.IsSimpleDirectory(root, volume) &&
            Btrfs.IsFlatDirectory(root, volume) && !Btrfs.IsFlatDirectory(root, volume with { Inode = 0 }) &&
            !Btrfs.TrySnapshot(root, baseline, true, out _) && !Directory.Exists(baseline),
            "ordinary directory can be imported but not snapshotted");
        Check(!Btrfs.TryCreate(baseline, out _, volume with { MountId = 0 }) && !Directory.Exists(baseline),
            "wrong mount cannot receive a subvolume");
        if (!Btrfs.TryCreate(baseline, out var source, volume))
        {
            Check(!required && !Directory.Exists(baseline), "required subvolume creation failed");
            Console.WriteLine("SKIP native btrfs: subvolume creation unavailable");
            return;
        }
        var owned = new Stack<(string Path, BtrfsInfo Info)>();
        owned.Push((baseline, source));
        try
        {
            File.SetUnixFileMode(baseline, owner);
            Check(source.IsRoot && source.Uuid != Guid.Empty && !source.ReadOnly && source.TreeId >= 256 &&
                source.FileSystemId == volume.FileSystemId && Btrfs.IsSameRoot(baseline, source), "new writable root");
            Check(!Btrfs.TryCreate(baseline, out _) && Btrfs.IsSameRoot(baseline, source), "never adopt pre-existing names");
            Check(!Btrfs.IsFlatDirectory(root, volume) && !Btrfs.IsSimpleDirectory(root, volume) &&
                !Btrfs.IsFlatDirectory(baseline, source) && !Btrfs.IsSimpleDirectory(baseline, source),
                "ordinary-directory guards never accept a subvolume or descend into one");
            string frozen = Path.Combine(root, "只读 candidate"), fork = Path.Combine(root, "fork");
            string payload = Path.Combine(baseline, "payload.bin");
            var bytes = new byte[128 * 1024 + 73];
            new Random(3405).NextBytes(bytes);
            File.WriteAllBytes(payload, bytes);
            Directory.CreateDirectory(Path.Combine(baseline, "empty"));
            Check(Btrfs.TryProbe(payload, out var file) && !file.IsRoot && file.FileSystemId == source.FileSystemId &&
                file.TreeId == source.TreeId, "regular file probe does not impersonate its subvolume root");
            Check(!Btrfs.TrySnapshot(baseline, frozen, true, out _, source with { MountId = 0 }) &&
                !Btrfs.TrySnapshot(baseline, frozen, true, out _, source with { Uuid = Guid.NewGuid() }),
                "remount or replacement refuses snapshot");
            Check(!Btrfs.TrySnapshot(baseline, Path.Combine(baseline, "recursive"), true, out _, source),
                "snapshot into same subvolume rejected");
            Check(Btrfs.TrySnapshot(baseline, frozen, true, out var candidate, source), "read-only snapshot");
            owned.Push((frozen, candidate));
            Check(candidate.ReadOnly && candidate.ParentUuid == source.Uuid && candidate.Uuid != source.Uuid &&
                candidate.Generation != 0 && Btrfs.IsSimpleTree(frozen, candidate), "frozen snapshot identity");
            try
            {
                using var writer = File.OpenWrite(Path.Combine(frozen, "payload.bin"));
                throw new InvalidOperationException("btrfs: read-only snapshot admitted a writer");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Check(!requiredSearch || candidate.CanTreeSearch, "required privileged search unavailable");
            bool searched = Btrfs.TryFindNew(frozen, candidate, 0, out var hints);
            Check(candidate.CanTreeSearch ? searched && hints.Contains(file.Inode) : !searched && hints.Length == 0,
                "privileged find-new extent hint or permission fallback");
            Check(!Btrfs.TryFindNew(baseline, source, 0, out _) &&
                !Btrfs.TryFindNew(frozen, candidate with { Generation = 0 }, 0, out _) &&
                !Btrfs.TryFindNew(frozen, candidate with { CanTreeSearch = false }, 0, out var denied) && denied.Length == 0,
                "never search a moving, stale or unprivileged candidate");
            Check(Btrfs.TrySnapshot(frozen, fork, false, out var writable, candidate), "writable fork");
            owned.Push((fork, writable));
            string slow = Path.Combine(root, "filewise");
            var copy = Trees.CloneDirectory(frozen, slow, new() { Mode = CloneMode.RequireBlockClone });
            Check(copy.ClonedBytes == bytes.Length && Directory.Exists(Path.Combine(fork, "empty")) &&
                File.ReadAllBytes(Path.Combine(fork, "payload.bin")).SequenceEqual(File.ReadAllBytes(Path.Combine(slow, "payload.bin"))),
                "snapshot equals per-file FICLONE across btrfs subvolumes");
            File.WriteAllText(Path.Combine(fork, "payload.bin"), "shorter");
            File.Delete(payload);
            Check(File.ReadAllBytes(Path.Combine(frozen, "payload.bin")).SequenceEqual(bytes), "isolation from both writable trees");
            Check(!Btrfs.TryDestroy(fork, source) && !Btrfs.TryClearAndRemove(fork, source) &&
                !Btrfs.TryDestroy(fork, writable with { FileSystemId = Guid.NewGuid() }) &&
                !Btrfs.TryClearAndRemove(fork, writable with { MountSequence = writable.MountSequence + 1 }) &&
                !Btrfs.TrySetReadOnly(fork, source, true) && Btrfs.IsSameRoot(fork, writable), "wrong identity never mutates a root");
            try
            {
                Btrfs.TryClearAndRemove(fork, writable, new CancellationToken(true));
                throw new InvalidOperationException("btrfs: cancellation ignored");
            }
            catch (OperationCanceledException) { }
            Check(File.ReadAllText(Path.Combine(fork, "payload.bin")) == "shorter", "cancellation before retirement preserves data");
            string outside = fixture.CreateSubdirectory("unrelated").FullName;
            string sentinel = Path.Combine(outside, "keep");
            File.WriteAllText(sentinel, "preserved");
            string link = Path.Combine(fork, "link");
            Directory.CreateSymbolicLink(link, outside);
            string rejected = Path.Combine(root, "rejected");
            Check(!Btrfs.TryCreate(Path.Combine(link, "foreign"), out _) && !Directory.Exists(Path.Combine(outside, "foreign")) &&
                !Btrfs.TryProbe(link, out _) && Btrfs.IsFlatTree(fork, writable) && !Btrfs.IsSimpleTree(fork, writable) &&
                !Btrfs.TrySnapshot(fork, rejected, true, out _, writable) && !Directory.Exists(rejected), "no symlink traversal or capture");
            var locked = Directory.CreateDirectory(Path.Combine(fork, "locked"));
            string readOnlyFile = Path.Combine(locked.FullName, "readme");
            File.WriteAllText(readOnlyFile, "x");
            File.SetUnixFileMode(readOnlyFile, UnixFileMode.UserRead);
            File.SetUnixFileMode(locked.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Check(Btrfs.TryInspect(fork, out var view) && view.Uuid == writable.Uuid &&
                Btrfs.TryInspect(locked.FullName, out var lockedDir) && Btrfs.IsSimpleDirectory(locked.FullName, lockedDir),
                "read-only regular file and directory are valid private entries");
            Check(Btrfs.TryClearAndRemove(fork, writable) && !Directory.Exists(fork) && File.ReadAllText(sentinel) == "preserved",
                "fd-relative slow deletion unlinks, never follows, a symlink");
            owned.Pop();
            string nested = Path.Combine(baseline, "nested");
            Check(Btrfs.TryCreate(nested, out var child), "nested fixture");
            owned.Push((nested, child));
            Check(!Btrfs.IsFlatTree(baseline, source) && !Btrfs.TrySnapshot(baseline, rejected, true, out _, source) &&
                !Btrfs.TryDestroy(baseline, source) && !Btrfs.TryClearAndRemove(baseline, source) &&
                Btrfs.IsSameRoot(nested, child) && !Directory.Exists(rejected), "never omit or recursively retire a nested subvolume");
            Check(Btrfs.TryClearAndRemove(nested, child), "empty rmdir");
            owned.Pop();
            File.WriteAllBytes(payload, bytes);
            string alias = Path.Combine(baseline, "alias");
            Check(Link(payload, alias) == 0 && !Btrfs.IsSimpleTree(baseline, source), "hard-link topology rejected");
            File.Delete(alias);
            Check(MkFifo(alias, 0x180) == 0 && !Btrfs.IsSimpleTree(baseline, source), "FIFO rejected without blocking");
            File.Delete(alias);
            Check(Btrfs.TrySetReadOnly(baseline, source, true) && Btrfs.TryProbe(baseline, out var sealedRoot) &&
                sealedRoot.ReadOnly && Btrfs.TrySetReadOnly(baseline, sealedRoot, false), "RO flags round trip");
            Check(Btrfs.TryClearAndRemove(frozen, candidate), "unprivileged read-only candidate cleanup");
            owned.Pop();
            bool fast = Btrfs.TryDestroy(baseline, source);
            Check(!(requiredSearch || source.UserSubvolRmAllowed) || fast, "authorized direct destruction");
            if (!fast) Check(Btrfs.TryClearAndRemove(baseline, source), "ordinary cleanup after denied direct destruction");
            owned.Pop();
            Check(!Directory.Exists(baseline), "retired name gone");
            File.CreateSymbolicLink(Path.Combine(slow, "link"), sentinel);
            Check(Btrfs.TryInspect(slow, out var plain) && !Btrfs.IsSimpleDirectory(slow, plain) &&
                Btrfs.IsFlatDirectory(slow, plain), "ordinary directory distinguishes safe unlink from strict import");
            Console.WriteLine($"PASS btrfs snapshot + filewise parity, isolation, rejection, reclaim (search={searched}, direct={fast})");
        }
        finally
        {
            while (owned.TryPop(out var entry))
                if (Btrfs.IsSameRoot(entry.Path, entry.Info) && !Btrfs.TryDestroy(entry.Path, entry.Info))
                    Check(Btrfs.TryClearAndRemove(entry.Path, entry.Info), "cleanup of " + entry.Path);
        }
    }

    private static void ParserChecks()
    {
        Check(Btrfs.ValidPath("/data/中文") && !Btrfs.ValidPath("/data/../x") && !Btrfs.ValidPath("/data/./x") &&
            !Btrfs.ValidPath("/data//x") && !Btrfs.ValidPath("relative") && !Btrfs.ValidPath("/a\0b") &&
            !Btrfs.ValidPath("/a\ud800") && !Btrfs.ValidPath("/" + new string('é', 128)), "strict Linux names and UTF-8 byte limit");
        const string mount = "23 12 0:1 / /data rw shared:1 - btrfs /dev/test rw,user_subvol_rm_allowed,subvol=/";
        const string other = "22 12 0:1 / /data/with\\040space/file ro - btrfs /dev/test ro";
        Check(Btrfs.ReadMount([other, mount], 23, "/data/with", out bool allowed) && allowed &&
            !Btrfs.ReadMount([mount, other], 23, "/data/with space", out _) &&
            !Btrfs.ReadMount([mount], 999, null, out _) && Btrfs.ReadMount([mount, other], 22, null, out bool wrong) && !wrong,
            "exact mount ID, option scope, escaped nested mount, component boundary");
        var min = new Btrfs.SearchKey(256, 0, 0);
        var ids = new List<ulong>();
        byte[] page = [.. Item(257, 1, 0, 5), .. Item(257, 108, 0, 4), .. Item(258, 108, 0, 5), .. Item(258, 108, 9, 9)];
        Check(Btrfs.CollectExtents(page, 4, 5, ref min, ids) && ids.SequenceEqual([258UL]) &&
            min == new Btrfs.SearchKey(258, 108, 10), "extent generation (not leaf transid), dedup, ordered continuation");
        Check(!Btrfs.CollectExtents(page, 4, 5, ref min, ids) &&
            !Btrfs.CollectExtents(Item(260, 108, 0, 6).AsSpan(0, 39), 1, 5, ref min, ids), "replayed or incomplete page rejected");
        Check(Btrfs.CollectExtents(Item(260, 255, ulong.MaxValue, 6), 1, 5, ref min, ids) &&
            min == new Btrfs.SearchKey(261, 0, 0), "136-bit key carry");

        static byte[] Item(ulong id, uint type, ulong offset, ulong gen)
        {
            var bytes = new byte[32 + 21];
            WriteUInt64LittleEndian(bytes, 100);
            WriteUInt64LittleEndian(bytes.AsSpan(8), id);
            WriteUInt64LittleEndian(bytes.AsSpan(16), offset);
            WriteUInt32LittleEndian(bytes.AsSpan(24), type);
            WriteUInt32LittleEndian(bytes.AsSpan(28), 21);
            WriteUInt64LittleEndian(bytes.AsSpan(32), gen);
            return bytes;
        }
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string alias);
    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MkFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
}
