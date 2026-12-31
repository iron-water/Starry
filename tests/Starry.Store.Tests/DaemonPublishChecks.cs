using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Starry.Client;
using Starry.Store;

[SupportedOSPlatform("windows")]
internal static class DaemonPublishChecks
{
    private const string Branch = "bound";

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("Daemon publication failed: " + message);
        Console.WriteLine("PASS daemon publication " + message);
    }

    private static string Read(SnapshotStore store, GenerationId id)
    {
        using var reader = new StreamReader(store.OpenRead(id, "item"));
        return reader.ReadToEnd();
    }

    internal static void Run(string root)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "item"), "base");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var initial = store.Initialize("main", source);
        store.CreateBranch(Branch, initial);
        var name = "starry-publish-" + Guid.NewGuid().ToString("N");
        var profile = Path.Combine(Path.GetTempPath(), "ff-b2-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(profile)) throw new IOException("Unexpected test profile.");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "Starry.Daemon.dll"), "--store", store.Root,
                "--pipe", name, "--branch", Branch, "--scheduler", "parallel" }
        };
        start.Environment["STARRY_DAEMON_TEST_PROFILE"] = profile;
        using var server = new Process { StartInfo = start };
        bool started = false;
        void Start()
        {
            started = server.Start();
            if (!started || server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))
                    .GetAwaiter().GetResult() != "READY")
                throw new IOException("Daemon did not start.");
        }
        void Stop()
        {
            if (!started) return;
            if (!server.HasExited) server.Kill(entireProcessTree: true);
            if (!server.WaitForExit(30000)) throw new IOException("Daemon did not exit.");
            started = false;
        }

        try
        {
            Start();
            Race(name, store, initial);
            ResumeFailure(name, store);
            InterruptedReply(name, store, oldServer: true);
            InterruptedReply(name, store, oldServer: false);
            Check(store.Head("main") == initial && Read(store, initial) == "base", "only the bound branch moved");

            using var client = new DaemonClient(name, timeoutMs: 250);
            var lease = client.Fork();
            var before = client.Capabilities();
            var requestId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(lease.Root, "item"), "before restart");
            var published = client.CheckpointAndPublish(lease.Id, before.Head, requestId);
            Check(published.Published && published.Head == store.Head(Branch), "published before forced restart");
            Stop();
            // First discover the broken old pipe, fail to reconnect, then ask the new process with the old epoch.
            var broken = client.QueryPublication(lease.Id, before.Head, requestId);
            Check(broken.OutcomeUnknown && client.QueryPublication(lease.Id, before.Head, requestId).OutcomeUnknown,
                "a broken pipe and an unavailable service do not imply failure");
            Start();
            var recovered = client.CheckpointAndPublish(lease.Id, before.Head, requestId);
            using var fresh = new DaemonClient(name);
            var after = fresh.Capabilities();
            Check(recovered.OutcomeUnknown && !recovered.Published && recovered.Candidate == null &&
                after.SessionId != before.SessionId && after.Head == published.Head &&
                Read(SnapshotStore.Open(store.Root), after.Head) == "before restart", "restart requires reconciliation; head survives reopening");
            fresh.Shutdown();
            Check(server.WaitForExit(30000) && server.ExitCode == 0, "server drained");

            using var local = new DaemonClient(name, 20, store.Root, Branch);
            var direct = local.Fork();
            File.WriteAllText(Path.Combine(direct.Root, "item"), "local");
            var result = local.CheckpointAndPublish(direct.Id, after.Head, Guid.NewGuid());
            Check(local.Status().IsLocal && result.Published && result.Head == store.Head(Branch) &&
                Read(store, store.Head(Branch)) == "local", "direct fallback uses the same publication path");
            local.Return(direct.Id);
        }
        finally
        {
            Stop();
            if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true);
        }
    }

    private static void Race(string name, SnapshotStore store, GenerationId initial)
    {
        using var left = new DaemonClient(name);
        using var right = new DaemonClient(name);
        var peer = left.Capabilities();
        Check(peer.ProtocolVersion == Protocol.Version && peer.SupportsCheckpointAndPublish && peer.Branch == Branch &&
            peer.Head == initial && peer.SessionId == right.Capabilities().SessionId, "negotiated branch, head and epoch");
        var a = left.Fork();
        var b = right.Fork();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        File.WriteAllText(Path.Combine(a.Root, "item"), "left");
        File.WriteAllText(Path.Combine(b.Root, "item"), "right");
        var draft = left.Checkpoint(a.Id);
        Check(Read(store, draft.Id) == "left" && left.QueryPublication(a.Id, initial, first).OutcomeUnknown &&
            store.Head(Branch) == initial, "private checkpoint and unknown query do not publish");
        try { right.CheckpointAndPublish(a.Id, initial, first); throw new Exception("Accepted another client's lease."); }
        catch (IOException) { Check(store.Head(Branch) == initial, "foreign lease rejected"); }
        try { left.CheckpointAndPublish(a.Id, initial, Guid.Empty); throw new Exception("Accepted empty request ID."); }
        catch (ArgumentException) { }

        var one = Task.Run(() => left.CheckpointAndPublish(a.Id, initial, first));
        var two = Task.Run(() => right.CheckpointAndPublish(b.Id, initial, second));
        Task.WaitAll(one, two);
        var x = one.Result;
        var y = two.Result;
        var head = store.Head(Branch);
        Check(x.Published != y.Published && !x.OutcomeUnknown && !y.OutcomeUnknown && x.Head == head && y.Head == head &&
            x.WorkspaceUpdateError == null && y.WorkspaceUpdateError == null && (x.Published ? x : y).Candidate == head,
            "one CAS winner, both receipts identify the observed head");
        store.CollectGarbage(new() { KeepClosedWorkspaces = false, KeepLast = 1 });
        Check(Read(store, x.Candidate!.Value) == "left" && Read(store, y.Candidate!.Value) == "right" &&
            Encoding.UTF8.GetString(left.ReadFile("item")) == (x.Published ? "left" : "right"),
            "winner visible; losing private checkpoint survives GC");
        var (winner, current, loser, stale) = x.Published ? (left, a, right, b) : (right, b, left, a);
        File.WriteAllText(Path.Combine(stale.Root, "item"), "stale");
        var conflict = loser.CheckpointAndPublish(stale.Id, head, Guid.NewGuid());
        Check(!conflict.OutcomeUnknown && !conflict.Published && conflict.Head == head && store.Head(Branch) == head &&
            Read(store, conflict.Candidate!.Value) == "stale", "fresh expectation cannot override a stale baseline");
        File.WriteAllText(Path.Combine(current.Root, "item"), "again");
        var next = winner.CheckpointAndPublish(current.Id, head, Guid.NewGuid());
        Check(next.Published && next.Head == store.Head(Branch) && Read(store, next.Candidate!.Value) == "again",
            "successful publication advances the lease baseline");
        Check(left.CheckpointAndPublish(a.Id, initial, first) == x && right.QueryPublication(b.Id, initial, second) == y &&
            store.Head(Branch) == next.Head, "replay returns original receipts even after head and workspace changes");
        try { left.CheckpointAndPublish(a.Id, head, first); throw new Exception("Accepted a different expectation for the same request ID."); }
        catch (IOException) { Check(store.Head(Branch) == next.Head, "request ID bound to its expectation"); }
        left.Return(a.Id);
        right.Return(b.Id);
        Check(left.QueryPublication(a.Id, initial, first).OutcomeUnknown && right.QueryPublication(b.Id, initial, second).OutcomeUnknown,
            "released leases no longer confer access to receipts");
    }

    private static void ResumeFailure(string name, SnapshotStore store)
    {
        using var client = new DaemonClient(name);
        var lease = client.Fork();
        File.WriteAllText(Path.Combine(lease.Root, "item"), "resume record blocked");
        var expected = store.Head(Branch);
        var id = Guid.NewGuid();
        // Pause CAS after capture. Deny replacement of the private resume record only, not the head.
        string binding = store.WorkspaceFile(lease.Root, ".json");
        using var gate = new FileStream(store.PathIn("locks", SnapshotStore.Key(Branch) + ".lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var pending = Task.Run(() => client.CheckpointAndPublish(lease.Id, expected, id));
        if (!SpinWait.SpinUntil(() => SnapshotStore.Read<Binding>(binding).Current != expected || pending.IsCompleted, 5000))
            throw new TimeoutException("Checkpoint did not precede the branch lock.");
        DaemonPublishResult receipt;
        using (var blocked = new FileStream(binding, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            gate.Dispose();
            receipt = pending.GetAwaiter().GetResult();
        }
        Check(receipt.Published && receipt.WorkspaceUpdateError != null && !receipt.OutcomeUnknown &&
            receipt.Head == store.Head(Branch) && Read(store, receipt.Head!.Value) == "resume record blocked" &&
            client.CheckpointAndPublish(lease.Id, expected, id) == receipt,
            "resume-record failure does not undo publication or invite a retry");
        client.Return(lease.Id);
    }

    // A same-process test relay keeps the verified client PID. It can emulate a pre-negotiation
    // V2 peer or drop a real successful reply and force a fresh authenticated upstream connection.
    private static void InterruptedReply(string name, SnapshotStore store, bool oldServer)
    {
        string proxy = "starry-relay-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(proxy, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var relay = Task.Run(async () =>
        {
            try
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    await pipe.WaitForConnectionAsync(ct);
                    using var upstream = new NamedPipeClientStream(".", name, (PipeAccessRights)0x0012019B,
                        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
                    await upstream.ConnectAsync(5000, ct);
                    async Task<(int Length, byte[] Reply)> Forward(byte[] frame)
                    {
                        await upstream.WriteAsync(frame, ct);
                        byte[] prefix = new byte[4];
                        await upstream.ReadExactlyAsync(prefix, ct);
                        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
                        if (length is < -65536 or > 65536) throw new InvalidDataException("Unexpected daemon reply.");
                        byte[] data = new byte[4 + Math.Abs(length)];
                        prefix.CopyTo(data, 0);
                        await upstream.ReadExactlyAsync(data.AsMemory(4), ct);
                        return (length, data);
                    }
                    while (true)
                    {
                        byte[] header = new byte[20];
                        await pipe.ReadExactlyAsync(header, ct);
                        int size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2));
                        byte[] request = new byte[20 + size];
                        header.CopyTo(request, 0);
                        await pipe.ReadExactlyAsync(request.AsMemory(20), ct);
                        if (oldServer && header[1] == 12) // Capabilities: unrecognized by older V2 servers.
                        {
                            await pipe.WriteAsync(new byte[] { 255, 255, 255, 255, (byte)'?' }, ct);
                            continue;
                        }
                        if (oldServer && header[1] is not (4 or 6)) throw new Exception("Unexpected fallback operation.");
                        var (length, reply) = await Forward(request);
                        if (length < 0) throw new InvalidDataException("Unexpected daemon rejection.");
                        if (header[1] == 13 && pass == 0)
                        {
                            // Exercise server deduplication independently of the client's query-only safeguard.
                            var duplicate = await Forward(request);
                            Check(duplicate.Reply.AsSpan().SequenceEqual(reply), "duplicate mutation frame returns the same receipt");
                            request[20] = (byte)'Q';
                            Guid.NewGuid().TryWriteBytes(request.AsSpan(4, 16));
                            Check((await Forward(request)).Length < 0, "foreign session cannot retrieve a cached receipt");
                            pipe.Disconnect(); // The daemon has committed, but the client gets no receipt.
                            break;
                        }
                        if (header[1] == 13 && request[20] != 'Q') throw new Exception("Mutation retransmitted.");
                        await pipe.WriteAsync(reply, ct);
                        if (header[1] == 6) return; // Return
                    }
                }
            }
            catch { pipe.Dispose(); throw; }
        });
        using var client = new DaemonClient(proxy);
        var lease = client.Fork();
        var expected = store.Head(Branch);
        var id = Guid.NewGuid();
        File.WriteAllText(Path.Combine(lease.Root, "item"), "lost reply");
        if (oldServer)
        {
            try { client.CheckpointAndPublish(lease.Id, expected, id); throw new Exception("Old daemon silently accepted publication."); }
            catch (NotSupportedException) { Check(store.Head(Branch) == expected, "unsupported daemon does not downgrade publication"); }
        }
        else
        {
            var lost = client.CheckpointAndPublish(lease.Id, expected, id);
            var observed = store.Head(Branch);
            File.WriteAllText(Path.Combine(lease.Root, "item"), "not part of first attempt");
            var replay = client.CheckpointAndPublish(lease.Id, expected, id);
            Check(lost.OutcomeUnknown && !lost.Published && observed != expected && replay.Published &&
                replay.Candidate == observed && replay.Head == observed && Read(store, observed) == "lost reply" &&
                store.Head(Branch) == observed, "lost reply recovered by query alone on a new pipe");
        }
        client.Return(lease.Id);
        relay.GetAwaiter().GetResult();
    }
}
