using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Starry.Store;

namespace Starry.Client;

// Diagnostic rounds only. No frame change and no path, operand, lease ID or bearer GUID in
// the trace. Match a server receive to the same client tag + verb inside [send_qpc,end_qpc].
// DaemonClient is single-writer. Windows QPC is shared across processes; receive - send
// includes framing, scheduling and pipe transit, NOT idle time between keep-alive requests.
internal sealed class SessionTrace : IDisposable
{
    private readonly SessionLog log;
    private readonly Verb verb;
    private readonly long sequence, connection, start = Stopwatch.GetTimestamp();
    private readonly string clientTag, side;
    internal WarmRefillSnapshot? Refill;
    private long send, waited, work, coldWait, cold, rented, publish, served, replied;
    private string outcome = "";
    internal int InFlight;

    internal SessionTrace(SessionLog log, Guid client, Verb verb, long sequence, string side, long connection)
    {
        this.log = log;
        this.verb = verb;
        this.sequence = sequence;
        this.side = side;
        this.connection = connection;
        clientTag = client == Guid.Empty ? "" : Convert.ToHexString(SHA256.HashData(client.ToByteArray()).AsSpan(0, 12));
    }

    internal static SessionTrace? BeginClient(Guid client, Verb verb) => ClientLog.Instance?.Begin(client, verb, 0, "client");
    internal static SessionTrace? BeginLocal(Guid client, Verb verb) => ClientLog.Instance?.Begin(client, verb, 0, "local");

    private static class ClientLog
    {
        internal static readonly SessionLog? Instance = Open();

        private static SessionLog? Open()
        {
            // One new file per process, including when many short-lived clients share a directory.
            var folder = Environment.GetEnvironmentVariable("STARRY_CLIENT_TRACE");
            if (string.IsNullOrWhiteSpace(folder)) return null;
            try
            {
                var file = Path.Combine(folder, $"client-{Environment.ProcessId}-{Guid.NewGuid():N}.csv");
                return new SessionLog(file, null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        }
    }

    internal static long Timestamp(SessionTrace? trace) => trace == null ? 0 : Stopwatch.GetTimestamp();
    internal void Connected() => send = Stopwatch.GetTimestamp();
    internal void Waited(long before) => waited += Stopwatch.GetTimestamp() - before;
    internal void StartWork() => work = Stopwatch.GetTimestamp();
    internal void WaitingForCold() => coldWait = Stopwatch.GetTimestamp();
    internal void StartCold() => cold = Stopwatch.GetTimestamp();
    internal void Rented(bool hit)
    {
        rented = Stopwatch.GetTimestamp();
        outcome = hit ? "warm" : "cold";
    }
    internal void StartPublish() => publish = Stopwatch.GetTimestamp();
    internal void ServingDone(object? response, bool failed)
    {
        served = Stopwatch.GetTimestamp();
        outcome = failed ? "error" : response switch
        {
            bool parked when verb == Verb.Return => parked ? "reused" : "discarded",
            ReclaimReceipt r => r.Queued ? "queued" : "rejected",
            DaemonPublishResult p => p.OutcomeUnknown ? "unknown" : p.Published ? "published" : "conflict",
            _ => outcome.Length == 0 ? "ok" : outcome
        };
    }
    internal void Replied() => replied = Stopwatch.GetTimestamp();

    private static string Ms(long from, long to) => from == 0 || to == 0 ? "" :
        Stopwatch.GetElapsedTime(from, to).TotalMilliseconds.ToString("F4", CultureInfo.InvariantCulture);

    public void Dispose()
    {
        long end = replied != 0 ? replied : Stopwatch.GetTimestamp();
        // A lost reply does not undo a publication. Likewise a successful receipt lookup is
        // not another commit. Do not mix either with fresh publication samples.
        string delivery = side == "server" ? replied == 0 ? "no-reply" : "written" : "";
        string result = verb == Verb.CheckpointAndPublish && work == 0 && outcome is "published" or "conflict"
            ? "replay-" + outcome : outcome;
        string checkpoint = verb is Verb.Checkpoint or Verb.CheckpointAndPublish ? Ms(work, publish == 0 ? served : publish) : "";
        string pool = verb == Verb.Fork ? Ms(work, coldWait == 0 ? rented : coldWait) : "";
        log.Write(string.Join(',', side, clientTag, verb.ToString(), connection == 0 ? "" : connection, sequence == 0 ? "" : sequence,
            Stopwatch.Frequency, start, send == 0 ? "" : send, end, InFlight, result, delivery, Ms(start, send),
            side is "server" or "local" ? Ms(start, start + waited) : "", Ms(start, served), Ms(work, served), pool,
            Ms(coldWait, cold), Ms(cold, rented), checkpoint, Ms(publish, served), Ms(served, replied), Ms(start, end),
            Refill?.Built, Refill?.AdmittedBytes, Refill?.Unused, Refill?.Skipped, Refill?.Preempted, Refill?.Failures,
            Refill?.Elapsed.TotalMilliseconds.ToString("F4", CultureInfo.InvariantCulture),
            Refill?.ProcessCpu.TotalMilliseconds.ToString("F4", CultureInfo.InvariantCulture), Refill?.LastReason));
    }
}

internal sealed class SessionLog : IDisposable
{
    private readonly StreamWriter output;
    private readonly Process process = Process.GetCurrentProcess();
    private nint query, counter;

