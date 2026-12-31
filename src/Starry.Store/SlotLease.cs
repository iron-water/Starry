namespace Starry.Store;

/// <summary>One exclusive projection. Stop the command's process tree before capture or disposal.
/// Capture and Follow never move an external reference.</summary>
public sealed class SlotLease : IAsyncDisposable
{
    private readonly SlotPool pool;
    private readonly SlotPool.Claim claim;
    private readonly Workspace workspace;
    private readonly DerivedPolicy policy;
    private SlotRecord record;
    private StateId before;
    private bool disposed, broken, recorded;
    public string Root => workspace.Root;
    public GenerationId Current => workspace.Current;
    public Checkpoint? LastCheckpoint { get; private set; }
    public string SlotId => record.Id;
    /// <summary>First of 64 ports assigned to this lease across cooperating pools.
    /// The range is advisory. Individual ports remain available for tools to bind.</summary>
    public int PortStart => claim.PortStart;
    public int PortEnd => PortStart + SlotPool.PortsPerLease - 1;
    public bool IsClean { get; private set; }

    internal SlotLease(SlotPool pool, SlotPool.Claim claim, Workspace workspace, SlotRecord record,
        DerivedPolicy policy, bool clean, StateId state)
    {
        (this.pool, this.claim, this.workspace, this.record, this.policy, IsClean) = (pool, claim, workspace, record, policy, clean);
        before = state;
    }

    private void RequireOpen()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (broken) throw new InvalidOperationException("Slot switch interrupted.");
    }

    public GenerationId Capture(CancellationToken ct = default)
    {
        lock (workspace.Gate)
        {
            RequireOpen();
            LastCheckpoint = workspace.Checkpoint(ct);
            return LastCheckpoint.Id;
        }
    }

    /// <summary>Push a new state to a running reader. Refuse to overwrite uncaptured source edits.</summary>
    public void Follow(GenerationId next, CancellationToken ct = default)
    {
        lock (workspace.Gate)
        {
            RequireOpen();
            workspace.VerifySlot(ct);
            if (next == Current) return;
            var state = workspace.Store.GetStateId(next, ct);
            broken = true;
            record = pool.Switch(claim.Number, workspace, record, next, policy, ct);
            broken = false;
            before = state;
            IsClean = false;
            recorded = false;
            LastCheckpoint = null;
        }
    }

    public Evidence Record(string command, string environment, int exitCode, string outputDigest)
    {
        lock (workspace.Gate)
        {
            RequireOpen();
            ArgumentException.ThrowIfNullOrWhiteSpace(command);
            ArgumentNullException.ThrowIfNull(environment);
            ArgumentNullException.ThrowIfNull(outputDigest);
            var after = workspace.Store.GetStateId(Capture());
            var result = new Evidence(before, after, command, environment, exitCode, outputDigest,
                SlotId, IsClean && !recorded, DateTimeOffset.UtcNow);
            pool.Record(new(result, record.Key.Toolchain, policy, Guarded: true));
            before = after;
            recorded = true;
            return result;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (workspace.Gate)
        {
            if (disposed) return default;
            disposed = true;
            pool.Return(claim, workspace, record, broken);
            return default;
        }
    }
}
