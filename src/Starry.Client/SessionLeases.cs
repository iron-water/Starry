using Microsoft.Win32.SafeHandles;
using Starry.Store;

namespace Starry.Client;

internal sealed partial class StoreSession
{
    private enum Phase { Reserved, Building, Delivered, Closing, Released }

    private sealed class Active(Guid client, uint pid, SafeProcessHandle? owner)
    {
        internal readonly object Execution = new();
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly Guid Client = client;
        internal readonly uint Pid = pid;
        internal readonly SafeProcessHandle? Owner = owner;
        internal readonly PublicationHistory Publications = new();
        internal Phase Phase;
        internal Workspace? Workspace;
        internal PrivateDirectories.FileId Identity;

        // Called under state. The original process handle, not just a reusable PID,
        // must still denote a live process. Only a local session has no process handle.
        internal bool Exited => Owner != null && PipeIdentity.HasExited(Owner);
    }

    private readonly Dictionary<string, Active> leases = new(StringComparer.Ordinal);
    private readonly PublicationSession publications = new();
    // A Release spans every connection of this client/process, not just the current pipe.
    // Keep this fence only for concurrent requests, never a permanent list of past clients.
    private readonly Dictionary<(Guid Client, uint Pid), int> releases = [];

    private Active? Admit(Verb verb, Guid client, uint pid, bool busy, SessionTrace? trace)
    {
        var key = (client, pid);
        var lease = verb == Verb.Fork ? new Active(client, pid, local ? null : PipeIdentity.Watch(pid)) : null;
        try
        {
            lock (state)
            {
                ObjectDisposedException.ThrowIf(stopping, this);
                if (lease != null)
                {
                    if (lease.Exited) throw new UnauthorizedAccessException();
                    if (releases.ContainsKey(key)) throw new IOException("Client is releasing its workspaces.");
                    if (leases.Count >= 16) throw new InvalidOperationException("Active workspace limit reached.");
                    // Publish the reservation before any wait for serial dispatch, disk or pool.
                    // Release on another pipe can now find even a queued, unbuilt lease.
                    leases.Add(lease.Id, lease);
                }
                if (verb == Verb.Release) releases[key] = releases.GetValueOrDefault(key) + 1;
                inFlight++;
                if (busy) foreground++;
                if (trace != null) trace.InFlight = inFlight;
                return lease;
            }
        }
        catch { lease?.Owner?.Dispose(); throw; }
    }

    private DaemonLease Fork(Active lease, CancellationToken ct, SessionTrace? trace, Func<bool>? connected)
    {
        var root = Path.Combine(directories.Work, Guid.NewGuid().ToString("N"));
        lock (lease.Execution)
        {
            lock (state)
            {
                if (stopping || lease.Phase != Phase.Reserved || lease.Exited || releases.ContainsKey((lease.Client, lease.Pid)))
                    throw new IOException("Reservation cancelled.");
                lease.Phase = Phase.Building;
            }
            try
            {
                trace?.StartWork();
                var workspace = lease.Workspace = pool.ForkReusable(root, out bool hit, ct, enterCold: () =>
                {
                    trace?.WaitingForCold();
                    var slot = Take(cold, ct, null); // cold_wait_ms has its own interval
                    trace?.StartCold();
                    return slot;
                });
                trace?.Rented(hit);
                directories.Verify();
                lease.Identity = PrivateDirectories.Inspect(root);
                using var pin = PrivateDirectories.Hold(root, lease.Identity);
                if (connected != null && !connected()) throw new IOException("Client disconnected before delivery.");
                if (!workspace.InitialBinding.Owned || workspace.InitialBinding.Identity != lease.Identity.Id ||
                    workspace.Root != root || workspace.Current != workspace.Base || store.Head(branch) != workspace.Base)
                    throw new IOException("Workspace or branch changed before delivery.");
                var reply = new DaemonLease(lease.Id, root, hit);
                lock (state)
                {
                    ct.ThrowIfCancellationRequested();
                    if (stopping || lease.Phase != Phase.Building || lease.Exited || releases.ContainsKey((lease.Client, lease.Pid)))
                        throw new IOException("Reservation cancelled before delivery.");
                    lease.Phase = Phase.Delivered;
                }
                return reply;
            }
            catch
            {
                // Before the wire handoff there cannot be client edits. Never sweep by name:
                // use the binding's owned flag, no-link and identity checks, bypassing reuse.
                if (lease.Workspace is { } unissued && unissued.Root == root &&
                    unissued.InitialBinding is { Owned: true, Identity: Guid identity } &&
                    PrivateDirectories.Inspect(root).Id == identity)
                    unissued.DestroyPermanently(default);
                throw;
            }
        }
    }

