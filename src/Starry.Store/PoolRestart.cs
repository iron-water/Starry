using System.Security.Cryptography;
using System.Text.Json;

namespace Starry.Store;

public sealed partial class SnapshotStore
{
    internal Guid RestartHeadFile(string branch) => PoolRestartKey.FileId(HeadPath(branch));

    // File.Exists also reports false for an inaccessible record. Only an absent marker means
    // the private directory is not tracked as a live workspace at this exact name.
    internal bool IsUnbound(string root)
    {
        try { _ = File.GetAttributes(WorkspaceFile(root, ".json")); }
        catch (FileNotFoundException) { return true; }
        return false;
    }

    internal static void RemoveEmptyPrivateDirectory(string path, ulong volume, Guid expected)
    {
        if (PoolRestartKey.DirectoryId(path, out ulong serial) != expected || volume != serial)
            throw new IOException("Private directory was replaced.");
        Native.DeleteVerified(path, expected, directory: true);
    }

    // Only the allowlisted, single-instance daemon calls this before serving clients. Keep the
    // private service tree disjoint from Root, as required by CheckRoot and PrepareFork.
    internal WarmPool EnableRestartableReuse(string branch, WarmPoolOptions options, out int restored)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (!options.Enabled || options.Capacity < 1) throw new ArgumentException("An enabled pool is required.", nameof(options));
        string service = Root + ".daemon";
        var managed = options.ForRegistration() with { Directory = Path.Combine(service, "pools", Key(branch)) };
        lock (reusePools)
        {
            if (reusePools.ContainsKey(branch)) throw new InvalidOperationException("Branch already registered.");
            restored = 0;
            WarmPool pool;
            PoolRestartKey? previous = null;
            try
            {
                if (!OperatingSystem.IsWindows()) throw new NotSupportedException("Restart proof requires Windows.");
                string scope = Key(Root.ToUpperInvariant() + "\0" + branch);
                string profile = PoolRestartKey.ProfileFile(scope);
                previous = PoolRestartKey.Start(profile, scope);
                Trees.PrivateDirectory(Path.Combine(service, "work"));
                Trees.PrivateDirectory(managed.Directory!);
                pool = new WarmPool(this, branch, managed, scope, profile, previous, out restored);
            }
            catch (Exception e) when (WarmPool.RestartUnavailable(e))
            {
                // A replaced pool parent cannot be entered even for cleanup. Keep destination
                // validation enabled and let the normal cold fork validate its own parent.
                pool = new WarmPool(this, branch, managed with { Enabled = false }, null, null, null, out restored);
                pool.RestartFailure = e.Message;
            }
            finally
            {
                if (previous?.SigningKey != null) CryptographicOperations.ZeroMemory(previous.SigningKey);
            }
            if (reusePools.TryAdd(branch, pool)) return pool;
            pool.Dispose();
            throw new InvalidOperationException("Branch already registered.");
        }
    }
}

public sealed partial class WarmPool
{
    private readonly bool restartManaged;
    private bool restartSealed;
    private readonly PoolRestartKey? restartOwner;
    private readonly string? restartProfile;
    internal string RestartStatePath => store.PathIn("locks", SnapshotStore.Key(branch) + ".restart");
    internal string? RestartPoolPath => poolRoot;
    internal string? RestartProfilePath => restartProfile;
    internal string? RestartFailure { get; set; }
    internal static bool RestartUnavailable(Exception e) => CanDiscard(e) || e is CryptographicException or
        JsonException or OverflowException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException;

