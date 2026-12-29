using System.Diagnostics;
using System.Diagnostics.Tracing;
using Starry.Store;

[EventSource(Name = "Starry-BtrfsScale")]
internal sealed class Profile : EventSource
{
    internal static readonly Profile Log = new();
    [Event(1)] public void StageStart(string operation, int files, int round, string mode) =>
        WriteEvent(1, operation, files, round, mode);
    [Event(2)] public void StageStop(string operation, int files, int round, string mode) =>
        WriteEvent(2, operation, files, round, mode);

    internal static double Time(Action action)
    {
        long start = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    internal static object[] Phases(IReadOnlyList<StorePhaseTiming> timings) => timings.Select(t => (object)new
    {
        phase = t.Phase.ToString(), calls = t.Calls, wallMs = t.WallTime.TotalMilliseconds,
        workersMs = t.ParallelWorkerTime.TotalMilliseconds, hashMs = t.HashTime.TotalMilliseconds,
        copyMs = t.CopyTime.TotalMilliseconds, hashed = t.HashedBytes, cloned = t.ClonedBytes, copied = t.CopiedBytes,
        fallbacks = t.FallbackCount, reason = t.LastFallbackReason
    }).ToArray();
}

internal sealed record Sample(int Files, int Round, string Requested, string Actual, double? IoctlMs, double? ForkMs,
    double? CpuMs, long? AllocatedBytes, double IdentityProbeMs, double FirstReadMs, double VerifyMs, long VerifiedBytes,
    string Retirement, double DestroyMs, double DrainMs, double ReclaimMs, object[] Phases)
{
    public bool Hit => Requested == Actual;
}
