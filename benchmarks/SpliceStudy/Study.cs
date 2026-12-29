using System.Diagnostics;
using System.Text.Json;
using static SpliceStudy.Checks;

namespace SpliceStudy;

internal readonly record struct Timing(double Ms, double CpuMs)
{
    internal static Timing Measure(Action run)
    {
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long start = Stopwatch.GetTimestamp();
        run();
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        process.Refresh();
        return new(ms, (process.TotalProcessorTime - cpu).TotalMilliseconds);
    }
}

internal sealed class Study(string directory, StreamWriter log)
{
    private readonly record struct Edit(string Name, int At, int Drop, int Add);
    private sealed record State(Image Image, VerifiedIndex[] Verified, string Sha256);
    private readonly byte[] scratch = new byte[HashWork.LeafBytes];
    private readonly Method[] methods = Enum.GetValues<Method>();
    private const int K = Pages.Size, Reads = 128;
    private readonly string dataPath = Path.Combine(directory, "payload.bin");
    private readonly string indexPath = Path.Combine(directory, "index.bin");

    internal void Run(int mib, int round)
    {
        int length = mib * HashWork.LeafBytes, mid = length / 2;
        var arena = new Pages();
        var original = new byte[length];
        new Random(2200 + mib).NextBytes(original);
        // The independent flat oracle uses overlapping Array.Copy, never Pages or segment indices.
        var reference = new byte[length + 4 * K];
        original.CopyTo(reference, 0);
        Image seed = null!;
        var import = Timing.Measure(() => seed = Image.Import(arena, original, 1));
        var initial = Snapshot(seed, null, "Seed", import, null);
        var independent = new Edit[]
        {
            new("E1", mid, K, K), new("E2", length, 0, K), new("E3", mid, 0, K),
            new("E4", mid, K, 0), new("E5", length - K, K, 0)
        };
        var chain = new Edit[]
        {
            new("leaf-1", mid - 1, 0, K), new("leaf+1", mid + 1, K, 0),
            new("page-1", mid + K - 1, 0, K), new("page+1", mid + K + 1, K, 0),
            new("tail+37", length, 0, 37), new("insert17", mid - 17, 0, 17),
            new("delete11", mid + K + 3, 11, 0), new("tail-overwrite", length + 24, 19, 19)
        };
        int generation = 1;
        foreach (var edit in independent) Step(initial, edit, reset: true);
        var prior = initial;
        foreach (var edit in chain) prior = Step(prior, edit, reset: false);

        State Step(State parent, Edit edit, bool reset)
        {
            int sourceLength = parent.Image.Length;
            var patch = new byte[edit.Add];
            new Random(4000 + ++generation).NextBytes(patch);
            Image image = null!;
            var create = Timing.Measure(() => image = new Image(parent.Image, generation, edit.At, edit.Drop, patch));
            // Test the *previous* generation after creating its child and before collecting any pages.
            var oldCheck = Timing.Measure(() =>
            {
                parent.Image.Compare(reference.AsSpan(0, sourceLength));
                Require(Sha(reference.AsSpan(0, sourceLength)) == parent.Sha256, "Old generation changed.");
            });
            Array.Copy(reference, edit.At + edit.Drop, reference, edit.At + edit.Add, sourceLength - edit.At - edit.Drop);
            patch.CopyTo(reference, edit.At);
            var result = Snapshot(image, parent, edit.Name, create, oldCheck);
            if (reset) original.CopyTo(reference, 0);
            return result;
        }

        State Snapshot(Image image, State? parent, string name, Timing materialize, Timing? oldCheck)
        {
            int n = image.Length;
            string sha = "";
            var oracle = Timing.Measure(() =>
            {
                image.Compare(reference.AsSpan(0, n));
                sha = Sha(reference.AsSpan(0, n));
            });
            var commits = new Commit[methods.Length];
            var verified = new VerifiedIndex[methods.Length];
            int first = (round - 1 + (int)image.Generation) % methods.Length;
            var order = methods.Skip(first).Concat(methods.Take(first));
            var rows = new List<object>();
            var builds = new Dictionary<Method, (HashWork Work, Timing Time)>();
            foreach (var method in order)
            {
                int i = (int)method;
                var work = new HashWork(scratch);
                var elapsed = Timing.Measure(() => commits[i] = VerifiedIndex.Build(image, method, parent?.Verified[i], work));
                builds.Add(method, (work, elapsed));
            }
            Require(commits[(int)Method.Flat].Receipt.Root == sha, "Flat SHA-256 mismatch.");
            Require(commits[(int)Method.FixedFull].Receipt.Root == commits[(int)Method.FixedDelta].Receipt.Root,
                "Fixed incremental and fresh trees disagree.");
            Require(builds[Method.FixedFull].Work.PayloadBytes == n && builds[Method.Flat].Work.PayloadBytes == n,
                "Full baseline failed to read the complete payload.");
            AssertCounts(name, n, builds[Method.FixedDelta].Work.PayloadBytes, builds[Method.Splice].Work.PayloadBytes, mid);

            int reclaimed = 0;
            var sweep = Timing.Measure(() => reclaimed = arena.Collect(seed, image));
            var afterGc = Timing.Measure(() =>
            {
                image.Compare(reference.AsSpan(0, n));
                seed.Compare(original);
            });
            var offsets = new int[Reads];
            var rng = new Random(911);
            for (int i = 0; i < offsets.Length; i++) offsets[i] = rng.Next(n - K + 1);
            var reads = Timing.Measure(() =>
            {
                foreach (int pos in offsets)
                {
                    image.Read(pos, scratch.AsSpan(0, K));
                    Require(scratch.AsSpan(0, K).SequenceEqual(reference.AsSpan(pos, K)), "Random read mismatch.");
                }
            });
            // Payload backup/reload is common work, done once. Every method gets its own sidecar and
            // validates every restored byte again. There is no process-global receipt or index cache.
            var backup = Timing.Measure(() =>
            {
                using var file = new FileStream(dataPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    HashWork.LeafBytes, FileOptions.SequentialScan);
                image.Backup(file);
            });
            Image restored = null!;
            var restore = Timing.Measure(() =>
            {
                using var file = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    HashWork.LeafBytes, FileOptions.SequentialScan);
                restored = Image.Restore(file, image.Generation, n);
            });
            File.Delete(dataPath);
            var restoreCheck = Timing.Measure(() => restored.Compare(reference.AsSpan(0, n)));
            foreach (var method in order)
            {
                int i = (int)method;
                var (work, build) = builds[method];
                var commit = commits[i];
                var check = new HashWork(scratch);
                var verify = Timing.Measure(() => verified[i] = VerifiedIndex.Reopen(image, commit.Receipt, commit.Index, check));
                var indexBackup = Timing.Measure(() =>
                {
                    using var file = File.Open(indexPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(commit.Index);
                });
                var recovery = new HashWork(scratch);
                var indexRecovery = Timing.Measure(() =>
                    VerifiedIndex.Reopen(restored, commit.Receipt, File.ReadAllBytes(indexPath), recovery));
                File.Delete(indexPath);
                Require(check.PayloadBytes == n && recovery.PayloadBytes == n, "Incomplete verification.");
                rows.Add(new
                {
                    Method = method.ToString(), commit.Receipt.Root, Leaves = commit.Receipt.Count,
                    IndexBytes = commit.Index.Length, work.PayloadBytes, work.TreeBytes, work.Reused,
                    Build = build, Verify = verify, VerifyPayloadBytes = check.PayloadBytes, VerifyTreeBytes = check.TreeBytes,
                    IndexBackup = indexBackup, IndexRecovery = indexRecovery, RecoveryPayloadBytes = recovery.PayloadBytes,
                    RecoveryTreeBytes = recovery.TreeBytes
                });
            }
            log.WriteLine(JsonSerializer.Serialize(new
            {
                Event = "sample", Round = round, MiB = mib, Case = name, image.Generation,
                Parent = parent?.Image.Generation, ParentSha256 = parent?.Sha256, Sha256 = sha,
                Edit = parent == null ? (Change?)null : image.Change, Length = n, image.MapBytes, image.ReusedPages,
                NewPages = (n + K - 1) / K - image.ReusedPages, ReclaimedPages = reclaimed,
                Materialize = materialize, VerifyOld = oldCheck, VerifyOldShaBytes = parent?.Image.Length,
                Oracle = oracle, OracleShaBytes = n, Collect = sweep,
                VerifyAfterCollect = afterGc, RandomReadCount = Reads, RandomReads = reads,
                BackupPayloadBytes = n + 12, Backup = backup, Restore = restore, VerifyRestore = restoreCheck, Arms = rows
            }));
            Console.WriteLine($"{round,2} {mib,3} {name,-14} {image.ReusedPages,7} " +
                string.Join(" ", methods.Select(m => $"{builds[m].Work.PayloadBytes,10}")));
            return new(image, verified, sha);
        }
    }

    private static void AssertCounts(string name, int n, long fixedBytes, long spliceBytes, int mid)
    {
        const int leaf = HashWork.LeafBytes;
        (int Fixed, int Segments)? expected = name switch
        {
            "Seed" => (n, n), "E1" => (leaf, leaf), "E2" => (K, K), "E3" => (mid + K, K),
            "E4" => (mid - K, leaf - K), "E5" => (leaf - K, leaf - K), _ => null
        };
        if (expected.HasValue) Require(expected.Value == (fixedBytes, spliceBytes), $"Unexpected work: {name}");
        else Require(spliceBytes <= 2 * leaf + K, $"Unnecessary suffix rehash: {name}");
    }
}
