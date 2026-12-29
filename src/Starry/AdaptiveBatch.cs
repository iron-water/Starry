using System.Globalization;
using System.Runtime.InteropServices;

namespace Starry;

/// <summary>Opt-in policy for <see cref="Trees.ReadFilesBatchAdaptive"/>. The existing fixed
/// <see cref="BatchReadOptions"/> path is unchanged; adaptive scheduling is selected only through this API.
/// Planning uses only the caller's manifest sizes plus available-memory information; it never probes files.</summary>
public sealed record AdaptiveBatchOptions
{
    /// <summary>Explicit queue depth (1–1024). When set, this exact value is preserved as the concurrency ceiling
    /// (the adaptive distribution rule is skipped). Null lets the planner choose from the manifest size distribution.</summary>
    public int? QueueDepth { get; init; }

    /// <summary>Opt in to <c>FILE_FLAG_NO_BUFFERING</c> on Windows; default false keeps buffered IOCP reads.</summary>
    public bool NoBuffering { get; init; }

    /// <summary>Maximum per-slot native buffer size in bytes (4096..64 MiB, default 1 MiB). Under memory pressure the
    /// planner may lower the effective cap so one in-flight read cannot exceed the byte budget.</summary>
    public int MaxBufferBytes { get; init; } = 1 << 20;

    /// <summary>Hard cap on bytes reserved by in-flight reads. Zero uses the policy-computed bounded budget;
    /// a positive value is honored as an upper bound (never above the available-memory budget).</summary>
    public long MaxInFlightBytes { get; init; }

    /// <summary>Hard cap on batch handles (open + in-flight). Zero means the effective queue depth.
    /// When positive it is honored as an upper bound; the requested <see cref="QueueDepth"/> value is still preserved.</summary>
    public int MaxInFlightHandles { get; init; }

    /// <summary>Minimum available memory to keep free (default 64 MiB). If available memory is at or below this
    /// reserve (or the computed budget is below one 4 KiB read), adaptive selection falls back to sequential QD=1
    /// with a small buffer cap instead of claiming memory it cannot safely use.</summary>
    public long MinimumAvailableMemoryBytes { get; init; } = AdaptiveBatchPlanner.DefaultMinimumAvailableMemoryBytes;

    /// <summary>Share of memory available above <see cref="MinimumAvailableMemoryBytes"/> that batch buffers may
    /// claim (0..1, default 0.25).</summary>
    public double MaxMemoryFraction { get; init; } = 0.25;

    /// <summary>Absolute cap on the computed batch memory budget. Zero uses the default 64 MiB (or the explicit
    /// <see cref="MaxInFlightBytes"/> when that is larger).</summary>
    public long MaxBatchMemoryBytes { get; init; }

    /// <summary>Optional available-memory override for deterministic tests and diagnostics; null queries the OS.
    /// This is a memory hint only, never a per-file probe.</summary>
    public long? AvailableMemoryBytes { get; init; }
}

/// <summary>Summary of manifest sizes used by the adaptive planner (pure statistics; no file I/O).</summary>
public sealed record BatchSizeDistribution(
    int Count, long TotalBytes, long MinBytes, long MedianBytes, long P90Bytes, long P95Bytes, long MaxBytes, long MeanBytes,
    int ZeroLengthCount, int SmallFileCount, int PipelineCount, int SyncFallbackCount);

/// <summary>The bounded plan selected for one adaptive batch read. <see cref="QueueDepth"/> is the requested or
/// policy-selected concurrency ceiling (explicit values are preserved verbatim); <see cref="MaxInFlightHandles"/>
/// and <see cref="MaxInFlightBytes"/> are the enforced bounds.</summary>
public sealed record AdaptiveBatchPlan(
    int QueueDepth, int MaxInFlightHandles, long MaxInFlightBytes, int MaxBufferBytes, bool NoBuffering,
    bool SequentialFallback, long AvailableMemoryBytes, long MinimumAvailableMemoryBytes, long MemoryBudgetBytes,
    int? ExplicitQueueDepth, string Reason, BatchSizeDistribution Distribution)
{
    /// <summary>Actual concurrency the runtime will use (1 when the sequential fallback is active).</summary>
    public int EffectiveConcurrency => SequentialFallback ? 1 : Math.Max(1, Math.Min(QueueDepth, MaxInFlightHandles));
}

