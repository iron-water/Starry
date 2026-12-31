using System.ComponentModel;
using System.IO.Enumeration;
using System.Text.Json.Serialization;

namespace Starry.Store;

public sealed record SlotKey(string Toolchain, string Dependencies);
public enum DerivedPolicy { Trust, CleanAffected, CleanAll }

[JsonConverter(typeof(JsonStringEnumConverter<SlotPhase>))]
internal enum SlotPhase { Switching, Leased, Idle, Isolated }
internal sealed record SlotRecord(string Id, SlotKey Key, GenerationId Current, string? Affinity, SlotPhase Phase,
    string PolicyVersion, Guid? Identity = null, bool OutputsMatchInputs = false);

/// <summary>A bounded set of private projections. The lock lives outside the command's tree
/// and spans validation, switching, the lease and return, including across processes.</summary>
public sealed class SlotPool : IAsyncDisposable
{
    private const int RangeCount = 512;
    internal const int PortsPerLease = 64;
    private readonly SnapshotStore store;
    private readonly string root;
    private readonly int capacity;
    private readonly Action<string>? seed;
    private readonly RecycleProof?[] proofs;
    private readonly CancellationTokenSource shutdown = new();
    private readonly SemaphoreSlim admission;
    private readonly SlotEvidence evidence;
    private static readonly GenerationDeltaOptions FullDelta = new() { IncludeSnapshotOnly = true };

    public IReadOnlyList<string> ProjectFiles { get; init; } =
        ["*.csproj", "*.fsproj", "*.vbproj", "*.vcxproj", "package.json", "Cargo.toml", "CMakeLists.txt"];

    public SlotPool(SnapshotStore store, string root, int? capacity = null, Action<string>? seed = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        this.seed = seed;
        this.capacity = capacity ?? Math.Max(2, Environment.ProcessorCount / 4);
        if (this.capacity is < 1 or > RangeCount) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.root = Trees.PrivateDirectory(store.CheckRoot(root));
        using var gate = AtomicFiles.Lock(Path.Combine(this.root, "pool.lock"), default);
        string config = Path.Combine(this.root, "pool.json");
        if (!File.Exists(config)) SnapshotStore.Write(config, store.Root, overwrite: false);
        if (!Trees.PathComparer.Equals(SnapshotStore.Read<string>(config), store.Root))
            throw new IOException("Slot pool belongs to a different store.");
        proofs = new RecycleProof?[this.capacity];
        admission = new(this.capacity, this.capacity);
        evidence = new(this.root);
        RecoverInterrupted();
    }

    public Evidence? FindEvidence(StateId state, string command, string environment, bool requireClean = false) =>
        evidence.Find(state, command, environment, requireClean);
    public bool IsFlaky(StateId state) => evidence.Flaky(state);
    public IReadOnlyList<Evidence> PendingRechecks() => evidence.Pending();
    public DerivedPolicy EffectivePolicy(string toolchain, DerivedPolicy requested = DerivedPolicy.CleanAffected) =>
        evidence.Policy(toolchain, requested);

    public async ValueTask<SlotLease> BorrowAsync(GenerationId target, SlotKey key,
        DerivedPolicy derived = DerivedPolicy.CleanAffected, string? affinity = null, bool requireClean = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Toolchain);
        ArgumentNullException.ThrowIfNull(key.Dependencies);
        if (!Enum.IsDefined(derived)) throw new ArgumentOutOfRangeException(nameof(derived));
        ObjectDisposedException.ThrowIf(shutdown.IsCancellationRequested, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
        ct = linked.Token;
        await admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var winner = Select(target, key, affinity, requireClean, ct);
                if (winner != null)
                {
                    try
                    {
                        if (winner.TryReservePorts(ct))
                        {
                            var policy = EffectivePolicy(key.Toolchain, derived);
                            return Prepare(winner, target, key, affinity, policy, requireClean, ct);
                        }
                    }
                    catch { winner.Dispose(); throw; }
                    winner.Dispose(); // All ranges are busy. Retry without holding a projection lock.
                }
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
        catch { admission.Release(); throw; }
    }

    internal sealed class Claim(int number, FileStream guard, SlotRecord? previous) : IDisposable
    {
        internal int Number { get; } = number;
        internal FileStream Guard { get; } = guard;
        internal SlotRecord? Previous { get; } = previous;
        internal int PortStart { get; private set; }
        private Mutex? reservation;

