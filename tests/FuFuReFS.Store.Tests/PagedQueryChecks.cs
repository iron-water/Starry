using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

// Verifies LogicalWorkspace query wiring (Snapshot, ListDirectory, ListDirectoryPage, Glob, GlobPage,
// ReadBytes, ReadLines), sparse ChangePlan commits, exact TreeHash parity across full & incremental
// builds, zero LoadIndex calls on indexed reopened stores, and binary v3 tamper rejection.
internal static class PagedQueryChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("PagedQueryChecks: " + label);
        Console.WriteLine("PASS paged queries: " + label);
    }

    private static void Throws<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS paged queries: " + label); return; }
        throw new InvalidOperationException("PagedQueryChecks: expected " + typeof(T).Name + " for " + label);
    }

    private static void AutomaticPages(string root)
    {
        var options = new StoreOptions { CollectTimings = true };
        Check(!options.ShareWholeFiles && !options.TrustMetadataOnRescan &&
            options.ForkReadAheadBytes == 0 && options.SharedSmallFileEntries == 0 &&
            !options.CloneOptions.FlushSourceBeforeClone && !options.CloneOptions.AtomicSourceClone &&
            options.CloneOptions.MaxParallelism <= 8, "automatic pages leave negative defaults disabled");
        var dir = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(dir, "empty"));
        for (int i = 0; i < 998; i++) File.WriteAllText(Path.Combine(dir, $"r{i:D3}"), "x");
        string db = Path.Combine(root, "db");
        string Pages(GenerationId id) => Path.Combine(db, "generations", id.Value, "manifest.bin");
        bool HasPages(GenerationId id) => File.ReadAllBytes(Pages(id)).AsSpan().StartsWith("FFPG\x03"u8);
        var store = SnapshotStore.Open(db, options);
        var initial = store.Initialize("main", dir);
        Check(HasPages(initial) && store.GetPageIndexReport(initial).Pages == 4, "999 entries use native pages");
        using var create = store.BeginChanges("main", initial);
        create.Write("new", "one"u8);
        var full = create.Commit().Head;
        Check(HasPages(full), "1,000 entries including the directory retain native binary indexing");
        var cold = SnapshotStore.Open(db, options);
        using (var ws = cold.OpenLogicalWorkspace("main"))
        {
            Check(ws.ReadBytes("new").Data.AsSpan().SequenceEqual("one"u8) &&
                !cold.TakeTimings().Any(x => x.Phase == StorePhase.LoadIndex), "cold read uses verified automatic pages");
        }
        using var edit = cold.BeginChanges("main", full);
        edit.Write("new", "two"u8);
        var delta = edit.Commit().Head;
        Check(HasPages(delta) && !cold.TakeTimings().Any(x => x.Phase == StorePhase.LoadIndex),
            "a one-row sparse delta maintains the entire indexed namespace");
        using var shrink = SnapshotStore.Open(db).BeginChanges("main", delta);
        shrink.Delete("new");
        var small = shrink.Commit().Head;
        Check(HasPages(small) && SnapshotStore.Open(db).Manifest(small).Entries.Count == 999,
            "a shrinking generation still resolves all surviving pages");
        File.WriteAllText(Path.Combine(dir, "new"), "import");
        var imported = store.Initialize("large", dir);
        Check(HasPages(imported), "initial import builds binary pages at the boundary");
        using (var ws = store.Fork(imported, Path.Combine(root, "work")))
        {
            File.WriteAllText(Path.Combine(ws.Root, "new"), "checkpoint");
            var checkpoint = ws.Checkpoint();
            Check(HasPages(checkpoint.Id), "workspace checkpoint maintains pages for the effective tree");
            ws.Destroy();
        }
    }

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        AutomaticPages(Path.Combine(root, "auto"));
        // 1,200 files exercise the compact binary page format.
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);
        for (int d = 0; d < 12; d++)
        {
            string dir = Path.Combine(source, $"d{d:D2}");
            Directory.CreateDirectory(dir);
            for (int f = 0; f < 100; f++)
            {
                string ext = (f % 5 == 0) ? ".md" : ".txt";
                File.WriteAllText(Path.Combine(dir, $"f{f:D3}{ext}"), $"dir={d:D2}\nfile={f:D3}\nline3\n");
            }
        }
        Directory.CreateDirectory(Path.Combine(source, "d05", "nested"));
        File.WriteAllText(Path.Combine(source, "d05", "nested", "deep.txt"), "\uFEFFalpha\r\nbeta\ngamma\n");
        Directory.CreateDirectory(Path.Combine(source, "empty_dir"));
        File.WriteAllText(Path.Combine(source, "root.txt"), "top-level\nsecond\n");

        bool hasLink = false;
        try
        {
            File.CreateSymbolicLink(Path.Combine(source, "alias.txt"), "root.txt");
            hasLink = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }

        string storePath = Path.Combine(root, "store");
        var buildStore = SnapshotStore.Open(storePath);
        var gen0 = buildStore.Initialize("main", source);
        var manifest0 = buildStore.Manifest(gen0);
        var fullReport = buildStore.GetPageIndexReport(gen0);
        Check(!fullReport.Incremental && fullReport.Pages >= 5, "binary page index built for 1200+ entries");

        // Confirm on-disk binary magic FFPG\x03 and FFPL\x03.
        byte[] rootRaw = File.ReadAllBytes(Path.Combine(storePath, "generations", gen0.Value, "manifest.bin"));
        Check(rootRaw.AsSpan().StartsWith("FFPG\x03"u8), "large tree uses compact binary root magic");
        Check(rootRaw.AsSpan(41).StartsWith("FFPL\x03"u8) && rootRaw.AsSpan().IndexOf("FFPD\x03"u8) > 41,
            "the primary manifest stores both leaves and directory hashes");

        // Reopen with CollectTimings = true so we can prove zero LoadIndex calls on all paged operations!
        var timedOptions = new StoreOptions { CollectTimings = true };
        void AssertNoFullLoad(SnapshotStore s, string label)
        {
            var timings = s.TakeTimings();
            long loads = timings.FirstOrDefault(p => p.Phase == StorePhase.LoadIndex)?.Calls ?? 0;
            Check(loads == 0, label + " triggered 0 LoadIndex calls (actual=" + loads + ")");
        }

        // 1. All LogicalWorkspace query paths on reopened binary-indexed store.
        var readerStore = SnapshotStore.Open(storePath, timedOptions);
        using (var ws = readerStore.OpenLogicalWorkspace("main"))
        {
            var snap = ws.Snapshot();
            Check(snap.Stamp == manifest0.RootHash && snap.Generation == gen0 && snap.Source == WorkspaceQuerySource.Logical,
                "Snapshot returns exact manifest RootHash from binary page root");

            var st = ws.Stat("d05/nested/deep.txt");
            Check(st != null && st.Kind == EntryKind.File, "Stat resolves file from binary leaf");

            var bytes = ws.ReadBytes("d05/nested/deep.txt", 3, 5);
            Check(Encoding.UTF8.GetString(bytes.Data) == "alpha" && bytes.Snapshot == snap && !bytes.AtEnd,
                "ReadBytes serves range with exact snapshot");
            var zeroRead = ws.ReadBytes("d05/nested/deep.txt", 0, 0);
            Check(zeroRead.Data.Length == 0 && !zeroRead.AtEnd && zeroRead.Snapshot == snap, "ReadBytes count=0 succeeds");
            var pastEndRead = ws.ReadBytes("d05/nested/deep.txt", bytes.TotalLength, 10);
            Check(pastEndRead.Data.Length == 0 && pastEndRead.AtEnd, "ReadBytes at EOF returns empty AtEnd");
            Throws<FileNotFoundException>(() => ws.ReadBytes("d05/missing.txt"), "ReadBytes missing file");
            Throws<FileNotFoundException>(() => ws.ReadBytes("d05"), "ReadBytes directory rejected");
            if (hasLink)
            {
                Throws<InvalidOperationException>(() => ws.ReadBytes("alias.txt"), "ReadBytes refuses link");
                Throws<InvalidOperationException>(() => ws.ReadLines("alias.txt"), "ReadLines refuses link");
            }

            var linePage1 = ws.ReadLines("d05/nested/deep.txt", 1, 2, 4096);
            Check(linePage1.Lines.Select(l => l.Text).SequenceEqual(["alpha", "beta"]) && linePage1.Next != null && linePage1.Snapshot == snap,
                "ReadLines page 1 serves decoded lines with exact snapshot");
            var linePage2 = ws.ReadLines(linePage1.Next!);
            Check(linePage2.Lines.Select(l => l.Text).SequenceEqual(["gamma"]) && linePage2.Next == null && linePage2.Snapshot == snap,
                "ReadLines page 2 continues cursor seamlessly");

            var dirAll = ws.ListDirectory("d03");
            var expectedD03 = manifest0.Entries.Where(e => Path.GetDirectoryName(e.RelativePath) == "d03")
                .Select(e => e.RelativePath).ToArray();
            Check(dirAll.Select(e => e.RelativePath).SequenceEqual(expectedD03), "ListDirectory matches Manifest in ordinal order");
            Check(ws.ListDirectory("empty_dir").Count == 0, "ListDirectory handles empty directory");
            Throws<DirectoryNotFoundException>(() => ws.ListDirectory("no_such_dir"), "ListDirectory missing dir throws");
            Throws<DirectoryNotFoundException>(() => ws.ListDirectory("root.txt"), "ListDirectory file throws");

            var dp1 = ws.ListDirectoryPage("d03", 40);
            Check(dp1.TotalEntries == 100 && dp1.Entries.Count == 40 && dp1.Next != null && dp1.Snapshot == snap,
                "ListDirectoryPage returns exact TotalEntries and page 1");
            var walked = new List<string>(dp1.Entries.Select(e => e.RelativePath));
            var cur = dp1.Next;
            while (cur != null)
            {
                var next = ws.ListDirectoryPage(cur);
                walked.AddRange(next.Entries.Select(e => e.RelativePath));
                cur = next.Next;
            }
            Check(walked.SequenceEqual(expectedD03), "ListDirectoryPage continuation covers directory completely");

            var scopedGlob = ws.Glob("d05/**/*.txt");
            var expectedScoped = manifest0.Entries
                .Where(e => e.Kind == EntryKind.File &&
                    (e.RelativePath.StartsWith("d05" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) &&
                    e.RelativePath.EndsWith(".txt", StringComparison.Ordinal))
                .Select(e => e.RelativePath).ToArray();
            Check(scopedGlob.Select(e => e.RelativePath).SequenceEqual(expectedScoped), "prefix-scoped Glob matches Manifest");

            var directGlob = ws.Glob("d05/*.md");
            var expectedDirect = manifest0.Entries
                .Where(e => e.Kind == EntryKind.File && Path.GetDirectoryName(e.RelativePath) == "d05" &&
                    e.RelativePath.EndsWith(".md", StringComparison.Ordinal))
                .Select(e => e.RelativePath).ToArray();
            Check(directGlob.Select(e => e.RelativePath).SequenceEqual(expectedDirect), "direct-children Glob matches Manifest");

            var gpReq = new WorkspaceGlobRequest
            {
                Include = ["d05/**"],
                Exclude = ["d05/nested/**"],
                Files = true,
                Directories = true,
                PageSize = 30
            };
            var gp1 = ws.GlobPage(gpReq);
            Check(gp1.TotalMatches == 101 && gp1.Entries.Count == 30 && gp1.Next != null && gp1.Snapshot == snap,
                "GlobPage scoped with exclude and directories returns exact count");
            var gWalked = new List<string>(gp1.Entries.Select(e => e.RelativePath));
            var gCur = gp1.Next;
            while (gCur != null)
            {
                var next = ws.GlobPage(gCur);
                gWalked.AddRange(next.Entries.Select(e => e.RelativePath));
                gCur = next.Next;
            }
            Check(gWalked.Count == 101 && gWalked[0] == "d05", "GlobPage continuation covers all matches in ordinal order");

            var wildGlob = ws.GlobPage(new WorkspaceGlobRequest { Include = ["**/*.md"], PageSize = 50 });
            Check(wildGlob.TotalMatches == 240 && wildGlob.Entries.Count == 50 && wildGlob.Next != null,
                "wildcard GlobPage streams leaves without LoadIndex");
        }
        AssertNoFullLoad(readerStore, "all reopened paged LogicalWorkspace queries");

        // 2. Sparse CreateLogicalWorkspace + sparse ChangeSet commit without LoadIndex!
        var writerStore = SnapshotStore.Open(storePath, timedOptions);
        GenerationId gen1;
        using (var branchWs = writerStore.CreateLogicalWorkspace("lane", gen0))
        {
            using var batch = branchWs.BeginChanges();
            batch.Write("d02/f010.md", "edited-in-sparse\n"u8);
            batch.Write("d02/new_sparse.txt", "brand-new\n"u8);
            batch.CreateDirectory("d02/sub_sparse");
            batch.Write("d02/sub_sparse/inside.txt", "nested-new\n"u8);
            batch.Move("d04/f001.txt", "d04/f001_renamed.txt");
            batch.Copy("d04/f002.txt", "d04/f002_copied.txt");
            batch.Delete("d04/f003.txt");
            var res = batch.Commit();
            Check(res.Published, "sparse ChangeSet committed on reopened store");
            gen1 = res.Head;
        }
        AssertNoFullLoad(writerStore, "CreateLogicalWorkspace + sparse ChangeSet commit");

        // Verify sparse commit matches a full page scan & incremental GetPageIndexReport produces exact TreeHash!
        var verifyStore = SnapshotStore.Open(storePath);
        var manifest1 = verifyStore.Manifest(gen1);
        Check(manifest1.GetEntry("d02/new_sparse.txt") != null &&
              manifest1.GetEntry("d02/sub_sparse/inside.txt") != null &&
              manifest1.GetEntry("d04/f001.txt") == null &&
              manifest1.GetEntry("d04/f001_renamed.txt") != null &&
              manifest1.GetEntry("d04/f002_copied.txt") != null &&
              manifest1.GetEntry("d04/f003.txt") == null,
              "sparse commit manifest matches every added, moved, copied and deleted path");

        var incReport = buildStore.GetPageIndexReport(gen1);
        Check(incReport.Incremental && incReport.SharedPages > 0 && incReport.RewrittenPages < incReport.Pages,
            "incremental binary GetPageIndexReport reuses untouched leaves after sparse commit");

        var reopened1 = SnapshotStore.Open(storePath, timedOptions);
        using (var ws1 = reopened1.OpenLogicalWorkspace("lane"))
        {
            var snap1 = ws1.Snapshot();
            Check(snap1.Stamp == manifest1.RootHash, "incremental binary GetPageIndexReport preserves bit-exact TreeManifest.RootHash");
            Check(Encoding.UTF8.GetString(ws1.ReadBytes("d02/f010.md").Data) == "edited-in-sparse\n" &&
                  Encoding.UTF8.GetString(ws1.ReadBytes("d02/sub_sparse/inside.txt").Data) == "nested-new\n" &&
                  ws1.Stat("d04/f003.txt") == null &&
                  ws1.Stat("d04/f001_renamed.txt") != null,
                  "reopened queries serve incrementally updated binary pages");
        }
        AssertNoFullLoad(reopened1, "reopened queries after incremental binary GetPageIndexReport");

        // 3. Stale cursor rejection across generations on paged path.
        using (var wsStale = SnapshotStore.Open(storePath).OpenLogicalWorkspace("lane"))
        {
            var oldPage = wsStale.ListDirectoryPage("d03", 10);
            var oldLines = wsStale.ReadLines("d05/nested/deep.txt", 1, 1, 4096);
            using (var b = wsStale.BeginChanges())
            {
                b.Write("d03/f001.txt", "mutated\n"u8);
                Check(b.Commit().Published, "advance branch for stale cursor test");
            }
            var gen2 = wsStale.Head;
            buildStore.GetPageIndexReport(gen2);
            Throws<InvalidOperationException>(() => wsStale.ListDirectoryPage(oldPage.Next!), "stale paged directory cursor rejected");
            Throws<InvalidOperationException>(() => wsStale.ReadLines(oldLines.Next!), "stale paged line cursor rejected");
        }

        // 4. Sparse ChangePlan fallback cases (directory delete & quota limit & path past last fence).
        using (var wsFallback = SnapshotStore.Open(storePath).OpenLogicalWorkspace("main"))
        {
            using var b = wsFallback.BeginChanges();
            b.Delete("d05", recursive: true);
            b.Write("zzz_after_last_fence.txt", "tail\n"u8);
            var r = b.Commit();
            Check(r.Published && wsFallback.Stat("d05") == null && wsFallback.Stat("zzz_after_last_fence.txt") != null,
                "sparse ChangePlan safely falls back on recursive directory delete and tail paths");
        }
        {
            var quotaStore = SnapshotStore.Open(storePath, new StoreOptions { MaxFiles = (int)manifest0.FileCount });
            using var b = quotaStore.BeginChanges("main", quotaStore.Head("main"));
            // Adding a new file after deleting d05 won't overflow, so test on gen0 directly with a branch at gen0.
            quotaStore.CreateBranch("quota-b", gen0);
            using var bq = quotaStore.BeginChanges("quota-b", gen0);
            bq.Write("d01/overflow.txt", "x"u8);
            Throws<NotSupportedException>(() => bq.Commit(), "sparse ChangePlan enforces MaxFiles quota");
        }

        // 5. Cold lookup and a sparse commit must both fail closed on a damaged local page.
        buildStore.CreateBranch("tamper-lane", gen1);
        string file = Path.Combine(storePath, "generations", gen1.Value, "manifest.bin");
        byte[] original = File.ReadAllBytes(file);
        var attributes = File.GetAttributes(file);
        File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        try
        {
            var damaged = original.ToArray();
            damaged[^1] ^= 1;
            File.WriteAllBytes(file, damaged);
            var cold = SnapshotStore.Open(storePath);
            using var ws = cold.OpenLogicalWorkspace("tamper-lane");
            Throws<InvalidDataException>(() => ws.Snapshot(), "damaged root rejected");
            Throws<InvalidDataException>(() => ws.ListDirectoryPage("d03", 10), "damaged root rejects directory cursor");
            Throws<InvalidDataException>(() => ws.Glob("d05/*.md"), "damaged root rejects glob");
            damaged = original.ToArray();
            damaged[41] ^= 1;
            File.WriteAllBytes(file, damaged);
            Throws<InvalidDataException>(() => ws.ReadBytes("d02/f010.md"), "damaged local leaf rejected");
            using var edit = ws.BeginChanges();
            edit.Write("d02/f010.md", "after-corrupt-leaf\n"u8);
            Throws<InvalidDataException>(() => edit.Commit(), "sparse commit rejects damaged touched leaf");
            Check(cold.Head("tamper-lane") == gen1, "damaged sparse edit leaves the branch unchanged");
        }
        finally
        {
            File.WriteAllBytes(file, original);
            File.SetAttributes(file, attributes);
        }
        Console.WriteLine("PASS PagedQueryChecks: logical queries, sparse ChangePlan, exact RootHash and binary v3 integrity");
    }
}
