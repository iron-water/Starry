using Starry;
using Starry.Store;

internal static class DeclaredExecutionChecks
{
    internal static void Run(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string work = Path.Combine(root, "work");
        string In(string relative) => Path.Combine(source, relative);
        string At(string relative) => Path.Combine(work, relative);
        foreach (string dir in new[] { "module/empty", "module/nested", "module!", "tools", "omitted" })
            Directory.CreateDirectory(In(dir));
        File.WriteAllText(In("module/nested/file"), "abcdef");
        File.WriteAllText(In("tools/in"), "tool");
        File.WriteAllText(In("tools/other"), "sibling");
        File.WriteAllText(In("module!/other"), "prefix");
        File.WriteAllText(In("snapshot"), "readonly");
        for (int i = 0; i < 270; i++) File.WriteAllText(In("omitted/f" + i), "untouched");
        var options = new StoreOptions
        {
            CollectTimings = true, ReadIndexCacheEntries = 0, TrustMetadataOnRescan = true, CompactEvery = 2,
            Policy = p => Path.GetFileName(p) switch
            {
                "snapshot" => EntryPolicy.SnapshotOnly, "excluded" => EntryPolicy.Exclude, _ => EntryPolicy.Track
            }
        };
        var store = SnapshotStore.Open(Path.Combine(root, "store"), options);
        var initial = store.Initialize("main", source);
        using var logical = store.OpenLogicalWorkspace("main");
        Throws<ArgumentException>(() => logical.GetExecutionRoot(work, []));
        foreach (string invalid in new[] { "../escape", ".", "a/../b", "bad//path", source })
            Throws<ArgumentException>(() => logical.GetExecutionRoot(work, [invalid]));
        Throws<IOException>(() => logical.GetExecutionRoot(work, ["tools/in/child"]));
        Throws<DirectoryNotFoundException>(() => logical.GetExecutionRoot(work, ["missing/dependency"]));
        Throws<IOException>(() => logical.GetExecutionRoot(work, ["snapshot"]));
        Throws<IOException>(() => logical.GetExecutionRoot(work, ["excluded"]));
        Throws<IOException>(() => logical.GetExecutionRoot(source, ["module"]));
        Throws<IOException>(() => logical.GetExecutionRoot(Path.Combine(store.Root, "nested"), ["module"]));
        Throws<OperationCanceledException>(() => logical.GetExecutionRoot(work, ["module"], new(true)));
        Check(!Directory.Exists(work) && logical.ExecutionRoot == null && File.Exists(In("tools/other")), "failed requests leave existing paths alone");

        string[] paths = ["module", "module/nested", "module", "tools/in", "tools/out", "moved"];
        store.TakeTimings();
        Check(logical.GetExecutionRoot(work, paths) == work && logical.ExecutionRoot == work && logical.IsDeclaredExecution &&
            Directory.Exists(At("module/empty")) && !Directory.Exists(At("omitted")) && !Directory.Exists(At("module!")) &&
            !File.Exists(At("tools/other")) && !File.Exists(At("snapshot")) && Directory.GetFiles(work, "*", SearchOption.AllDirectories).Length == 2,
            "only the declared tree, individual file and their parents exist");
        var phases = store.TakeTimings();
        var apply = phases.Single(p => p.Phase == StorePhase.Apply);
        Check(apply.ClonedBytes + apply.CopiedBytes == 10 && !phases.Any(p => p.Phase == StorePhase.LoadIndex),
            "declared fork materialized 2 files / 10 bytes without a full index load");
        Throws<InvalidOperationException>(() => logical.GetExecutionRoot(work));
        Throws<InvalidOperationException>(() => logical.GetExecutionRoot(work, ["tools"]));
        Throws<InvalidOperationException>(() => logical.CurrentManifest());
        Throws<InvalidOperationException>(() => logical.BeginChanges());
        Throws<InvalidOperationException>(() => logical.TakeWorkspace());
        Throws<InvalidOperationException>(() => logical.ReforkExecution());
        Check(logical.PublishExecution() is { Published: true } first && first.Head == initial, "unchanged projection does not delete omitted paths");
        Directory.Move(At("module"), At("module!"));
        Throws<IOException>(() => logical.PublishAndRelease());
        Check(logical.ExecutionRoot == work && File.Exists(At("module!/nested/file")) && store.Head("main") == initial &&
            Read(store, initial, "module!/other") == "prefix" && Read(store, initial, "module/nested/file") == "abcdef",
            "moving a subtree to an undeclared prefix lookalike preserves both committed names and local files");
        Directory.Move(At("module!"), At("module"));
        File.Move(At("tools/in"), At("tools/input"));
        Throws<IOException>(() => logical.PublishExecution());
        File.Move(At("tools/input"), At("tools/in"));
        File.WriteAllText(At("tools/other"), "not declared");
        Throws<IOException>(() => logical.PublishExecution());
        File.Delete(At("tools/other"));
        File.WriteAllText(At("module/excluded"), "blocked");
        Throws<IOException>(() => logical.PublishExecution());
        File.Delete(At("module/excluded"));
        Check(store.Head("main") == initial && Read(store, initial, "tools/other") == "sibling", "out-of-scope and excluded writes fail atomically");
        CheckLinks(store, logical, work, Path.GetFullPath(In("tools/other")));
        string parked = Path.Combine(root, "parked");
        Directory.Move(work, parked);
        Directory.CreateDirectory(work);
        Throws<IOException>(() => logical.PublishExecution());
        Throws<IOException>(() => logical.DiscardExecution());
        Directory.Delete(work);
        Directory.Move(parked, work);
        Throws<OperationCanceledException>(() => logical.PublishExecution(new(true)));
        Throws<OperationCanceledException>(() => logical.DiscardExecution(new(true)));
        Check(logical.ExecutionRoot == work && store.Head("main") == initial && File.ReadAllText(At("tools/in")) == "tool",
            "cancelled publish and discard keep the execution directory and original head");

        Directory.Move(At("module"), At("moved"));
        Directory.Delete(At("moved/empty"));
        Directory.CreateDirectory(At("moved/new-empty"));
        File.Move(At("tools/in"), At("tools/out"));
        paths[0] = "omitted";
        Check(logical.GetExecutionRoot(work, ["moved", "tools/out", "tools/in", "module"]) == work &&
            File.ReadAllText(At("moved/nested/file")) == "abcdef", "reacquiring a frozen declaration keeps edits");
        var renamed = logical.PublishExecution();
        var tree = store.Manifest(renamed.Head);
        Check(renamed.Published && renamed.Head == logical.Head && tree.GetEntry("module") == null &&
            tree.GetEntry("tools/in") == null && tree.GetEntry("moved/empty") == null &&
            tree.GetEntry("moved/new-empty")?.Kind == EntryKind.Directory && Read(store, renamed.Head, "tools/out") == "tool" &&
            Read(store, renamed.Head, "module!/other") == "prefix" && Read(store, renamed.Head, "omitted/f269") == "untouched",
            "file and directory moves, deletions and empty directories are overlaid on the full generation");
        string changed = At("moved/nested/file");
        var time = File.GetLastWriteTimeUtc(changed);
        File.WriteAllText(changed, "edited");
        File.SetLastWriteTimeUtc(changed, time);
        Directory.Delete(At("tools"), recursive: true);
        var second = logical.PublishAndRelease();
        Check(second.Published && !Directory.Exists(work) && !logical.IsDeclaredExecution && logical.Stat("tools/out") == null &&
            Read(store, second.Head, "tools/other") == "sibling" && Read(store, second.Head, "moved/nested/file") == "edited" &&
            Read(store, initial, "module/nested/file") == "abcdef" && logical.Stat("snapshot")!.SnapshotOnly,
            "same-metadata edits survive compaction; removing scaffolding never deletes a sibling");

        // Apply the equivalent edits to a full fork of the original generation. Its complete tree
        // digest includes every omitted file and directory, with no workspace-specific file IDs.
        var referenceStore = SnapshotStore.Open(store.Root, options with { TrustMetadataOnRescan = false });
        using (var full = referenceStore.Fork(initial, work))
        {
            var files = Directory.GetFiles(work, "*", SearchOption.AllDirectories);
            long bytes = files.Sum(path => new FileInfo(path).Length);
            Check(files.Length == 275 && bytes == 2461, $"full fork materialized {files.Length} files / {bytes} bytes");
            Directory.Move(At("module"), At("moved"));
            Directory.Delete(At("moved/empty"));
            Directory.CreateDirectory(At("moved/new-empty"));
            File.Move(At("tools/in"), At("tools/out"));
            var reference = full.Checkpoint();
            Check(store.Manifest(reference.Id).RootHash == tree.RootHash, "renamed tree matches the complete fork including all omitted directories");
            File.WriteAllText(changed, "edited");
            File.SetLastWriteTimeUtc(changed, time);
            File.Delete(At("tools/out"));
            Check(store.Manifest(full.Checkpoint().Id).RootHash == logical.Manifest().RootHash,
                "deletions, empty directories and same-metadata edits match the complete fork");
            full.Destroy();
        }

        logical.GetExecutionRoot(work, ["moved"]);
        File.WriteAllText(changed, "local");
        using var rival = store.BeginChanges("main", second.Head);
        rival.Write("tools/other", "winner"u8);
        var won = rival.Commit();
        var lost = logical.PublishExecution();
        Check(won.Published && !lost.Published && lost.Head == won.Head && logical.Head == second.Head &&
            File.ReadAllText(changed) == "local" && Read(store, won.Head, "moved/nested/file") == "edited", "a strict CAS conflict preserves both writers' files");
        logical.DiscardExecution();
        Throws<InvalidOperationException>(() => logical.GetExecutionRoot(work, ["moved"]));
        Check(logical.Refresh() == won.Head && !Directory.Exists(work) && Read(store, won.Head, "tools/other") == "winner", "discard never advances the branch");

        using (var limited = SnapshotStore.Open(store.Root, options with { MaxFiles = (int)logical.Manifest().FileCount }).OpenLogicalWorkspace("main"))
        {
            limited.GetExecutionRoot(work, ["new-output"]);
            File.WriteAllText(At("new-output"), "extra");
            Throws<NotSupportedException>(() => limited.PublishExecution());
            limited.DiscardExecution();
        }
        using (var abandoned = store.OpenLogicalWorkspace("main")) abandoned.GetExecutionRoot(work, ["moved"]);
        Throws<IncompleteForkException>(() => store.OpenWorkspace(work));
        Check(store.DiscardIncompleteFork(work) && !Directory.Exists(work), "released partial trees cannot be checkpointed as complete workspaces");
        logical.GetExecutionRoot(work, declaredPaths: null);
        Check(!logical.IsDeclaredExecution && File.Exists(At("omitted/f269")) && logical.GetExecutionRoot(work, default) == work,
            "unknown dependencies explicitly use the full fork and the original default-token call still compiles");
        logical.DiscardExecution();
    }

