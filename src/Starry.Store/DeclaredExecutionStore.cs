namespace Starry.Store;

public sealed partial class SnapshotStore
{
    internal DeclaredExecution CreateDeclared(string root, DeclaredPaths paths, string branch, GenerationId expected, CancellationToken ct)
    {
        using var access = Enter(ct);
        Trees.NoLinks(Path.GetDirectoryName(root) ?? throw new IOException("Cannot fork a volume root."));
        Trees.ValidateNonOverlapping(Root, root); // Also reject short-name or alternate volume spellings on Windows.
        string state = WorkspaceFile(root, ".json");
        var lease = AtomicFiles.Lock(WorkspaceFile(root, ".lease"), ct);
        bool created = false, registered = false;
        DeclaredExecution? directory = null;
        try
        {
            if (File.Exists(state)) throw new IOException("Already attached: " + root);
            if (Head(branch) != expected) throw new InvalidOperationException("Branch advanced. Refresh before materializing.");
            EnsureAvailable(expected);
            var selected = ReadDeclared(ReadRoot(expected, ct), paths, ct);
            Native.NewDirectory(root);
            created = true;
            var binding = new Binding(root, true, expected, expected, Identity(root), Incomplete: true);
            directory = new(binding, paths, lease);
            Write(state, binding, overwrite: false);
            registered = true;
            Apply(root, new(), selected, ct);
            directory.CheckRoot();
            ct.ThrowIfCancellationRequested();
            if (Head(branch) != expected) throw new InvalidOperationException("Branch changed during acquisition. Refresh before retrying.");
            return directory;
        }
        catch
        {
            try
            {
                directory?.CheckRoot();
                if (created) Trees.DeleteDirectory(root);
                if (registered) File.Delete(state);
            }
            finally { lease.Dispose(); }
            throw;
        }
    }

