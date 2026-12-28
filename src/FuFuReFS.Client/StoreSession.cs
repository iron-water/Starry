using System.Buffers.Binary;
using System.Runtime.Versioning;
using FuFuReFS.Store;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Client;

internal interface ILocalSession : IDisposable
{
    object? Execute(Verb verb, string operand, Guid client, uint pid = 0);
}

// One actor owns all workspace handles. Only the store's identity-checked reclaim worker
// may run beside it. A lease requires its original private client session as well as its public ID.
[SupportedOSPlatform("windows")]
internal sealed class StoreSession : ILocalSession
{
    internal delegate WarmPool Register(SnapshotStore store, string branch, WarmPoolOptions options, out int restored);
    private sealed record Active(Workspace Workspace, PrivateDirectories.FileId Identity, Guid Client, SafeProcessHandle? Owner);
    private readonly Dictionary<string, Active> leases = new(StringComparer.Ordinal);
    private readonly PrivateDirectories directories;
    private readonly SnapshotStore store;
    private readonly string branch;
    private readonly WarmPool pool;
    private readonly ResidentJournal? tracker;
    private readonly int restored;
    private readonly Timer drain;
    private readonly bool local;
    private int drainErrors, pending;
    private long lastRequest;
    private bool disposed;

    internal StoreSession(string root, string branch, PipeIdentity owner, int capacity = 1, int maxPending = 16,
        long maxBytes = 8L << 30, Register? register = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        if (capacity is < 1 or > 16 || maxPending < 0 || maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.branch = branch;
        local = register == null;
        directories = new(root, owner, local);
        try
        {
            store = SnapshotStore.Open(directories.Root, new StoreOptions
            {
                ManualReclaimDrain = true, MaxPendingReclaims = maxPending, MaxPendingReclaimBytes = maxBytes,
                ReadIndexCacheEntries = 524_288, CachedLeafPages = 128
            });
            _ = store.Head(branch);
            var options = new WarmPoolOptions { Directory = directories.Pool, Capacity = capacity, MaxConcurrency = 1 };
            if (register == null) pool = store.EnableWorkspaceReuse(branch, options);
            else
            {
                tracker = store.EnableJournalTracking();
                pool = register(store, branch, options, out restored);
            }
            pending = CountPending();
            lastRequest = Environment.TickCount64;
            drain = new Timer(DrainIfIdle, null, 250, Timeout.Infinite);
        }
        catch
        {
            pool?.Dispose();
            tracker?.Dispose();
            directories.Dispose();
            throw;
        }
    }

    public object? Execute(Verb verb, string operand, Guid client, uint pid = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (verb is Verb.Fork or Verb.Status or Verb.Shutdown or Verb.Release && operand.Length != 0)
            throw new InvalidDataException("Unexpected operand.");
        // A monitoring client must not starve the idle worker by polling Status.
        if (verb != Verb.Status) Volatile.Write(ref lastRequest, long.MaxValue);
        try
        {
            // All managed directories stay pinned without FileShare.Delete for the session lifetime,
            // and store reads open no-follow handles and authenticate content digests. Re-verify
            // directory identities on every mutating verb (and on Seal/Drain/Dispose).
            if (verb is not (Verb.ReadFile or Verb.ReadFiles or Verb.Stat or Verb.List or Verb.Status))
                directories.Verify();
            // Process handles identify a specific lifetime even after PID reuse. An abrupt
            // client exit releases only the open lease, never a caller's uncommitted work.
            if (leases.Count != 0) ReleaseExitedClients();
            switch (verb)
            {
                case Verb.ReadFile: return ReadFile(operand);
                case Verb.ReadFiles: return ReadFiles(Protocol.BatchPaths(operand));
                case Verb.Stat: return store.Stat(store.Head(branch), operand);
                case Verb.List:
                    using (var view = store.OpenLogicalWorkspace(branch)) return view.ListDirectory(operand);
                case Verb.Fork:
                    if (leases.Count >= 16) throw new InvalidOperationException("Active workspace limit reached.");
                    string id = Guid.NewGuid().ToString("N");
                    string root = Path.Combine(directories.Work, Guid.NewGuid().ToString("N"));
                    long before = pool.Snapshot().Adopted;
                    var owner = local ? null : PipeIdentity.Watch(pid);
                    try
                    {
                        var workspace = store.Fork(branch, root);
                        try { leases.Add(id, new(workspace, PrivateDirectories.Inspect(root), client, owner)); }
                        catch { workspace.Dispose(); throw; }
                    }
                    catch { owner?.Dispose(); throw; }
                    return new DaemonLease(id, root, pool.Snapshot().Adopted != before);
                case Verb.Checkpoint:
                {
                    var lease = Find(operand, client);
                    var writer = lease.Workspace;
                    using var pin = PrivateDirectories.Hold(writer.Root, lease.Identity);
                    return writer.Checkpoint();
                }
                case Verb.Return:
                    var returning = Get(operand, client);
                    long count = pool.Snapshot().Recycled;
                    returning.Destroy();
                    Release(operand);
                    return pool.Snapshot().Recycled != count;
                case Verb.Destroy:
                    var result = Get(operand, client).TryDestroyDeferred();
                    if (result.Queued) Release(operand);
                    Volatile.Write(ref pending, 1);
                    return result;
                case Verb.Status:
                    var stats = pool.Snapshot();
                    return new DaemonStatus(leases.Count, stats.Ready, stats.Adopted, stats.Recycled, restored,
                        CountPending(), local, Volatile.Read(ref drainErrors), stats.ColdRents, stats.Evicted,
                        tracker?.Statistics ?? default);
                case Verb.Release:
                    foreach (var (key, active) in leases)
                    {
                        if (active.Client != client) continue;
                        Release(key);
                    }
                    return true;
                case Verb.Shutdown:
                    if (leases.Count != 0) throw new InvalidOperationException("Release active workspaces before shutdown.");
                    return true;
                default: throw new InvalidDataException("Unsupported operation.");
            }
        }
        finally { if (verb != Verb.Status) Volatile.Write(ref lastRequest, Environment.TickCount64); }
    }

    private void ReleaseExitedClients()
    {
        foreach (var (key, lease) in leases)
            if (lease.Owner != null && PipeIdentity.HasExited(lease.Owner)) Release(key);
    }

    private void Release(string key)
    {
        if (!leases.Remove(key, out var lease)) return;
        using (lease.Owner) lease.Workspace.Dispose();
    }

    private Active Find(string id, Guid client) => id.Length == 32 && leases.TryGetValue(id, out var lease) && lease.Client == client
        ? lease : throw new IOException("Unknown workspace lease.");

    private Workspace Get(string id, Guid client)
    {
        var active = Find(id, client);
        if (PrivateDirectories.Inspect(active.Workspace.Root) != active.Identity) throw new IOException("Workspace was replaced.");
        return active.Workspace;
    }

    // A point lookup needs only the authenticated root chain and the file and ancestor leaves.
    // Resolving Stat and opening the owner separately would walk the chain twice.
    private byte[] ReadFile(string path)
    {
        using var file = store.TryPagedOpenFile(store.Head(branch), branch, path, null, null,
            static entry => { ValidateFile(entry, Protocol.MaxReply); return true; }, default, out _, out _)
            ?? throw new FileNotFoundException();
        byte[] data = GC.AllocateUninitializedArray<byte>((int)file.Entry.Length);
        ReadVerified(file.Stream, file.Entry, data);
        return data;
    }

    // Both transports check availability and the cached manifest chain once per batch. The GC
    // lease covers all no-follow owner opens, never the pipe write or idle time. Resolve all names
    // and bound the complete reply, including duplicates and lengths, before opening any payload.
    private byte[] ReadFiles(string[] paths) => store.WithPagedFiles(store.Head(branch), paths, ReadBatch);

    private static byte[] ReadBatch(TreeEntry[] entries, Func<int, FileStream> open)
    {
        int offset = Protocol.TableSize(entries.Length);
        int total = offset;
        foreach (var entry in entries)
        {
            ValidateFile(entry, Protocol.MaxReply - total);
            total += (int)entry.Length;
        }

        byte[] reply = GC.AllocateUninitializedArray<byte>(total);
        BinaryPrimitives.WriteInt32LittleEndian(reply, entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            int length = (int)entry.Length;
            BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan((i + 1) * sizeof(int)), length);
            using var file = open(i);
            ReadVerified(file, entry, reply.AsSpan(offset, length));
            offset += length;
        }
        return reply;
    }

