using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Starry;
using Starry.Store;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("BtrfsScale requires the Linux loopback runner.");
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var runner = new RunnerRoot(args);
bool quick = Environment.GetEnvironmentVariable("STARRY_SCALE_QUICK") == "1";
int[] sizes = quick ? [1_000] : [10_000, 100_000, 300_000];
int rounds = quick ? 1 : 3;
Report.Emit("environment", new
{
    quick, sizes, rounds, cloneCounter = "logical bytes covered by successful ioctl; not physical sharing",
    pid = Environment.ProcessId, os = Environment.OSVersion.VersionString, dotnet = Environment.Version.ToString(),
    cpus = Environment.ProcessorCount, workers = Suite.Options.CloneOptions.MaxParallelism,
    clusterBytes = Trees.Probe(runner.PathName).ClusterBytes, bytesPerFile = Corpus.Bytes,
    runner.Volume.UserSubvolRmAllowed, runner.Volume.HasSysAdmin, runner.Volume.MountId,
    runner.Volume.FileSystemId, runner.Volume.KernelVersion, run = Path.GetFileName(runner.PathName)
});
int missed = 0, samples = 0;
foreach (int count in sizes)
{
    var rows = new Suite(runner, count).Run(rounds);
    samples += rows.Count;
    missed += rows.Count(s => !s.Hit);
}
runner.CheckRoot();
Directory.Delete(runner.PathName); // nonrecursive: unexpected residue fails the run
RunnerRoot.RequireAbsent(runner.PathName);
Report.Emit("end", new { quick, samples, missed, cleaned = true, passed = missed == 0 });
return missed == 0 ? 0 : 1;

internal static class Report
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal static void Emit<T>(string kind, T data) => Console.WriteLine(JsonSerializer.Serialize(new { kind, data }, Json));

    internal static void Summary(IEnumerable<Sample> samples)
    {
        foreach (var rows in samples.GroupBy(s => (s.Files, s.Requested)))
        {
            if (rows.Count() != 3 || rows.Any(s => !s.Hit)) continue;
            double Median(Func<Sample, double> field) => rows.Select(field).Order().ElementAt(1);
            Emit("median", new
            {
                rows.Key.Files, rows.Key.Requested, rounds = rows.Count(),
                ioctlMs = rows.First().IoctlMs.HasValue ? Median(s => s.IoctlMs!.Value) : (double?)null,
                forkMs = rows.First().ForkMs.HasValue ? Median(s => s.ForkMs!.Value) : (double?)null,
                identityProbeMs = Median(s => s.IdentityProbeMs),
                firstReadMs = Median(s => s.FirstReadMs), verifyMs = Median(s => s.VerifyMs),
                destroyMs = Median(s => s.DestroyMs), drainMs = Median(s => s.DrainMs), reclaimMs = Median(s => s.ReclaimMs)
            });
        }
    }
}

[SupportedOSPlatform("linux")]
internal sealed class Suite(RunnerRoot runner, int files)
{
    internal static readonly StoreOptions Options = new()
    {
        UseTreeSnapshots = true, CollectTimings = true, ManualReclaimDrain = true, ReadIndexCacheEntries = 0,
        CloneOptions = new() { Mode = CloneMode.RequireBlockClone, SmallFileBytes = 0 }
    };
    private readonly Corpus corpus = new(files);
    private readonly string parent = Path.Combine(runner.PathName, $"size-{files}");
    private readonly string db = Path.Combine(runner.PathName, $"size-{files}", "store");
    private const string Raw = "ioctl", Snapshot = "snapshot", PerFile = "ficlone";
    private static readonly string[] Modes = [Raw, Snapshot, PerFile];

    internal IReadOnlyList<Sample> Run(int rounds)
    {
        runner.CheckRoot();
        Native.NewDirectory(parent);
        var directory = runner.Inspect(parent);
        string source = Path.Combine(parent, "source");
        double writeMs = Profile.Time(() => corpus.Write(source));
        var store = SnapshotStore.Open(db, Options);
        GenerationId id = default;
        double initializeMs = Profile.Time(() => id = store.Initialize("base", source));
        string sealedRoot = Path.Combine(db, "generations", id.Value, "files");
        var basis = runner.Inspect(sealedRoot);
        if (!basis.IsRoot || !basis.ReadOnly || basis.Uuid == Guid.Empty || basis.Uuid.ToString("N") != id.Value)
            throw new InvalidDataException("Initialize did not create a verified read-only generation; cannot benchmark snapshots.");
        double verifyMs = Profile.Time(() => corpus.Verify(sealedRoot, basis));
        Report.Emit("baseline", new { files, generation = id.Value, writeMs, initializeMs, verifyMs,
            verifiedBytes = corpus.LogicalBytes, phases = Profile.Phases(store.TakeTimings()) });
        var samples = new List<Sample>();
        for (int round = 1; round <= rounds; round++)
        {
            // Each mode occupies each position exactly once. No pool or shared in-process Store view.
            for (int position = 0; position < Modes.Length; position++)
            {
                runner.CheckRoot();
                var mode = Modes[(round - 1 + position) % Modes.Length];
                var path = Path.Combine(parent, Guid.NewGuid().ToString("N"));
                Profile.Log.StageStart("sample", files, round, mode);
                var row = mode == Raw ? MeasureIoctl(path, round, sealedRoot, basis) : MeasureFork(path, round, mode, id, basis);
                Profile.Log.StageStop("sample", files, round, mode);
                RunnerRoot.RequireAbsent(path);
                if (!Btrfs.IsSameRoot(sealedRoot, basis) || !runner.Inspect(sealedRoot).ReadOnly)
                    throw new IOException("Baseline changed while measuring.");
                samples.Add(row);
                Report.Emit("sample", row);
            }
        }
        corpus.Verify(sealedRoot, basis);
        double cleanupMs = Profile.Time(() =>
        {
            if (!store.DeleteBranch("base", id) || !store.CollectGarbage().Complete) throw new IOException("Generation still retained.");
            Drain(store);
            if (Directory.Exists(sealedRoot)) throw new IOException("Sealed generation not reclaimed.");
            runner.RemoveOrdinary(parent, directory);
        });
        Report.Emit("cleanup", new { files, cleanupMs });
        Report.Summary(samples);
        return samples;
    }

