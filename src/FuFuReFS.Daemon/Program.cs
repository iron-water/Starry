using System.ComponentModel;
using System.Globalization;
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
            using var pipe = LocalPipe.Create(name, owner);
            using var session = new StoreSession(root, options.GetValueOrDefault("--branch", "main"), owner,
                int.Parse(options.GetValueOrDefault("--capacity", "1"), CultureInfo.InvariantCulture),
                int.Parse(options.GetValueOrDefault("--max-pending", "16"), CultureInfo.InvariantCulture),
                long.Parse(options.GetValueOrDefault("--max-bytes", "8589934592"), CultureInfo.InvariantCulture),
                static (SnapshotStore store, string branch, WarmPoolOptions config, out int restored) =>
                    store.EnableRestartableReuse(branch, config, out restored));
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.WriteLine("READY");
            bool shutdown = false;
            while (!stop.IsCancellationRequested && !shutdown)
            {
                bool connected = false;
                try
                {
                    await pipe.WaitForConnectionAsync(stop.Token);
                    connected = true;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    var (verb, operand, client) = await Protocol.Receive(pipe, deadline.Token);
                    uint pid = owner.VerifyClient(pipe);
                    deadline.CancelAfter(Timeout.Infinite);
                    object? response;
                    bool error = false;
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
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    await Protocol.Reply(pipe, response, error, deadline.Token);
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
                    if (connected) pipe.Disconnect();
                }
            }
            session.Seal(static pool => pool.SealForRestart());
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static ArgumentException Usage() => new("Expected --store ROOT --pipe NAME [--branch main] " +
        "[--capacity 1] [--max-pending 16] [--max-bytes 8589934592]");
}