public static class AdaptiveBatchPlanner
{
    public const int DefaultMaxQueueDepth = 64;
    public const int MaxQueueDepth = 1024;
    public const int DefaultMaxBufferBytes = 1 << 20;
    public const long DefaultMinimumAvailableMemoryBytes = 64L << 20;
    public const long DefaultMaxBatchMemoryBytes = 64L << 20;
    public const long LowMemoryBufferCapBytes = 64L << 10;
    public const long SmallFileThresholdBytes = 4096;
    private const int MinimumBufferBytes = 4096;
    private const long MaxBufferBytesLimit = 64L << 20;

    /// <summary>Build a bounded plan from manifest sizes. Deterministic when <paramref name="availableMemoryBytes"/>
    /// (or <see cref="AdaptiveBatchOptions.AvailableMemoryBytes"/>) is supplied. No file is opened or probed.</summary>
    public static AdaptiveBatchPlan Plan(IReadOnlyList<long> manifestSizes, AdaptiveBatchOptions? options = null,
        long? availableMemoryBytes = null)
    {
        ArgumentNullException.ThrowIfNull(manifestSizes);
        options ??= new AdaptiveBatchOptions();
        ValidateOptions(options);
        long available = availableMemoryBytes ?? options.AvailableMemoryBytes ?? QueryAvailableMemoryBytes();
        if (available < 0)
            throw new ArgumentOutOfRangeException(nameof(availableMemoryBytes), "Available memory must be non-negative.");

        int n = manifestSizes.Count;
        long totalBytes = 0;
        int zeroCount = 0, smallCount = 0;
        long[] sorted = n == 0 ? Array.Empty<long>() : new long[n];
        for (int i = 0; i < n; i++)
        {
            long size = manifestSizes[i];
            if (size < 0)
                throw new ArgumentOutOfRangeException(nameof(manifestSizes), $"Manifest size at index {i} must be non-negative.");
            sorted[i] = size;
            totalBytes += size;
            if (size == 0) zeroCount++;
            if (size <= SmallFileThresholdBytes) smallCount++;
        }
        if (n > 0) Array.Sort(sorted);
        long minBytes = n == 0 ? 0 : sorted[0];
        long maxBytes = n == 0 ? 0 : sorted[^1];
        long median = Percentile(sorted, 0.50);
        long p90 = Percentile(sorted, 0.90);
        long p95 = Percentile(sorted, 0.95);
        long mean = n == 0 ? 0 : totalBytes / n;

        long reserve = options.MinimumAvailableMemoryBytes;
        long usable = Math.Max(0, available - reserve);
        double fractionValue = usable * options.MaxMemoryFraction;
        long fractionBudget = fractionValue >= long.MaxValue ? long.MaxValue : (long)Math.Floor(fractionValue);
        long cap = options.MaxBatchMemoryBytes > 0 ? options.MaxBatchMemoryBytes : DefaultMaxBatchMemoryBytes;
        if (options.MaxInFlightBytes > 0 && options.MaxBatchMemoryBytes == 0 && options.MaxInFlightBytes > cap)
            cap = options.MaxInFlightBytes;
        long budget = Math.Min(fractionBudget, cap);
        if (options.MaxInFlightBytes > 0) budget = Math.Min(budget, options.MaxInFlightBytes);
        if (budget < 0) budget = 0;

        bool lowMemory = available <= reserve || budget < MinimumBufferBytes;
        int explicitQd = options.QueueDepth ?? 0;
        int queueDepth;
        int maxInFlightHandles;
        long maxInFlightBytes;
        int bufferCap;
        bool sequentialFallback;
        string reason;

        if (n == 0)
        {
            queueDepth = explicitQd > 0 ? explicitQd : 1;
            maxInFlightHandles = options.MaxInFlightHandles > 0 ? Math.Min(options.MaxInFlightHandles, queueDepth) : queueDepth;
            bufferCap = Math.Min(options.MaxBufferBytes, MinimumBufferBytes);
            maxInFlightBytes = 0;
            sequentialFallback = true;
            reason = "empty batch";
        }
        else if (lowMemory)
        {
            if (explicitQd > 0)
            {
                queueDepth = explicitQd;
                maxInFlightHandles = 1;
                bufferCap = Math.Min(options.MaxBufferBytes, (int)LowMemoryBufferCapBytes);
                maxInFlightBytes = 0;
                sequentialFallback = true;
                reason = $"explicit QueueDepth={queueDepth} preserved; low memory (available={available}, reserve={reserve}, budget={budget}) uses sequential fallback";
            }
            else
            {
                queueDepth = 1;
                maxInFlightHandles = 1;
                bufferCap = Math.Min(options.MaxBufferBytes, (int)LowMemoryBufferCapBytes);
                maxInFlightBytes = 0;
                sequentialFallback = true;
                reason = $"low memory (available={available}, reserve={reserve}, budget={budget}): sequential QD=1";
            }
        }
        else
        {
            long cappedBuffer = Math.Min(options.MaxBufferBytes, budget);
            int alignedBuffer = (int)(cappedBuffer - (cappedBuffer % MinimumBufferBytes));
            if (alignedBuffer < MinimumBufferBytes) alignedBuffer = MinimumBufferBytes;
            bufferCap = alignedBuffer;
            int pipelineCount = CountPipeline(sorted, bufferCap);
            if (explicitQd > 0)
            {
                queueDepth = explicitQd;
                reason = $"explicit QueueDepth={explicitQd} preserved";
            }
            else if (pipelineCount == 0)
            {
                queueDepth = 1;
                reason = "no manifest sizes fit the per-slot buffer; sequential";
            }
            else if (n < 8)
            {
                queueDepth = 1;
                reason = "small batch; sequential";
            }
            else if (p90 <= SmallFileThresholdBytes || (long)smallCount * 4 >= (long)n * 3)
            {
                queueDepth = 1;
                reason = $"small-file distribution (p90={p90}, small={smallCount}/{n}): sequential";
            }
            else
            {
                int baseQd;
                if (mean <= 16384) baseQd = (long)smallCount * 4 >= n ? 16 : 64;
                else if (mean <= 65536) baseQd = 32;
                else if (mean <= 262144) baseQd = 16;
                else baseQd = 8;
                long typical = Math.Max(MinimumBufferBytes, Math.Min(bufferCap, p95 > 0 ? p95 : Math.Max(1, mean)));
                int byBytes = budget > 0 ? (int)Math.Min(DefaultMaxQueueDepth, Math.Max(1, budget / typical)) : 1;
                queueDepth = Math.Min(baseQd, byBytes);
                reason = $"adaptive size class mean={mean} p95={p95}: QD={queueDepth} (base={baseQd}, byteCap={byBytes}, budget={budget})";
            }
            maxInFlightHandles = options.MaxInFlightHandles > 0 ? Math.Min(options.MaxInFlightHandles, queueDepth) : queueDepth;
            int effectiveSlots = Math.Max(1, Math.Min(queueDepth, maxInFlightHandles));
            long perSlotRaw = Math.Min(options.MaxBufferBytes, budget / effectiveSlots);
            int perSlot = (int)(perSlotRaw - (perSlotRaw % MinimumBufferBytes));
            if (perSlot < MinimumBufferBytes) perSlot = MinimumBufferBytes;
            bufferCap = Math.Min(bufferCap, perSlot);
            int handleByMemory = (int)Math.Min(MaxQueueDepth, Math.Max(1, budget / Math.Max(MinimumBufferBytes, bufferCap)));
            maxInFlightHandles = Math.Min(maxInFlightHandles, handleByMemory);
            if (maxInFlightHandles < 1) maxInFlightHandles = 1;
            sequentialFallback = !OperatingSystem.IsWindows() ||
                (Math.Min(queueDepth, maxInFlightHandles) <= 1 && !options.NoBuffering);
            maxInFlightBytes = sequentialFallback ? 0 : budget;
        }

        int pipeline = 0, syncFallback = 0;
        for (int i = 0; i < n; i++)
        {
            long size = sorted[i];
            if (size == 0) continue;
            if (size <= bufferCap) pipeline++;
            else syncFallback++;
        }
        var distribution = new BatchSizeDistribution(n, totalBytes, minBytes, median, p90, p95, maxBytes, mean,
            zeroCount, smallCount, pipeline, syncFallback);
        return new AdaptiveBatchPlan(queueDepth, maxInFlightHandles, maxInFlightBytes, bufferCap, options.NoBuffering,
            sequentialFallback, available, reserve, budget, options.QueueDepth, reason, distribution);
    }

