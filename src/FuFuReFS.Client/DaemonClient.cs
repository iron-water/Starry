using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using FuFuReFS.Store;

namespace FuFuReFS.Client;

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
    private readonly HashSet<string> leases = new(StringComparer.Ordinal);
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
        leases.Add(lease.Id);
        pendingFork = false;
        return lease;
    }
    /// <summary>Capture a private workspace checkpoint. The branch head stays unchanged.</summary>
    public Checkpoint Checkpoint(string id) => Call<Checkpoint>(Verb.Checkpoint, id);
    /// <summary>Stop writers and close handles first. Consumes the lease. False indicates a cold discard.</summary>
    public bool Return(string id)
    {
        bool recycled = Call<bool>(Verb.Return, id);
        leases.Remove(id);
        return recycled;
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
                // The connect timeout must not abort a long native materialization or checkpoint.
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                byte[] reply;
                try
                {
                    reply = Protocol.Exchange(connection!, request, deadline.Token).GetAwaiter().GetResult();
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException)
                {
                    // Application-level errors encoded in negative reply lengths throw IOException without breaking framing.
                    // Only discard the persistent pipe when the stream itself broke or timed out.
                    if (connection != null && (!connection.IsConnected || e is EndOfStreamException or OperationCanceledException or InvalidDataException))
                    {
                        transportFailed = true;
                        connection.Dispose();
                        connection = null;
                    }
                    throw;
                }
                return Protocol.Decode(verb, reply);
            }
        }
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
