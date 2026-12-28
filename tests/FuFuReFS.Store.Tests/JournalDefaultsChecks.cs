using System.Security.Principal;
using FuFuReFS;
using FuFuReFS.Store;

internal static class JournalDefaultsChecks
{
    // Run first in a fresh process under each token so the volume starts without a cached decision.
    public static void Run(string root, bool native)
    {
        var defaults = new StoreOptions();
        var disabled = defaults with { UseJournalNames = false };
        Check(defaults.UseJournalNames && !disabled.UseJournalNames, "Store preference and opt-out");
        Check(!new SyncTracker().UseJournalNames && !new ConflictWatchOptions().UseJournalNames,
            "mirror and conflict tracking stay opt-in");
        if (!native || !OperatingSystem.IsWindows()) return;

        using var identity = WindowsIdentity.GetCurrent();
        bool admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "before"), "seed");
        var volume = ReFS.Probe(source);
        string id = volume.VolumeId ?? throw new InvalidOperationException("Missing ReFS volume identity.");
        var ordinary = SnapshotStore.Open(Path.Combine(root, "ordinary"), disabled);
        ordinary.Initialize("main", source);
        using (var workspace = ordinary.Fork("main", Path.Combine(root, "ordinary-work")))
        {
            File.AppendAllText(Path.Combine(workspace.Root, "before"), "!");
            Check(workspace.Checkpoint() is { Incremental: true, ChangedPaths: 1, FallbackReason: null },
                "explicit opt-out keeps incremental reads");
        }
        Check(ChangeJournal.CachedNamedAccess(id) == null, "opt-out leaves the permission cache untouched");

        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        store.Initialize("main", source);
        using var work = store.Fork("main", Path.Combine(root, "work"));
        string sibling = Directory.CreateDirectory(Path.Combine(root, "sibling")).FullName;
        var since = ReFS.GetUsnCursor(work.Root);
        File.WriteAllText(Path.Combine(sibling, Guid.NewGuid().ToString("N")), "untracked");
        Check(work.InspectChanges() is { Incremental: true, Changes.Count: 0, FallbackReason: null },
            "unrelated identities are ignored");
        Check(ChangeJournal.CachedNamedAccess(id) == admin, "default Store scan caches the current token's result");

        // The moved file still has a known ID. Only its old managed path belongs in the deletion.
        File.Move(Path.Combine(work.Root, "before"), Path.Combine(sibling, Guid.NewGuid().ToString("N")));
        string after = Path.Combine(work.Root, "after");
        File.WriteAllText(after, "changed");
        Guid parent = Native.FileIdentity(work.Root), file = Native.FileIdentity(after);
        foreach (bool request in new[] { true, false, true })
        {
            using var journal = new ChangeJournal(volume, request, decodeNames: false);
            bool observed = false;
            journal.Read(since, (change, name) =>
            {
                Check(name == null, "the ID-only visitor receives no journal names");
                if (change.FileId == file && change.ParentId == parent && (change.Reason & ChangeJournal.NamespaceChange) != 0)
                    observed = true;
            }, default);
            Check(observed, "the selected reader sees the managed create");
            Check(journal.HasNames == (request && admin), "actual reader follows the token and opt-out");
            Check(journal.TriedNamedOpen == (request && admin), "a cached denial bypasses the volume open");
            Check(ChangeJournal.CachedNamedAccess(id) == admin, "opt-out preserves the volume decision");
        }
        Check(work.InspectChanges() is { Incremental: true, FallbackReason: null, Changes: [
            { RelativePath: "after", Before: null }, { RelativePath: "before", After: null }] },
            "only the managed create and removal are reported");
        Check(work.Checkpoint() is { Incremental: true, ChangedPaths: 2, FallbackReason: null },
            "the journal window commits without a full scan");
        Console.WriteLine($"PASS Store USN selection, cache and identity filtering (administrator={admin})");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Store USN check failed. " + message);
    }
}
