using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FuFuReFS.Client;
using FuFuReFS.Store;

[SupportedOSPlatform("windows")]
internal static class DaemonChecks
{
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateNamedPipeW(string name, uint mode, uint pipeMode, uint instances,
        uint output, uint input, uint timeout, nint security);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool CloseHandle(nint handle);
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("Daemon test failed. " + message);
        Console.WriteLine("PASS daemon " + message);
    }

    internal static void Run(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "short"), "abc");
        byte[] data = new byte[(1 << 20) + 13];
        new Random(20261228).NextBytes(data);
        File.WriteAllBytes(Path.Combine(source, "long"), data);
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var head = store.Initialize("main", source);
        string name = "ff-test-" + Guid.NewGuid().ToString("N");
        string profile = Path.Combine(Path.GetTempPath(), "ff-b2-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(profile)) throw new IOException("Unexpected test profile.");
        string daemon = Path.Combine(AppContext.BaseDirectory, "FuFuReFS.Daemon.dll");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { daemon, "--store", store.Root, "--pipe", name, "--max-bytes", "1" }
        };
        start.Environment["FUFUREFS_DAEMON_TEST_PROFILE"] = profile;
        using var server = Process.Start(start) ?? throw new IOException("Failed to start daemon.");
        try
        {
            if (server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult() != "READY")
                throw new IOException(server.StandardError.ReadToEnd());
            using var client = new DaemonClient(name);
            using var other = new DaemonClient(name);
            Check(!client.Status().IsLocal && other.Stat("long")?.Length == data.Length, "two live clients");
            // All daemon pipe instances are pre-allocated and held open; external CreateNamedPipeW must fail.
            nint rogue = CreateNamedPipeW(@"\\.\pipe\" + name, 3 /* DUPLEX */, 8 /* REJECT_REMOTE */, 255, 4096, 4096, 0, 0);
            int rogueErr = rogue == -1 ? Marshal.GetLastPInvokeError() : 0;
            if (rogue != -1) CloseHandle(rogue);
            Check(rogue == -1 && rogueErr is 5 or 231, $"external CreateNamedPipeW rejected (err={rogueErr})");
            var batch = client.ReadFiles(["short", "long", "short"]);
            Check(batch.Length == 3 && batch[0].AsSpan().SequenceEqual("abc"u8) && batch[1].AsSpan().SequenceEqual(data) &&
                batch[0].AsSpan().SequenceEqual(batch[2]), "verified batch preserves order and duplicates");
            try { client.ReadFiles(["short", "..\\short"]); throw new Exception("Accepted invalid batch."); }
            catch (IOException) { Check(client.ReadFile("long").AsSpan().SequenceEqual(data), "invalid batch rejected without disconnecting service"); }
            var lease = client.Fork();
            try { other.Return(lease.Id); throw new Exception("Cross-client return accepted."); }
            catch (IOException) { Check(other.Status().Active == 1, "other client cannot dispose a live lease"); }
            File.WriteAllText(Path.Combine(lease.Root, "short"), "new");
            var checkpoint = client.Checkpoint(lease.Id);
            using (var read = new StreamReader(store.OpenRead(checkpoint.Id, "short")))
                Check(read.ReadToEnd() == "new" && store.Head("main") == head, "private checkpoint does not publish");
            Check(!client.Destroy(lease.Id).Queued && client.Status().Active == 1, "byte budget keeps the rejected lease");
            client.Return(lease.Id);
            using (var direct = new DaemonClient(name + "-absent", 20, store.Root))
            {
                var directLease = direct.Fork();
                Check(direct.Status().IsLocal && directLease.Root.StartsWith(store.Root + ".direct-", StringComparison.OrdinalIgnoreCase) &&
                    direct.ReadFile("short").AsSpan().SequenceEqual("abc"u8), "fallback uses independent local pool while daemon holds its lock");
                direct.Return(directLease.Id);
            }
            Check(!Directory.EnumerateDirectories(root, "store.direct-*").Any(), "empty fallback directories removed");
            client.Shutdown();
            Check(server.WaitForExit(30000) && server.ExitCode == 0, "graceful shutdown");
        }
        finally
        {
            if (!server.HasExited) { server.Kill(entireProcessTree: true); server.WaitForExit(); }
            if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true);
            if (Directory.Exists(profile)) throw new IOException("Test restart profile was not removed.");
        }
    }
}