    private static void ValidateFile(TreeEntry entry, int remaining)
    {
        if (entry.Kind != EntryKind.File || entry.Sha256 == null) throw new FileNotFoundException();
        if (entry.Length < 0 || entry.Length > remaining) throw new InvalidDataException("Files exceed the transfer limit.");
    }

    private static void ReadVerified(Stream file, TreeEntry entry, Span<byte> data)
    {
        if (file.Length != entry.Length) throw new InvalidDataException("Snapshot length mismatch.");
        file.ReadExactly(data);
        if (!string.Equals(SnapshotStore.ContentDigest(data), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Snapshot content mismatch.");
    }

    private int CountPending() => Directory.EnumerateFiles(directories.Trash, "*.json").Count();

    private void DrainIfIdle(object? state)
    {
        try
        {
            if (Environment.TickCount64 - Volatile.Read(ref lastRequest) >= 200 && Interlocked.Exchange(ref pending, 0) != 0)
            {
                directories.Verify();
                int errors = store.DrainReclaimsAsync().GetAwaiter().GetResult().Count;
                Volatile.Write(ref drainErrors, errors);
                if (errors != 0) Volatile.Write(ref pending, 1);
            }
        }
        catch (Exception)
        {
            Volatile.Write(ref drainErrors, 1);
            Volatile.Write(ref pending, 1);
        }
        finally
        {
            try { drain.Change(Volatile.Read(ref drainErrors) == 0 ? 250 : 5000, Timeout.Infinite); }
            catch (ObjectDisposedException) { } // Shutdown waits for this callback before releasing the pins.
        }
    }

    internal int Seal(Func<WarmPool, int> save)
    {
        directories.Verify();
        ReleaseExitedClients();
        if (leases.Count != 0) return 0;
        return save(pool);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        drain.DisposeAsync().AsTask().GetAwaiter().GetResult();
        using (directories)
        using (tracker)
        using (pool)
        {
            // A forced stop never guesses that active work is disposable.
            foreach (var key in leases.Keys) Release(key);
            directories.Verify();
            if (store.DrainReclaimsAsync().GetAwaiter().GetResult().Count != 0)
                throw new IOException("Deferred reclamation has outstanding errors.");
        }
    }
}
