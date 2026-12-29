using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Starry.Client;
using Starry.Store;

[assembly: SupportedOSPlatform("windows")]

namespace Starry.Daemon;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length || args[i] is not ("--store" or "--pipe" or "--branch" or "--capacity" or
                    "--max-pending" or "--max-bytes" or "--scheduler" or "--cold-slots" or "--copy-workers" or
                    "--pool-slots" or "--refill" or "--refill-low" or "--refill-high" or "--refill-max-bytes" or
                    "--refill-min-free-bytes" or "--diagnostics") || !options.TryAdd(args[i], args[i + 1])) throw Usage();
            }
            if (!options.TryGetValue("--store", out var root) || !options.TryGetValue("--pipe", out var name)) throw Usage();
            int Number(string key, int fallback) => options.TryGetValue(key, out var value)
                ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;
            long Bytes(string key, long fallback) => options.TryGetValue(key, out var value)
                ? long.Parse(value, CultureInfo.InvariantCulture) : fallback;
            WarmRefillBudget? budget = null;
            if (bool.Parse(options.GetValueOrDefault("--refill", "false")))
            {
                var defaults = new WarmRefillBudget();
                budget = defaults with
                {
                    LowWatermark = Number("--refill-low", defaults.LowWatermark),
                    HighWatermark = Number("--refill-high", defaults.HighWatermark),
                    MaxPoolBytes = Bytes("--refill-max-bytes", defaults.MaxPoolBytes),
                    MinFreeBytes = Bytes("--refill-min-free-bytes", defaults.MinFreeBytes)
                };
                budget.Validate();
            }
            else if (options.Keys.Any(key => key.StartsWith("--refill-", StringComparison.Ordinal))) throw Usage();
            var scheduling = new SessionOptions(
                options.GetValueOrDefault("--scheduler", "serial") switch
                {
                    "serial" => false, "parallel" => true, _ => throw Usage()
                },
                Number("--cold-slots", 1), Number("--copy-workers", 0),
                Number("--pool-slots", budget == null ? 1 : 2), budget);
            var owner = PipeIdentity.Current();
            var pipes = LocalPipe.CreateAll(name, owner);
            try
            {
                using var log = options.TryGetValue("--diagnostics", out var output) ? new SessionLog(output, root) : null;
                using var session = new StoreSession(root, options.GetValueOrDefault("--branch", "main"), owner,
                    Number("--capacity", 1), Number("--max-pending", 16), Bytes("--max-bytes", 8L << 30),
                    static (SnapshotStore store, string branch, WarmPoolOptions config, out int restored) =>
                        store.EnableRestartableReuse(branch, config, out restored), scheduling, log);
                using var stop = new CancellationTokenSource();
                void Cancel(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; stop.Cancel(); }
                Console.CancelKeyPress += Cancel;
                try
                {
                    var workers = new Task[pipes.Length];
                    for (int i = 0; i < pipes.Length; i++)
                    {
                        var pipe = pipes[i];
                        workers[i] = Task.Run(() => ServeAsync(pipe, owner, session, log, stop));
                    }
                    Console.WriteLine("READY");
                    await Task.WhenAll(workers);
                    session.Seal(static pool => pool.SealForRestart());
                    return 0;
                }
                finally { Console.CancelKeyPress -= Cancel; }
            }
            finally
            {
                foreach (var pipe in pipes) pipe.Dispose();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, PipeIdentity owner, StoreSession session,
        SessionLog? log, CancellationTokenSource stop)
    {
        var ct = stop.Token;
        bool Connected() => PeekNamedPipe(pipe.SafePipeHandle, 0, 0, 0, 0, 0);
        while (!ct.IsCancellationRequested)
        {
            bool connected = false;
            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                connected = true;
                long sequence = 0, connectionId = log?.NextConnection() ?? 0;
                while (!ct.IsCancellationRequested)
                {
                    using var firstDeadline = sequence == 0 ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
                    firstDeadline?.CancelAfter(TimeSpan.FromSeconds(5));
                    var received = await Protocol.TryReceive(pipe, firstDeadline?.Token ?? ct, ct).ConfigureAwait(false);
                    if (received is not var (verb, operand, client)) break;
                    sequence++;
                    using var trace = log?.Begin(client, verb, sequence, connectionId: connectionId);
                    uint pid = owner.VerifyClient(pipe);
                    if (ct.IsCancellationRequested) break;
                    object? response;
                    bool error = false;
                    bool shutdown = false;
                    try
                    {
                        response = session.ExecuteRequest(verb, operand, client, pid, ct, trace,
                            verb == Verb.Fork ? Connected : null);
                        shutdown = verb == Verb.Shutdown;
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        // Never send host paths or native exception details over the pipe.
                        error = true;
                        response = $"{verb} failed ({e.GetType().Name}).";
                    }
                    trace?.ServingDone(response, error);
                    try
                    {
                        // Graceful shutdown stops new receives, but lets already admitted
                        // replies finish within their own deadline. No session locks here.
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        await Protocol.Reply(pipe, response, error, deadline.Token).ConfigureAwait(false);
                        trace?.Replied();
                        if (shutdown)
                        {
                            using var bye = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                            await pipe.ReadAsync(new byte[1], bye.Token).ConfigureAwait(false);
                            break;
                        }
                    }
                    catch
                    {
                        if (response is DaemonLease lease) session.LostForkReply(lease.Id, client, pid);
                        throw;
                    }
                    finally
                    {
                        // Admission was already closed by ExecuteRequest. Even a lost shutdown
                        // reply must wake the idle pipe instances and complete the drain.
                        if (shutdown) stop.Cancel();
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or UnauthorizedAccessException or IOException or
                InvalidDataException or ArgumentException or Win32Exception or System.Security.SecurityException)
            {
                // A truncated frame or a peer disconnect affects only this connection.
            }
            finally
            {
                // IsConnected also returns false when a read discovered a broken pipe. The
                // server must still reset that instance before accepting the next caller.
                if (connected)
                {
                    try { pipe.Disconnect(); }
                    catch (IOException) { }
                }
            }
        }
    }

    // IsConnected alone does not notice an otherwise idle peer exiting during a long fork.
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, nint buffer, uint size, nint read, nint available, nint remaining);

    private static ArgumentException Usage() => new("Expected --store ROOT --pipe NAME [--branch main] " +
        "[--capacity 1] [--max-pending 16] [--max-bytes 8589934592] [--scheduler serial|parallel] " +
        "[--cold-slots 1|2|4] [--copy-workers 0] [--pool-slots N (default 1, 2 with refill)] [--refill false] [--refill-low 1] " +
        "[--refill-high 16] [--refill-max-bytes 2147483648] [--refill-min-free-bytes 1073741824] [--diagnostics NEW_CSV]");
}
