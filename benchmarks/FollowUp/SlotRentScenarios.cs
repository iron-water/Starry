using System.Diagnostics;
using System.Globalization;
using Starry;
using Starry.Store;

namespace Starry.FollowUp;

/// <summary>Publishes repeatedly, then compares slot borrows with direct forks at the same head.</summary>
internal static class SlotRentScenarios
{
    public static async Task RunAsync(string parent, Options options, Report report)
    {
        const string command = "warm";
        options.Allow("files", "publishes", "rents-per-publish", "warm-capacity", "verify-files", "interval-ms", "keep");
        int interval = options.Range("interval-ms", 0, 0, 60000);
        int files = options.Range("files", 200, 1, 1_000_000);
        int publishes = options.Range("publishes", 6, 1, 1000);
        int rents = options.Range("rents-per-publish", 1, 1, 16);
        int capacity = options.Range("warm-capacity", 1, 1, 16);
        int verifyFiles = options.Range("verify-files", 3, 0, 100);

        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        string source = sandbox.CreatedDirectory("source");
        var seed = Data.Seed(source, files);
        report.Info(command, "build", SupportInfo.Build());
        report.Info(command, "volume", SupportInfo.Volume(Trees.Probe(sandbox.Root)));
        report.Info(command, "seed", "files=" + files.ToString(CultureInfo.InvariantCulture) +
            ";sha256=" + seed.Digest);

        var store = SnapshotStore.Open(sandbox.PathOf("store"));
        try
        {
            var head = store.Initialize("main", source);
            report.Check(command, "initialize", head.ToString().Length > 0, head.ToString());
            string seedVerify = Verify.Sample(store, head, source, 3, store.Manifest(head),
                Data.Relative(0), Data.Relative(files - 1),
                Data.RenameRelative(0), Data.RenameRelative(Data.RenameFiles - 1));
            report.Check(command, "seed", seedVerify.Length == 0,
                seedVerify.Length == 0 ? "sha256=" + seed.Digest : seedVerify);
            await using var pool = new SlotPool(store, sandbox.PathOf("slots"), capacity);
            var key = new SlotKey("follow-up", "");
            int hits = 0;
            var tree = store.Manifest(head);
            var treeHead = head;
            var schedule = Stopwatch.StartNew();
            for (int round = 0; round < publishes; round++)
            {
                var previous = head;
                string publisherRoot = sandbox.PathOf("publisher-" + round.ToString(CultureInfo.InvariantCulture));
                var publisher = store.Fork(previous, publisherRoot);
                try
                {
                    Data.Write(publisher.Root, 0, round + 2);
                    var checkpoint = publisher.Checkpoint();
                    if (round == 0) schedule.Restart();
                    var wait = interval * round - schedule.Elapsed.TotalMilliseconds;
                    if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait));
                    var startMs = schedule.Elapsed.TotalMilliseconds;
                    var (publishMs, published) = Timed.Measure(() => store.Publish(publisher, "main", previous));
                    if (!published.Published)
                    {
                        report.Measure(command, "publish", "r" + round.ToString(CultureInfo.InvariantCulture),
                            publishMs, false, null, "published=false;head=" + published.Head);
                        break;
                    }
                    head = published.Head;
                    report.Time(command, "publish", "r" + round.ToString(CultureInfo.InvariantCulture), publishMs, files,
                        "head=" + head + ";startMs=" + startMs.ToString("F2", CultureInfo.InvariantCulture) +
                        ";checkpointChanged=" + checkpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture) +
                        ";incremental=" + checkpoint.Incremental.ToString(CultureInfo.InvariantCulture) +
                        ";journalRecords=" + checkpoint.JournalRecords.ToString(CultureInfo.InvariantCulture));
                    if (treeHead != head)
                    {
                        tree = store.Manifest(head);
                        treeHead = head;
                    }
                }
                finally
                {
                    string cleanup = Workspaces.Close(publisher);
                    if (cleanup.Length > 0) report.Check(command, "publisher-cleanup", false, cleanup);
                }

                for (int rent = 0; rent < rents; rent++)
                {
                    string label = "r" + round.ToString(CultureInfo.InvariantCulture) + "-" +
                        rent.ToString(CultureInfo.InvariantCulture);

                    var (directMs, direct) = Timed.Measure(() => store.Fork(head, sandbox.PathOf("direct-" + label)));
                    using (direct)
                    {
                        string error = Verify.Sample(store, head, direct.Root, verifyFiles, tree, Data.Relative(0));
                        report.Measure(command, "direct", label, directMs, error.Length == 0, files, error);
                        direct.Destroy();
                    }
                    var start = Stopwatch.GetTimestamp();
                    await using var lease = await pool.BorrowAsync(head, key);
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (!lease.IsClean) hits++;
                    string issue = Verify.Sample(store, head, lease.Root, verifyFiles, tree, Data.Relative(0));
                    report.Measure(command, lease.IsClean ? "clean" : "slot", label, elapsed, issue.Length == 0, files, issue);
                }
            }
            report.Count(command, "slot-hits", store.Head("main") == head, hits);
        }
        finally
        {
            string release = Workspaces.Release(store);
            if (release.Length > 0) report.Check(command, "store-release", false, release);
        }
        sandbox.Complete = true;
    }
}
