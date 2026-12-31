namespace Starry.Store;

public sealed partial class SnapshotStore
{
    // A full revision owns each payload at its canonical relative name. No second copy of
    // unchanged data and no new manifest encoding. Logical history is independent of storage depth.
    private CaptureResult? TryCaptureBtrfs(string root, Revision? previous, DirectoryIndex prior, CancellationToken ct,
        GenerationId? mergedParent, CommitMetadata? metadata)
    {
        if (!OperatingSystem.IsLinux() || !CanSnapshotTree()) return null;
        ct.ThrowIfCancellationRequested();
        Trees.NoLinks(root);
        if (!Btrfs.TryProbe(root, out var source) || !Btrfs.TryProbe(Root, out var store) ||
            source.FileSystemId != store.FileSystemId || source.MountId != store.MountId ||
            previous != null && !source.IsRoot) return null;

        // Initialize may import a plain directory. Later snapshot captures require the workspace
        // itself to be a subvolume root because its parent may include unrelated data.
        Delta? import = null;
        if (!source.IsRoot)
        {
            if (!Btrfs.IsSimpleDirectory(root, source, ct)) return null;
            import = Scan(root, null, new(), ct);
            if (import.Updates.Any(i => i.Entry.Kind is not (EntryKind.File or EntryKind.Directory) ||
                i.Entry.Kind == EntryKind.Directory && i.Attributes.HasFlag(FileAttributes.ReadOnly))) return null;
            CheckBtrfsLimits(import.HashedFiles, import.Updates.Sum(i => i.Entry.Length));
        }
        // Use the kernel-issued UUID as the generation key. Even after an owner outlives its
        // manifest, GC can compare the name with the exact subvolume it is about to remove.
        string stage = Generation(GenerationId.New()) + ".building";
        Trees.NoLinks(Path.GetDirectoryName(stage)!);
        Native.NewDirectory(stage);
        BtrfsInfo? owned = null;
        try
        {
            File.SetUnixFileMode(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (!Btrfs.TryInspect(stage, out var parent) || parent.IsRoot || parent.MountId != store.MountId ||
                parent.FileSystemId != store.FileSystemId || parent.TreeId != store.TreeId) return null;
            string files = Path.Combine(stage, "files");
            BtrfsInfo candidate;
            GenerationId id;
            using (var meter = Measure(StorePhase.Save))
            {
                if (!(import == null ? Trees.TrySnapshot(root, files, true, out candidate, source) :
                    Btrfs.TryCreate(files, out candidate, store))) return null;
                owned = candidate;
                id = new(candidate.Uuid.ToString("N"));
                string verifiedStage = Generation(id) + ".building";
                Directory.Move(stage, verifiedStage);
                stage = verifiedStage;
                files = Path.Combine(stage, "files");
                if (import != null && !ImportBtrfs(root, stage, files, candidate, import, meter, ct)) return null;
            }
            var frozen = CheckFrozen(files, candidate);
            var reason = BtrfsScanReason(previous, files, frozen);
            // Publish exactly the immutable candidate. Force a new scan without prior IDs,
            // metadata or cursors, even if the caller opted into trusting rescan metadata.
            var scan = Scan(files, null, new(), ct);
            if (scan.Incremental || scan.ReusedHashes != 0 || scan.RootId != frozen.Uuid)
                throw new InvalidDataException("Invalid snapshot scan identity or hash coverage.");
            var entries = scan.Updates.ToArray();
            if (entries.Any(i => i.Entry.Kind is not (EntryKind.File or EntryKind.Directory) ||
                i.Entry.Kind == EntryKind.Directory && i.Attributes.HasFlag(FileAttributes.ReadOnly))) return null;
            var index = new DirectoryIndex(entries.Length);
            int changed = prior.Items.Count;
            for (int i = 0; i < entries.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = entries[i];
                if (prior.Items.TryGetValue(item.Path, out var old))
                {
                    if (item.SameContent(old)) changed--;
                    // Without a rename proof only the same name and kind inherit logical identity,
                    // just as they do for a non-journal ScanCore.
                    if (item.Entry.Kind == old.Entry.Kind) item = item with { LogicalId = old.LogicalId };
                }
                else changed++;
                if (item.Entry.Kind == EntryKind.File) item = item with { Owner = id };
                entries[i] = item;
                index.Set(item.Path, item);
            }
            CheckBtrfsLimits(index.FileCount, index.Bytes);
            if (index.FileCount != scan.HashedFiles || index.Items.Count != entries.Length || import != null &&
                (import.Updates.Count != entries.Length || import.Updates.Any(i => !i.SameContent(index.Items.GetValueOrDefault(i.Path)))))
                throw new InvalidDataException("Incomplete or inconsistent subvolume import.");
            _ = CheckFrozen(files, frozen);
            if (source.IsRoot ? !Btrfs.IsSameRoot(root, source) : !Btrfs.IsSimpleDirectory(root, source, ct))
                throw new IOException("Snapshot source replaced during capture.");
            if (previous != null && changed == 0 && previous.PolicyVersion == Options.PolicyVersion &&
                (mergedParent == null || mergedParent == previous.Id))
            {
                // The staged subvolume will be discarded. Keep only live metadata, never its owners.
                foreach (var item in entries)
                {
                    var old = prior.Items[item.Path];
                    if (item.SameEntry(old)) continue;
                    prior.Set(item.Path, old with { Entry = item.Entry, Attributes = item.Attributes });
                    (prior.PendingMetadata ??= new(Trees.PathComparer)).Add(item.Path);
                }
                return new(previous, prior, new(previous.Id, 0, false, 0, reason)
                    { HashedFiles = scan.HashedFiles, ScannedDirectories = scan.ScannedDirectories }, null, false);
            }
            Array.Sort(entries, static (a, b) => string.CompareOrdinal(a.Path, b.Path));
            var report = new Checkpoint(id, changed, false, 0, reason)
                { HashedFiles = scan.HashedFiles, ScannedDirectories = scan.ScannedDirectories };
            var revision = new Revision(id, null, 0, null, frozen.Uuid, Options.PolicyVersion, entries, [],
                previous == null ? [] : mergedParent is { } other && other != previous.Id ? [previous.Id, other] : [previous.Id],
                DateTime.UtcNow) { Commit = metadata };
            byte[] digest = Stage(id, _ => revision, ct, entryCount: entries.Length, liveIndex: index,
                callerOwnsStage: true) ?? throw new InvalidOperationException("Expected a snapshot manifest.");
            return new(revision, index, report, digest, false);
        }
        finally { if (Directory.Exists(stage)) RollbackBtrfsStage(stage, owned); }
    }

    private void CheckBtrfsLimits(int count, long bytes)
    {
        if (count > Options.MaxFiles || bytes > Options.MaxLogicalBytes)
            throw new NotSupportedException($"Checkpoint exceeds configured limits ({count} files, {bytes} bytes).");
    }

    private bool ImportBtrfs(string source, string stage, string files, BtrfsInfo expected, Delta imported,
        PhaseMeter? meter, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || !Btrfs.IsSameRoot(files, expected)) return false;
        foreach (var item in imported.Updates)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Entry.Kind == EntryKind.Directory)
                Trees.PrivateDirectory(Path.Combine(files, Trees.CheckedRelative(item.Path)));
        }
        var data = imported.Updates.Where(i => i.Entry.Kind == EntryKind.File).ToArray();
        if (data.Length > 0) SaveFiles(source, stage, data, Options.CloneOptions.MaxParallelism, meter, ct);
        // The subvolume, rather than a per-file chmod, seals the payloads. A writable fork
        // must expose the original Unix modes, including files that were already read-only.
        foreach (var item in data)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Entry.Mode is not { } mode) return false;
            File.SetUnixFileMode(Path.Combine(files, item.Path), mode);
        }
        return Btrfs.TrySetReadOnly(files, expected, true);
    }

    private static BtrfsInfo CheckFrozen(string path, BtrfsInfo expected)
    {
        if (!Btrfs.IsSameRoot(path, expected) || !Btrfs.TryProbe(path, out var current) ||
            !current.IsRoot || current.Uuid == Guid.Empty || current.Uuid != expected.Uuid || !current.ReadOnly)
            throw new IOException("Expected a sealed snapshot of the original subvolume: " + path);
        return current;
    }

    private string BtrfsScanReason(Revision? previous, string path, BtrfsInfo snapshot)
    {
        // find-new sees candidate extents, not a complete record of removals, renames, holes,
        // truncations or metadata. Even an empty successful result requires a complete scan.
        if (previous != null && snapshot.CanTreeSearch &&
            Btrfs.TryProbe(Path.Combine(Generation(previous.Id), "files"), out var basis) && basis.IsRoot &&
            basis.ReadOnly && basis.Uuid == previous.RootId && basis.FileSystemId == snapshot.FileSystemId &&
            basis.Generation <= snapshot.Generation && Btrfs.TryFindNew(path, snapshot, basis.Generation, out var hints))
            return $"Verifying the complete btrfs snapshot after receiving {hints.Length} candidate inodes.";
        return "Verifying the complete btrfs snapshot without a complete change journal.";
    }
}