        // Pool-local ordinals are only preferences. The lifetime of the named handle
        // coordinates all pools, even across processes. No thread owns the mutex, so an
        // async continuation can close it and a crash leaves no persistent allocation.
        internal bool TryReservePorts(CancellationToken ct)
        {
            for (int i = 0; i < RangeCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                int start = 16384 + (Number + i) % RangeCount * PortsPerLease;
                Mutex marker;
                bool created;
                try
                {
                    marker = new Mutex(false, $"Starry.SlotPorts.{start}",
                        new NamedWaitHandleOptions { CurrentSessionOnly = false, CurrentUserOnly = false }, out created);
                }
                catch (UnauthorizedAccessException) { continue; } // Another user owns this range.
                if (!created) { marker.Dispose(); continue; }
                reservation = marker;
                PortStart = start;
                return true;
            }
            return false;
        }

        public void Dispose()
        {
            try { Guard.Dispose(); }
            finally { reservation?.Dispose(); }
        }
    }

    private string Metadata(int n) => Path.Combine(root, $"slot-{n}.json");
    private string DirectoryFor(SlotRecord record)
    {
        if (!Guid.TryParseExact(record.Id, "N", out _)) throw new InvalidDataException("Invalid slot identifier.");
        return Path.Combine(root, record.Id);
    }

    private FileStream? TryAcquire(int n)
    {
        try { return new(Path.Combine(root, $"slot-{n}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) when ((e.HResult & 65535) is 11 or 32 or 33) { return null; }
    }

    // Live cross-process owners retain the file lock. An abandoned command may contain
    // user changes, while a transition is disposable only with a matching owned binding.
    private void RecoverInterrupted()
    {
        for (int n = 0; n < capacity; n++)
        {
            var metadata = Metadata(n);
            if (!File.Exists(metadata)) continue;
            using var guard = TryAcquire(n);
            if (guard == null || !File.Exists(metadata)) continue;
            var old = SnapshotStore.Read<SlotRecord>(metadata);
            if (old.Phase == SlotPhase.Idle) continue;
            var path = DirectoryFor(old);
            if (old.Phase == SlotPhase.Switching)
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        using var ws = OpenOwned(path, old);
                        CheckLocks(ws, default);
                        ws.Destroy();
                    }
                    else store.ForgetWorkspace(path);
                }
                catch (Exception e) when (Unavailable(e)) { Isolate(n, old); }
            }
            else Isolate(n, old);
            File.Delete(metadata);
        }
    }

    private Workspace OpenOwned(string path, SlotRecord old)
    {
        var ws = store.OpenSlotWorkspace(path);
        if (ws.InitialBinding.Owned && (old.Identity == null || old.Identity == ws.InitialBinding.Identity)) return ws;
        ws.Dispose();
        throw new IOException("Slot root changed.");
    }

    private Claim? Select(GenerationId target, SlotKey key, string? affinity, bool clean, CancellationToken ct)
    {
        Claim? best = null;
        (int Rank, int Distance) score = (int.MaxValue, int.MaxValue);
        try
        {
            for (int n = 0; n < capacity; n++)
            {
                ct.ThrowIfCancellationRequested();
                var guard = TryAcquire(n);
                if (guard == null) continue;
                try
                {
                    var metadata = Metadata(n);
                    SlotRecord? old = File.Exists(metadata) ? SnapshotStore.Read<SlotRecord>(metadata) : null;
                    bool match = !clean && old is { Phase: SlotPhase.Idle } && old.Key == key &&
                        old.PolicyVersion == store.Options.PolicyVersion;
                    int rank = !match ? old == null ? 2 : 3 : affinity != null && affinity == old!.Affinity ? 0 : 1;
                    if (rank > score.Rank) continue;
                    int distance = 0;
                    if (match && old!.Current != target)
                    {
                        try { distance = store.DiffLogicalDelta(old.Current, target, FullDelta, ct).Changes.Count; }
                        catch (Exception e) when (Unavailable(e)) { rank = 3; distance = int.MaxValue; }
                    }
                    if ((rank, distance).CompareTo(score) >= 0) continue;
                    best?.Dispose();
                    best = new(n, guard, old);
                    score = (rank, distance);
                    if (rank == 0 && distance == 0) break;
                }
                finally { if (best?.Guard != guard) guard.Dispose(); }
            }
            return best;
        }
        catch { best?.Dispose(); throw; }
    }

    private static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception;

