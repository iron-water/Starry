using Starry;
using Starry.Store;

internal static class BtrfsStoreChecks
{
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("btrfs store: " + label);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    public static void Run(string root, bool required = false)
    {
        Directory.CreateDirectory(root);
        bool native = OperatingSystem.IsLinux() && Trees.Probe(root).Has(VolumeFeatures.TreeSnapshot);
        if (required && !native)
            throw new InvalidOperationException($"--btrfs requires Linux tree snapshot support in the test directory '{root}'.");
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "empty"));
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "small"), "before");
        File.WriteAllText(Path.Combine(source, "remove"), "gone");
        byte[] data = new byte[(1 << 20) + 37];
        new Random(17).NextBytes(data);
        File.WriteAllBytes(Path.Combine(source, "sub", "large"), data);
        string db = Path.Combine(root, "db");
        var options = new StoreOptions { UseTreeSnapshots = true, ManualReclaimDrain = true, TrustMetadataOnRescan = native };
        var store = SnapshotStore.Open(db, options);
        if (native && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(Path.Combine(source, "small"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var initial = store.Initialize("main", source);
        string GenerationFiles(GenerationId id) => Path.Combine(store.Generation(id), "files");
        bool IsSnapshot(GenerationId id) => Btrfs.TryProbe(GenerationFiles(id), out var info) && info.IsRoot && info.ReadOnly &&
            store.ReadRevision(id).RootId == info.Uuid;
        try
        {
            if (native) Check(IsSnapshot(initial), "Initialize sealed an ordinary directory as a read-only subvolume");
            string path = Path.Combine(root, "work");
            using var work = store.Fork("main", path);
            Check(!native || Btrfs.TryProbe(path, out var created) && created.IsRoot && !created.ReadOnly &&
                created.ParentUuid == store.ReadRevision(initial).RootId && created.Uuid == work.InitialBinding.Identity,
                "writable fork has the sealed generation as its parent and a distinct lease identity");
            Check(!native || !Btrfs.TryProbe(source, out var input) || !input.IsRoot, "source was not replaced");
            var perFile = SnapshotStore.Open(db, options with
            {
                UseTreeSnapshots = false,
                CollectTimings = true,
                CloneOptions = new() { Mode = native ? CloneMode.RequireBlockClone : CloneMode.Auto }
            });
            using (var baseline = perFile.Fork(initial, Path.Combine(root, "per-file")))
            {
                Check(!Btrfs.TryProbe(baseline.Root, out var plain) || !plain.IsRoot, "forced per-file baseline");
                Compare(source, baseline.Root);
                Compare(baseline.Root, path);
                if (native) Check(perFile.TakeTimings().Any(t => t.Phase == StorePhase.Apply && t.ClonedBytes >= data.Length),
                    "per-file control used FICLONE for the large payload");
                baseline.Destroy();
            }
            string small = Path.Combine(path, "small");
            var stamp = File.GetLastWriteTimeUtc(small);
            File.WriteAllText(small, "after!");
            File.SetLastWriteTimeUtc(small, stamp);
            File.Delete(Path.Combine(path, "remove"));
            string moved = Path.Combine(path, "sub", "moved");
            File.Move(Path.Combine(path, "sub", "large"), moved);
            using (var output = File.OpenWrite(moved)) output.SetLength(4_097);
            var result = work.Checkpoint();
            Check(result.ChangedPaths == 4 && File.ReadAllText(Path.Combine(GenerationFiles(initial), "small")) == "before",
                "same-metadata edit, delete, rename and truncate leave the previous generation intact");
            if (native) Check(IsSnapshot(result.Id) && !result.Incremental && result.ReusedHashes == 0 && result.HashedFiles == 2,
                "even a matching stamp or empty tree search cannot suppress full hashing");
            using (var frozen = store.Fork(result.Id, Path.Combine(root, "frozen")))
            using (var plain = perFile.Fork(result.Id, Path.Combine(root, "compare")))
            {
                Compare(path, frozen.Root);
                Compare(path, plain.Root);
                frozen.Destroy();
                plain.Destroy();
            }
            Check(store.Publish(work, "main", initial).Published, "publish");
            if (native)
            {
                NativeChecks(root, options, store, work, result.Id);
                CorruptionChecks(root, options, source);
            }
            else work.Destroy();
            Check(store.DrainReclaimsAsync().GetAwaiter().GetResult().Count == 0, "drain");
            Check(perFile.CheckIntegrity().Healthy, "reopen with snapshots disabled");
            var backup = Path.Combine(root, "backup");
            store.BackupTo(backup);
            var restored = Path.Combine(root, "restored");
            LocalBackup.Restore(backup, null, restored);
            var reopened = SnapshotStore.Open(restored, options);
            Check(reopened.Head("main") == result.Id && reopened.CheckIntegrity().Healthy, "portable backup and restore");
            using (var recovered = reopened.Fork(result.Id, Path.Combine(root, "recovered")))
            {
                Check(File.ReadAllText(Path.Combine(recovered.Root, "small")) == "after!", "restored payload");
                recovered.Destroy();
            }
            var gc = store.CollectGarbage(new() { KeepLast = 1 });
            Check(gc.Complete && store.CheckIntegrity().Healthy && (!native || !Directory.Exists(GenerationFiles(initial))),
                "retained manifest can release an expired read-only tree");
            Console.WriteLine(native ? "PASS btrfs Store snapshots and fallback" : "PASS Store snapshot capability fallback");
        }
        finally
        {
            // No mount management. Clean up only the test store's own named roots.
            if (store.TryHead("main", out var head)) store.DeleteBranch("main", head);
            store.CollectGarbage(new() { KeepClosedWorkspaces = false });
            Check(store.DrainReclaimsAsync().GetAwaiter().GetResult().Count == 0, "final drain");
        }
    }

    private static void NativeChecks(string root, StoreOptions options, SnapshotStore store, Workspace work, GenerationId tip)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var path = work.Root;
        string shared = Directory.CreateDirectory(Path.Combine(root, "shared-parent")).FullName;
        File.SetUnixFileMode(shared, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupWrite);
        using (var restricted = store.Fork(tip, Path.Combine(shared, "restricted")))
        {
            Check(Btrfs.TryInspect(restricted.Root, out var ordinary) && !ordinary.IsRoot,
                "a parent writable by another principal forces the per-file path");
            Compare(path, restricted.Root);
            restricted.Destroy();
        }
        string saved = Path.Combine(root, "saved");
        Directory.Move(path, saved);
        Directory.CreateDirectory(path);
        string sentinel = Path.Combine(path, "untouched");
        File.WriteAllText(sentinel, "keep");
        try
        {
            Expect<IOException>(() => work.Checkpoint());
            Expect<IOException>(() => work.Destroy());
            Check(File.ReadAllText(sentinel) == "keep", "replaced root was not touched");
        }
        finally
        {
            File.Delete(sentinel);
            Directory.Delete(path);
            Directory.Move(saved, path);
        }
        string nested = Path.Combine(path, "nested");
        Check(Btrfs.TryCreate(nested, out var child), "nested fixture");
        try
        {
            File.WriteAllText(Path.Combine(nested, "data"), "nested");
            var checkpoint = work.Checkpoint();
            string files = Path.Combine(store.Generation(checkpoint.Id), "files");
            Check(!Btrfs.TryProbe(files, out var volume) || !volume.IsRoot, "nested subvolume forces per-file capture");
            using var copy = store.Fork(checkpoint.Id, Path.Combine(root, "nested-copy"));
            Check(File.ReadAllText(Path.Combine(copy.Root, "nested", "data")) == "nested", "nested content is not lost");
            copy.Destroy();
            Expect<IOException>(() => work.TryDestroyDeferred());
        }
        finally { Check(Btrfs.TryDestroy(nested, child) || Btrfs.TryClearAndRemove(nested, child), "nested cleanup"); }
        var retired = work.TryDestroyDeferred();
        Check(retired.Queued && !Directory.Exists(path), "deferred destruction frees the old name");
        var reopened = SnapshotStore.Open(store.Root, options);
        Check(reopened.DrainReclaimsAsync().GetAwaiter().GetResult().Count == 0, "reclaim survives reopen");
        using var attach = reopened.Attach("main", Directory.CreateDirectory(Path.Combine(root, "attached")).FullName);
        File.WriteAllText(Path.Combine(attach.Root, "keep"), "keep");
        attach.Destroy();
        Check(File.Exists(Path.Combine(attach.Root, "keep")), "attached tree remains caller-owned");
        using var limited = SnapshotStore.Open(store.Root, options with { MaxFiles = 1 }).Fork(tip, Path.Combine(root, "limited"));
        Expect<NotSupportedException>(() => limited.Checkpoint());
        Check(limited.Current == tip && !Directory.EnumerateDirectories(Path.Combine(store.Root, "generations"), "*.building").Any(),
            "failed capture cleans the frozen candidate without advancing the workspace");
        limited.Destroy();
    }

    private static void CorruptionChecks(string root, StoreOptions options, string source)
    {
        var store = SnapshotStore.Open(Path.Combine(root, "tamper"), options);
        var id = store.Initialize("once", source);
        string directory = store.Generation(id);
        string files = Path.Combine(directory, "files");
        Check(Btrfs.TryInspect(files, out var original) && original.ReadOnly, "sealed corruption fixture");
        try
        {
            Check(Btrfs.TrySetReadOnly(files, original, false), "unseal test generation");
            string path = Path.Combine(files, "small");
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "poison");
            File.SetLastWriteTimeUtc(path, stamp);
            Check(Btrfs.TrySetReadOnly(files, original, true), "reseal test generation");
            foreach (bool snapshots in new[] { true, false })
            {
                var reader = SnapshotStore.Open(store.Root, options with { UseTreeSnapshots = snapshots });
                string dest = Path.Combine(root, "must-not-be-bound");
                Expect<InvalidDataException>(() => reader.Fork(id, dest));
                Check(!Directory.Exists(dest) && !File.Exists(reader.WorkspaceFile(dest, ".json")),
                    "mismatched bytes prevent delivery and leave no owned candidate");
            }
            Check(store.DeleteBranch("once", id), "retire corrupt fixture");
            string real = Path.Combine(directory, "saved");
            Directory.Move(files, real);
            try
            {
                Check(Btrfs.TryCreate(files, out var replacement), "foreign subvolume");
                try
                {
                    string sentinel = Path.Combine(files, "sentinel");
                    File.WriteAllText(sentinel, "user-data");
                    Expect<InvalidDataException>(() => store.CollectGarbage());
                    Check(File.ReadAllText(sentinel) == "user-data", "GC rejects a swapped subvolume without touching it");
                }
                finally { Check(Btrfs.TryDestroy(files, replacement) || Btrfs.TryClearAndRemove(files, replacement), "foreign cleanup"); }
            }
            finally { Directory.Move(real, files); }
        }
        finally
        {
            if (store.TryHead("once", out _)) store.DeleteBranch("once", id);
            store.CollectGarbage();
            Check(store.DrainReclaimsAsync().GetAwaiter().GetResult().Count == 0, "corrupt fixture drain");
        }
    }

    private static void Compare(string a, string b)
    {
        static string[] Paths(string root) => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p)).Order(StringComparer.Ordinal).ToArray();
        var expected = Paths(a);
        Check(expected.SequenceEqual(Paths(b)), "identical names and empty directories");
        foreach (string path in expected)
        {
            var left = Path.Combine(a, path);
            var right = Path.Combine(b, path);
            if (Directory.Exists(left)) { Check(Directory.Exists(right), "directory " + path); continue; }
            Check(File.ReadAllBytes(left).SequenceEqual(File.ReadAllBytes(right)), "payload " + path);
            if (OperatingSystem.IsLinux()) Check(File.GetUnixFileMode(left) == File.GetUnixFileMode(right), "mode " + path);
        }
    }
}