    private static void CheckLinks(SnapshotStore store, LogicalWorkspace logical, string work, string outside)
    {
        string path = Path.Combine(work, "module", "link");
        foreach (bool hard in new[] { false, true })
        {
            try
            {
                if (hard) FidelityPlatform.CreateHardLink(outside, path);
                else File.CreateSymbolicLink(path, outside);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            { Console.WriteLine($"SKIP declared execution link (hard={hard}): {e.Message}"); continue; }
            try
            {
                Throws<IOException>(() => logical.PublishExecution());
                Check(File.ReadAllText(outside) == "sibling" && store.Head("main") == logical.Head,
                    $"link output (hard={hard}) is refused without changing the target");
                if (hard) continue;
                store.Initialize("with-link", work);
                using var linked = store.OpenLogicalWorkspace("with-link");
                string dest = work + "-linked";
                Throws<IOException>(() => linked.GetExecutionRoot(dest, ["module"]));
                Throws<IOException>(() => linked.GetExecutionRoot(dest, ["module/link/child"]));
                Check(!Directory.Exists(dest), "links in a selected generation or ancestor cannot be materialized");
            }
            finally { File.Delete(path); }
        }
    }

    private static string Read(SnapshotStore store, GenerationId id, string path)
    {
        using var reader = new StreamReader(store.OpenRead(id, path));
        return reader.ReadToEnd();
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception("Declared execution: " + message);
        Console.WriteLine("PASS declared execution: " + message);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Declared execution expected " + typeof(T).Name);
    }
}
