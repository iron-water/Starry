using System.Security.Cryptography;
using Starry;

internal static class AdaptiveBatchChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("AdaptiveBatch test failed: " + label);
        Console.WriteLine("PASS adaptive-batch " + label);
    }

    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS adaptive-batch " + label); return; }
        catch (AggregateException e) when (e.Flatten().InnerExceptions.All(ex => ex is T))
        {
            Console.WriteLine("PASS adaptive-batch " + label);
            return;
        }
        throw new InvalidOperationException("AdaptiveBatch accepted " + label);
    }

    private static long[] Repeat(int count, long size)
    {
        var values = new long[count];
        Array.Fill(values, size);
        return values;
    }

    private static long[] Alternating(int count, long first, long second)
    {
        var values = new long[count];
        for (int i = 0; i < count; i++) values[i] = i % 2 == 0 ? first : second;
        return values;
    }

    internal static void Run(DirectoryInfo root)
    {
        PlannerChecks();
        FunctionalChecks(root.CreateSubdirectory("files"));
    }

    private static void PlannerChecks()
    {
        const long ample = 4L << 30;

        var small = AdaptiveBatchPlanner.Plan(Repeat(10000, 1024), new AdaptiveBatchOptions { AvailableMemoryBytes = ample });
        Check(small.QueueDepth == 1 && small.SequentialFallback && small.EffectiveConcurrency == 1 && small.MaxInFlightBytes == 0,
            "small-file manifest (C3-like) chooses sequential QD=1");
        Check(small.Distribution is { Count: 10000, MedianBytes: 1024, P90Bytes: 1024, MeanBytes: 1024, SmallFileCount: 10000 },
            "small-file distribution stats");
        Check(small.Reason.Contains("small-file", StringComparison.Ordinal), "small-file reason recorded");

        var eightK = AdaptiveBatchPlanner.Plan(Repeat(10000, 8192), new AdaptiveBatchOptions { AvailableMemoryBytes = ample });
        Check(eightK.QueueDepth == 64 && eightK.MaxInFlightHandles == 64, "8 KiB manifest (C5-like) chooses QD=64");
        Check(eightK.Distribution is { Count: 10000, MedianBytes: 8192, P95Bytes: 8192, PipelineCount: 10000, SyncFallbackCount: 0 },
            "8 KiB distribution stats");
        if (OperatingSystem.IsWindows())
            Check(!eightK.SequentialFallback && eightK.MaxInFlightBytes == AdaptiveBatchPlanner.DefaultMaxBatchMemoryBytes, "8 KiB plan uses bounded IOCP budget on Windows");

        var explicitQd = AdaptiveBatchPlanner.Plan(Repeat(200, 1024),
            new AdaptiveBatchOptions { QueueDepth = 8, AvailableMemoryBytes = ample });
        Check(explicitQd.QueueDepth == 8 && explicitQd.ExplicitQueueDepth == 8 && explicitQd.MaxInFlightHandles == 8,
            "explicit QD=8 preserved even for small files");
        Check(explicitQd.Reason.Contains("explicit QueueDepth=8", StringComparison.Ordinal), "explicit QD reason recorded");
        if (OperatingSystem.IsWindows())
        {
            Check(!explicitQd.SequentialFallback, "explicit QD=8 stays on IOCP path on Windows");
            Check(explicitQd.MaxInFlightBytes == AdaptiveBatchPlanner.DefaultMaxBatchMemoryBytes, "explicit QD byte bound");
        }

        var explicitQdOne = AdaptiveBatchPlanner.Plan(Repeat(200, 8192),
            new AdaptiveBatchOptions { QueueDepth = 1, AvailableMemoryBytes = ample });
        Check(explicitQdOne.QueueDepth == 1 && explicitQdOne.SequentialFallback && explicitQdOne.EffectiveConcurrency == 1,
            "explicit QD=1 preserved as sequential");

        var explicitHandles = AdaptiveBatchPlanner.Plan(Repeat(200, 8192),
            new AdaptiveBatchOptions { QueueDepth = 64, MaxInFlightHandles = 5, AvailableMemoryBytes = ample });
        Check(explicitHandles.QueueDepth == 64 && explicitHandles.MaxInFlightHandles == 5,
            "explicit handle cap preserves requested QD and caps handles");
        if (OperatingSystem.IsWindows()) Check(explicitHandles.EffectiveConcurrency == 5, "explicit handle cap effective concurrency");

        var explicitBytes = AdaptiveBatchPlanner.Plan(Repeat(200, 8192),
            new AdaptiveBatchOptions { MaxInFlightBytes = 64 * 1024, AvailableMemoryBytes = ample });
        Check(explicitBytes.MemoryBudgetBytes == 64 * 1024 && explicitBytes.Distribution.P95Bytes == 8192,
            "explicit in-flight byte cap bounds budget");
        Check(explicitBytes.QueueDepth == 8 && explicitBytes.MaxBufferBytes == 8192,
            "byte budget caps adaptive QD and per-slot buffer");

        var lowMemory = AdaptiveBatchPlanner.Plan(Repeat(200, 8192),
            new AdaptiveBatchOptions { AvailableMemoryBytes = 8L << 20 });
        Check(lowMemory.QueueDepth == 1 && lowMemory.SequentialFallback && lowMemory.MaxInFlightBytes == 0 &&
              lowMemory.MaxBufferBytes == (int)AdaptiveBatchPlanner.LowMemoryBufferCapBytes && lowMemory.MemoryBudgetBytes == 0,
            "low memory falls back to sequential with small buffer cap");
        Check(lowMemory.Reason.Contains("low memory", StringComparison.Ordinal), "low memory reason recorded");

        var lowWithExplicit = AdaptiveBatchPlanner.Plan(Repeat(200, 8192),
            new AdaptiveBatchOptions { QueueDepth = 16, AvailableMemoryBytes = 8L << 20 });
        Check(lowWithExplicit.QueueDepth == 16 && lowWithExplicit.ExplicitQueueDepth == 16 &&
              lowWithExplicit.MaxInFlightHandles == 1 && lowWithExplicit.MaxInFlightBytes == 0 &&
              lowWithExplicit.SequentialFallback && lowWithExplicit.MaxBufferBytes == (int)AdaptiveBatchPlanner.LowMemoryBufferCapBytes &&
              lowWithExplicit.MemoryBudgetBytes == 0,
            "low memory preserves explicit QD value while falling back to sequential with bounded buffer");
        Check(lowWithExplicit.Reason.Contains("explicit QueueDepth=16 preserved", StringComparison.Ordinal), "low-memory explicit QD reason recorded");

        var fractionBudget = AdaptiveBatchPlanner.Plan(Repeat(200, 64 * 1024),
            new AdaptiveBatchOptions
            {
                AvailableMemoryBytes = (64L << 20) + (8L << 20),
                MinimumAvailableMemoryBytes = 64L << 20,
                MaxMemoryFraction = 0.25,
                MaxBufferBytes = 1 << 20,
            });
        Check(fractionBudget.MemoryBudgetBytes == 2L << 20 && fractionBudget.QueueDepth == 32,
            "available-memory fraction budget caps QD");

        var mixed = AdaptiveBatchPlanner.Plan(Alternating(200, 1024, 8192), new AdaptiveBatchOptions { AvailableMemoryBytes = ample });
        Check(mixed.QueueDepth == 16 && mixed.Distribution is { SmallFileCount: 100, MedianBytes: 1024, P90Bytes: 8192 },
            "mixed small/8 KiB manifest chooses moderate QD");

        var large = AdaptiveBatchPlanner.Plan(Repeat(10, 2L << 20),
            new AdaptiveBatchOptions { MaxBufferBytes = 8192, AvailableMemoryBytes = ample });
        Check(large.QueueDepth == 1 && large.Distribution.PipelineCount == 0 && large.Distribution.SyncFallbackCount == 10,
            "files above the per-slot buffer are counted as synchronous fallback");

        var tinyBatch = AdaptiveBatchPlanner.Plan(Repeat(4, 8192), new AdaptiveBatchOptions { AvailableMemoryBytes = ample });
        Check(tinyBatch.QueueDepth == 1, "tiny batch uses sequential reader");

        var empty = AdaptiveBatchPlanner.Plan(Array.Empty<long>(), new AdaptiveBatchOptions { AvailableMemoryBytes = ample });
        Check(empty.Distribution.Count == 0 && empty.QueueDepth == 1 && empty.SequentialFallback, "empty manifest plan");

        long available = AdaptiveBatchPlanner.QueryAvailableMemoryBytes();
        Check(available >= 0, "available memory query is non-negative");

        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan([-1L]), "negative manifest size rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { QueueDepth = 0 }), "zero explicit queue depth rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { QueueDepth = 1025 }), "oversized explicit queue depth rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { MaxBufferBytes = 1024 }), "undersized adaptive buffer limit rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { MaxBufferBytes = (64 << 20) + 1 }), "oversized adaptive buffer limit rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { MaxInFlightBytes = -1 }), "negative in-flight bytes rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { MaxInFlightHandles = 1025 }), "oversized in-flight handles rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { MaxMemoryFraction = 1.5 }), "invalid memory fraction rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { MaxMemoryFraction = double.NaN }), "NaN memory fraction rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { MaxBatchMemoryBytes = -1 }), "negative batch memory cap rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { MinimumAvailableMemoryBytes = -1 }), "negative memory reserve rejected");
        Reject<ArgumentOutOfRangeException>(() => AdaptiveBatchPlanner.Plan(Repeat(8, 1), new AdaptiveBatchOptions { AvailableMemoryBytes = -1 }), "negative available memory rejected");
    }

    private static AdaptiveBatchPlan RunMode(string name, IReadOnlyList<string> paths, IReadOnlyList<long> sizes,
        IReadOnlyList<byte[]> expected, AdaptiveBatchOptions options, Action<AdaptiveBatchPlan>? inspect = null)
    {
        var seen = new bool[paths.Count];
        var hashes = new string[paths.Count];
        var plan = Trees.ReadFilesBatchAdaptive(paths, sizes, (index, bytes) =>
        {
            if (seen[index]) throw new InvalidOperationException("Duplicate callback for index " + index + " in " + name);
            seen[index] = true;
            if (!bytes.SequenceEqual(expected[index]))
                throw new InvalidDataException($"Payload mismatch at index {index} in {name}");
            hashes[index] = Convert.ToHexString(SHA256.HashData(bytes));
        }, options);
        Check(seen.All(static x => x), $"{name} verified all {paths.Count} slots");
        Check(hashes[^4] == hashes[3] && hashes[^1] == hashes[6], $"{name} duplicate paths map independently");
        inspect?.Invoke(plan);
        return plan;
    }

    private static void FunctionalChecks(DirectoryInfo filesDir)
    {
        int[] cycle = [0, 1, 13, 511, 512, 513, 4095, 4096, 4097, 8192, 16385, 70000];
        var random = new Random(20261230);
        var paths = new List<string>();
        var sizes = new List<long>();
        var expected = new List<byte[]>();
        for (int i = 0; i < 96; i++)
        {
            int length = i < 48 ? cycle[i % cycle.Length] : (i % 4 == 0 ? 70000 : 8192);
            byte[] data = new byte[length];
            if (length > 0) random.NextBytes(data);
            string path = Path.Combine(filesDir.FullName, $"f{i:D4}.bin");
            File.WriteAllBytes(path, data);
            paths.Add(path);
            sizes.Add(length);
            expected.Add(data);
        }
        for (int duplicate = 0; duplicate < 4; duplicate++)
        {
            paths.Add(paths[3 + duplicate]);
            sizes.Add(sizes[3 + duplicate]);
            expected.Add(expected[3 + duplicate]);
        }
        const long ample = 4L << 30;

        var emptyHits = 0;
        var emptyPlan = Trees.ReadFilesBatchAdaptive(Array.Empty<string>(), Array.Empty<long>(), (_, _) => emptyHits++);
        Check(emptyHits == 0 && emptyPlan.Distribution.Count == 0, "empty adaptive batch is a no-op");

        Reject<ArgumentException>(() => Trees.ReadFilesBatchAdaptive([paths[0]], [1, 2], (_, _) => { },
            new AdaptiveBatchOptions { AvailableMemoryBytes = ample }), "mismatched manifest size count rejected");

        RunMode("adaptive-default", paths, sizes, expected,
            new AdaptiveBatchOptions { AvailableMemoryBytes = ample },
            plan => Check(plan.Distribution.Count == paths.Count && plan.Distribution.TotalBytes == sizes.Sum() && plan.EffectiveConcurrency >= 1,
                "default adaptive plan reports distribution and concurrency"));

        RunMode("explicit-qd8", paths, sizes, expected,
            new AdaptiveBatchOptions { QueueDepth = 8, AvailableMemoryBytes = ample },
            plan => Check(plan.QueueDepth == 8 && plan.ExplicitQueueDepth == 8 && plan.MaxInFlightHandles == 8,
                "explicit QD=8 preserved end to end"));

        RunMode("explicit-qd1", paths, sizes, expected,
            new AdaptiveBatchOptions { QueueDepth = 1, AvailableMemoryBytes = ample },
            plan => Check(plan.QueueDepth == 1 && plan.SequentialFallback, "explicit QD=1 uses sequential path"));

        RunMode("byte-throttled-qd16", paths, sizes, expected,
            new AdaptiveBatchOptions { QueueDepth = 16, MaxInFlightBytes = 32 * 1024, MaxBufferBytes = 16384, AvailableMemoryBytes = ample },
            plan =>
            {
                Check(plan.QueueDepth == 16 && plan.MemoryBudgetBytes <= 32 * 1024 && plan.MaxBufferBytes == 4096 &&
                      plan.MaxInFlightHandles == 8,
                    "byte-throttled adaptive plan preserves QD and bounds handles/buffer");
                if (OperatingSystem.IsWindows()) Check(plan.MaxInFlightBytes == 32 * 1024, "byte-throttled in-flight bound");
            });

        RunMode("tight-budget-qd16", paths, sizes, expected,
            new AdaptiveBatchOptions { QueueDepth = 16, MaxBufferBytes = 8192, MaxInFlightBytes = 4096, AvailableMemoryBytes = ample },
            plan =>
            {
                Check(plan.QueueDepth == 16 && plan.MaxInFlightHandles == 1 && plan.SequentialFallback &&
                      plan.MaxBufferBytes == 4096 && plan.MemoryBudgetBytes == 4096 && plan.MaxInFlightBytes == 0,
                    "tight in-flight budget limits handles to one and falls back to sequential");
            });

        RunMode("low-memory-sequential", paths, sizes, expected,
            new AdaptiveBatchOptions { AvailableMemoryBytes = 8L << 20 },
            plan => Check(plan.QueueDepth == 1 && plan.SequentialFallback && plan.MaxBufferBytes <= AdaptiveBatchPlanner.LowMemoryBufferCapBytes,
                "low memory functional fallback"));

        RunMode("nobuffering-adaptive", paths, sizes, expected,
            new AdaptiveBatchOptions { NoBuffering = true, MaxBufferBytes = 16384, AvailableMemoryBytes = ample },
            plan => Check(plan.NoBuffering && plan.MaxBufferBytes == 16384, "NoBuffering adaptive plan"));

        var entries = new TreeEntry[paths.Count];
        for (int i = 0; i < entries.Length; i++) entries[i] = new TreeEntry(Path.GetFileName(paths[i]), EntryKind.File, sizes[i]);
        var entrySeen = new bool[paths.Count];
        var entryPlan = Trees.ReadFilesBatchAdaptive(paths, entries, (index, bytes) =>
        {
            entrySeen[index] = true;
            if (!bytes.SequenceEqual(expected[index])) throw new InvalidDataException("TreeEntry overload payload mismatch " + index);
        }, new AdaptiveBatchOptions { AvailableMemoryBytes = ample });
        Check(entrySeen.All(static x => x) && entryPlan.Distribution.Count == paths.Count && entryPlan.Distribution.TotalBytes == sizes.Sum(),
            "TreeEntry manifest overload verifies all files");
        var smallHints = new long[paths.Count];
        Array.Fill(smallHints, 1024L);
        RunMode("sizes-are-hints-small", paths, smallHints, expected,
            new AdaptiveBatchOptions { AvailableMemoryBytes = ample },
            plan => Check(plan.QueueDepth == 1 && plan.Distribution.MedianBytes == 1024,
                "small manifest hints choose sequential without truncating actual files"));

        var hugeHints = new long[paths.Count];
        Array.Fill(hugeHints, 8L << 20);
        RunMode("sizes-are-hints-huge", paths, hugeHints, expected,
            new AdaptiveBatchOptions { AvailableMemoryBytes = ample },
            plan => Check(plan.QueueDepth == 1 && plan.Distribution.PipelineCount == 0 && plan.Distribution.SyncFallbackCount == paths.Count,
                "huge manifest hints are statistics only and never probe or truncate"));

        using (var pre = new CancellationTokenSource())
        {
            pre.Cancel();
            Reject<OperationCanceledException>(() => Trees.ReadFilesBatchAdaptive(paths, sizes, (_, _) => { },
                new AdaptiveBatchOptions { QueueDepth = 32, MaxInFlightBytes = 32768, AvailableMemoryBytes = ample }, pre.Token),
                "pre-cancelled adaptive batch");
        }
        using (var mid = new CancellationTokenSource())
        {
            int hits = 0;
            Reject<OperationCanceledException>(() => Trees.ReadFilesBatchAdaptive(paths, sizes, (_, _) =>
            {
                if (++hits == 5) mid.Cancel();
            }, new AdaptiveBatchOptions { QueueDepth = 32, MaxInFlightBytes = 32768, AvailableMemoryBytes = ample }, mid.Token),
                "mid-batch adaptive cancellation drains cleanly");
        }
        Reject<InvalidOperationException>(() =>
        {
            int hits = 0;
            Trees.ReadFilesBatchAdaptive(paths, sizes, (_, _) =>
            {
                if (++hits == 7) throw new InvalidOperationException("boom");
            }, new AdaptiveBatchOptions { QueueDepth = 32, MaxInFlightBytes = 32768, AvailableMemoryBytes = ample });
        }, "adaptive callback exception drains in-flight and pending work");

        var subDir = filesDir.CreateSubdirectory("subdir");
        Reject<IOException>(() => Trees.ReadFilesBatchAdaptive([subDir.FullName], [0], (_, _) => { },
            new AdaptiveBatchOptions { QueueDepth = 8, AvailableMemoryBytes = ample }), "adaptive directory rejected");
        string link = Path.Combine(filesDir.FullName, "junction-dir");
        var outside = filesDir.CreateSubdirectory("link-target");
        if (OperatingSystem.IsWindows())
        {
            var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = "/d /v:off /c mklink /J \"%TEST_LINK%\" \"%TEST_TARGET%\""
            };
            psi.Environment["TEST_LINK"] = link;
            psi.Environment["TEST_TARGET"] = outside.FullName;
            using var process = System.Diagnostics.Process.Start(psi)!;
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException("Could not create junction fixture.");
            Reject<IOException>(() => Trees.ReadFilesBatchAdaptive([link], [0], (_, _) => { },
                new AdaptiveBatchOptions { QueueDepth = 8, AvailableMemoryBytes = ample }), "adaptive reparse link rejected");
            Directory.Delete(link);
        }
        else
        {
            Directory.CreateSymbolicLink(link, outside.FullName);
            Reject<IOException>(() => Trees.ReadFilesBatchAdaptive([link], [0], (_, _) => { },
                new AdaptiveBatchOptions { QueueDepth = 8, AvailableMemoryBytes = ample }), "adaptive reparse link rejected");
            Directory.Delete(link);
        }
    }
}
