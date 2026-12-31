using Starry;
using Starry.Store;
using System.Diagnostics;
using System.Globalization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
// Multi-tenant amortization matrix. Everything else in this file stays the single-round probe.
if (args.Length > 0 && args[0] == "--logical")
    return SlotBenchmarks.LogicalChanges.Run(args[1..]);
if (args.Length == 5 && args[0] == "--import-side")
    return SlotBenchmarks.Sharing.ImportSide(args[1..]);
if (args.Length > 0 && args[0] == "--sharing")
    return SlotBenchmarks.Sharing.Run(args[1..]);
if (args.Length > 0 && args[0] == "--pressure")
    return await SlotBenchmarks.Pressure.Run(args[1..]);
if (args.Length > 0 && args[0] == "--cycles")
    return await SlotBenchmarks.Cycles.RunAsync(args[1..]);
if (args.Length > 0 && args[0] == "--repeat")
    return await SlotBenchmarks.Repeat.RunAsync(args[1..]);
string parent = Path.GetFullPath(args.Single());
if (!Trees.Probe(parent).SupportsBlockCloning) throw new ArgumentException("Supply a ReFS parent");
string root = Directory.CreateDirectory(Path.Combine(parent, "reuse-" + Guid.NewGuid().ToString("N"))).FullName;
var volume = new DriveInfo(Path.GetPathRoot(root)!);
try
{
    string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
    byte[] content = new byte[1024];
    for (int i = 0; i < 10000; i++)
    {
        if (i % 100 == 0) Directory.CreateDirectory(Path.Combine(source, $"d{i / 100}"));
        BitConverter.TryWriteBytes(content, i);
        File.WriteAllBytes(Path.Combine(source, $"d{i / 100}", $"f{i}"), content);
    }
    var store = SnapshotStore.Open(Path.Combine(root, "store"));
    var seed = store.Initialize("main", source);
    string baseline = store.Manifest(seed).RootHash!;
    Console.WriteLine("shape,mode,hit,prepare_ms,open_ms,edit_commit_ms,release_ms,free_after,verified");
    foreach (string shape in new[] { "T4", "W2" })
    foreach (bool clean in new[] { true, false })
    {
        var timer = Stopwatch.StartNew();
        double Split() { double elapsed = timer.Elapsed.TotalMilliseconds; timer.Restart(); return elapsed; }
        await using var pool = new SlotPool(store, Path.Combine(root, $"{shape}-{clean}"), 1);
        var key = new SlotKey("cycles", "");
        if (!clean) await (await pool.BorrowAsync(seed, key)).DisposeAsync();
        double prepare = Split();
        await using var lease = await pool.BorrowAsync(seed, key, requireClean: clean);
        double open = Split();
        if (lease.IsClean != clean || Trees.CaptureManifest(lease.Root, true).RootHash != baseline)
            throw new InvalidDataException("Invalid initial tree or rent path");
        timer.Restart();
        for (int cycle = 0; cycle < (shape == "W2" ? 20 : 1); cycle++)
        {
            for (int i = 0; i < (shape == "W2" ? 1 : 10); i++)
                File.WriteAllText(Path.Combine(lease.Root, "d0", $"f{i}"), $"edit-{cycle}");
            lease.Capture();
            if (lease.LastCheckpoint!.ChangedPaths != (shape == "W2" ? 1 : 10)) throw new InvalidDataException("Change count");
        }
        double edits = Split();
        if (store.Manifest(lease.Current).RootHash != Trees.CaptureManifest(lease.Root, true).RootHash)
            throw new InvalidDataException("Checkpoint mismatch");
        timer.Restart();
        await lease.DisposeAsync();
        double release = Split();
        await using var next = await pool.BorrowAsync(seed, key);
        if (next.IsClean || Trees.CaptureManifest(next.Root, true).RootHash != baseline)
            throw new InvalidDataException("Contaminated next rent");
        Console.WriteLine($"{shape},{(clean ? "clean" : "slot")},{!lease.IsClean},{prepare},{open},{edits},{release},{volume.AvailableFreeSpace},True");
    }
}
finally { Trees.DeleteDirectory(root); }
return 0;