    /// <summary>Estimate currently available physical memory (bytes). Uses GlobalMemoryStatusEx on Windows and
    /// /proc/meminfo MemAvailable on Linux, with a GC memory-info fallback. Never touches the batch's files.</summary>
    public static long QueryAvailableMemoryBytes()
    {
        if (OperatingSystem.IsWindows() && TryWindowsAvailableMemory(out long windowsAvailable))
            return Math.Max(0, windowsAvailable);
        if (OperatingSystem.IsLinux() && TryLinuxAvailableMemory(out long linuxAvailable))
            return Math.Max(0, linuxAvailable);
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        long total = info.TotalAvailableMemoryBytes;
        long load = info.MemoryLoadBytes;
        if (total > 0 && load > 0 && load < total) return total - load;
        return total > 0 ? total : 0;
    }

    private static void ValidateOptions(AdaptiveBatchOptions options)
    {
        if (options.QueueDepth is int queueDepth && (queueDepth < 1 || queueDepth > MaxQueueDepth))
            throw new ArgumentOutOfRangeException(nameof(options), "QueueDepth must be between 1 and 1024 when set.");
        if (options.MaxBufferBytes is < MinimumBufferBytes or > (int)MaxBufferBytesLimit)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxBufferBytes must be between 4096 and 64 MiB.");
        if (options.MaxInFlightBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxInFlightBytes must be non-negative.");
        if (options.MaxInFlightHandles is < 0 or > MaxQueueDepth)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxInFlightHandles must be between 0 and 1024.");
        if (options.MinimumAvailableMemoryBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MinimumAvailableMemoryBytes must be non-negative.");
        if (double.IsNaN(options.MaxMemoryFraction) || options.MaxMemoryFraction is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxMemoryFraction must be between 0 and 1.");
        if (options.MaxBatchMemoryBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxBatchMemoryBytes must be non-negative.");
        if (options.AvailableMemoryBytes is long availableMemory && availableMemory < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "AvailableMemoryBytes must be non-negative.");
    }

    private static long Percentile(long[] sorted, double quantile)
    {
        if (sorted.Length == 0) return 0;
        int index = (int)Math.Ceiling(quantile * sorted.Length) - 1;
        if (index < 0) index = 0;
        if (index >= sorted.Length) index = sorted.Length - 1;
        return sorted[index];
    }

    private static int CountPipeline(long[] sorted, int bufferCap)
    {
        int count = 0;
        for (int i = 0; i < sorted.Length; i++)
            if (sorted[i] > 0 && sorted[i] <= bufferCap) count++;
        return count;
    }

    private static bool TryWindowsAvailableMemory(out long available)
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref status))
        {
            available = status.AvailPhys > (ulong)long.MaxValue ? long.MaxValue : (long)status.AvailPhys;
            return true;
        }
        available = 0;
        return false;
    }

    private static bool TryLinuxAvailableMemory(out long available)
    {
        available = 0;
        try
        {
            foreach (string line in File.ReadLines("/proc/meminfo"))
            {
                if (!line.StartsWith("MemAvailable:", StringComparison.Ordinal)) continue;
                string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long kilobytes))
                {
                    available = kilobytes > long.MaxValue / 1024 ? long.MaxValue : kilobytes * 1024;
                    return true;
                }
                return false;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        internal uint Length;
        internal uint MemoryLoad;
        internal ulong TotalPhys;
        internal ulong AvailPhys;
        internal ulong TotalPageFile;
        internal ulong AvailPageFile;
        internal ulong TotalVirtual;
        internal ulong AvailVirtual;
        internal ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}

public static partial class Trees
{
    /// <summary>Opt-in bounded adaptive batch read. Uses <paramref name="manifestSizes"/> (one entry length per
    /// path) plus available memory to pick a queue depth and in-flight byte/handle limits without any per-file
    /// probing. Explicit <see cref="AdaptiveBatchOptions.QueueDepth"/> is preserved verbatim. Returns the plan used
    /// so callers can record it. On Windows this uses the same IOCP pipeline as <see cref="ReadFilesBatch"/>;
    /// non-Windows and QD=1 fall back to the sequential reader. The fixed <see cref="BatchReadOptions"/> API and
    /// its default QD=64 behavior are unchanged.</summary>
    public static AdaptiveBatchPlan ReadFilesBatchAdaptive(IReadOnlyList<string> paths, IReadOnlyList<long> manifestSizes,
        Action<int, ReadOnlySpan<byte>> onFile, AdaptiveBatchOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(manifestSizes);
        ArgumentNullException.ThrowIfNull(onFile);
        if (paths.Count != manifestSizes.Count)
            throw new ArgumentException("manifestSizes must contain exactly one length per path.", nameof(manifestSizes));
        AdaptiveBatchPlan plan = AdaptiveBatchPlanner.Plan(manifestSizes, options ?? new AdaptiveBatchOptions());
        if (paths.Count == 0) return plan;
        cancellationToken.ThrowIfCancellationRequested();
        int concurrency = Math.Max(1, Math.Min(plan.QueueDepth, plan.MaxInFlightHandles));
        if (OperatingSystem.IsWindows() && !plan.SequentialFallback && (concurrency > 1 || plan.NoBuffering))
        {
            ReadFilesBatchWindows(paths, onFile, plan.NoBuffering, concurrency, plan.MaxBufferBytes,
                plan.MaxInFlightBytes, plan.MaxInFlightHandles, cancellationToken);
        }
        else
        {
            ReadFilesBatchSequential(paths, onFile, plan.MaxBufferBytes, cancellationToken);
        }
        return plan;
    }

    /// <summary>Convenience overload for a Store manifest/TreeEntry list: uses each entry's already-recorded
    /// <see cref="TreeEntry.Length"/> as the size distribution. Nothing is probed or opened during planning.
    /// Entries are expected to be regular files (callers normally pass the filtered file list).</summary>
    public static AdaptiveBatchPlan ReadFilesBatchAdaptive(IReadOnlyList<string> paths, IReadOnlyList<TreeEntry> manifestEntries,
        Action<int, ReadOnlySpan<byte>> onFile, AdaptiveBatchOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(manifestEntries);
        ArgumentNullException.ThrowIfNull(onFile);
        if (paths.Count != manifestEntries.Count)
            throw new ArgumentException("manifestEntries must contain exactly one entry per path.", nameof(manifestEntries));
        long[] sizes = new long[manifestEntries.Count];
        for (int i = 0; i < sizes.Length; i++) sizes[i] = manifestEntries[i].Length;
        return ReadFilesBatchAdaptive(paths, sizes, onFile, options, cancellationToken);
    }
}