    private SlotLease Prepare(Claim claim, GenerationId target, SlotKey key, string? affinity, DerivedPolicy policy,
        bool clean, CancellationToken ct)
    {
        using var access = store.Enter(ct);
        store.EnsureAvailable(target);
        var state = store.GetStateId(target, ct);
        var old = claim.Previous;
        int n = claim.Number;
        var cached = Interlocked.Exchange(ref proofs[n], null);
        if (old != null)
        {
            var path = DirectoryFor(old);
            if (old.Phase is SlotPhase.Leased or SlotPhase.Isolated) Isolate(n, old);
            else
            {
                Workspace? ws = null;
                try
                {
                    if (Directory.Exists(path))
                    {
                        ws = OpenOwned(path, old);
                        CheckLocks(ws, ct);
                        if (!clean && old.Phase == SlotPhase.Idle && old.Key == key && old.Current == ws.Current &&
                            old.PolicyVersion == store.Options.PolicyVersion && !evidence.Invalid(old.Id))
                        {
                            ws.VerifySlot(ct, cached);
                            var next = old with { Affinity = affinity };
                            next = Switch(n, ws, next, target, policy, ct, borrowing: true);
                            var lease = new SlotLease(this, claim, ws, next, policy, false, state);
                            ws = null;
                            return lease;
                        }
                        Save(n, old with { Phase = SlotPhase.Switching });
                        ws.Destroy(ct);
                    }
                    else store.ForgetWorkspace(path, ct);
                }
                catch (Exception e) when (Unavailable(e)) { Isolate(n, old); }
                finally { ws?.Dispose(); }
            }
        }
        var fresh = new SlotRecord(Guid.NewGuid().ToString("N"), key, target, affinity, SlotPhase.Switching, store.Options.PolicyVersion);
        Save(n, fresh);
        if (cached != null) store.JournalTracker?.Forget(cached.Index);
        var workspace = store.ForkSlot(target, DirectoryFor(fresh), ct);
        try
        {
            fresh = fresh with { Identity = workspace.InitialBinding.Identity };
            seed?.Invoke(workspace.Root);
            workspace.VerifySlot(ct);
            ct.ThrowIfCancellationRequested();
            fresh = fresh with { Phase = SlotPhase.Leased, OutputsMatchInputs = true };
            Save(n, fresh);
            return new(this, claim, workspace, fresh, policy, true, state);
        }
        catch { workspace.Dispose(); throw; }
    }

    private void Save(int n, SlotRecord record) => SnapshotStore.Write(Metadata(n), record);
    private void Isolate(int n, SlotRecord record)
    {
        var isolated = record with { Phase = SlotPhase.Isolated };
        Save(n, isolated);
        SnapshotStore.Write(Path.Combine(root, $"isolated-{record.Id}.json"), isolated);
    }

    internal SlotRecord Switch(int n, Workspace ws, SlotRecord record, GenerationId target, DerivedPolicy policy,
        CancellationToken ct, bool borrowing = false)
    {
        using var access = store.Enter(ct);
        store.EnsureAvailable(target);
        Save(n, record with { Phase = SlotPhase.Switching });
        var changes = ws.Current == target ? [] : store.DiffLogicalDelta(ws.Current, target, FullDelta, ct).Changes;
        // Checkpoint can advance Current while the command also writes outputs. The
        // delta to the next target (even an empty one) cannot tell when they were built.
        bool edited = !record.OutputsMatchInputs || ws.Current != record.Current;
        bool cleaned = CleanDerived(ws.Root, record.Key, policy, changes, edited, ct);
        if (ws.Current != target) ws.SwitchSlot(target, changes, ct);
        // Excluded files may have been edited by the previous tenant. Always refresh
        // them at handoff, even with Trust and an unchanged target. Follow only needs
        // to restore the seeds when cleaning may have removed a derived file.
        if (seed != null && (borrowing || cleaned))
        {
            seed(ws.Root);
            ws.VerifySlot(ct);
        }
        ct.ThrowIfCancellationRequested();
        var next = record with { Phase = SlotPhase.Leased, Current = target, OutputsMatchInputs = true };
        Save(n, next);
        return next;
    }