    private Sample MeasureIoctl(string path, int round, string source, BtrfsInfo basis)
    {
        var (child, ms) = RawSnapshot.Create(runner, source, basis, parent, path);
        double first = corpus.FirstRead(path, round);
        double identity = ProbeIdentity(path, child);
        double verify = Profile.Time(() => corpus.Verify(path, child));
        string retirement = "";
        double destroy = Profile.Time(() => retirement = RawSnapshot.Retire(path, child));
        return new(files, round, Raw, Raw, ms, null, null, null, identity, first, verify, corpus.LogicalBytes,
            retirement, destroy, 0, destroy, []);
    }

    private Sample MeasureFork(string path, int round, string mode, GenerationId id, BtrfsInfo basis)
    {
        var store = SnapshotStore.Open(db, Options with { UseTreeSnapshots = mode == Snapshot });
        _ = store.TakeTimings();
        using var process = Process.GetCurrentProcess();
        Profile.Log.StageStart("fork", files, round, mode);
        var before = process.TotalProcessorTime;
        long allocated = GC.GetTotalAllocatedBytes();
        long start = Stopwatch.GetTimestamp();
        using var workspace = store.Fork(id, path);
        double fork = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        allocated = GC.GetTotalAllocatedBytes() - allocated;
        double cpu = (process.TotalProcessorTime - before).TotalMilliseconds;
        Profile.Log.StageStop("fork", files, round, mode);
        double first = corpus.FirstRead(path, round);
        var phases = store.TakeTimings();
        var child = runner.Inspect(path);
        double identity = ProbeIdentity(path, child);
        string actual = Detect(child, basis, phases);
        if (workspace.Current != id || workspace.Root != path) throw new IOException("Wrong workspace binding.");
        Profile.Log.StageStart("verify", files, round, mode);
        double verify = Profile.Time(() => corpus.Verify(path, child));
        Profile.Log.StageStop("verify", files, round, mode);
        Profile.Log.StageStart("reclaim", files, round, mode);
        long reclaimStart = Stopwatch.GetTimestamp();
        workspace.Destroy();
        double destroy = Stopwatch.GetElapsedTime(reclaimStart).TotalMilliseconds;
        bool deferred = Directory.Exists(Path.Combine(db, "reclaims")) &&
            Directory.EnumerateFiles(Path.Combine(db, "reclaims"), "*.json").Any();
        double drain = Profile.Time(() => Drain(store));
        double reclaim = Stopwatch.GetElapsedTime(reclaimStart).TotalMilliseconds;
        Profile.Log.StageStop("reclaim", files, round, mode);
        return new(files, round, mode, actual, null, fork, cpu, allocated, identity, first, verify, corpus.LogicalBytes,
            deferred ? "deferred" : "synchronous", destroy, drain, reclaim, Profile.Phases(phases));
    }

    private string Detect(BtrfsInfo child, BtrfsInfo basis, IReadOnlyList<StorePhaseTiming> phases)
    {
        var apply = phases.Single(t => t.Phase == StorePhase.Apply);
        if (child.ReadOnly) throw new InvalidDataException("Fork is read-only.");
        if (child.IsRoot)
        {
            if (child.ParentUuid != basis.Uuid || child.Uuid == Guid.Empty || child.Uuid == basis.Uuid ||
                apply.ClonedBytes != 0 || apply.CopiedBytes != 0)
                throw new InvalidDataException("Snapshot lineage or copy accounting mismatch.");
            return Snapshot;
        }
        if (apply.ClonedBytes + apply.CopiedBytes != corpus.LogicalBytes)
            throw new InvalidDataException("Per-file byte counters do not cover the corpus.");
        if (apply.ClonedBytes == corpus.LogicalBytes) return PerFile;
        return apply.ClonedBytes == 0 ? "physical" : "mixed";
    }

    private double ProbeIdentity(string path, BtrfsInfo expected)
    {
        long start = Stopwatch.GetTimestamp();
        var actual = runner.Inspect(path);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (actual.Uuid != expected.Uuid || actual.TreeId != expected.TreeId || actual.Inode != expected.Inode || actual.ReadOnly)
            throw new IOException("Workspace identity changed.");
        return elapsed;
    }

    private static void Drain(SnapshotStore store)
    {
        var errors = store.DrainReclaimsAsync().GetAwaiter().GetResult();
        if (errors.Count != 0) throw new IOException(string.Join("; ", errors));
        string trash = Path.Combine(store.Root, "reclaims");
        if (Directory.Exists(trash) && Directory.EnumerateFileSystemEntries(trash).Any())
            throw new IOException("Unexpected reclamation residue.");
    }
}
