namespace Starry.Store;

public sealed partial class LogicalWorkspace
{
    /// <summary>Create a private writable projection of exact relative files or subtrees, including empty
    /// directories and necessary parents. Pass null for unknown dependencies to request the ordinary full fork.
    /// A nonempty declaration also bounds publication: declare both sides of a rename. A new output may be
    /// absent if its parent exists. Links, non-tracked paths and undeclared outputs are refused, never followed
    /// or silently merged. This is not a process sandbox. Stop writers before reuse, publication or discard.</summary>
    /// <remarks>Use the returned path directly; whole-workspace APIs require DiscardExecution first. Repeating
    /// the same request preserves edits. Partial trees never enter the reuse pool or become full workspaces.</remarks>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(-1)] // Keep GetExecutionRoot(path, default) unambiguous.
    public string GetExecutionRoot(string destination, IReadOnlyCollection<string>? declaredPaths, CancellationToken ct = default)
    {
        if (declaredPaths == null) return GetExecutionRoot(destination, ct);
        Check(declared != null);
        ct.ThrowIfCancellationRequested();
        busy = true;
        try
        {
            string root = store.CheckRoot(destination);
            var paths = new DeclaredPaths(declaredPaths, ct);
            if (declared == null) declared = store.CreateDeclared(root, paths, Branch, Head, ct);
            else
            {
                if (!Trees.PathComparer.Equals(declared.Root, root) || !declared.Paths.Roots.SetEquals(paths.Roots))
                    throw new InvalidOperationException("Discard the existing execution directory before changing the declaration.");
                declared.CheckFiles(store, ct);
            }
            return declared.Root;
        }
        finally { busy = false; }
    }
}

// Ancestor directories are scaffolding only: they are neither recursive selections nor deletion candidates.
internal sealed class DeclaredPaths
{
    internal HashSet<string> Roots { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> Parents { get; } = new(StringComparer.Ordinal);

    internal DeclaredPaths(IReadOnlyCollection<string> names, CancellationToken ct)
    {
        var all = new HashSet<string>(Trees.PathComparer);
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            string path = SnapshotStore.ChangePath(name);
            if (all.TryGetValue(path, out var other) && other != path) throw new ArgumentException("Conflicting declarations: " + name);
            all.Add(path);
        }
        if (all.Count == 0) throw new ArgumentException("Declare at least one path or request a full fork.", nameof(names));
        foreach (string path in all.OrderBy(p => p.Length))
        {
            ct.ThrowIfCancellationRequested();
            if (Includes(path)) continue;
            Roots.Add(path);
            for (var p = Path.GetDirectoryName(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                Parents.Add(p);
        }
    }

    internal bool Includes(string path)
    {
        for (string? p = path; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
            if (Roots.Contains(p)) return true;
        return false;
    }
}

// An incomplete binding pins the base and prevents a crash or lease release from turning a projection
// into an ordinary checkpoint (which would interpret all unmaterialized names as deletions).
internal sealed class DeclaredExecution(Binding binding, DeclaredPaths paths, FileStream lease) : IDisposable
{
    internal string Root => binding.Root;
    internal DeclaredPaths Paths => paths;
    private readonly FidelityFileId identity = RootIdentity(binding.Root);
    private bool discarding;

    private static FidelityFileId RootIdentity(string root)
    {
        Trees.NoLinks(root);
        if (SnapshotStore.Identity(root) is Guid id) return new(0, 0, id);
        return FidelityPlatform.TryProbe(root, out var info) ? info.Id : throw new IOException("Cannot identify directory: " + root);
    }

    internal void CheckRoot()
    {
        if (RootIdentity(Root) != identity) throw new IOException("Declared execution directory replaced.");
    }

    // Validate before Scan can open a payload. In particular, do not read through an external hard link,
    // hash a FIFO or let a policy exclusion silently turn an existing tracked path into a deletion.
    internal void CheckFiles(SnapshotStore store, CancellationToken ct)
    {
        if (discarding) throw new InvalidOperationException("Discard was interrupted. Finish discarding before continuing.");
        CheckRoot();
        var pending = new Stack<string>();
        pending.Push("");
        while (pending.TryPop(out var directory))
        {
            var names = new HashSet<string>(Trees.PathComparer);
            DirectoryIdentities.Visit(Path.Combine(Root, directory), entry =>
            {
                string path = SnapshotStore.ChangePath(Path.Combine(directory, entry.Name));
                if (entry.Link || !names.Add(entry.Name) || store.PolicyOf(path) != EntryPolicy.Track ||
                    !paths.Includes(path) && !(entry.Directory && paths.Parents.Contains(path)))
                    throw new IOException("Unsupported or undeclared output: " + path);
                if (entry.Directory) pending.Push(path);
                else if (!FidelityPlatform.TryProbe(Path.Combine(Root, path), out var probe) || !probe.Regular || probe.Links != 1)
                    throw new IOException("Expected a private regular file: " + path);
            }, ct, rejectLinks: true);
        }
    }

    internal void Advance(SnapshotStore store, GenerationId head) =>
        SnapshotStore.Write(store.WorkspaceFile(Root, ".json"), binding with { Base = head, Current = head });

    internal void Discard(SnapshotStore store, CancellationToken ct)
    {
        using var access = store.Enter(ct);
        CheckRoot();
        ct.ThrowIfCancellationRequested();
        // A cancelled or failed recursive delete may already have removed a subset of files.
        // Never allow a subsequent publish to mistake those losses for intentional edits.
        discarding = true;
        Trees.DeleteDirectory(Root, cancellationToken: ct);
        File.Delete(store.WorkspaceFile(Root, ".json"));
        Dispose();
    }

    public void Dispose() => lease.Dispose();
}