    internal WarmPool(SnapshotStore store, string branch, WarmPoolOptions options, string? scope, string? profile,
        PoolRestartKey? previous, out int restored)
        : this(store, branch, options, registered: true)
    {
        restartManaged = true;
        restored = 0;
        if (scope == null || profile == null || poolRoot == null || registeredRootId is not Guid id) return;
        restartProfile = profile;
        try
        {
            try
            {
                if (previous != null)
                {
                    var dirty = previous with { SigningKey = null, StateId = null };
                    string oldRoot = CheckRestartRoot(previous);
                    try
                    {
                        if (previous.SigningKey != null && CanRestart())
                        {
                            var state = PoolRestartKey.ReadFile(RestartStatePath, MaxRestartBytes, previous.StateId);
                            var entries = RestoreRestart(previous, oldRoot, state);
                            try
                            {
                                foreach (var entry in entries) entry.Recycled!.WatchIdle(store);
                                Native.DeleteVerified(poolRoot, id, directory: true);
                            }
                            catch
                            {
                                foreach (var entry in entries) store.JournalTracker?.Forget(entry.Index);
                                throw;
                            }
                            poolRoot = oldRoot;
                            registeredRootId = previous.Pool;
                            restartOwner = dirty;
                            foreach (var entry in entries) ready.Enqueue(entry);
                            restored = entries.Count;
                            return;
                        }
                    }
                    catch (Exception e) when (RestartUnavailable(e)) { RestartFailure = e.Message; }
                    ReclaimRestart(previous, oldRoot);
                }
            }
            catch (Exception e) when (RestartUnavailable(e)) { RestartFailure = e.Message; }
            if (!CanRestart()) return;
            if (!Guid.TryParseExact(Path.GetFileName(poolRoot).AsSpan("pool-".Length), "N", out Guid name))
                throw new IOException("Invalid private pool name.");
            var storeId = PoolRestartKey.DirectoryId(store.Root, out ulong serial);
            var owner = new PoolRestartKey(scope, serial, storeId, PoolRestartKey.DirectoryId(options.Directory!),
                name, id, RandomNumberGenerator.GetBytes(32));
            CheckRestartRoot(owner);
            owner.Save(restartProfile);
            restartOwner = owner;
        }
        catch (Exception e) when (RestartUnavailable(e)) { RestartFailure = e.Message; }
    }

    private bool CanRestart() => store.Options.Policy == null && !store.Options.TrustMetadataOnRescan;

    private string CheckRestartRoot(PoolRestartKey owner)
    {
        string parent = options.Directory!;
        string root = Path.Combine(parent, "pool-" + owner.PoolName.ToString("N"));
        if (PoolRestartKey.DirectoryId(store.Root, out var serial) != owner.Store || serial != owner.Volume ||
            PoolRestartKey.DirectoryId(parent, out serial) != owner.Parent || serial != owner.Volume ||
            PoolRestartKey.DirectoryId(root, out serial) != owner.Pool || serial != owner.Volume)
            throw new IOException("Private pool root replaced.");
        return root;
    }

    private void CheckEntry(PoolRestartKey owner, string path, Guid id)
    {
        string root = Path.Combine(options.Directory!, "pool-" + owner.PoolName.ToString("N"));
        if (id == Guid.Empty || path != Path.Combine(root, owner.EntryName(id)) ||
            PoolRestartKey.DirectoryId(path, out var serial) != id || serial != owner.Volume)
            throw new IOException("Replaced private pool entry.");
        if (!store.IsUnbound(path)) throw new IOException("Bound workspaces cannot enter the restart pool.");
    }

    private void CheckManagedDestination(string path)
    {
        string parent = Path.Combine(store.Root + ".daemon", "work");
        if (!Trees.PathComparer.Equals(parent, Path.GetDirectoryName(path)) ||
            !Guid.TryParseExact(Path.GetFileName(path), "N", out var id) || id.ToString("N") != Path.GetFileName(path))
            throw new IOException("Not a private daemon workspace.");
        if (OperatingSystem.IsWindows()) _ = PoolRestartKey.DirectoryId(parent);
        else Trees.NoLinks(parent);
    }

    private string ManagedEntryPath(Guid id)
    {
        if (restartOwner == null || id == Guid.Empty) throw new IOException("No restart ownership key.");
        CheckRestartRoot(restartOwner);
        return Path.Combine(poolRoot!, restartOwner.EntryName(id));
    }

