using System.Security.Cryptography;
using Starry;

internal static class BatchReadChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("BatchRead test failed: " + label);
        Console.WriteLine("PASS batch-read " + label);
    }

    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS batch-read " + label); return; }
        throw new InvalidOperationException("BatchRead accepted " + label);
    }

    internal static void Run(DirectoryInfo root)
    {
        var filesDir = root.CreateSubdirectory("files");
        int[] sizes = [0, 1, 13, 511, 512, 513, 4095, 4096, 4097, 8192, 16385, 70000];
        var rng = new Random(20261229);
        var paths = new List<string>();
        var expected = new List<byte[]>();

        for (int i = 0; i < 120; i++)
        {
            int len = sizes[i % sizes.Length];
            byte[] data = new byte[len];
            if (len > 0) rng.NextBytes(data);
            string p = Path.Combine(filesDir.FullName, $"f{i:D4}.bin");
            File.WriteAllBytes(p, data);
            paths.Add(p);
            expected.Add(data);
        }
        // Include duplicate path entries to verify index mapping stays independent per input slot.
        paths.Add(paths[3]);
        expected.Add(expected[3]);

        // Empty list is a clean no-op.
        int emptyHits = 0;
        Trees.ReadFilesBatch([], (_, _) => emptyHits++);
        Check(emptyHits == 0, "empty batch succeeds with zero callbacks");

        // Argument validation.
        Reject<ArgumentOutOfRangeException>(() => Trees.ReadFilesBatch(paths, (_, _) => { }, new() { QueueDepth = 0 }), "zero queue depth");
        Reject<ArgumentOutOfRangeException>(() => Trees.ReadFilesBatch(paths, (_, _) => { }, new() { QueueDepth = 1025 }), "oversized queue depth");
        Reject<ArgumentOutOfRangeException>(() => Trees.ReadFilesBatch(paths, (_, _) => { }, new() { MaxBufferBytes = 1024 }), "undersized buffer limit");

        // Verify QD=1 sequential, QD=64 buffered, QD=16 with small MaxBufferBytes fallback, and NoBuffering=true.
        var modes = new (string Name, BatchReadOptions Options)[]
        {
            ("qd1-sync", new() { QueueDepth = 1 }),
            ("qd64-buffered", new() { QueueDepth = 64 }),
            ("qd16-small-cap", new() { QueueDepth = 16, MaxBufferBytes = 8192 }),
            ("qd32-nobuffering", new() { QueueDepth = 32, NoBuffering = true, MaxBufferBytes = 16384 }),
        };
        foreach (var (name, opts) in modes)
        {
            var seen = new bool[paths.Count];
            var hashes = new string[paths.Count];
            Trees.ReadFilesBatch(paths, (idx, bytes) =>
            {
                if (seen[idx]) throw new InvalidOperationException("Duplicate callback for index " + idx);
                seen[idx] = true;
                if (!bytes.SequenceEqual(expected[idx]))
                    throw new InvalidDataException($"Payload mismatch at index {idx} in mode {name}");
                hashes[idx] = Convert.ToHexString(SHA256.HashData(bytes));
            }, opts);
            Check(seen.All(static x => x) && hashes[^1] == hashes[3], $"{name} verified all {paths.Count} slots");
        }

        // Safe cancellation & callback-exception drain while I/O may be in flight.
        using (var pre = new CancellationTokenSource())
        {
            pre.Cancel();
            Reject<OperationCanceledException>(() => Trees.ReadFilesBatch(paths, (_, _) => { }, new() { QueueDepth = 32 }, pre.Token), "pre-cancelled batch");
        }
        using (var mid = new CancellationTokenSource())
        {
            int hits = 0;
            Reject<OperationCanceledException>(() => Trees.ReadFilesBatch(paths, (_, _) =>
            {
                if (++hits == 5) mid.Cancel();
            }, new() { QueueDepth = 32 }, mid.Token), "mid-batch cancellation drains cleanly");
        }
        Reject<InvalidOperationException>(() =>
        {
            int hits = 0;
            Trees.ReadFilesBatch(paths, (_, _) =>
            {
                if (++hits == 7) throw new InvalidOperationException("boom");
            }, new() { QueueDepth = 32 });
        }, "callback exception drains in-flight IOCP cleanly");

        // Reject directory and reparse point inputs (use a junction on Windows so standard users can run it too).
        var subDir = root.CreateSubdirectory("sub");
        Reject<IOException>(() => Trees.ReadFilesBatch([subDir.FullName], (_, _) => { }, new() { QueueDepth = 8 }), "directory rejected");
        string link = Path.Combine(root.FullName, "junction-dir");
        var outside = root.CreateSubdirectory("link-dir-target");
        if (OperatingSystem.IsWindows())
        {
            var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                Arguments = "/d /v:off /c mklink /J \"%TEST_LINK%\" \"%TEST_TARGET%\""
            };
            psi.Environment["TEST_LINK"] = link;
            psi.Environment["TEST_TARGET"] = outside.FullName;
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit();
            if (p.ExitCode != 0) throw new IOException("Could not create junction fixture.");
            Reject<IOException>(() => Trees.ReadFilesBatch([link], (_, _) => { }, new() { QueueDepth = 8 }), "reparse link rejected");
            Directory.Delete(link);
        }
        else
        {
            Directory.CreateSymbolicLink(link, outside.FullName);
            Reject<IOException>(() => Trees.ReadFilesBatch([link], (_, _) => { }, new() { QueueDepth = 8 }), "reparse link rejected");
            Directory.Delete(link);
        }
    }
}