    private bool CleanDerived(string path, SlotKey key, DerivedPolicy policy, IReadOnlyList<TreeChange> changes,
        bool edited, CancellationToken ct)
    {
        // A custom MSBuild target can keep compiling generated sources after their
        // inputs disappear. Keep ordinary incremental edits hot, even in this profile.
        bool msbuild = key.Toolchain.Equals("dotnet-msbuild", StringComparison.OrdinalIgnoreCase);
        if (policy == DerivedPolicy.Trust && !msbuild) return false;
        var affected = new HashSet<string>(Trees.PathComparer);
        bool Definition(string file) => ProjectFiles.Any(p => FileSystemName.MatchesSimpleExpression(p, Path.GetFileName(file), true));
        bool all = edited || policy == DerivedPolicy.CleanAll;
        if (!all) foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            string name = change.RelativePath;
            // Imports can affect projects outside the directory containing the file.
            if (msbuild && (name.EndsWith(".props", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))) { all = true; break; }
            bool definition = Definition(name);
            if (!definition && (change.Before == null || change.After?.RelativePath == name && change.Before.Kind == change.After.Kind)) continue;
            string? parent = Path.GetDirectoryName(name);
            while (parent != null && !definition && !Directory.EnumerateFiles(Path.Combine(path, parent)).Any(Definition))
                parent = Path.GetDirectoryName(parent);
            if (parent == null) { all = true; break; }
            affected.Add(parent);
        }
        if (!all && affected.Count == 0) return false;
        var stack = new Stack<(string Relative, bool Clean)>();
        stack.Push(("", all || affected.Contains("")));
        while (stack.TryPop(out var visit))
        {
            ct.ThrowIfCancellationRequested();
            var folder = Path.Combine(path, visit.Relative);
            bool clean = visit.Clean;
            if (!all && visit.Relative.Length > 0 && Directory.EnumerateFiles(folder).Any(Definition))
                clean = affected.Contains(visit.Relative);
            foreach (var child in Directory.EnumerateFileSystemEntries(folder))
            {
                var relative = Path.Combine(visit.Relative, Path.GetFileName(child));
                var kind = store.PolicyOf(relative);
                if (kind == EntryPolicy.Exclude) continue;
                var flags = File.GetAttributes(child);
                bool directory = flags.HasFlag(FileAttributes.Directory);
                bool link = flags.HasFlag(FileAttributes.ReparsePoint);
                if (kind == EntryPolicy.Derived)
                {
                    if (!clean) continue;
                    if (directory && !link) SnapshotStore.DeletePlainTree(child, ct);
                    else Trees.DeleteSingleEntry(child, directory);
                }
                else if (directory && !link) stack.Push((relative, clean || affected.Contains(relative)));
            }
        }
        return true;
    }

    // Probe all regular files, including ignored compiler outputs. An external lock
    // quarantines the entire projection, even if the next delta would leave it alone.
    private static void CheckLocks(Workspace workspace, CancellationToken ct)
    {
        workspace.CheckOpen(ct);
        workspace.CheckSlotTopology(ct);
        var path = workspace.Root;
        var stack = new Stack<string>();
        stack.Push(path);
        while (stack.TryPop(out var dir))
            DirectoryIdentities.Visit(dir, entry =>
            {
                if (entry.Link) return;
                var file = Path.Combine(dir, entry.Name);
                if (entry.Directory) { stack.Push(file); return; }
                using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.None);
            }, ct, rejectLinks: true);
    }

    internal void Return(Claim claim, Workspace workspace, SlotRecord record, bool broken)
    {
        try
        {
            if (broken) return; // Leave the durable switching marker for the next borrower.
            try
            {
                CheckLocks(workspace, default);
                workspace.Checkpoint();
                workspace.VerifySlot(default);
                record = record with
                {
                    Current = workspace.Current, Phase = SlotPhase.Idle,
                    OutputsMatchInputs = workspace.Current == record.Current
                };
                var proof = workspace.ReleaseSlot();
                proofs[claim.Number] = proof;
                if (shutdown.IsCancellationRequested) ForgetProof(claim.Number);
                Save(claim.Number, record);
            }
            catch (Exception e) when (Unavailable(e))
            {
                // A locked or unreadable source remains in a recoverable workspace.
                Isolate(claim.Number, record);
            }
        }
        finally
        {
            try { workspace.Dispose(); }
            finally
            {
                try { claim.Dispose(); }
                finally { admission.Release(); }
            }
        }
    }

    internal void Record(EvidenceRecord row) => evidence.Append(row);
    private void ForgetProof(int n)
    {
        var proof = Interlocked.Exchange(ref proofs[n], null);
        if (proof != null) store.JournalTracker?.Forget(proof.Index);
    }

    public ValueTask DisposeAsync()
    {
        shutdown.Cancel();
        for (int i = 0; i < capacity; i++) ForgetProof(i);
        return default;
    }
}
