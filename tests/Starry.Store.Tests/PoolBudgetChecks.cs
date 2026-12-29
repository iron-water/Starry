using Starry;
using Starry.Store;

internal static class PoolBudgetChecks
{
    private static readonly WarmRefillBudget Immediate = new() { QuietPeriod = TimeSpan.Zero, MinFreeBytes = 0 };

    internal static async Task Run(string root, bool native)
    {
        await PerLease(Path.Combine(root, "leases"), native);
        await Ownership(Path.Combine(root, "ownership"), native);
        await Limits(Path.Combine(root, "limits"));
        await Pressure(Path.Combine(root, "pressure"));
        await Tamper(Path.Combine(root, "tamper"), false);
        await Tamper(Path.Combine(root, "substitution"), true);
        await Interrupt(Path.Combine(root, "interrupt"), publish: false);
        await Interrupt(Path.Combine(root, "advance"), publish: true);
        await Interrupt(Path.Combine(root, "close"), publish: false, close: true);
        if (native && OperatingSystem.IsWindows()) await Restart(Path.Combine(root, "restart"));
    }

    private static SnapshotStore Create(string root, StoreOptions? options = null)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllBytes(Path.Combine(source, "payload"), [1, 2, 3, 4]);
        var store = SnapshotStore.Open(Path.Combine(root, "store"), options);
        store.Initialize("main", source);
        return store;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Pool budget check: " + message);
        Console.WriteLine("PASS pool budget: " + message);
    }

    private static async Task<WarmPoolSnapshot> WaitForIdle(WarmPool pool)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (pool.Snapshot().Refill.Pending) await Task.Delay(10, timeout.Token);
        return pool.Snapshot();
    }

    private sealed class Guard(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    private static async Task PerLease(string root, bool native)
    {
        var store = Create(root);
        using var pool = store.EnableWorkspaceReuse("main", new() { Capacity = 1, MaxConcurrency = 2 });
        int seeds = (await pool.WarmAsync()).Ready;
        Check(seeds == 1 || !native && seeds == 0, "only a proven seed may serve concurrent renters");
        int cold = 0, released = 0;
        var leases = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => Task.Run(() =>
        {
            bool entered = false;
            var ws = pool.ForkReusable(Path.Combine(root, $"rent-{i}"), out bool hit, enterCold: () =>
            {
                entered = true;
                Interlocked.Increment(ref cold);
                return new Guard(() => Interlocked.Increment(ref released));
            });
            return (Workspace: ws, Hit: hit, Entered: entered);
        })));
        using var first = leases[0].Workspace;
        using var second = leases[1].Workspace;
        var stats = pool.Snapshot();
        Check(cold == 2 - seeds && released == cold && leases.Count(l => l.Hit) == seeds && leases.All(l => l.Entered != l.Hit) &&
            stats.Adopted == seeds && stats.ColdRents == cold && stats.Refill is { Pending: false, Target: 0 },
            "only the miss takes a cold slot, registration does not implicitly opt into refill");
        var kept = await Task.WhenAll(leases.Select(l => Task.Run(() => l.Workspace.DestroyForReuse())));
        int successful = kept.Count(value => value);
        Check(successful <= 1 && (!native || successful == 1) && pool.Snapshot().Recycled == successful &&
            pool.ReadyCount == successful && leases.All(l => !Directory.Exists(l.Workspace.Root)),
            "racing returns each report their own transfer into the last vacancy");
        using var direct = store.Fork(store.Head("main"), Path.Combine(root, "direct"));
        Check(!direct.DestroyForReuse() && !Directory.Exists(direct.Root), "an unarmed workspace is retired without reuse");
    }

    private static async Task Ownership(string root, bool native)
    {
        var store = Create(root, new() { UseTreeSnapshots = OperatingSystem.IsLinux(), CollectTimings = true });
        string work = Path.Combine(root, "work");
        using var pool = store.EnableWorkspaceReuse("main");
        if (!OperatingSystem.IsWindows())
        {
            Check((await pool.WarmAsync()).Skipped, "a subvolume identity cannot be used as a USN proof");
            using var lease = pool.ForkReusable(work, out bool hit);
            Check(!hit && !lease.DestroyForReuse() && pool.ReadyCount == 0 && !Directory.Exists(work) &&
                !store.TakeTimings().Any(t => t.Phase == StorePhase.MoveToPool), "unsupported backends keep destruction with the store");
            return;
        }
        using (var lease = pool.ForkReusable(work, out _))
        {
            File.Delete(store.WorkspaceFile(work, ".json"));
            Check(!lease.DestroyForReuse() && pool.ReadyCount == 0 && !Directory.Exists(work) &&
                !store.TakeTimings().Any(t => t.Phase == StorePhase.MoveToPool), "a missing durable binding prevents cross-directory return");
        }
        if (!native) return;
        using (var lease = pool.ForkReusable(work, out _))
        {
            var marker = store.WorkspaceFile(work, ".json");
            var binding = lease.InitialBinding;
            SnapshotStore.Write(marker, binding with { Owned = false });
            try { lease.DestroyForReuse(); throw new Exception("Conflicting marker was consumed"); }
            catch (InvalidOperationException) { }
            Check(Directory.Exists(work) && !SnapshotStore.Read<Binding>(marker).Owned && pool.ReadyCount == 0 &&
                !store.TakeTimings().Any(t => t.Phase == StorePhase.MoveToPool), "a conflicting marker leaves both names untouched");
            SnapshotStore.Write(marker, binding);
            Check(lease.DestroyForReuse(), "a proven live lease can return after marker repair");
        }
        string parked = Directory.EnumerateDirectories(store.Root + ".warm", "entry-*", SearchOption.AllDirectories).Single();
        using var attached = store.Attach("main", parked);
        using var next = pool.ForkReusable(work, out bool reused);
        Check(!reused && Directory.Exists(parked) && File.Exists(store.WorkspaceFile(parked, ".json")),
            "an idle name which acquired a live binding is neither moved nor deleted");
        attached.Destroy();
        next.Destroy();
    }

    private static async Task Limits(string root)
    {
        var store = Create(root);
        WarmPool New(WarmRefillBudget budget, bool enabled = true) => new(store, "main",
            new() { Capacity = 4, AutoRefill = enabled, RefillBudget = budget });
        foreach (var invalid in new[] { Immediate with { LowWatermark = 0 }, Immediate with { HighWatermark = 0 },
            Immediate with { MaxPoolBytes = -1 }, Immediate with { MinFreeBytes = -1 },
            Immediate with { MaxPendingReclaims = -1 }, Immediate with { MaxPendingReclaimBytes = -1 },
            Immediate with { DemandWindow = TimeSpan.Zero }, Immediate with { QuietPeriod = TimeSpan.FromTicks(-1) } })
        {
            try { using var bad = New(invalid); throw new Exception("Invalid pool limit accepted"); }
            catch (ArgumentOutOfRangeException) { }
        }
        async Task Rent(WarmPool pool, int i)
        {
            using var lease = await pool.RentAsync(Path.Combine(root, $"lease-{i}"));
            lease.Workspace.Destroy();
        }
        using (var off = New(Immediate, enabled: false))
        {
            await Rent(off, 0);
            Check(off.Snapshot() is { Built: 0, Refill: { Target: 0, Pending: false } }, "explicit disable beats a supplied budget");
        }
        using (var bounded = New(Immediate with { HighWatermark = 2 }))
        {
            using (bounded.EnterForeground())
            {
                await Rent(bounded, 1);
                Check(bounded.Snapshot().Refill.Target == 1, "one rent does not fill capacity");
                await Rent(bounded, 2);
                await Rent(bounded, 3);
                Check(bounded.Snapshot() is { Ready: 0, PendingWarmRequests: 0, Refill: { Pending: true, Target: 2 } },
                    "foreground work coalesces demand and holds back the builder");
            }
            Check(await WaitForIdle(bounded) is { Ready: 2, Built: 2, Refill: { Built: 2, AdmittedBytes: 8, Failures: 0 } },
                "recent demand stops at the high watermark");
            using var hit = await bounded.RentAsync(Path.Combine(root, "warm"));
            Check(hit.FromWarmPool && File.ReadAllBytes(Path.Combine(hit.Destination, "payload")).SequenceEqual(new byte[] { 1, 2, 3, 4 }) &&
                !bounded.Snapshot().Refill.Pending, "verified delivery at the low watermark schedules no extra work");
            bounded.Dispose();
            Check(bounded.Snapshot().Refill.Unused == 1 && Directory.Exists(hit.Destination),
                "shutdown records unused speculative copies and leaves the live workspace alone");
            hit.Workspace.Destroy();
        }
        using (var bytes = New(Immediate with { LowWatermark = 2, MaxPoolBytes = 7 }))
        {
            await Rent(bytes, 4);
            Check(await WaitForIdle(bytes) is { Ready: 1, Built: 1, Refill: { AdmittedBytes: 4, Skipped: 1, LastReason: "pool-bytes" } },
                "a second four-byte tree is declined before copying into a seven-byte pool budget");
        }
        using (var space = New(Immediate with { MinFreeBytes = long.MaxValue }))
        {
            await Rent(space, 5);
            Check(await WaitForIdle(space) is { Ready: 0, Built: 0, Refill: { AdmittedBytes: 0, LastReason: "free-space" } },
                "free-space reserve cannot overflow or defer a partial tree");
        }
    }

    private static async Task Pressure(string root)
    {
        var store = Create(root, new() { ManualReclaimDrain = true });
        var trash = Directory.CreateDirectory(Path.Combine(store.Root, "reclaims")).FullName;
        var file = Path.Combine(trash, Guid.NewGuid().ToString("N") + ".json");
        try
        {
            foreach (var budget in new[] { Immediate, Immediate with { MaxPendingReclaims = 1, MaxPendingReclaimBytes = 4 } })
            {
                SnapshotStore.Write(file, new SnapshotStore.Intent(Path.Combine(root, "missing"), Guid.NewGuid(), 5));
                using var pool = new WarmPool(store, "main", new() { RefillBudget = budget });
                using var lease = await pool.RentAsync(Path.Combine(root, "rent"));
                lease.Workspace.Destroy();
                Check(await WaitForIdle(pool) is { Built: 0, Refill: { Skipped: 1, LastReason: "reclaims", AdmittedBytes: 0 } }
                    && File.Exists(file), "reclaim count and byte pressure pause speculation without changing queue records");
                File.Delete(file);
                pool.ReclaimsDrained();
                Check(await WaitForIdle(pool) is { Ready: 1, Built: 1 }, "idle drain resumes a blocked request once");
            }
        }
        finally { File.Delete(file); }
    }

    private static async Task Tamper(string root, bool replace)
    {
        var store = Create(root);
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, RefillBudget = Immediate });
        using (var first = await pool.RentAsync(Path.Combine(root, "first"))) first.Workspace.Destroy();
        Check((await WaitForIdle(pool)).Ready == 1, "a speculative copy is available for isolation checks");
        string idle = Directory.EnumerateDirectories(store.Root + ".warm", "entry-*", SearchOption.AllDirectories).Single();
        string payload = Path.Combine(idle, "payload");
        var stamp = File.GetLastWriteTimeUtc(payload);
        if (replace)
        {
            Directory.Move(idle, Path.Combine(root, "old"));
            Directory.CreateDirectory(idle);
        }
        File.WriteAllBytes(payload, [4, 3, 2, 1]);
        File.SetLastWriteTimeUtc(payload, stamp);
        using (pool.EnterForeground())
        {
            using var second = await pool.RentAsync(Path.Combine(root, "second"));
            Check(!second.FromWarmPool && pool.Snapshot().Refill.Unused == 1 &&
                File.ReadAllBytes(Path.Combine(second.Destination, "payload")).SequenceEqual(new byte[] { 1, 2, 3, 4 }),
                "a substituted or same-metadata edited refill is never delivered");
            second.Workspace.Destroy();
        }
        pool.Dispose();
        if (replace) Check(File.Exists(payload), "disposal leaves the substituted private directory intact");
    }

    private static async Task Interrupt(string root, bool publish, bool close = false)
    {
        using var started = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int block = 0;
        var store = Create(root, new() { Policy = _ =>
        {
            if (Interlocked.Exchange(ref block, 0) == 1)
            {
                started.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Refill barrier");
            }
            return EntryPolicy.Track;
        } });
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, RefillBudget = Immediate });
        using var writer = store.Fork(store.Head("main"), Path.Combine(root, "writer"));
        using (pool.EnterForeground())
        {
            using var lease = await pool.RentAsync(Path.Combine(root, "first"));
            lease.Workspace.Destroy();
            Volatile.Write(ref block, 1);
        }
        Task? closing = null;
        try
        {
            if (!started.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Background copy did not start");
            if (close)
            {
                closing = Task.Run(pool.Dispose);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (true)
                {
                    try { await pool.WarmAsync(0); }
                    catch (ObjectDisposedException) { break; }
                    await Task.Delay(10, timeout.Token);
                }
                Check(!closing.IsCompleted, "disposal joins an in-flight builder before freeing its private root");
            }
            else if (publish)
            {
                File.WriteAllBytes(Path.Combine(writer.Root, "payload"), [5, 6, 7, 8]);
                writer.Checkpoint();
                Check(store.Publish(writer, "main", writer.Base).Published, "head advances during a budgeted copy");
            }
            else
            {
                using var priority = pool.EnterForeground();
                using var lease = await pool.RentAsync(Path.Combine(root, "second"));
                Check(!lease.FromWarmPool && lease.Base == writer.Base, "a blocked refill does not delay a foreground miss");
                lease.Workspace.Destroy();
            }
        }
        finally { resume.Set(); }
        if (closing != null) await closing;
        var stats = await WaitForIdle(pool);
        if (close)
        {
            Check(stats is { Ready: 0, PendingWarmRequests: 0, Refill: { Pending: false, Preempted: 1 } } &&
                !Directory.EnumerateDirectories(store.Root + ".warm").Any(), "shutdown removes interrupted copies and reservations");
        }
        else if (publish)
        {
            Check(stats is { Ready: 0, Refill: { LastReason: "head-changed", Unused: 1 } },
                "a speculative copy cannot follow a new head past its reservation");
            using var lease = await pool.RentAsync(Path.Combine(root, "fresh"));
            Check(!lease.FromWarmPool && lease.Base == store.Head("main") &&
                File.ReadAllBytes(Path.Combine(lease.Destination, "payload")).SequenceEqual(new byte[] { 5, 6, 7, 8 }),
                "cold fallback delivers exactly the advanced generation");
            lease.Workspace.Destroy();
        }
        else Check(stats is { Ready: 1, PendingWarmRequests: 0, Built: 1, Refill: { Preempted: 1, Failures: 0 } },
            "the interrupted builder drains and replenishes once on return to idle");
        writer.Destroy();
    }

    private static async Task Restart(string root)
    {
        var store = Create(root);
        var options = new WarmPoolOptions { Capacity = 1, MaxConcurrency = 2, RefillBudget = Immediate };
        string Work() => Path.Combine(store.Root + ".daemon", "work", Guid.NewGuid().ToString("N"));
        using (var pool = store.EnableRestartableReuse("main", options, out _))
        {
            using var first = pool.ForkReusable(Work(), out var hit);
            first.DestroyPermanently(default);
            Check(!hit && (await WaitForIdle(pool)).Refill.Built == 1 && pool.Snapshot().Recycled == 0,
                "a real destroy stays distinct from a verified background build");
            Check(pool.SealForRestart() == 1, "a completed refill can seal");
        }
        using (var pool = store.EnableRestartableReuse("main", options with { RefillBudget = Immediate with
            { QuietPeriod = TimeSpan.FromSeconds(5) } }, out var restored))
        {
            using var second = pool.ForkReusable(Work(), out var hit);
            Check(restored == 1 && hit && second.DestroyForReuse() && pool.SealForRestart() == 1,
                "sealing drains a pending refill and preserves the proven return");
        }
        using var final = store.EnableRestartableReuse("main", options, out var count);
        Check(count == 1, "the re-sealed pool is recoverable");
    }
}
