using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Starry;
using Starry.Store;

internal static class SlotChecks
{
    private static readonly SlotKey Key = new("test", "deps");
    private static StoreOptions Options => new()
    {
        Policy = path => Path.GetFileName(path) switch
        {
            "bin" or "obj" => EntryPolicy.Derived,
            ".env" => EntryPolicy.Exclude,
            _ => EntryPolicy.Track
        }
    };
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("Slot test failed: " + message);
        Console.WriteLine("PASS " + message);
    }
    private static void Write(string root, string name, string text)
    {
        var destination = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, text);
    }
    private static GenerationId Change(SnapshotStore store, Action<ChangeSet> edit)
    {
        using var change = store.BeginChanges("main", store.Head("main"));
        edit(change);
        var result = change.Commit();
        if (!result.Published) throw new InvalidOperationException("Unexpected branch race.");
        return result.Head;
    }

    public static async Task Run(string root, bool exhaustive = false, bool native = false)
    {
        await Sequential(Path.Combine(root, "sequential"), native);
        var source = Path.Combine(root, "src");
        Write(source, "a/App.csproj", "a");
        Write(source, "a/first.cs", "old");
        Write(source, "b/B.csproj", "b");
        Write(source, "b/second.cs", "same");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), Options);
        var a = store.Initialize("main", source);
        var b = Change(store, edit => edit.Delete("a/first.cs"));
        var c = Change(store, edit => edit.Write("a/App.csproj", "changed"u8));
        await CrossProjectPorts(Path.Combine(root, "ports"), store, a, b);
        await InputChanges(Path.Combine(root, "inputs"));
        await ReopenUnguarded(Path.Combine(root, "old-pool"), store, a);
        await Policies(root, store, a, b, c);
        await Contention(root, store, a, b, c);
        await Ledger(root, store, a, b, c);
        if (!exhaustive) return;
        await Crash(Path.Combine(root, "crash"));
        await Scripts(Path.Combine(root, "scripts"));
        await Msbuild(Path.Combine(root, "msbuild"));
    }

    internal static async Task Sequential(string root, bool native)
    {
        string source = Path.Combine(root, "src");
        for (int i = 0; i < 10; i++) Write(source, $"f{i}", "base");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), Options);
        var a = store.Initialize("main", source);
        string seed = "original";
        int injections = 0;
        await using var pool = new SlotPool(store, Path.Combine(root, "pool"), 1, path =>
        {
            injections++;
            Write(path, ".env", seed);
        });
        var first = await pool.BorrowAsync(a, Key);
        string path = first.Root;
        string file = Path.Combine(path, "f0");
        string stable = Path.Combine(path, "f9");
        Guid? Id(string name) => OperatingSystem.IsWindows() ? Native.FileIdentity(name) : null;
        var unchanged = Id(stable);
        var stamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "leak");
        File.SetLastWriteTimeUtc(file, stamp);
        Write(path, ".env", "other-tenant");
        var privateEdit = first.Capture();
        Check(privateEdit != a && first.Capture() == privateEdit, "same-size edit captured once despite unchanged timestamp");
        await first.DisposeAsync();
        seed = "updated";
        await using (var second = await pool.BorrowAsync(a, Key, DerivedPolicy.Trust))
        {
            Check(!second.IsClean && second.Root == path && File.ReadAllText(file) == "base" && injections == 2 &&
                File.ReadAllText(Path.Combine(path, ".env")) == "updated", "Trust restores private edits and injects the new tenant seed once");
            var replaced = Id(file);
            File.Move(file, Path.Combine(root, "old"));
            File.WriteAllText(file, "base");
            File.SetLastWriteTimeUtc(file, stamp);
            Check(second.Capture() == a && (!OperatingSystem.IsWindows() || Id(file) != replaced),
                "same-content replacement updates the physical FileId without creating a generation");
            Write(path, ".env", "other-tenant");
        }
        GenerationId b;
        await using (var third = await pool.BorrowAsync(a, Key))
        {
            Check(!third.IsClean && third.Root == path && injections == 3 &&
                File.ReadAllText(Path.Combine(path, ".env")) == "updated", "same-state borrow refreshes excluded seed without rebuilding");
            using var writer = store.Fork(a, Path.Combine(root, "writer"));
            Write(writer.Root, "f1", "new head");
            b = writer.Checkpoint().Id;
            Check(store.Publish(writer, "main", a).Published, "neighbor advances A to B while leased");
            writer.Destroy();
        }
        await using (var advanced = await pool.BorrowAsync(b, Key))
        {
            Check(!advanced.IsClean && advanced.Root == path && Id(stable) == unchanged && File.ReadAllText(file) == "base" &&
                File.ReadAllText(Path.Combine(path, "f1")) == "new head", "A to B preserves the same slot and stable identities");
            File.WriteAllText(file, "changed again");
            var modified = advanced.Capture();
            var report = advanced.LastCheckpoint!;
            Check(modified != b && report.ChangedPaths == 1 && (!native || report.Incremental && report.HashedFiles == 1),
                $"advanced lease captures one edit (incremental={report.Incremental}, hashed={report.HashedFiles})");
        }
        await using (var again = await pool.BorrowAsync(b, Key))
        {
            Check(!again.IsClean && again.Root == path && File.ReadAllText(file) == "base" &&
                File.ReadAllText(Path.Combine(path, "f1")) == "new head" && again.Capture() == b,
                "next reuse after advance restores edits without a clean fallback");
            Write(path, "f1", "neighbor");
            Write(path, "nested/added", "transient");
            Check(again.Capture() != b, "adjacent lease records source and namespace edits");
        }
        await using var back = await pool.BorrowAsync(a, Key);
        Check(!back.IsClean && back.Root == path && back.SlotId == first.SlotId && Id(stable) == unchanged &&
            !Directory.Exists(Path.Combine(path, "nested")) && Enumerable.Range(0, 10).All(i => File.ReadAllText(Path.Combine(path, $"f{i}")) == "base") &&
            back.Capture() == a && store.Head("main") == b && injections == 6,
            "A to B to A reuses the same directory without leaked sources, foreign FileIds or ref movement");
    }

    private static SlotPool NewProject(string root, out GenerationId head)
    {
        var source = Path.Combine(root, "src");
        Write(source, "input", "test");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), Options);
        head = store.Initialize("main", source);
        return new SlotPool(store, Path.Combine(root, "pool"), 1);
    }

    internal static async Task PortChild(string root)
    {
        await using var pool = NewProject(root, out var head);
        await using var lease = await pool.BorrowAsync(head, Key);
        Console.WriteLine(lease.PortStart);
        Console.Out.Flush();
        Console.ReadLine();
    }

    private static async Task CrossProjectPorts(string root, SnapshotStore store, GenerationId a, GenerationId b)
    {
        await using var first = new SlotPool(store, root, 1);
        await using var second = NewProject(root + "-other", out var head);
        await using var left = await first.BorrowAsync(a, Key);
        await using var right = await second.BorrowAsync(head, Key);
        int original = left.PortStart;
        left.Follow(b);
        Check(left.PortStart == original && left.PortEnd - original == 63 && right.PortEnd - right.PortStart == 63 &&
            (left.PortEnd < right.PortStart || right.PortEnd < original), "independent projects lease disjoint ranges stable across Follow");
        using var child = Process.Start(new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true,
            ArgumentList = { typeof(SlotChecks).Assembly.Location, "--slot-ports", root + "-child" }
        }) ?? throw new IOException("No port child.");
        try
        {
            var line = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Check(int.TryParse(line, out int port) && port is >= 16384 and <= 49088 &&
                Math.Abs(port - left.PortStart) >= 64 && Math.Abs(port - right.PortStart) >= 64,
                "a separate process and project cannot reuse either live port range");
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(5000)) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        Check(child.ExitCode == 0, "child releases its port lease on exit");
    }

    private static async Task InputChanges(string root)
    {
        var source = Path.Combine(root, "src");
        Write(source, "App.csproj", "v1");
        Write(source, "src/Type.cs", "v1");
        Write(source, "other/Other.csproj", "v1");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), Options);
        var start = store.Initialize("main", source);
        var edit = Change(store, set => set.Write("src/Type.cs", "v2"u8));
        var renamed = Change(store, set => set.Move("src/Type.cs", "src/Moved.cs"));
        var project = Change(store, set => set.Write("App.csproj", "v2"u8));
        var removed = Change(store, set => set.Delete("src/Moved.cs"));
        var imports = Change(store, set => set.Write("Directory.Build.targets", "v1"u8));
        var msbuild = new SlotKey("dotnet-msbuild", "deps");
        await using var pool = new SlotPool(store, Path.Combine(root, "pool"), 1);
        await using (var slot = await pool.BorrowAsync(start, msbuild, DerivedPolicy.Trust))
        {
            Write(slot.Root, "obj/generated.cs", "old");
            Write(slot.Root, "other/obj/cache", "keep");
            slot.Follow(edit);
            Check(File.Exists(Path.Combine(slot.Root, "obj/generated.cs")), "a normal content edit keeps the hot MSBuild cache");
            slot.Follow(renamed);
            Check(!File.Exists(Path.Combine(slot.Root, "obj/generated.cs")), "MSBuild Trust discards renamed inputs' outputs during Follow");
            Write(slot.Root, "bin/generated.dll", "old");
            slot.Follow(project);
            Check(!File.Exists(Path.Combine(slot.Root, "bin/generated.dll")), "MSBuild Trust cleans changed project definitions before build");
            Write(slot.Root, "obj/generated.cs", "old");
        }
        await using (var next = await pool.BorrowAsync(removed, msbuild, DerivedPolicy.Trust))
            Check(!next.IsClean && !File.Exists(Path.Combine(next.Root, "obj/generated.cs")) && File.Exists(Path.Combine(next.Root, "other/obj/cache")),
                "MSBuild Trust removes deleted inputs' generated outputs and keeps independent project caches");
        await using (var shared = await pool.BorrowAsync(imports, msbuild, DerivedPolicy.Trust))
            Check(!File.Exists(Path.Combine(shared.Root, "other/obj/cache")), "shared MSBuild imports invalidate nested project outputs");
        GenerationId captured;
        await using (var writer = await pool.BorrowAsync(start, Key))
        {
            Write(writer.Root, "obj/generated.txt", "stale");
            Write(writer.Root, "src/Type.cs", "edited by command");
            captured = writer.Capture();
        }
        await using var verifier = await pool.BorrowAsync(captured, Key);
        Check(!verifier.IsClean && !File.Exists(Path.Combine(verifier.Root, "obj/generated.txt")),
            "capturing a source edit alongside generated output cannot bless that output on same-generation reuse");
    }

    private static async Task ReopenUnguarded(string root, SnapshotStore store, GenerationId target)
    {
        var state = store.GetStateId(target);
        await using (var before = new SlotPool(store, root, 1))
        {
            await using (var clean = await before.BorrowAsync(target, Key)) clean.Record("cold", "local", 0, "ok");
            await using var hot = await before.BorrowAsync(target, Key);
            Write(hot.Root, "obj/previous", "stale");
            hot.Record("warm", "local", 0, "ok");
        }
        // Simulate a v4 cache and journal produced before output provenance was recorded.
        static string Without(string text, string field)
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
            if (!json.Remove(field)) throw new InvalidDataException("Missing field " + field);
            return json.ToJsonString();
        }
        var metadata = Path.Combine(root, "slot-0.json");
        File.WriteAllText(metadata, Without(File.ReadAllText(metadata), "OutputsMatchInputs"));
        var log = Path.Combine(root, "evidence.ndjson");
        File.WriteAllLines(log, File.ReadAllLines(log).Select(row => Without(row, "Guarded")));
        await using var after = new SlotPool(store, root, 1);
        Check(after.FindEvidence(state, "warm", "local") == null && after.FindEvidence(state, "cold", "local", true) != null,
            "replay keeps clean results but cannot resurrect an unguarded warm pass");
        await using var next = await after.BorrowAsync(target, Key);
        Check(!File.Exists(Path.Combine(next.Root, "obj/previous")), "idle projections with unknown output provenance start with empty derived caches");
    }

    private static async Task Policies(string root, SnapshotStore store, GenerationId a, GenerationId b, GenerationId c)
    {
        await using var pool = new SlotPool(store, Path.Combine(root, "policy"), 1, p => Write(p, ".env", "seed"));
        var first = await pool.BorrowAsync(a, Key);
        string path = first.Root;
        string file = Path.Combine(path, "a/first.cs");
        var stable = File.GetLastWriteTimeUtc(Path.Combine(path, "b/second.cs"));
        Check(first.IsClean && File.ReadAllText(Path.Combine(path, ".env")) == "seed", "seeded clean projection");
        Write(path, "a/bin/result", "a");
        Write(path, "b/obj/result", "b");
        Check(first.Capture() == a, "generated and excluded entries do not change state");
        await first.DisposeAsync();
        await using (var lease = await pool.BorrowAsync(b, Key))
        {
            Check(!lease.IsClean && lease.Root == path && !File.Exists(file) && !Directory.Exists(Path.Combine(path, "a/bin")) &&
                File.Exists(Path.Combine(path, "b/obj/result")), "CleanAffected removes only the project of the deleted source");
            Write(path, "a/bin/result", "stale");
            lease.Follow(c);
            Check(!Directory.Exists(Path.Combine(path, "a/bin")) && File.ReadAllText(Path.Combine(path, "a/App.csproj")) == "changed" &&
                File.GetLastWriteTimeUtc(Path.Combine(path, "b/second.cs")) == stable, "Follow cleans changed project outputs and preserves unchanged mtimes");
            Write(path, "a/bin/result", "keep");
        }
        await using (var lease = await pool.BorrowAsync(a, Key, DerivedPolicy.Trust))
        {
            Check(lease.Root == path && File.Exists(file) && File.Exists(Path.Combine(path, "a/bin/result")), "Trust preserves incremental outputs");
            Write(path, "a/first.cs", "new");
            try { lease.Follow(b); throw new Exception("Follow lost a source edit"); }
            catch (InvalidDataException) { }
            var saved = lease.Capture();
            Check(saved != a && store.Head("main") == c && store.Manifest(saved).GetEntry("a/bin") == null,
                "Capture preserves edits without advancing an external ref");
            Write(path, "extra", "late");
        }
        var afterReturn = store.GetWorkspaceStatus(path)!.Current;
        Check(store.Manifest(afterReturn).GetEntry("extra") != null, "disposal captures late source changes");
        await using (var lease = await pool.BorrowAsync(c, Key, DerivedPolicy.CleanAll))
            Check(lease.Root == path && !Directory.Exists(Path.Combine(path, "b/obj")) && !File.Exists(Path.Combine(path, "extra")),
                "CleanAll and delta restore from the actual post-command generation");
        await using (var lease = await pool.BorrowAsync(c, Key with { Dependencies = "changed" }))
            Check(lease.IsClean && lease.Root != path, "different dependencies require a new projection");
    }

    private static async Task Contention(string root, SnapshotStore store, GenerationId a, GenerationId b, GenerationId c)
    {
        string directory = Path.Combine(root, "concurrent");
        await using var pool = new SlotPool(store, directory, 2);
        await using var peer = new SlotPool(store, directory, 2);
        var one = await pool.BorrowAsync(a, Key, affinity: "one");
        var two = await peer.BorrowAsync(c, Key, affinity: "two");
        Check(one.Root != two.Root && (one.PortEnd < two.PortStart || two.PortEnd < one.PortStart), "independent pool handles share locks and disjoint ports");
        using var cancel = new CancellationTokenSource(80);
        try { await pool.BorrowAsync(a, Key, ct: cancel.Token); throw new Exception("Unbounded admission"); }
        catch (OperationCanceledException) { }
        await one.DisposeAsync();
        await two.DisposeAsync();
        await using (var lease = await pool.BorrowAsync(c, Key, affinity: "one"))
            Check(lease.Root == one.Root && lease.Capture() == c, "affinity wins over a smaller delta");
        await using (var lease = await pool.BorrowAsync(b, Key, affinity: "two"))
            Check(lease.Root == two.Root, "second affinity remains independent");
        await using (var lease = await pool.BorrowAsync(b, Key))
            Check(lease.Root == two.Root, "smallest delta breaks an unaffiliated tie");
        var locked = await pool.BorrowAsync(c, Key, affinity: "one");
        Write(locked.Root, "obj/held", "locked");
        using (File.Open(Path.Combine(locked.Root, "obj/held"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await locked.DisposeAsync();
            await using var next = await peer.BorrowAsync(c, Key);
            Check(next.Root != locked.Root && Directory.Exists(locked.Root) && Directory.GetFiles(directory, "isolated-*.json").Length == 1,
                "a retained external handle isolates its tree without blocking other slots");
        }
        var idle = await pool.BorrowAsync(b, Key);
        await idle.DisposeAsync();
        var stable = Path.Combine(idle.Root, "b/second.cs");
        var stamp = File.GetLastWriteTimeUtc(stable);
        File.WriteAllText(stable, "evil");
        File.SetLastWriteTimeUtc(stable, stamp);
        await using var safe = await pool.BorrowAsync(b, Key);
        Check(safe.Root != idle.Root && File.ReadAllText(Path.Combine(safe.Root, "b/second.cs")) == "same",
            "same-length, same-mtime idle tampering forces a clean rebuild");
    }

    private static async Task Ledger(string root, SnapshotStore store, GenerationId a, GenerationId b, GenerationId c)
    {
        var path = Path.Combine(root, "ledger");
        var sa = store.GetStateId(a);
        var sb = store.GetStateId(b);
        var sc = store.GetStateId(c);
        await using (var pool = new SlotPool(store, path, 1))
        {
            await using (var seed = await pool.BorrowAsync(a, Key, DerivedPolicy.Trust))
            {
                seed.Record("external", "external:db", 0, "network");
                Write(seed.Root, "source", "modified");
                var changed = seed.Record("mutate", "local", 0, "changed");
                Check(changed.Before != changed.After && pool.FindEvidence(sa, "external", "external:db") == null &&
                    pool.FindEvidence(sa, "mutate", "local") == null, "mutating and external commands cannot certify a state");
            }
            await using (var previous = await pool.BorrowAsync(b, Key, DerivedPolicy.Trust))
                previous.Record("check", "local", 0, "prior");
            await using (var hot = await pool.BorrowAsync(c, Key, DerivedPolicy.Trust))
            {
                var pass = hot.Record("check", "local", 0, "hot");
                Check(!pass.CleanSlot && pool.FindEvidence(sc, "check", "local") == pass &&
                    pool.FindEvidence(sc, "check", "local", true) == null, "hot evidence does not satisfy a clean check");
            }
            await using var clean = await pool.BorrowAsync(c, Key, requireClean: true);
            clean.Record("check", "local", 1, "cold");
        }
        await using var replay = new SlotPool(store, path, 1);
        Check(replay.IsFlaky(sc) && replay.FindEvidence(sc, "check", "local") == null &&
            replay.FindEvidence(sb, "check", "local") == null && replay.PendingRechecks() is [{ Before: var state }] && state == sb &&
            replay.EffectivePolicy(Key.Toolchain, DerivedPolicy.Trust) == DerivedPolicy.CleanAffected,
            "hot/clean conflict invalidates the entire batch, queues other heads and lowers trust across restart");
        await using (var retry = await replay.BorrowAsync(b, Key, requireClean: true))
            retry.Record("check", "local", 0, "verified");
        Check(replay.PendingRechecks().Count == 0 && replay.FindEvidence(sb, "check", "local", true) != null,
            "clean recheck retires the pending record");
        await using (var hot = await replay.BorrowAsync(b, Key, DerivedPolicy.Trust))
            hot.Record("check", "local", 1, "hot failed after clean pass");
        Check(replay.IsFlaky(sb) && replay.FindEvidence(sb, "check", "local", true) == null &&
            replay.EffectivePolicy(Key.Toolchain, DerivedPolicy.Trust) == DerivedPolicy.CleanAll,
            "clean-first contradiction blocks even clean evidence and lowers the next policy to CleanAll");
        await using (var first = await replay.BorrowAsync(a, Key, requireClean: true))
            first.Record("determinism", "local", 0, "pass");
        await using (var second = await replay.BorrowAsync(a, Key, requireClean: true))
            second.Record("determinism", "local", 9, "fail");
        Check(replay.IsFlaky(sa) && replay.FindEvidence(sa, "determinism", "local") == null,
            "contradictory clean outcomes also poison state evidence");
    }

    internal static async Task CrashChild(string root)
    {
        var store = SnapshotStore.Open(Path.Combine(root, "store"), Options);
        await using var pool = new SlotPool(store, Path.Combine(root, "pool"), 1, path =>
        {
            // The parent waits on stdout, never on timing or a synthetic crash marker.
            Write(path, "input", "interrupted");
            Console.WriteLine(path);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });
        await using var lease = await pool.BorrowAsync(store.Head("main"), Key, DerivedPolicy.CleanAll);
    }

    private static async Task Crash(string root)
    {
        var source = Path.Combine(root, "src");
        Write(source, "input", "original");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), Options);
        var a = store.Initialize("main", source);
        await using (var before = new SlotPool(store, Path.Combine(root, "pool"), 1))
        await using (var lease = await before.BorrowAsync(a, Key)) Write(lease.Root, "bin/old", "cache");
        var target = Change(store, change => change.Write("input", "expected"u8));
        using var child = Process.Start(new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = root,
            ArgumentList = { typeof(SlotChecks).Assembly.Location, "--slot-crash", root }
        }) ?? throw new IOException("No crash child.");
        string? interrupted;
        try { interrupted = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        Check(interrupted != null && File.ReadAllText(Path.Combine(interrupted, "input")) == "interrupted", "process killed inside a live switching interval");
        await using var after = new SlotPool(store, Path.Combine(root, "pool"), 1);
        Check(!Directory.Exists(interrupted), "restart removes interrupted switching trees before admission");
        await using var restored = await after.BorrowAsync(target, Key);
        Check(restored.IsClean && restored.Root != interrupted && !Directory.Exists(interrupted) &&
            File.ReadAllText(Path.Combine(restored.Root, "input")) == "expected", "restart discards a half-switched projection");
    }

    private static async Task<(int Exit, string Output)> Execute(string root, string file, params string[] args)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = root, CreateNoWindow = true
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var process = Process.Start(info) ?? throw new IOException("Cannot start " + file);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1)); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, ((await stdout) + (await stderr)).Trim());
    }

    private static async Task Scripts(string root)
    {
        var source = Path.Combine(root, "src");
        Write(source, "input", "0");
        bool windows = OperatingSystem.IsWindows();
        var script = windows ? "run.cmd" : "run.sh";
        Write(source, script, windows ? "@echo off\r\ntype input > result\r\necho -%1>>result\r\ntype result\r\n" :
            "cat input > result\nprintf -- '-%s\\n' \"$1\" >> result\ncat result\n");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), Options);
        var states = new List<GenerationId> { store.Initialize("main", source) };
        for (int i = 1; i <= 6; i++) states.Add(Change(store, change => change.Write("input", Encoding.UTF8.GetBytes(i.ToString()))));
        await using var pool = new SlotPool(store, Path.Combine(root, "pool"), 4);
        var roots = new ConcurrentDictionary<string, byte>();
        var active = new ConcurrentDictionary<string, byte>();
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        Task<(int, string)> Script(string path, int i) => windows ?
            Execute(path, Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d", "/c", script, i.ToString()) :
            Execute(path, "/bin/sh", script, i.ToString());
        await Task.WhenAll(Enumerable.Range(0, 100).Select(async i =>
        {
            var target = states[i % states.Count];
            await using var lease = await pool.BorrowAsync(target, Key, affinity: $"job-{i % 4}");
            if (!active.TryAdd(lease.Root, 0)) throw new Exception("Concurrent lease collision.");
            roots.TryAdd(lease.Root, 0);
            if (Interlocked.Increment(ref entered) == 4) admitted.TrySetResult();
            await admitted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using var fresh = store.Fork(target, Path.Combine(root, "fresh-" + i));
            var results = await Task.WhenAll(Script(lease.Root, i), Script(fresh.Root, i));
            if (results[0].Item1 != 0 || results[0] != results[1] || !results[0].Item2.Contains($"{i % states.Count}-{i}") ||
                store.GetStateId(lease.Capture()) != store.GetStateId(fresh.Checkpoint().Id))
                throw new Exception($"Script {i} differed from fresh directory: {results[0]} vs {results[1]}");
            fresh.Destroy();
            active.TryRemove(lease.Root, out _);
        }));
        Check(entered == 100 && roots.Count == 4 && active.IsEmpty, $"100 concurrent scripts on {roots.Count} slots matched fresh stdout, exit and state");
    }

    private static async Task Msbuild(string root)
    {
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework>
                <UseAppHost>false</UseAppHost><DebugType>none</DebugType>
                <PathMap>$(MSBuildProjectDirectory)=/probe</PathMap>
                <DefineConstants>ORIGINAL</DefineConstants>
              </PropertyGroup>
            </Project>
            """;
        string source = Path.Combine(root, "src");
        Write(source, "Probe.csproj", project);
        Write(source, "NuGet.Config", "<configuration><packageSources><clear /></packageSources></configuration>");
        Write(source, "Required.cs", "static class Required { public const string Value = \"required\"; }");
        Write(source, "Program.cs", """
            using System;
            using System.Linq;
            using System.Reflection;
            Console.Write(Required.Value + "/");
            #if ORIGINAL
            Console.Write("original/");
            #else
            Console.Write("changed/");
            #endif
            foreach (var t in Assembly.GetExecutingAssembly().GetTypes().OrderBy(x => x.Name))
                if (t.GetMethod("Name") is { } f) Console.Write(f.Invoke(null, null));
            """);
        Write(source, "Existing.cs", """
            class Existing {
                static string Source([System.Runtime.CompilerServices.CallerFilePath] string path = "") => System.IO.Path.GetFileName(path);
                public static string Name() => Source();
            }
            """);
        var store = SnapshotStore.Open(Path.Combine(root, "store"), Options);
        var a = store.Initialize("main", source);
        var add = Change(store, change => change.Write("Extra.cs", "class Extra { public static string Name() => \"+extra\"; }"u8));
        var remove = Change(store, change => change.Delete("Extra.cs"));
        var move = Change(store, change => change.Move("Existing.cs", "Renamed.cs"));
        var modify = Change(store, change => change.Write("Probe.csproj", Encoding.UTF8.GetBytes(project.Replace("ORIGINAL", "CHANGED"))));
        var brokenProject = Change(store, change => change.Write("Probe.csproj", Encoding.UTF8.GetBytes(project.Replace("</Project>", "<ItemGroup><Compile Remove=\"Required.cs\" /></ItemGroup></Project>"))));
        var deleted = Change(store, change => { change.Write("Probe.csproj", Encoding.UTF8.GetBytes(project)); change.Delete("Required.cs"); });
        var key = new SlotKey("dotnet-msbuild", "net11.0");
        await using var pool = new SlotPool(store, Path.Combine(root, "pool"), 1);
        async Task<string> Build(string path)
        {
            var result = await Execute(path, "dotnet", "build", "Probe.csproj", "-v:q", "-warnaserror", "--disable-build-servers", "-p:NuGetAudit=false");
            if (result.Exit != 0)
            {
                if (!result.Output.Contains("CS0103")) throw new IOException(result.Output);
                return "CS0103";
            }
            var run = await Execute(path, "dotnet", "bin/Debug/net11.0/Probe.dll");
            return run.Exit == 0 ? run.Output : throw new IOException(run.Output);
        }
        string? id = null;
        foreach (var (name, generation, expected) in new[]
        {
            ("base", a, "required/original/Existing.cs"), ("add", add, "required/original/Existing.cs+extra"),
            ("delete", remove, "required/original/Existing.cs"), ("rename", move, "required/original/Renamed.cs"),
            ("project", modify, "required/changed/Renamed.cs"), ("excluded input", brokenProject, "CS0103"),
            ("repair", modify, "required/changed/Renamed.cs"), ("missing input", deleted, "CS0103")
        })
        {
            await using var lease = await pool.BorrowAsync(generation, key, DerivedPolicy.Trust);
            id ??= lease.SlotId;
            using var fresh = store.Fork(generation, Path.Combine(root, "fresh-" + name));
            var actual = await Task.WhenAll(Build(lease.Root), Build(fresh.Root));
            Check(id == lease.SlotId && actual[0] == expected && actual[1] == expected && lease.Capture() == generation,
                $".NET/MSBuild Trust {name} hot={actual[0]} fresh={actual[1]}");
            fresh.Destroy();
        }

        // This generator never removes its previous source. Without the handoff
        // guard, a warm build compiles the deleted type and hides the missing input.
        var generator = project.Replace("</Project>", """
              <ItemGroup Condition="!Exists('Required.cs') And Exists('obj/previous.cs')">
                <Compile Include="obj/previous.cs" />
              </ItemGroup>
              <Target Name="GenerateFromInput" AfterTargets="Build" Condition="Exists('Required.cs')">
                <Copy SourceFiles="Required.cs" DestinationFiles="obj/previous.cs" />
              </Target>
            </Project>
            """);
        var withInput = Change(store, change =>
        {
            change.Write("Probe.csproj", Encoding.UTF8.GetBytes(generator));
            change.Write("Required.cs", "static class Required { public const string Value = \"required\"; }"u8);
        });
        var exclude = Change(store, change => change.Write("Probe.csproj", Encoding.UTF8.GetBytes(generator
            .Replace("!Exists('Required.cs') And ", "")
            .Replace("</Project>", "<ItemGroup><Compile Remove=\"Required.cs\" /></ItemGroup></Project>"))));
        var withoutInput = Change(store, change =>
        {
            change.Write("Probe.csproj", Encoding.UTF8.GetBytes(generator));
            change.Delete("Required.cs");
        });
        const string command = "dotnet build Probe.csproj";
        const string environment = "net11.0/local";
        await using (var warmup = await pool.BorrowAsync(withInput, key, DerivedPolicy.Trust))
        {
            string output = await Build(warmup.Root);
            Check(output == "required/original/Renamed.cs" && File.Exists(Path.Combine(warmup.Root, "obj/previous.cs")),
                "the incremental generator produced a real cached source");
            warmup.Record(command, environment, 0, Digest(output));
        }
        await using (var changed = await pool.BorrowAsync(exclude, key, DerivedPolicy.Trust))
        {
            using var fresh = store.Fork(exclude, Path.Combine(root, "fresh-generator"));
            var results = await Task.WhenAll(Build(changed.Root), Build(fresh.Root));
            Check(!changed.IsClean && results is ["CS0103", "CS0103"],
                "first warm check after project exclusion fails exactly like a new directory");
            fresh.Destroy();
        }
        await using (var restored = await pool.BorrowAsync(withInput, key, DerivedPolicy.Trust))
            Check(await Build(restored.Root) == "required/original/Renamed.cs", "regenerated cached source before deletion");
        await using (var hot = await pool.BorrowAsync(withoutInput, key, DerivedPolicy.Trust))
        {
            using var fresh = store.Fork(withoutInput, Path.Combine(root, "fresh-delete-generator"));
            var results = await Task.WhenAll(Build(hot.Root), Build(fresh.Root));
            Check(!hot.IsClean && results is ["CS0103", "CS0103"],
                "first warm check after deletion fails exactly like a new directory");
            fresh.Destroy();

            // Keep the contradiction test independent of the fixed transition. Simulate
            // a faulty tool writing an invalid output *after* the guard has run.
            Write(hot.Root, "obj/previous.cs", "static class Required { public const string Value = \"required\"; }");
            string output = await Build(hot.Root);
            Check(output == "required/original/Renamed.cs", "injected generator fault produces an actual divergent warm build");
            hot.Record(command, environment, 0, Digest(output));
        }
        await using (var clean = await pool.BorrowAsync(withoutInput, key, DerivedPolicy.Trust, requireClean: true))
        {
            string output = await Build(clean.Root);
            Check(output == "CS0103", "the same MSBuild command fails without the stale generated source");
            clean.Record(command, environment, 1, Digest(output));
        }
        var previous = store.GetStateId(withInput);
        Check(pool.IsFlaky(store.GetStateId(withoutInput)) && pool.FindEvidence(previous, command, environment) == null &&
            pool.PendingRechecks() is [{ Before: var pending }] && pending == previous &&
            pool.EffectivePolicy(key.Toolchain, DerivedPolicy.Trust) == DerivedPolicy.CleanAffected,
            "real MSBuild divergence invalidates earlier successes, queues recheck and downgrades Trust");
        await using (var restored = await pool.BorrowAsync(withInput, key, DerivedPolicy.Trust))
            Check(await Build(restored.Root) == "required/original/Renamed.cs", "input restored after downgrade");
        await using (var downgraded = await pool.BorrowAsync(withoutInput, key, DerivedPolicy.Trust))
            Check(!downgraded.IsClean && await Build(downgraded.Root) == "CS0103", "downgraded deletion removes the stale source before the next build");

        static string Digest(string output) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(output)));
    }
}
