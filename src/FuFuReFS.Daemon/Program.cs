using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.Versioning;
using FuFuReFS.Client;
using FuFuReFS.Store;

[assembly: SupportedOSPlatform("windows")]

namespace FuFuReFS.Daemon;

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
                    "--max-pending" or "--max-bytes") || !options.TryAdd(args[i], args[i + 1])) throw Usage();
            }
            if (!options.TryGetValue("--store", out var root) || !options.TryGetValue("--pipe", out var name)) throw Usage();
            var owner = PipeIdentity.Current();
            var pipes = LocalPipe.CreateAll(name, owner);
            try
            {
                using var session = new StoreSession(root, options.GetValueOrDefault("--branch", "main"), owner,
                    int.Parse(options.GetValueOrDefault("--capacity", "1"), CultureInfo.InvariantCulture),
                    int.Parse(options.GetValueOrDefault("--max-pending", "16"), CultureInfo.InvariantCulture),
                    long.Parse(options.GetValueOrDefault("--max-bytes", "8589934592"), CultureInfo.InvariantCulture),
                    static (SnapshotStore store, string branch, WarmPoolOptions config, out int restored) =>
                        store.EnableRestartableReuse(branch, config, out restored));
                using var stop = new CancellationTokenSource();
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
                var sessionGate = new object();
                var workers = new Task[pipes.Length];
                for (int i = 0; i < pipes.Length; i++)
                {
                    var pipe = pipes[i];
                    workers[i] = Task.Run(() => ServeAsync(pipe, owner, session, sessionGate, stop));
                }
                Console.WriteLine("READY");
                await Task.WhenAll(workers);
                session.Seal(static pool => pool.SealForRestart());
                return 0;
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
        object sessionGate, CancellationTokenSource stop)
    {
        var ct = stop.Token;
        while (!ct.IsCancellationRequested)
        {
            bool connected = false;
            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                connected = true;
                bool first = true;
                while (!ct.IsCancellationRequested)
                {
                    using var firstDeadline = first ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
                    firstDeadline?.CancelAfter(TimeSpan.FromSeconds(5));
                    var received = await Protocol.TryReceive(pipe, firstDeadline?.Token ?? ct, ct).ConfigureAwait(false);
                    if (received is not var (verb, operand, client)) break;
                    uint pid = owner.VerifyClient(pipe);
                    first = false;
                    object? response;
                    bool error = false;
                    bool shutdown = false;
                    lock (sessionGate)
                    {
                        if (ct.IsCancellationRequested) break;
                        try
                        {
                            response = session.Execute(verb, operand, client, pid);
                            shutdown = verb == Verb.Shutdown;
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            // Never send host paths or native exception details over the pipe.
                            error = true;
                            response = $"{verb} failed ({e.GetType().Name}).";
                        }
                    }
                    using var replyDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    replyDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                    await Protocol.Reply(pipe, response, error, replyDeadline.Token).ConfigureAwait(false);
                    if (shutdown)
                    {
                        // Wait briefly for the caller to consume the shutdown reply before disconnecting and stopping.
                        using var bye = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try { await pipe.ReadAsync(new byte[1], bye.Token).ConfigureAwait(false); }
                        catch (Exception e) when (e is IOException or OperationCanceledException) { }
                        stop.Cancel();
                        break;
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

    private static ArgumentException Usage() => new("Expected --store ROOT --pipe NAME [--branch main] " +
        "[--capacity 1] [--max-pending 16] [--max-bytes 8589934592]");
}
