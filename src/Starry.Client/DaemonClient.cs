using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Starry.Store;

namespace Starry.Client;

/// <summary>Single-writer client for a local, branch-bound daemon. Use one instance per caller.
/// Supplying fallbackStore permits a direct in-process session if the first connection fails.
/// Once a request is sent the client never changes transports or retries a mutation.</summary>
[SupportedOSPlatform("windows")]
public sealed class DaemonClient : IDisposable
{
    private readonly string pipeName, branch;
    private readonly int timeoutMs;
    private readonly string? fallbackStore;
    private readonly PipeIdentity owner;
    private readonly Guid client = Guid.NewGuid();
    private NamedPipeClientStream? connection;
    private ILocalSession? local;
    private bool remote, transportFailed, disposed;
    // A lease remembers its original service epoch across pipe reconnects. A repeated request
    // can only look up its receipt, even when the first frame may never have reached the server.
    private sealed class Publications(Guid session)
    {
        internal readonly Guid Session = session;
        internal readonly HashSet<Guid> Submitted = [];
    }
    private readonly Dictionary<string, Publications?> leases = new(StringComparer.Ordinal);
    private bool pendingFork;

    public DaemonClient(string pipeName, int timeoutMs = 2000, string? fallbackStore = null, string branch = "main")
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        this.pipeName = Protocol.PipeName(pipeName);
        this.timeoutMs = timeoutMs;
        this.fallbackStore = fallbackStore;
        this.branch = branch;
        owner = PipeIdentity.Current();
    }

    /// <summary>Read and authenticate a complete regular file, up to 128 MiB.</summary>
    public byte[] ReadFile(string path) => Call<byte[]>(Verb.ReadFile, path);
    /// <summary>Read 1–256 regular files at one observed head, in order, including duplicates.
    /// Paths share a 16 KiB UTF-8 budget including separators. The complete reply, including
    /// the length table, must fit in 128 MiB. Any failed check rejects the whole batch.</summary>
    public byte[][] ReadFiles(string[] relativePaths)
    {
        string operand = Protocol.BatchOperand(relativePaths);
        return Protocol.Unpack(Call<byte[]>(Verb.ReadFiles, operand), relativePaths.Length);
    }
    public TreeEntry? Stat(string path) => Call<TreeEntry?>(Verb.Stat, path);
    public IReadOnlyList<TreeEntry> List(string path = "") => Call<IReadOnlyList<TreeEntry>>(Verb.List, path);
    public DaemonLease Fork()
    {
        pendingFork = true;
        var lease = Call<DaemonLease>(Verb.Fork);
        leases.Add(lease.Id, null);
        pendingFork = false;
        return lease;
    }
    /// <summary>Capture a private workspace checkpoint. The branch head stays unchanged.</summary>
    public Checkpoint Checkpoint(string id) => Call<Checkpoint>(Verb.Checkpoint, id);

    /// <summary>Observe the service version, optional operations and current branch head.
    /// Older V2 services without negotiation report NotSupportedException.</summary>
    public DaemonCapabilities Capabilities()
    {
        try { return Call<DaemonCapabilities>(Verb.Capabilities); }
        catch (Protocol.RequestException e)
        {
            throw new NotSupportedException("The daemon did not accept capability negotiation.", e);
        }
    }

    /// <summary>Stop all writers first. Capture a private generation, then publish it only if both the
    /// lease baseline and the bound branch head match expectedHead. Never falls back to Checkpoint.
    /// Use a new nonempty request ID for each attempt (up to 4096 per live lease). Repeating an ID
    /// only queries its original receipt. Resolve unknown outcomes before releasing the lease.</summary>
    public DaemonPublishResult CheckpointAndPublish(string id, GenerationId expectedHead, Guid requestId) =>
        Publication(id, expectedHead, requestId, queryOnly: false);

    /// <summary>Look up a receipt without capturing or publishing. Use the original client, lease,
    /// expected head and request ID. If unavailable (including after restart), reconcile with the
    /// bound branch and workspace before submitting any new request.</summary>
    public DaemonPublishResult QueryPublication(string id, GenerationId expectedHead, Guid requestId) =>
        Publication(id, expectedHead, requestId, queryOnly: true);

    private DaemonPublishResult Publication(string id, GenerationId expectedHead, Guid requestId, bool queryOnly)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (requestId == Guid.Empty) throw new ArgumentException("A publication request ID is required.", nameof(requestId));
        _ = expectedHead.Key;
        if (!leases.TryGetValue(id, out var state))
        {
            if (queryOnly) return DaemonPublishResult.Unknown;
            throw new IOException("Unknown workspace lease.");
        }
        if (state == null)
        {
            var peer = Capabilities();
            if (!peer.SupportsCheckpointAndPublish)
                throw new NotSupportedException("The daemon does not support CheckpointAndPublish.");
            state = new(peer.SessionId);
            leases[id] = state;
        }
        if (!queryOnly && !state.Submitted.Contains(requestId))
        {
            if (state.Submitted.Count >= PublicationHistory.Limit)
                throw new InvalidOperationException("Publication history is full. Use a new lease.");
            state.Submitted.Add(requestId);
        }
        else queryOnly = true;
        var request = new PublicationRequest(id, expectedHead, requestId, state.Session, queryOnly);
        try { return Call<DaemonPublishResult>(Verb.CheckpointAndPublish, request.Encode()); }
        catch (Exception e) when (queryOnly && remote && connection == null && e is TimeoutException or IOException)
        {
            // Failure to reconnect says nothing about the original commit. A complete server
            // rejection (e.g. changed expectation) keeps its live connection and propagates.
            return DaemonPublishResult.Unknown;
        }
    }

    /// <summary>Stop writers and close handles first. Deletes the private workspace and consumes the lease.</summary>
    public bool Return(string id)
    {
        bool returned = Call<bool>(Verb.Return, id);
        leases.Remove(id);
        return returned;
    }
    /// <summary>Stop writers first. If admission fails the lease remains usable and may be retried.</summary>
    public ReclaimReceipt Destroy(string id)
    {
        var receipt = Call<ReclaimReceipt>(Verb.Destroy, id);
        if (receipt.Queued) leases.Remove(id);
        return receipt;
    }
    public DaemonStatus Status() => Call<DaemonStatus>(Verb.Status);
    /// <summary>Stop serving and drain the queue. Refuses to stop with outstanding leases.</summary>
    public void Shutdown()
    {
        Call<bool>(Verb.Shutdown);
        Dispose();
    }

    private T Call<T>(Verb verb, string operand = "") => (T)Call(verb, operand)!;

    // Isolated so remote-only clients never JIT StoreSession or load SnapshotStore.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ILocalSession OpenLocal() => new StoreSession(fallbackStore!, branch, owner);

    private object? Call(Verb verb, string operand)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        byte[] request = Protocol.Request(verb, operand, client);
        using var trace = SessionTrace.BeginClient(client, verb);
        if (local == null)
        {
            if (connection == null)
            {
                NamedPipeClientStream? opened = null;
                try
                {
                    opened = PipeIdentity.ConnectPipe(pipeName, timeoutMs);
                    owner.VerifyServer(opened);
                    connection = opened;
                    transportFailed = false;
                    opened = null;
                }
                catch (Exception e) when (!remote && fallbackStore != null && e is TimeoutException or UnauthorizedAccessException or IOException)
                {
                    opened?.Dispose();
                    local = OpenLocal();
                }
                catch
                {
                    opened?.Dispose();
                    throw;
                }
            }
            if (local == null)
            {
                remote = true;
                trace?.Connected();
                // The connect timeout must not abort a long native materialization or checkpoint.
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                try
                {
                    byte[] reply = Protocol.Exchange(connection!, request, deadline.Token).GetAwaiter().GetResult();
                    return Protocol.Decode(verb, reply);
                }
                catch (Protocol.RequestException) { throw; } // Complete application error; framing remains intact.
                catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException or
                    ArgumentException or FormatException)
                {
                    transportFailed = true;
                    connection!.Dispose();
                    connection = null;
                    // The pointer may already have moved. Never retry or switch to the fallback store.
                    if (verb == Verb.CheckpointAndPublish) return DaemonPublishResult.Unknown;
                    throw;
                }
            }
        }
        trace?.Connected();
        return local.Execute(verb, operand, client);
    }

    public void Dispose()
    {
        if (disposed) return;
        if (remote && !transportFailed && (leases.Count != 0 || pendingFork))
        {
            // Release handles only. An abandoned directory may still contain uncommitted work.
            try { Call<bool>(Verb.Release); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException) { }
        }
        disposed = true;
        connection?.Dispose();
        connection = null;
        local?.Dispose();
    }
}
