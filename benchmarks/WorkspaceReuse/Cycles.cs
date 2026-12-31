using System.Diagnostics;
using System.Globalization;
using Starry;
using Starry.Store;

namespace SlotBenchmarks;

// Each route starts at the same immutable seed in its own slot pool.
internal static class Cycles
{
    private const string Header = "round,route,mode,files,bytes,dirty,cycles,hits,first_ms,next_avg_ms," +
        "edit_ms,release_ms,verify_ms,wall_ms,incremental,checkpoint_hashed,verified";

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args.Length % 2 == 0) throw new ArgumentException(
            "--cycles <ReFS parent> [--files 10000] [--bytes 1024] [--dirty 10] [--count 5] [--rounds 3] " +
            "[--modes discard,publish,namespace,rename,clean] [--routes cold,slot] [--out results.csv]");
        int files = 10_000, bytes = 1024, dirty = 10, count = 5, rounds = 3;
        string[] routes = ["cold", "slot"], modes = ["discard", "publish", "namespace"];
        string? output = null;
        for (int i = 1; i < args.Length; i += 2)
        {
            var value = args[i + 1];
            switch (args[i])
            {
                case "--files": files = int.Parse(value); break;
                case "--bytes": bytes = int.Parse(value); break;
                case "--dirty": dirty = int.Parse(value); break;
                case "--count": count = int.Parse(value); break;
                case "--rounds": rounds = int.Parse(value); break;
                case "--modes": modes = value.Split(','); break;
                case "--routes": routes = value.Split(','); break;
                case "--out": output = Path.GetFullPath(value); break;
                default: throw new ArgumentException("Unknown option " + args[i]);
            }
        }
        if (files < 1 || dirty < 1 || dirty > files || count < 2 || rounds < 1 || bytes < 8 ||
            routes.Any(r => r is not ("cold" or "slot")) ||
            modes.Any(m => m is not ("discard" or "publish" or "namespace" or "rename" or "clean")))
            throw new ArgumentException("Invalid cycle settings");
        if (modes.Length > 1 && modes.Contains("rename")) throw new ArgumentException("Run rename separately: its fixture has one additional directory level.");
        if (!Trees.Probe(args[0]).SupportsBlockCloning) throw new ArgumentException("Supply a ReFS parent");
        if (output != null) Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using var csv = output == null ? null : new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write));
        void Emit(string row) { Console.WriteLine(row); csv?.WriteLine(row); csv?.Flush(); }
        string root = Directory.CreateDirectory(Path.Combine(args[0], "ff-cycles-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            bool nested = modes.Contains("rename");
            string data = nested ? Path.Combine(source, "tree") : source;
            byte[] payload = new byte[bytes];
            for (int i = 0; i < files; i++)
            {
                if (i % 100 == 0) Directory.CreateDirectory(Path.GetDirectoryName(Name(data, i))!);
                BitConverter.TryWriteBytes(payload, i);
                File.WriteAllBytes(Name(data, i), payload);
            }
            var oracle = SnapshotStore.Open(Path.Combine(root, "store"), new() { CollectTimings = true });
            var import = Stopwatch.StartNew();
            var seed = oracle.Initialize("seed", source);
            import.Stop();
            var initial = oracle.TakeTimings().SingleOrDefault(t => t.Phase == StorePhase.Save);
            Console.Error.WriteLine($"Shared seed: {import.Elapsed.TotalMilliseconds:F3} ms, saves={initial?.Calls}, " +
                $"saved_bytes={initial?.CopiedBytes + initial?.ClonedBytes}, fallback={initial?.LastFallbackReason ?? "none"}");
            Emit(Header);
            for (int round = 0; round < rounds; round++)
            foreach (var mode in modes)
            for (int j = 0; j < routes.Length; j++)
            {
                string route = routes[(j + round) % routes.Length];
                string branch = $"b-{round}-{mode}-{j}";
                oracle.CreateBranch(branch, seed);
                var store = SnapshotStore.Open(oracle.Root, new() { CollectTimings = true });
                string stats = await RunCase(store, oracle, Path.Combine(root, "work"), branch, route, mode, count, dirty, payload);
                Emit($"{round + 1},{route},{mode},{files},{bytes},{dirty},{count},{stats}");
            }
            return 0;
        }
        finally { Trees.DeleteDirectory(root); }
    }

    private static string Name(string root, int i) => Path.Combine(root, $"d{i / 100}", $"f{i}");

    private static async Task<string> RunCase(SnapshotStore store, SnapshotStore oracle, string path, string branch,
        string route, string mode, int count, int dirty, byte[] payload)
    {
        double first = 0, next = 0, edit = 0, release = 0, verify = 0;
        int hits = 0, incremental = 0;
        long checkpointHashed = 0;
        var watch = Stopwatch.StartNew();
        await using var pool = new SlotPool(store, Path.Combine(path, branch), 1);
        for (int cycle = 0; cycle < count; cycle++)
        {
            var head = oracle.Head(branch);
            var timer = Stopwatch.StartNew();
            await using var lease = await pool.BorrowAsync(head, new("cycles", ""), requireClean: route == "cold");
            if (cycle == 0) first = timer.Elapsed.TotalMilliseconds;
            else next += timer.Elapsed.TotalMilliseconds;
            if (!lease.IsClean) hits++;
            timer.Restart();
            if (lease.Current != head || StoreVerification.DiskRoot(lease.Root) != oracle.Manifest(head).RootHash)
                throw new InvalidDataException($"{route}/{mode} tree mismatch at cycle {cycle}");
            verify += timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            if (cycle < count - 1 && mode != "clean")
            {
                Edit(lease.Root, mode, dirty, payload, cycle);
                lease.Capture();
                var saved = lease.LastCheckpoint!;
                if (saved.Incremental) incremental++;
                checkpointHashed += saved.HashedFiles;
                if (saved.ChangedPaths < 1 || (mode is "publish" or "discard" && saved.ChangedPaths != dirty) ||
                    (mode == "publish" && !store.TryUpdateRef(new(branch), head, saved.Id)))
                    throw new InvalidDataException("Missing checkpoint or publish");
            }
            edit += timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            await lease.DisposeAsync();
            release += timer.Elapsed.TotalMilliseconds;
        }
        string Ms(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
        return $"{hits},{Ms(first)},{Ms(next / (count - 1))},{Ms(edit)},{Ms(release)},{Ms(verify)}," +
            $"{Ms(watch.Elapsed.TotalMilliseconds)},{incremental},{checkpointHashed},True";
    }

    private static void Edit(string path, string mode, int dirty, byte[] payload, int cycle)
    {
        if (mode == "rename")
        {
            // Move the entire fixture, not one 100-file leaf. Also change a file below the moved root.
            Directory.Move(Path.Combine(path, "tree"), Path.Combine(path, "renamed"));
            File.WriteAllText(Path.Combine(path, "renamed", "d0", "f0"), "temporary");
            return;
        }
        if (mode == "namespace") Directory.CreateDirectory(Path.Combine(path, "scratch"));
        for (int i = 0; i < dirty; i++)
        {
            BitConverter.TryWriteBytes(payload, i);
            BitConverter.TryWriteBytes(payload.AsSpan(4), cycle + 1);
            if (mode == "namespace")
            {
                File.Delete(Name(path, i));
                File.WriteAllBytes(Path.Combine(path, "scratch", $"tmp{i}"), payload);
            }
            else File.WriteAllBytes(Name(path, i), payload);
        }
    }
}
