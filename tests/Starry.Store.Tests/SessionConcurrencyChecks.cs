using System.Diagnostics;
using System.Runtime.Versioning;
using Starry.Client;
using Starry.Store;

[SupportedOSPlatform("windows")]
internal static class SessionConcurrencyChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("Session concurrency failed: " + message);
        Console.WriteLine("PASS session " + message);
    }

    private static void Reject<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    internal static void Run(string root)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a"), "initial");
        File.WriteAllText(Path.Combine(source, "b"), "initial");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        store.Initialize("main", source);
        var owner = PipeIdentity.Current();
        var client = Guid.NewGuid();
        var schedule = new SessionOptions(Parallel: true, ColdSlots: 2, CopyWorkers: 2);
        using (var session = new StoreSession(store.Root, "main", owner, scheduling: schedule))
        {
            DaemonStatus Status() => (DaemonStatus)session.Execute(Verb.Status, "", client)!;
            DaemonLease Rent() => (DaemonLease)session.Execute(Verb.Fork, "", client)!;
            using var holding = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var blocked = Task.Run(() => session.ExecuteRequest(Verb.Fork, "", client, 0, default, connected: () =>
            {
                holding.Set();
                return resume.Wait(Timeout);
            }));
            try
            {
                if (!holding.Wait(Timeout)) throw new TimeoutException("Fork did not reach delivery.");
                Check(Status().Active == 1, "undelivered reservation counts against the active limit");
                Reject<InvalidOperationException>(() => session.Execute(Verb.Shutdown, "", client));
                var read = Task.Run(() => (byte[])session.Execute(Verb.ReadFile, "a", client)!);
                Check(read.WaitAsync(Timeout).GetAwaiter().GetResult().AsSpan().SequenceEqual("initial"u8),
                    "short read completes while another lease is awaiting delivery");
                var others = Enumerable.Range(0, 15).Select(_ => Rent()).ToArray();
                Check(Status().Active == 16 && others.Select(x => x.Root).Distinct().Count() == 15,
                    "parallel scheduling keeps leased destinations unique");
                Reject<InvalidOperationException>(() => Rent());
                using var writer = store.Fork("main", Path.Combine(root, "writer"));
                File.WriteAllText(Path.Combine(writer.Root, "a"), "updated");
                File.WriteAllText(Path.Combine(writer.Root, "b"), "updated");
                writer.Checkpoint();
                if (!store.Publish(writer, "main", writer.Base).Published) throw new InvalidOperationException();
                writer.Destroy();
                Parallel.ForEach(others, lease => session.Execute(Verb.Return, lease.Id, client));
            }
            finally { resume.Set(); }
            Reject<IOException>(() => blocked.WaitAsync(Timeout).GetAwaiter().GetResult());
            Check(Status().Active == 0, "stale baseline is rejected and the reservation is released");
            Reject<IOException>(() => session.ExecuteRequest(Verb.Fork, "", client, 0, default, connected: () => false));
            using var cancel = new CancellationTokenSource();
            Reject<OperationCanceledException>(() => session.ExecuteRequest(Verb.Fork, "", client, 0, cancel.Token,
                connected: () => { cancel.Cancel(); return true; }));
            Check(Status().Active == 0 && !Directory.EnumerateFiles(Path.Combine(store.Root, "workspaces"), "*.json").Any(),
                "disconnect and cancellation before delivery leave no live handles or bindings");

            var lease = Rent();
            var ambiguous = Rent();
            File.WriteAllText(Path.Combine(ambiguous.Root, "a"), "keep");
            session.LostForkReply(ambiguous.Id, client, 0);
            using (var recovered = store.OpenWorkspace(ambiguous.Root))
            {
                Check(Status().Active == 1 && File.ReadAllText(Path.Combine(recovered.Root, "a")) == "keep",
                    "ambiguous reply only releases its own handle and preserves possible edits");
                recovered.Destroy();
            }
            Reject<IOException>(() => session.Execute(Verb.Checkpoint, lease.Id, Guid.NewGuid()));
            string parked = lease.Root + "-parked";
            Directory.Move(lease.Root, parked);
            try
            {
                Directory.CreateDirectory(lease.Root);
                foreach (var verb in new[] { Verb.Checkpoint, Verb.Return, Verb.Destroy })
                    Reject<IOException>(() => session.Execute(verb, lease.Id, client));
                Check(Status().Active == 1 && Directory.Exists(lease.Root), "replacement root is never checkpointed or retired");
            }
            finally
            {
                Directory.Delete(lease.Root);
                Directory.Move(parked, lease.Root);
            }
            int consumed = 0, rejected = 0;
            Parallel.ForEach(new[] { Verb.Return, Verb.Destroy }, verb =>
            {
                try
                {
                    object? result = session.Execute(verb, lease.Id, client);
                    if (result is ReclaimReceipt { Queued: false }) throw new InvalidOperationException("Retirement denied.");
                    Interlocked.Increment(ref consumed);
                }
                catch (IOException) { Interlocked.Increment(ref rejected); }
            });
            Check(consumed == 1 && rejected == 1 && Status().Active == 0, "only one terminal operation consumes a lease");
            var simultaneous = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(Rent))).WaitAsync(Timeout)
                .GetAwaiter().GetResult();
            Parallel.ForEach(simultaneous, item =>
            {
                File.WriteAllText(Path.Combine(item.Root, "a"), item.Id);
                var checkpoint = (Checkpoint)session.Execute(Verb.Checkpoint, item.Id, client)!;
                using (var reader = new StreamReader(store.OpenRead(checkpoint.Id, "a")))
                    if (reader.ReadToEnd() != item.Id) throw new IOException("Cross-lease capture.");
                session.Execute(Verb.Return, item.Id, client);
            });
            Check(Status().Active == 0, "independent checkpoints preserve private contents");
            VerifyConcurrentRelease(store, session, client);
            VerifyTrace(store, session, client, root);
            VerifyReadsDuringGc(store, session, root, client);
            session.Execute(Verb.Shutdown, "", client);
            Reject<ObjectDisposedException>(() => Rent());
        }
        Check(!Directory.EnumerateDirectories(root, "store.direct-*").Any() &&
            !Directory.EnumerateFiles(Path.Combine(store.Root, "reclaims"), "*.json").Any(),
            "shutdown drains reclaims and does not leave unissued directories");
        VerifyExit(store, owner, schedule);
        VerifyQuiescence(store, owner, schedule);
    }

    private static void VerifyConcurrentRelease(SnapshotStore store, StoreSession session, Guid client)
    {
        var live = (DaemonLease)session.Execute(Verb.Fork, "", client)!;
        File.WriteAllText(Path.Combine(live.Root, "a"), "work-in-progress");
        using var waiting = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var fork = Task.Run(() => session.ExecuteRequest(Verb.Fork, "", client, 0, default, connected: () =>
        {
            waiting.Set();
            return resume.Wait(Timeout);
        }));
        if (!waiting.Wait(Timeout)) throw new TimeoutException("Missing reservation.");
        // Simulate the same client ID and process on another pipe. Release must see the
        // already admitted fork, block new ones during teardown and preserve other users.
        var release = Task.Run(() => session.Execute(Verb.Release, "", client));
        try
        {
            if (!SpinWait.SpinUntil(() =>
            {
                try { session.Execute(Verb.Checkpoint, live.Id, client); return false; }
                catch (IOException) { return true; }
            }, Timeout)) throw new TimeoutException("Release did not close admission.");
            Reject<IOException>(() => session.Execute(Verb.Fork, "", client));
            var other = Guid.NewGuid();
            var unrelated = (DaemonLease)session.Execute(Verb.Fork, "", other)!;
            session.Execute(Verb.Return, unrelated.Id, other);
            Check(!release.IsCompleted, "multi-pipe release fences only the matching client and waits for its fork");
        }
        finally { resume.Set(); }
        Reject<IOException>(() => fork.WaitAsync(Timeout).GetAwaiter().GetResult());
        release.WaitAsync(Timeout).GetAwaiter().GetResult();
        using var preserved = store.OpenWorkspace(live.Root);
        Check(((DaemonStatus)session.Execute(Verb.Status, "", client)!).Active == 0 &&
            File.ReadAllText(Path.Combine(live.Root, "a")) == "work-in-progress", "release cancels undelivered work only");
        preserved.Destroy();
    }

    private static void VerifyTrace(SnapshotStore store, StoreSession session, Guid client, string root)
    {
        string csv = Path.Combine(root, "session.csv");
        var lease = (DaemonLease)session.Execute(Verb.Fork, "", client)!;
        var peer = (DaemonCapabilities)session.Execute(Verb.Capabilities, "", client)!;
        var request = new PublicationRequest(lease.Id, store.Head("main"), Guid.NewGuid(), peer.SessionId, false);
        using (var log = new SessionLog(csv, null))
        {
            foreach (bool replay in new[] { false, true })
            {
                using var trace = log.Begin(client, Verb.CheckpointAndPublish, 1, connectionId: log.NextConnection());
                var result = session.ExecuteRequest(Verb.CheckpointAndPublish, (request with { QueryOnly = replay }).Encode(), client, 0, default, trace);
                trace.ServingDone(result, false);
                if (replay) trace.Replied(); // first reply lost, then reconnected with the same ID
            }
        }
        session.Execute(Verb.Return, lease.Id, client);
        string[] rows = File.ReadAllLines(csv);
        string[] names = rows[0].Split(','), commit = rows[1].Split(','), receipt = rows[2].Split(',');
        string Field(string[] row, string name) => row[Array.IndexOf(names, name)];
        Check(commit.Length == names.Length && receipt.Length == names.Length &&
            Field(commit, "connection_id") != Field(receipt, "connection_id") &&
            Field(commit, "outcome") == "published" && Field(commit, "delivery") == "no-reply" &&
            Field(receipt, "outcome") == "replay-published" && Field(receipt, "publish_ms") == "" &&
            !rows.Any(row => row.Contains(lease.Id) || row.Contains(client.ToString("N"))),
            "trace separates delivery from publication and reconnect from another commit");
    }

    private static void VerifyReadsDuringGc(SnapshotStore store, StoreSession session, string root, Guid client)
    {
        var reads = Task.Run(() =>
        {
            for (int i = 0; i < 24; i++)
            {
                var batch = Protocol.Unpack((byte[])session.Execute(Verb.ReadFiles, "a\0b\0a", client)!, 3);
                if (!batch[0].AsSpan().SequenceEqual(batch[1]) || !batch[0].AsSpan().SequenceEqual(batch[2]) ||
                    session.Execute(Verb.Stat, "a", client) == null || session.Execute(Verb.List, "", client) == null)
                    throw new IOException("Mixed generation batch.");
            }
        });
        using var writer = store.Fork("main", Path.Combine(root, "gc-writer"));
        for (int i = 0; i < 4; i++)
        {
            File.WriteAllText(Path.Combine(writer.Root, "a"), $"revision-{i}");
            File.WriteAllText(Path.Combine(writer.Root, "b"), $"revision-{i}");
            writer.Checkpoint();
            if (!store.Publish(writer, "main", writer.Base).Published) throw new IOException("CAS failed.");
            store.CollectGarbage(new() { KeepLast = 1 });
        }
        writer.Destroy();
        reads.WaitAsync(Timeout).GetAwaiter().GetResult();
        Check(true, "concurrent GC and publication preserve single-generation batch reads");
    }

    private static void VerifyExit(SnapshotStore store, PipeIdentity owner, SessionOptions schedule)
    {
        // A real process handle is required to distinguish exit from a reused PID. The
        // private registration below avoids any dependency on a restart signing profile.
        using var session = new StoreSession(store.Root, "main", owner, register:
            static (SnapshotStore snapshot, string branch, WarmPoolOptions options, out int restored) =>
            {
                restored = 0;
                return snapshot.EnableWorkspaceReuse(branch, options);
            }, scheduling: schedule);
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true,
            ArgumentList = { "/d", "/q", "/c", "set /p done=" }
        }) ?? throw new IOException("No child process.");
        var client = Guid.NewGuid();
        uint here = (uint)Environment.ProcessId, pid = (uint)child.Id;
        try
        {
            var lease = (DaemonLease)session.Execute(Verb.Fork, "", client, pid)!;
            Reject<IOException>(() => session.Execute(Verb.Return, lease.Id, client, here));
            session.Execute(Verb.Release, "", client, here);
            Check(((DaemonStatus)session.Execute(Verb.Status, "", client, here)!).Active == 1, "foreign process cannot release a live lease");
            File.WriteAllText(Path.Combine(lease.Root, "a"), "uncommitted");
            child.StandardInput.Close();
            if (!child.WaitForExit(5000)) throw new TimeoutException("Child did not exit.");
            if (!SpinWait.SpinUntil(() => ((DaemonStatus)session.Execute(Verb.Status, "", client, here)!).Active == 0, Timeout))
                throw new TimeoutException("Exited owner was not released.");
            using var recovered = store.OpenWorkspace(lease.Root);
            Check(File.ReadAllText(Path.Combine(recovered.Root, "a")) == "uncommitted", "exit releases the handle without losing edits");
            recovered.Destroy();
        }
        finally { if (!child.HasExited) { child.Kill(); child.WaitForExit(); } }
    }

    private static void VerifyQuiescence(SnapshotStore store, PipeIdentity owner, SessionOptions schedule)
    {
        using var session = new StoreSession(store.Root, "main", owner, scheduling: schedule);
        var client = Guid.NewGuid();
        using var holding = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var fork = Task.Run(() => session.ExecuteRequest(Verb.Fork, "", client, 0, default, connected: () =>
        {
            holding.Set();
            return resume.Wait(Timeout);
        }));
        if (!holding.Wait(Timeout)) throw new TimeoutException("Did not start materialization.");
        var seal = Task.Run(() => session.Seal(_ => 42));
        try
        {
            Check(SpinWait.SpinUntil(() =>
            {
                try { session.Execute(Verb.Status, "", client); return false; }
                catch (ObjectDisposedException) { return true; }
            }, Timeout) && !seal.IsCompleted, "seal closes admission before waiting for in-flight materialization");
        }
        finally { resume.Set(); }
        Reject<IOException>(() => fork.WaitAsync(Timeout).GetAwaiter().GetResult());
        Check(seal.WaitAsync(Timeout).GetAwaiter().GetResult() == 42, "seal runs after the cancelled reservation is cleaned up");
    }
}
