using Starry;
using Starry.Store;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SlotBenchmarks;

/// <summary>Time sequential slot handoffs with fixed and advancing immutable states.</summary>
internal static class Repeat
{
    private const string Branch = "main";
    private const int Files = 10_000;

    private const string Header = "tasks,capacity,head,strategy,hits,final_hit,rent_ms,edit_ms,release_ms,wall_ms,free_after,verified";

    internal static async Task<int> RunAsync(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string? parent = null, output = null;
        var tasks = new List<int> { 1, 2, 5, 20 };
        var capacities = new List<int> { 1, 2 };
        var heads = new List<string> { "fixed", "advance" };
        var strategies = new List<string> { "slot", "cold" };
        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i];
            string Take() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing value after " + option);
            switch (option)
            {
                case "--tasks": tasks = Split(Take(), int.Parse); break;
                case "--capacity": capacities = Split(Take(), int.Parse); break;
                case "--head": heads = Split(Take(), s => s); break;
                case "--strategy": strategies = Split(Take(), s => s); break;
                case "--out": output = Take(); break;
                default:
                    if (option.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Unknown option " + option);
                    if (parent is not null) throw new ArgumentException("Only one parent directory may be given.");
                    parent = option;
                    break;
            }
        }

        if (parent is null)
            throw new ArgumentException("Usage: --repeat <ReFS parent> [--tasks 1,2,5,20] [--capacity 1,2] " +
                "[--head fixed,advance] [--strategy slot,cold] [--out file.csv]");
        if (tasks.Count == 0 || tasks.Any(t => t < 1)) throw new ArgumentException("--tasks needs positive counts.");
        if (capacities.Count == 0 || capacities.Any(c => c < 1)) throw new ArgumentException("--capacity needs positive values.");
        foreach (string head in heads)
            if (head is not ("fixed" or "advance")) throw new ArgumentException("--head accepts fixed and advance.");
        foreach (string strategy in strategies)
            if (strategy is not ("slot" or "cold")) throw new ArgumentException("--strategy accepts slot and cold.");

        if (!Trees.Probe(parent).SupportsBlockCloning) throw new ArgumentException("Supply a ReFS parent");
        string root = Directory.CreateDirectory(Path.Combine(parent, "reuse-" + Guid.NewGuid().ToString("N"))).FullName;
        var volume = new DriveInfo(Path.GetPathRoot(root)!);
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            string work = Path.Combine(root, "work");
            byte[] content = new byte[1024];
            for (int i = 0; i < Files; i++)
            {
                if (i % 100 == 0) Directory.CreateDirectory(Path.Combine(source, $"d{i / 100}"));
                BitConverter.TryWriteBytes(content, i);
                File.WriteAllBytes(Path.Combine(source, $"d{i / 100}", $"f{i}"), content);
            }

            var store = SnapshotStore.Open(Path.Combine(root, "store"));
            store.Initialize(Branch, source);

            var lines = new List<string> { Header };
            Console.WriteLine(Header);
            foreach (string strategy in strategies)
                foreach (string head in heads)
                    foreach (int capacity in capacities)
                        foreach (int count in tasks)
                        {
                            string row = await OneAsync(store, work, volume, new Case(count, capacity, head == "advance", strategy));
                            lines.Add(row);
                            Console.WriteLine(row);
                        }

            if (output is not null)
            {
                string full = Path.GetFullPath(output);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllLines(full, lines, new UTF8Encoding(false));
                Console.WriteLine("wrote " + full);
            }
            return 0;
        }
        finally
        {
            Trees.DeleteDirectory(root);
        }
    }

    private static List<T> Split<T>(string value, Func<string, T> parse) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(parse).ToList();

    private sealed record Case(int Tasks, int Capacity, bool AdvanceHead, string Strategy)
    {
        public string Head => AdvanceHead ? "advance" : "fixed";
    }

    private static async Task<string> OneAsync(SnapshotStore store, string work, DriveInfo volume, Case c)
    {
        var timer = Stopwatch.StartNew();
        await using var pool = new SlotPool(store, Path.Combine(work, Guid.NewGuid().ToString("N")), c.Capacity);
        var key = new SlotKey("repeat", "");
        int hits = 0;
        double rent = 0, edit = 0, release = 0;
        for (int task = 0; task < c.Tasks; task++)
        {
            var head = store.Head(Branch);
            long start = Stopwatch.GetTimestamp();
            await using var lease = await pool.BorrowAsync(head, key, requireClean: c.Strategy == "cold");
            rent += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!lease.IsClean) hits++;
            Verify(lease.Root, store, head, "rent");
            start = Stopwatch.GetTimestamp();
            File.WriteAllText(Path.Combine(lease.Root, "d0", "f0"), $"edit-{task}-{head}");
            var checkpoint = lease.Capture();
            if (c.AdvanceHead && !store.TryUpdateRef(new(Branch), head, checkpoint))
                throw new InvalidDataException("Publish lost the branch head.");
            edit += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (lease.LastCheckpoint!.ChangedPaths != 1) throw new InvalidDataException("Expected one changed path.");
            Verify(lease.Root, store, checkpoint, "checkpoint");
            start = Stopwatch.GetTimestamp();
            await lease.DisposeAsync();
            release += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        await using var next = await pool.BorrowAsync(store.Head(Branch), key, requireClean: c.Strategy == "cold");
        Verify(next.Root, store, store.Head(Branch), "final rent");
        return $"{c.Tasks},{c.Capacity},{c.Head},{c.Strategy},{hits},{!next.IsClean},{rent:F3},{edit:F3},{release:F3}," +
            $"{timer.Elapsed.TotalMilliseconds:F3},{volume.AvailableFreeSpace},True";
    }

    /// <summary>Independent full scan of the working tree against one stored generation.</summary>
    private static void Verify(string work, SnapshotStore store, GenerationId expected, string step)
    {
        string want = store.Manifest(expected).RootHash ?? throw new InvalidDataException("The generation has no root hash.");
        string got = Trees.CaptureManifest(work, hashContents: true).RootHash ?? string.Empty;
        if (got != want) throw new InvalidDataException($"{step}: tree {got} does not match generation {want}.");
    }
}