    private object Mutate(Verb verb, string operand, Guid client, uint pid, SessionTrace? trace)
    {
        PublicationRequest publication = default;
        string id = operand;
        if (verb == Verb.CheckpointAndPublish)
        {
            publication = PublicationRequest.Parse(operand);
            if (!publications.Owns(publication)) return DaemonPublishResult.Unknown;
            id = publication.Lease;
        }
        Active lease;
        lock (state)
        {
            if (id.Length != 32 || !leases.TryGetValue(id, out lease!) || lease.Phase != Phase.Delivered ||
                lease.Client != client || lease.Pid != pid || lease.Exited || releases.ContainsKey((client, pid))) throw Unknown();
        }
        // The strong reference is safe to wait on, not permission to use the handle.
        // Recheck after acquiring the lock: a close or owner exit may have won the race.
        long waiting = SessionTrace.Timestamp(trace);
        lock (lease.Execution)
        {
            trace?.Waited(waiting);
            lock (state)
                if (lease.Phase != Phase.Delivered || lease.Exited || releases.ContainsKey((client, pid))) throw Unknown();
            var workspace = lease.Workspace!;
            if (verb is Verb.Checkpoint or Verb.CheckpointAndPublish)
            {
                using var pin = PrivateDirectories.Hold(workspace.Root, lease.Identity);
                if (verb == Verb.CheckpointAndPublish)
                    return lease.Publications.Execute(publication, store, branch, workspace, trace);
                trace?.StartWork();
                return workspace.Checkpoint();
            }

            // A root pin denying rename is incompatible with retirement. Validate first,
            // then use the store's own identity-checked transfer under the same lease lock.
            if (PrivateDirectories.Inspect(workspace.Root) != lease.Identity) throw new IOException("Workspace was replaced.");
            trace?.StartWork();
            try
            {
                if (verb == Verb.Return)
                {
                    bool recycled = workspace.DestroyForReuse();
                    Close(lease);
                    return recycled;
                }
                var result = workspace.TryDestroyDeferred();
                if (result.Queued) Close(lease); // rejected admission leaves the live lease intact
                return result;
            }
            catch
            {
                // Cleanup after a successful directory move can itself fail. An already
                // consumed handle must not occupy a slot forever. Keep a retryable original.
                try { workspace.CheckOpen(); }
                catch (Exception e) when (e is ObjectDisposedException or IOException or UnauthorizedAccessException or
                    System.ComponentModel.Win32Exception) { Close(lease); }
                throw;
            }
            finally
            {
                if (verb == Verb.Destroy) Volatile.Write(ref pending, 1); // after intent/rename settles
            }
        }

        static IOException Unknown() => new("Unknown workspace lease.");
    }

    // A failed pipe write may have reached the caller. Release just that handle, never
    // destroy a possibly delivered directory or invalidate the caller's other leases.
    internal void LostForkReply(string id, Guid client, uint pid) =>
        ReleaseWhere(lease => lease.Id == id && lease.Client == client && lease.Pid == pid);

    private void ReleaseExitedClients()
    {
        if (!local) ReleaseWhere(static lease => lease.Exited);
    }

    private void ReleaseWhere(Predicate<Active> match)
    {
        List<Active>? closing = null;
        lock (state)
        {
            foreach (var lease in leases.Values)
            {
                if (!match(lease)) continue;
                lease.Phase = Phase.Closing;
                (closing ??= []).Add(lease);
            }
        }
        if (closing == null) return;
        Exception? failure = null;
        foreach (var lease in closing)
        {
            try { lock (lease.Execution) Close(lease); }
            catch (Exception e) when (e is not OutOfMemoryException) { failure ??= e; }
        }
        if (failure != null) throw new IOException("Could not release all workspace resources.", failure);
    }

    // Called with Execution held. Keep the slot counted until teardown has completed.
    private void Close(Active lease)
    {
        lock (state)
        {
            if (lease.Phase == Phase.Released) return;
            lease.Phase = Phase.Closing;
        }
        try { lease.Workspace?.Dispose(); }
        finally
        {
            lock (state)
            {
                leases.Remove(lease.Id);
                lease.Phase = Phase.Released;
            }
            lease.Owner?.Dispose();
        }
    }
}