    private DirectoryIndex PrepareRestartFork(GenerationId head, ref string path, CancellationToken ct,
        out ForkBaseline? tracking, Action<DirectoryIndex>? admit)
    {
        using var access = store.Enter(ct);
        var (basis, index) = store.AcquireIndex(head, forFork: true, ct);
        admit?.Invoke(index);
        if (index.LinkCount != 0) { tracking = null; return index; }
        CheckRestartRoot(restartOwner!);
        Native.NewDirectory(store.CheckRoot(path));
        var root = PoolRestartKey.DirectoryId(path);
        try
        {
            // Authenticate the empty shell before copying any payload. A crash in Apply leaves
            // a verifiable cleanup receipt and never turns a partially built tree into a hit.
            string target = ManagedEntryPath(root);
            Directory.Move(path, target);
            path = target;
        }
        catch { Native.DeleteVerified(path, root, directory: true); throw; }
        CheckEntry(restartOwner!, path, root);
        tracking = ForkBaseline.Begin(path, basis, index, store.Options);
        if (tracking?.RootId == root) store.Apply(path, new(), index, ct, tracking: tracking, initializing: true);
        else tracking = null;
        return index;
    }

    private void ReclaimRestart(PoolRestartKey owner, string root)
    {
        // Never infer ownership from a name prefix or a failed state document. Authenticate each
        // exact object against the independent service key, including after a forced termination.
        var entries = new List<(string Path, Guid Id)>();
        DirectoryIdentities.Visit(root, entry =>
        {
            if (entry.Directory && entry.Id is Guid id && entry.Name == owner.EntryName(id))
                entries.Add((Path.Combine(root, entry.Name), id));
        }, default, rejectLinks: true);
        foreach (var entry in entries)
        {
            try
            {
                CheckRestartRoot(owner);
                CheckEntry(owner, entry.Path, entry.Id);
                var receipt = store.TryRetireDirectory(entry.Path, entry.Id, default);
                if (!receipt.Queued)
                {
                    // A disabled or exhausted queue cannot absorb additional work. Recheck ownership
                    // before the ordinary synchronous fallback. Never move a substituted directory.
                    CheckRestartRoot(owner);
                    CheckEntry(owner, entry.Path, entry.Id);
                    Trees.DeleteDirectory(entry.Path);
                }
            }
            catch (Exception e) when (RestartUnavailable(e)) { RestartFailure = e.Message; }
        }
        // Only an empty original root can be removed. Unknown, substituted and linked items stay put.
        Native.DeleteVerified(root, owner.Pool, directory: true);
    }

    private void ReleaseRestartOwner(PoolRestartKey owner)
    {
        try
        {
            // Keep receipts for crash recovery or an interrupted deletion. Only remove our own
            // dirty receipt once an identity-checked, empty private pool root has gone away.
            if (restartSealed) return;
            string root = CheckRestartRoot(owner);
            Native.DeleteVerified(root, owner.Pool, directory: true);
            owner.RemoveReceipt(restartProfile!);
        }
        catch (Exception e) when (RestartUnavailable(e)) { RestartFailure = e.Message; }
        finally { CryptographicOperations.ZeroMemory(owner.OwnerKey); }
    }

    // Terminal operation. The daemon stops admission and returns leases first. Plain Dispose never
    // creates a restart ticket. Failed seals leave the entries with ordinary disposal.
    internal int SealForRestart()
    {
        // Never wait under gate: a cancelled builder must settle its reservation and remove its
        // partial directory before CheckInventory and signing, even when the ready queue is full.
        StopBudgetRefill();
        lock (gate)
        {
            if (disposed != 0 || activeOperations != 0 || restartOwner == null || ready.Count == 0) return 0;
            try
            {
                SaveRestart(restartOwner);
                int count = ready.Count;
                restartSealed = true;
                foreach (var entry in ready) store.JournalTracker?.Forget(entry.Index);
                ready.Clear();
                Dispose();
                return count;
            }
            catch (Exception e) when (RestartUnavailable(e)) { RestartFailure = e.Message; return 0; }
        }
    }
}
