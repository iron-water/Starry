using System.Diagnostics;
using Starry;
using Starry.Store;

namespace SlotBenchmarks;

// Hold one workspace while unrelated exact forks churn on its volume. No volume settings are changed.
internal static class Pressure
{
    internal static async Task<int> Run(string[] args)
    {
        bool after = args.Length == 4 && args[3] == "after";
        if ((!after && args.Length != 3) || !Trees.Probe(args[0]).SupportsBlockCloning ||
            !int.TryParse(args[1], out int files) || files is < 100 or > 100_000 ||
            !int.TryParse(args[2], out int rounds) || rounds is < 1 or > 100)
            throw new ArgumentException("--pressure <ReFS parent> <files> <sibling cycles> [after]");
        string root = Directory.CreateDirectory(Path.Combine(args[0], "ff-pressure-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            byte[] data = new byte[1024];
            for (int i = 0; i < files; i++)
            {
                string folder = Path.Combine(source, $"d{i / 100}");
                if (i % 100 == 0) Directory.CreateDirectory(folder);
                BitConverter.TryWriteBytes(data, i);
                File.WriteAllBytes(Path.Combine(folder, $"f{i}"), data);
            }
            var store = SnapshotStore.Open(Path.Combine(root, "store"));
            var seed = store.Initialize("main", source);
            await using var pool = new SlotPool(store, Path.Combine(root, "slots"), 1);
            var key = new SlotKey("pressure", "");
            await using var held = await pool.BorrowAsync(seed, key);
            string file = Path.Combine(held.Root, "d0", "f0");
            var start = Trees.GetUsnCursor(root);
            var stamp = File.GetLastWriteTimeUtc(file);
            Array.Fill(data, (byte)42);
            File.WriteAllBytes(file, data);
            File.SetLastWriteTimeUtc(file, stamp);
            double Churn()
            {
                long begin = Stopwatch.GetTimestamp();
                for (int i = 0; i < rounds; i++)
                {
                    using var sibling = store.Fork(seed, Path.Combine(root, "other"));
                    sibling.Destroy();
                }
                return Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            }
            double churn = after ? 0 : Churn();
            var end = Trees.GetUsnCursor(root);
            var timer = Stopwatch.StartNew();
            held.Capture();
            var saved = held.LastCheckpoint!;
            double commit = timer.Elapsed.TotalMilliseconds;
            if (saved.ChangedPaths != 1 || store.Manifest(saved.Id).RootHash != Trees.CaptureManifest(held.Root, true).RootHash)
                throw new InvalidDataException("Missed a same-stamp edit");
            if (after)
            {
                start = Trees.GetUsnCursor(root);
                churn = Churn();
                end = Trees.GetUsnCursor(root);
            }
            timer.Restart();
            await held.DisposeAsync();
            await using var next = await pool.BorrowAsync(seed, key);
            double handoff = timer.Elapsed.TotalMilliseconds;
            if (next.Current != seed || Trees.CaptureManifest(next.Root, true).RootHash != store.Manifest(seed).RootHash)
                throw new InvalidDataException("Private edit crossed the lease boundary");
            Console.WriteLine("files,cycles,delta_bytes,churn_ms,checkpoint_ms,handoff_ms,incremental,records,hashed,reforked,fallback,verified");
            Console.WriteLine($"{files},{rounds},{end.NextUsn - start.NextUsn},{churn:F3},{commit:F3},{handoff:F3}," +
                $"{saved.Incremental},{saved.JournalRecords},{saved.HashedFiles},{(next.IsClean ? 0 : 1)},{saved.FallbackReason?.Replace(',', ';')},True");
            return 0;
        }
        finally { Trees.DeleteDirectory(root); }
    }
}