    // Read only the declaration and ancestors, using the v3 parent-major fences. Direct children
    // and deeper descendants are two separate ranges (e.g. "src!" can sort between "src" and "src/").
    private DirectoryIndex ReadDeclared(PageRoot basis, DeclaredPaths paths, CancellationToken ct)
    {
        if (basis.Header.PolicyVersion != Options.PolicyVersion)
            throw new InvalidOperationException("Path policy changed. Recapture the tree first.");
        var result = new DirectoryIndex();
        var cache = new Dictionary<int, Item[]>();
        using var scan = new PageReader(this);
        foreach (string parent in paths.Parents)
        {
            ct.ThrowIfCancellationRequested();
            var item = ReadRow(basis, parent, cache, applyForkIds: false);
            if (item?.Entry.Kind != EntryKind.Directory) throw new DirectoryNotFoundException(parent);
            Add(item, parent);
        }
        foreach (string path in paths.Roots)
        {
            ct.ThrowIfCancellationRequested();
            if (PolicyOf(path) != EntryPolicy.Track) throw new IOException("Not a tracked path: " + path);
            if (ReadRow(basis, path, cache, applyForkIds: false) is not { } item) continue; // new output
            Add(item, path);
            if (item.Entry.Kind != EntryKind.Directory) continue;
            Range(path, null);
            Range(path + Path.DirectorySeparatorChar, path + (char)(Path.DirectorySeparatorChar + 1));
        }
        _ = result.Tree(); // Validate parent closure and metadata of the projection, not the whole generation.
        return result;

        void Add(Item item, string exact)
        {
            if (ChangePath(item.Path) != exact || item.Policy != EntryPolicy.Track || item.Entry.SnapshotOnly ||
                item.Entry.Kind is not (EntryKind.File or EntryKind.Directory) || PolicyOf(item.Path) != EntryPolicy.Track)
                throw new IOException("Expected an exact tracked file or directory: " + exact);
            // The physical IDs in the generation are not evidence of identity in this private directory.
            result.Set(item.Path, item with { Entry = item.Entry with { FileId = null } });
        }

        void Range(string start, string? end)
        {
            var pages = basis.Pages;
            for (int i = FindParentStart(pages, start); i < pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!cache.TryGetValue(i, out var rows))
                    cache[i] = rows = ReadLeaf(pages[i], i == 0 ? null : pages[i - 1].Last, scan);
                foreach (var row in rows)
                {
                    string parent = Path.GetDirectoryName(row.Path)!;
                    int order = Trees.PathComparer.Compare(parent, start);
                    if (order < 0) continue;
                    if (end == null ? order > 0 : Trees.PathComparer.Compare(parent, end) >= 0) return;
                    if (!paths.Includes(row.Path)) throw new InvalidDataException("Mismatched subtree name: " + row.Path);
                    Add(row, row.Path);
                }
            }
        }
    }

    internal PublishResult PublishDeclared(DeclaredExecution directory, string branch, GenerationId expected, CancellationToken ct)
    {
        using var access = Enter(ct);
        var observed = Head(branch);
        if (observed != expected) return new(false, observed);
        EnsureAvailable(expected);
        var basis = ReadRoot(expected, ct);
        var projection = ReadDeclared(basis, directory.Paths, ct);
        directory.CheckFiles(this, ct);
        // No inherited root identity, cursor or metadata trust: hash the quiescent projection. Never
        // compare this directory against the full tree. Only the actual selected delta is staged.
        var delta = Scan(directory.Root, null, projection, ct);
        delta.Removed.ExceptWith(directory.Paths.Parents);
        delta.Updates.RemoveAll(i => directory.Paths.Parents.Contains(i.Path) || i.SameContent(projection.Items.GetValueOrDefault(i.Path)));
        bool changed = delta.Updates.Count != 0 || delta.Removed.Count != 0;
        if (changed) SaveDeclared(directory, basis, projection, delta, ct);
        directory.CheckRoot();
        using var guard = LockBranch(branch, ct);
        observed = Head(branch);
        if (observed != expected) return new(false, observed);
        ct.ThrowIfCancellationRequested();
        if (!changed) return new(true, expected);
        Write(HeadPath(branch), new Pointer(branch, delta.Id));
        try { directory.Advance(this, delta.Id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return new(true, delta.Id) { WorkspaceUpdateError = e.Message }; }
        return new(true, delta.Id);
    }

    private void SaveDeclared(DeclaredExecution directory, PageRoot basis, DirectoryIndex projection, Delta delta, CancellationToken ct)
    {
        long files = basis.FileCount - projection.FileCount;
        long bytes = basis.LogicalBytes - projection.Bytes;
        long count = basis.Count - projection.Items.Count;
        var updates = delta.Updates;
        foreach (string path in delta.Removed) projection.Set(path, null);
        foreach (var item in updates)
        {
            if (item.Entry.Kind is not (EntryKind.File or EntryKind.Directory) || item.Policy != EntryPolicy.Track ||
                !directory.Paths.Includes(item.Path)) throw new IOException("Invalid declared output: " + item.Path);
            projection.Set(item.Path, item);
        }
        count += projection.Items.Count;
        if (files + projection.FileCount > Options.MaxFiles || bytes > Options.MaxLogicalBytes - projection.Bytes)
            throw new NotSupportedException("Declared execution exceeds configured tree limits.");
        _ = projection.Tree();
        if (Options.OwnerCapacity != 0) ShareSmallFiles(directory.Root, delta.Id, updates, ct);
        // Retain the scanned file IDs for Save's source checks, but never attach a journal cursor
        // or root identity to a revision that mixes projected and inherited paths.
        var parent = basis.Header;
        bool compact = parent.Depth >= Options.CompactEvery - 1;
        IEnumerable<Item> entries = updates;
        if (compact)
        {
            // Only scheduled metadata compaction needs the whole namespace; never read omitted payloads.
            var all = new SnapshotItems(ReadItems(parent.Id, ct));
            foreach (var removed in delta.Removed) all.Set(removed, null);
            foreach (var item in updates) all.Set(item.Path, item);
            entries = all.Values;
        }
        var revision = new Revision(delta.Id, compact ? null : parent.Id, compact ? 0 : parent.Depth + 1,
            null, null, Options.PolicyVersion, entries.OrderBy(i => i.Path, StringComparer.Ordinal).ToArray(),
            compact ? [] : delta.Removed.Order(StringComparer.Ordinal).ToArray(), [parent.Id], DateTime.UtcNow);
        Save(revision, directory.Root, ct, null, checked((int)count));
        if (Options.OwnerCapacity != 0) RememberSmallFiles(delta.Id, updates, ct);
    }
}
