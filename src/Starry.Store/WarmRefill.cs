using System.Diagnostics;

namespace Starry.Store;

/// <summary>Opt-in limits for a single, non-queued background builder. A rent below the low
/// watermark requests up to the recent rent count, clamped between the two watermarks and by
/// pool capacity. Foreground operations preempt a burst. Blocked passes await new demand or
/// notification that a blocking reclaim queue has drained.</summary>
public sealed record WarmRefillBudget
{
    /// <summary>Minimum ready threshold. It rises to half the current demand target during bursts.</summary>
    public int LowWatermark { get; init; } = 1;
    public int HighWatermark { get; init; } = 16;
    public TimeSpan QuietPeriod { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan DemandWindow { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Logical file bytes in the idle pool including the proposed copy. Zero disables refill.</summary>
    public long MaxPoolBytes { get; init; } = 2L << 30;
    /// <summary>Free space to leave after a full logical copy and any known cluster rounding. This
    /// admission check is not a reservation against other writers or filesystem metadata.</summary>
    public long MinFreeBytes { get; init; } = 1L << 30;
    /// <summary>By default even one outstanding reclaim pauses speculative I/O.</summary>
    public int MaxPendingReclaims { get; init; }
    public long MaxPendingReclaimBytes { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(LowWatermark, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(HighWatermark, LowWatermark);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxPoolBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(MinFreeBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxPendingReclaims);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxPendingReclaimBytes);
        if (QuietPeriod < TimeSpan.Zero || QuietPeriod.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(QuietPeriod));
        if (DemandWindow <= QuietPeriod) throw new ArgumentOutOfRangeException(nameof(DemandWindow));
    }
}

/// <summary>Per-pool budgeted refill statistics. AdmittedBytes is the logical payload allowed
/// before copying (including interrupted attempts), not physical writes. Unused counts copies
/// discarded before delivery in this process. Elapsed excludes the quiet period. ProcessCpu is
/// process-wide CPU sampled over the same intervals, not exclusive worker CPU.</summary>
public readonly record struct WarmRefillSnapshot(bool Pending, int Target, long Built, long AdmittedBytes,
    long Unused, long Skipped, long Preempted, long Failures, TimeSpan Elapsed, TimeSpan ProcessCpu, string? LastReason);

public sealed partial class SnapshotStore
{
    // A standalone pool can be used where no journal is available. A speculative copy there
    // requires a fresh scan without a prior index, identity vector or metadata-trust shortcut.
    internal void VerifyRefill(string root, DirectoryIndex expected, CancellationToken ct)
    {
        // Do not apply exclusion policies here. Even an ignored name must not reach a tenant.
        var directories = new Stack<string>();
        directories.Push(string.Empty);
        int seen = 0;
        while (directories.TryPop(out string? directory))
        {
            var folder = Path.Combine(root, directory);
            Trees.NoLinks(folder);
            DirectoryIdentities.Visit(folder, entry =>
            {
                string path = Path.Combine(directory, entry.Name);
                if (entry.Link || !expected.Items.TryGetValue(path, out var item) || item.Path != path ||
                    (item.Entry.Kind == EntryKind.Directory) != entry.Directory ||
                    OperatingSystem.IsWindows() && (item.Attributes & PortableFlags) != (entry.Attributes & PortableFlags))
                    throw new InvalidDataException("Unexpected speculative entry.");
                if (entry.Directory) directories.Push(path);
                else
                {
                    string file = Path.Combine(root, path);
                    if (!FidelityPlatform.TryProbe(file, out var info) || !info.Regular || info.Links != 1 ||
                        !OperatingSystem.IsWindows() && item.Entry.Mode is { } mode && File.GetUnixFileMode(file) != mode)
                        throw new InvalidDataException("Invalid speculative file.");
                    VerifyLive(root, item with { Entry = item.Entry with { FileId = null } }, ct, null);
                }
                seen++;
            }, ct, rejectLinks: true);
        }
        if (seen != expected.Items.Count) throw new InvalidDataException("Missing speculative entry.");
    }

    // Match reclamation's lock order (shared store lease, then admission). Do not finish a move,
    // delete a job or perform a recursive scan on the speculative path. Unknown pressure blocks it.
    internal bool CanRefill(WarmRefillBudget budget, CancellationToken ct)
    {
        using var admission = Admission(ct);
        try { _ = File.GetAttributes(Trash); }
        catch (DirectoryNotFoundException) { return true; }
        catch (FileNotFoundException) { return true; }
        Trees.NoLinks(Trash);
        int count = 0;
        long remaining = budget.MaxPendingReclaimBytes;
        foreach (string path in Directory.EnumerateFiles(Trash))
        {
            ct.ThrowIfCancellationRequested();
            if (path.EndsWith(".pending", StringComparison.OrdinalIgnoreCase)) return false;
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            if (++count > budget.MaxPendingReclaims) return false;
            var intent = Read<Intent>(path);
            if (intent.Failure != null || intent.Bytes < 0 || intent.Bytes > remaining) return false;
            remaining -= intent.Bytes;
        }
        return true;
    }
}

public sealed partial class WarmPool
{
    private readonly RefillController? refill;
    private sealed class RefillPaused(string reason) : Exception(reason);

    private static FidelityFileId RefillIdentity(string path)
    {
        if (OperatingSystem.IsWindows()) return new(0, 0, Native.FileIdentity(path));
        return FidelityPlatform.TryProbe(path, out var info) ? info.Id : throw new IOException("Missing pool identity.");
    }

    // Session reads and cold-fork admission use this scope too. Do not hold the lease table lock
    // while calling it. Enter/Exit also cover explicit warming, eviction, return and same-path refork.
    internal IDisposable? EnterForeground()
    {
        if (refill == null) return null;
        Enter();
        return new Foreground(this);
    }

    private sealed class Foreground(WarmPool pool) : IDisposable
    {
        private WarmPool? owner = pool;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Exit();
    }

    internal void ReclaimsDrained()
    {
        if (refill == null) return;
        lock (gate) refill.ReclaimsDrained();
    }

    private void StopBudgetRefill()
    {
        if (refill == null) return;
        Task? worker;
        lock (gate) worker = refill.Stop();
        worker?.GetAwaiter().GetResult();
    }

    // All mutable scheduling state belongs to pool.gate. No I/O, timer waits or joins under it.
    private sealed class RefillController(WarmPool pool, WarmRefillBudget budget)
    {
        internal readonly FidelityFileId RootId = RefillIdentity(pool.poolRoot!);
        private readonly int low = Math.Min(pool.options.Capacity, budget.LowWatermark);
        private readonly int high = Math.Min(pool.options.Capacity, budget.HighWatermark);
        private int demand, target;
        private long windowStart;
        private bool requested, stopped, waitingForDrain;
        private int Threshold => Math.Max(low, target - target / 2);
        private Task? worker, cancelling;
        private CancellationTokenSource? cancel;
        private long admittedBytes, skipped, preempted, failures;
        private TimeSpan elapsed, cpu;
        private string? lastReason;
        internal long Built, Unused;

        internal WarmRefillSnapshot Snapshot() => new(requested || worker != null, target, Built, admittedBytes,
            Interlocked.Read(ref Unused), skipped, preempted, failures, elapsed, cpu, lastReason);

        internal void NoteRent()
        {
            if (stopped) return;
            long now = Stopwatch.GetTimestamp();
            if (demand == 0 || Stopwatch.GetElapsedTime(windowStart, now) >= budget.DemandWindow)
            {
                windowStart = now;
                demand = 0;
            }
            if (demand < high) demand++;
            target = Math.Max(low, demand);
            if (pool.ready.Count < Threshold) requested = true;
        }

        internal void StartIfIdle()
        {
            if (stopped || pool.disposed != 0 || !requested || worker != null || pool.activeOperations != 0) return;
            requested = false;
            waitingForDrain = false;
            if (pool.ready.Count >= Threshold) return; // A foreground return filled the gap.
            var source = new CancellationTokenSource();
            cancel = source;
            worker = Task.Run(() => Run(source));
        }

        internal void Yield()
        {
            if (cancel is not { IsCancellationRequested: false }) return;
            requested = !stopped;
            // Mark cancellation immediately without running arbitrary I/O callbacks under gate.
            cancelling = cancel.CancelAsync();
        }

        internal void ReclaimsDrained()
        {
            if (!waitingForDrain || stopped || Stopwatch.GetElapsedTime(windowStart) >= budget.DemandWindow) return;
            waitingForDrain = false;
            requested = true;
            StartIfIdle();
        }

        internal Task? Stop()
        {
            stopped = true;
            requested = false;
            Yield();
            return worker;
        }

        private async Task Run(CancellationTokenSource source)
        {
            var ct = source.Token;
            long start = 0;
            TimeSpan before = default, used = default;
            string? reason = null;
            bool failed = false;
            try
            {
                await Task.Delay(budget.QuietPeriod, ct).ConfigureAwait(false);
                int missing;
                lock (pool.gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Stopwatch.GetElapsedTime(windowStart) >= budget.DemandWindow) target = low;
                    missing = target - pool.ready.Count;
                    if (missing <= 0) return;
                    if (pool.activeOperations != 0 || pool.advancing != 0 || pool.building.Count != 0 ||
                        Interlocked.CompareExchange(ref pool.warmRequests, 1, 0) != 0) throw new RefillPaused("busy");
                }
                try
                {
                    if (!pool.TryEnterBuildSlot()) throw new RefillPaused("busy");
                    try
                    {
                        using var process = Process.GetCurrentProcess();
                        before = process.TotalProcessorTime;
                        start = Stopwatch.GetTimestamp();
                        try
                        {
                            var report = pool.Build(missing, ct, speculative: true);
                            if (report.Built < missing) reason = "unavailable";
                        }
                        finally { used = process.TotalProcessorTime - before; }
                    }
                    finally { pool.ReleaseBuildSlot(); }
                }
                finally { Interlocked.Decrement(ref pool.warmRequests); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (RefillPaused pause) { reason = pause.Message; }
            catch (Exception error) { failed = true; reason = error.GetType().Name; }
            finally
            {
                Task? callbacks;
                lock (pool.gate)
                {
                    cancel = null;
                    callbacks = cancelling;
                    cancelling = null;
                }
                // No foreground caller waits on cancellation callbacks. Join them here before
                // disposing the token source and allowing a new pass to use the build slot.
                if (callbacks != null)
                {
                    try { await callbacks.ConfigureAwait(false); }
                    catch (Exception error) { failed = true; reason = error.GetType().Name; }
                }
                source.Dispose();
                lock (pool.gate)
                {
                    if (start != 0) { elapsed += Stopwatch.GetElapsedTime(start); cpu += used; }
                    if (failed) failures++;
                    else if (ct.IsCancellationRequested) { preempted++; reason = stopped ? "closing" : "foreground"; }
                    else if (reason != null) skipped++;
                    lastReason = reason;
                    worker = null;
                    StartIfIdle();
                }
            }
        }

        // Called with the actual, verified fork index, before creating a single directory. One
        // builder owns the only speculative reservation. Foreground work revokes it, never waits.
        internal void Admit(GenerationId head, DirectoryIndex index, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            long remaining = budget.MaxPoolBytes;
            if (remaining == 0 || index.Bytes > remaining) throw new RefillPaused("pool-bytes");
            if (index.LinkCount != 0) throw new RefillPaused("links");
            remaining -= index.Bytes;
            lock (pool.gate)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var entry in pool.ready)
                {
                    if (entry.Index.Bytes > remaining) throw new RefillPaused("pool-bytes");
                    remaining -= entry.Index.Bytes;
                }
            }
            // Arm before looking at the queue to avoid losing a drain that races the observation.
            lock (pool.gate) waitingForDrain = true;
            if (!pool.store.CanRefill(budget, ct)) throw new RefillPaused("reclaims");
            lock (pool.gate) waitingForDrain = false;
            pool.CheckPoolRoot();
            var volume = Trees.Probe(pool.poolRoot!);
            if (pool.registered && !volume.SupportsUsn)
                throw new RefillPaused("proof-unavailable");
            long free = new DriveInfo(pool.poolRoot!).AvailableFreeSpace;
            long reserve = checked(index.Bytes + (index.Items.Count + 1L) * volume.ClusterBytes);
            if (free < reserve || free - reserve < budget.MinFreeBytes) throw new RefillPaused("free-space");
            if (pool.store.Head(pool.branch) != head) throw new RefillPaused("head-changed");
            lock (pool.gate)
            {
                ct.ThrowIfCancellationRequested();
                admittedBytes = checked(admittedBytes + index.Bytes);
            }
        }
    }
}
