namespace Starry.Store;

public sealed partial class SnapshotStore
{
    /// <summary>Observe a branch without creating a workspace directory, a binding or a long-lived lock.</summary>
    public LogicalWorkspace OpenLogicalWorkspace(string branch) => new(this, branch, Head(branch));

    /// <summary>Create a persistent branch at a verified generation without allocating a mutable fork index.
    /// The branch outlives this session. DeleteBranch explicitly retires it.</summary>
    public LogicalWorkspace CreateLogicalWorkspace(string branch, GenerationId from, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        if (!TryValidateIndexedGeneration(from, ct)) _ = ReadItems(from, ct);
        using var guard = LockBranch(branch, ct);
        ct.ThrowIfCancellationRequested();
        Write(HeadPath(branch), new Pointer(branch, from), overwrite: false);
        return new(this, branch, from);
    }
}

/// <summary>A single-writer, branch-bound view. Reads see the last observed committed generation, never
/// edits in an external process. Concurrent changes need explicit Refresh. An old observation is not a GC pin.</summary>
public sealed partial class LogicalWorkspace : IDisposable
{
    private readonly SnapshotStore store;
    private Workspace? execution;
    private bool disposed, busy;
    public string Branch { get; }
    public GenerationId Head { get; private set; }
    public string? ExecutionRoot => execution?.Root;
    internal LogicalWorkspace(SnapshotStore store, string branch, GenerationId head) =>
        (this.store, Branch, Head) = (store, branch, head);

    private void Check(bool physical = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (busy) throw new InvalidOperationException("Reentrant logical workspace operation.");
        if ((ExecutionRoot != null) != physical) throw new InvalidOperationException(physical ?
            "Materialize the workspace first." : "Discard or transfer the execution directory first. Publishing keeps it open.");
    }

    public GenerationId Refresh()
    {
        Check();
        return Head = store.Head(Branch);
    }

    public TreeManifest Manifest() { Check(); return store.Manifest(Head); }
    public Stream OpenRead(string path) { Check(); return store.OpenRead(Head, path); }
    public ChangeSet BeginChanges() { Check(); return new(store, Branch, Head, this); }

    internal PublishResult Commit(GenerationId expected, List<ChangeSet.Operation> changes, CancellationToken ct, bool guarded,
        CommitMetadata? metadata = null)
    {
        Check();
        ct.ThrowIfCancellationRequested();
        if (!guarded && expected != Head) return new(false, store.Head(Branch));
        busy = true;
        try
        {
            var result = store.CommitChanges(Branch, expected, changes, ct, guarded, metadata);
            if (result.Published) Head = result.Head;
            return result;
        }
        finally { busy = false; }
    }

    /// <summary>Acquire a complete writable directory at the observed generation. Repeated calls with
    /// the same path reuse the same files, including uncommitted edits.</summary>
    public string GetExecutionRoot(string destination, CancellationToken ct = default)
    {
        Check(execution != null);
        ct.ThrowIfCancellationRequested();
        string root = store.CheckRoot(destination);
        if (execution != null)
        {
            if (!Trees.PathComparer.Equals(root, execution.Root)) throw new InvalidOperationException("Already materialized at another path.");
            execution.CheckOpen(ct);
            return execution.Root;
        }
        if (store.Head(Branch) != Head) throw new InvalidOperationException("Branch advanced. Refresh before materializing.");
        busy = true;
        try
        {
            var ws = store.Fork(Branch, root, ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (ws.Base != Head || store.Head(Branch) != Head)
                    throw new InvalidOperationException("Branch changed during acquisition. Refresh before retrying.");
            }
            catch
            {
                using (ws) ws.Destroy();
                throw;
            }
            execution = ws;
            return ws.Root;
        }
        finally { busy = false; }
    }

    /// <summary>Stop writers first. Keep the directory for the next command. On conflict preserve local files.
    /// Only complete forks also retain a checkpoint that TakeWorkspace can transfer for explicit merge.</summary>
    public PublishResult PublishExecution(CancellationToken ct = default)
    {
        Check(physical: true);
        busy = true;
        try
        {
            execution!.Checkpoint(ct);
            var result = store.Publish(execution, Branch, Head, ct: ct);
            if (result.Published) Head = result.Head;
            return result;
        }
        finally { busy = false; }
    }

    /// <summary>Discard local edits and synchronously destroy the directory.
    /// Only after all processes have stopped and all handles have closed.</summary>
    public void DiscardExecution(CancellationToken ct = default)
    {
        Check(physical: true);
        busy = true;
        try
        {
            execution!.Destroy(ct);
            execution.Dispose();
            execution = null;
        }
        finally { busy = false; }
    }

    /// <summary>End this session and transfer ownership of the complete workspace.</summary>
    public Workspace TakeWorkspace()
    {
        Check(physical: true);
        Workspace result = execution!;
        execution = null;
        disposed = true;
        return result;
    }

    /// <summary>Release the lease. The execution directory remains recoverable.</summary>
    public void Dispose()
    {
        if (disposed) return;
        if (busy) throw new InvalidOperationException("An operation is still running.");
        execution?.Dispose();
        execution = null;
        disposed = true;
    }
}