    internal SessionLog(string file, string? storeRoot)
    {
        output = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        try
        {
            output.WriteLine("side,client_tag,verb,connection_id,connection_seq,qpc_hz,start_qpc,send_qpc,end_qpc,in_flight,outcome,delivery," +
                "connect_ms,admission_wait_ms,server_ms,work_ms,pool_ms,cold_wait_ms,cold_ms,checkpoint_ms,publish_ms," +
                "reply_ms,total_ms,refill_built,refill_admitted_bytes,refill_unused,refill_skipped,refill_preempted," +
                "refill_failures,refill_total_ms,refill_cpu_ms,refill_last_reason,cpu_total_ms,working_set_bytes," +
                "peak_working_set_bytes,disk_queue");
            if (storeRoot != null && OperatingSystem.IsWindows()) OpenCounter(Path.GetPathRoot(storeRoot)?.TrimEnd('\\'));
        }
        catch { Dispose(); throw; }
    }

    private long connection;
    internal long NextConnection() => Interlocked.Increment(ref connection);
    internal SessionTrace Begin(Guid client, Verb verb, long sequence, string side = "server", long connectionId = 0) =>
        new(this, client, verb, sequence, side, connectionId);

    // Metrics are samples of process totals and the store drive, not attribution of all
    // process CPU or I/O to this request. Counter absence is an empty field, never a zero.
    internal void Write(string row)
    {
        lock (output)
        {
            try
            {
                process.Refresh();
                string disk = "";
                if (counter != 0 && PdhCollectQueryData(query) == 0 &&
                    PdhGetFormattedCounterValue(counter, 0x200 /* PDH_FMT_DOUBLE */, 0, out var sample) == 0 && sample.Status <= 1)
                    disk = sample.Value.ToString(CultureInfo.InvariantCulture);
                output.WriteLine(FormattableString.Invariant($"{row},{process.TotalProcessorTime.TotalMilliseconds:F4},{process.WorkingSet64},{process.PeakWorkingSet64},{disk}"));
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or
                UnauthorizedAccessException or NotSupportedException) { } // diagnostics never retry a completed mutation
        }
    }

    public void Dispose()
    {
        if (query != 0) PdhCloseQuery(query);
        process.Dispose();
        output.Dispose();
    }

    private void OpenCounter(string? drive)
    {
        try
        {
            if (drive is { Length: 2 } && PdhOpenQueryW(0, 0, out query) == 0 &&
                PdhAddEnglishCounterW(query, $@"\LogicalDisk({drive})\Current Disk Queue Length", 0, out counter) != 0)
                counter = 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { counter = 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Sample { internal uint Status; internal double Value; }
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(nint source, nint user, out nint query);
    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out Sample value);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(nint query);
}
