using Starry;
using Starry.Store;

namespace ReadSidecar;

sealed record VerifyRow(string Check, string Status, bool Rejected, string V4Result, string Rebuilt, string Notes);

/// <summary>Chain binding, staleness, damage and fallback checks. Each case gets its own small store.</summary>
static class Verify
{
    private sealed record Fx(string StoreRoot, string SidecarDir, string Source, SnapshotStore Store, GenerationId Gen0, GenerationId Gen1);

    public static List<VerifyRow> All(string sandbox)
    {
        string baseDir = Path.Combine(sandbox, "verify");
        Directory.CreateDirectory(baseDir);
        var rows = new List<VerifyRow>();
        void Check(string name, Func<string, VerifyRow> run, string status, string fallback = "ok", string rebuilt = "n/a")
        {
            var row = run(Path.Combine(baseDir, name));
            if (row.Check != name || row.Status != status || row.Rejected != (status != "ok") ||
                row.V4Result != fallback || row.Rebuilt != rebuilt)
                throw new InvalidDataException($"{name}: expected {status}/{fallback}/{rebuilt}, got {row}");
            rows.Add(row);
        }

        Check("baseline", Baseline, "ok");
        Check("missing", Missing, "missing");
        Check("truncate_root", TruncateRoot, "truncated", rebuilt: "ok");
        Check("truncate_pages", TruncatePages, "truncated", rebuilt: "ok");
        Check("root_flip", RootFlip, "root_digest", rebuilt: "ok");
        Check("page_flip", PageFlip, "page_digest", rebuilt: "ok");
        Check("policy_forge", PolicyForge, "policy_version", rebuilt: "ok");
        Check("case_forge", CaseForge, "case_rule", rebuilt: "ok");
        Check("platform_forge", PlatformForge, "platform", rebuilt: "ok");
        Check("storeformat_forge", StoreFormatForge, "store_format", rebuilt: "ok");
        Check("generation_forge", GenerationForge, "generation", rebuilt: "ok");
        Check("ancestor_flip", AncestorFlip, "chain_mismatch", nameof(InvalidDataException));
        Check("tip_flip", TipFlip, "chain_mismatch", nameof(InvalidDataException));
        Check("ancestor_missing", AncestorMissing, "chain_missing", nameof(FileNotFoundException));
        Check("leaf_flip", LeafFlip, "chain_mismatch", nameof(InvalidDataException));
        Check("root_length", RootLength, "chain_header", nameof(InvalidDataException));
        Check("gc_expire", GcExpire, "reclaimed", nameof(InvalidOperationException));
        Check("gc_currentonly", GcCurrentOnly, "chain_mismatch", rebuilt: "ok");
        Check("selfconsistent_forge", SelfConsistentForge, "ok");
        Check("missing_parent", MissingParent, "missing_parent");
        Check("new_generation", NewGeneration, "missing", rebuilt: "ok");
        return rows;
    }

    private static Fx Create(string dir)
    {
        Directory.CreateDirectory(dir);
        string source = Directory.CreateDirectory(Path.Combine(dir, "source")).FullName;
        string db = Path.Combine(dir, "store");
        string sidecar = Directory.CreateDirectory(Path.Combine(dir, "sidecar")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "a"));
        Directory.CreateDirectory(Path.Combine(source, "b"));
        File.WriteAllText(Path.Combine(source, "a", "f0"), "alpha-0");
        File.WriteAllText(Path.Combine(source, "a", "f1"), "alpha-1");
        File.WriteAllText(Path.Combine(source, "b", "f2"), "beta-2");
        File.WriteAllText(Path.Combine(source, "top"), "top");
        var store = SnapshotStore.Open(db);
        var gen0 = store.Initialize("main", source);
        GenerationId gen1;
        using (var workspace = store.Attach("main", source))
        {
            File.WriteAllText(Path.Combine(source, "a", "f0"), "beta-0");
            gen1 = workspace.Checkpoint().Id;
            if (!store.Publish(workspace, "main", gen0).Published) throw new IOException("Publish failed.");
        }
        return new(db, sidecar, source, store, gen0, gen1);
    }

    private static SidecarBuild Build(Fx fx, GenerationId generation, Forge? forge = null) =>
        SidecarBuilder.Build(fx.SidecarDir, StoreSidecar.ReadStoreFormat(fx.StoreRoot), fx.Store.Options.PolicyVersion,
            generation, StoreSidecar.Chain(fx.Store, generation), StoreSidecar.Rows(fx.Store, generation), forge);

    private static string IndexFile(Fx fx, GenerationId generation) => Path.Combine(fx.SidecarDir, generation.Value + ".idx");

    private static string Status(Fx fx, GenerationId generation, string path, string policy = "1", bool walk = false)
    {
        try
        {
            using var index = SidecarIndex.TryOpen(fx.StoreRoot, fx.SidecarDir, generation, policy, out string status);
            if (index == null) return status;
            var row = walk ? index.FindVerified(path) : index.Find(path);
            return row == null ? "not_found" : "ok";
        }
        catch (SidecarRejectedException error) { return error.Status; }
    }

    private static string ScanStatus(Fx fx, GenerationId generation)
    {
        try
        {
            using var index = SidecarIndex.TryOpen(fx.StoreRoot, fx.SidecarDir, generation, "1", out string status);
            if (index == null) return status;
            return "ok:" + index.Scan().Length;
        }
        catch (SidecarRejectedException error) { return error.Status; }
    }

    private static string V4(Fx fx, GenerationId generation, string path, out string? content)
    {
        try
        {
            var store = SnapshotStore.Open(fx.StoreRoot);
            using var stream = store.OpenRead(generation, path);
            using var reader = new StreamReader(stream);
            content = reader.ReadToEnd();
            string expected = path switch
            {
                @"a\f0" => generation == fx.Gen0 ? "alpha-0" : "beta-0",
                @"b\f2" => "beta-2",
                "top" => "top-2",
                _ => throw new ArgumentException("Unknown fixture path: " + path)
            };
            return content == expected ? "ok" : "content_mismatch";
        }
        catch (Exception error) when (error is InvalidDataException or IOException or InvalidOperationException)
        {
            content = null;
            return error.GetType().Name;
        }
    }

    private static string Rebuild(Fx fx, GenerationId generation)
    {
        File.Delete(IndexFile(fx, generation));
        Build(fx, generation);
        return Status(fx, generation, "a\\f0");
    }

    private static VerifyRow Row(string check, string status, string v4, string rebuilt, string notes) => new(check, status, status != "ok", v4, rebuilt, notes);

    private static VerifyRow Baseline(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        string status = Status(fx, fx.Gen1, "a\\f0");
        string upper = Status(fx, fx.Gen1, "A\\F0");
        string scan = ScanStatus(fx, fx.Gen1);
        string v4 = V4(fx, fx.Gen1, "a\\f0", out string? content);
        if (content != "beta-0" || scan != "ok:6" || upper != "ok")
            throw new InvalidDataException($"Baseline mismatch: content={content}, scan={scan}, uppercase={upper}");
        return Row("baseline", status, v4, "n/a",
            $"content={content}; scan={scan}; case_insensitive_lookup={upper}; fileid_omitted=true");
    }

    private static VerifyRow Missing(string dir)
    {
        var fx = Create(dir);
        return Row("missing", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), "n/a", "no index file; reader falls back to v4");
    }

    private static VerifyRow TruncateRoot(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        using (var handle = new FileStream(IndexFile(fx, fx.Gen1), FileMode.Open, FileAccess.Write)) handle.SetLength(20);
        return Row("truncate_root", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), Rebuild(fx, fx.Gen1), "length=20");
    }

    private static VerifyRow TruncatePages(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        long length = new FileInfo(IndexFile(fx, fx.Gen1)).Length;
        using (var handle = new FileStream(IndexFile(fx, fx.Gen1), FileMode.Open, FileAccess.Write)) handle.SetLength(length - 6);
        return Row("truncate_pages", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), Rebuild(fx, fx.Gen1), $"removed 6 of {length} bytes");
    }

    private static VerifyRow RootFlip(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        Flip(IndexFile(fx, fx.Gen1), Fmt.RootPrefix + 4);
        return Row("root_flip", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), Rebuild(fx, fx.Gen1), "one bit inside the root body");
    }

    private static VerifyRow PageFlip(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        long length = new FileInfo(IndexFile(fx, fx.Gen1)).Length;
        Flip(IndexFile(fx, fx.Gen1), length - 1);
        string intact = Status(fx, fx.Gen1, "top");
        string damaged = Status(fx, fx.Gen1, "b\\f2");
        string scan = ScanStatus(fx, fx.Gen1);
        if (intact != "ok" || scan != "page_digest") throw new InvalidDataException($"page_flip: intact={intact}, scan={scan}");
        return Row("page_flip", damaged, V4(fx, fx.Gen1, "b\\f2", out _), Rebuild(fx, fx.Gen1),
            $"untouched_page_lookup={intact}; scan={scan}; reader discards the whole file on any page failure");
    }

    private static VerifyRow PolicyForge(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1, new Forge(PolicyVersion: "9"));
        string other = Status(fx, fx.Gen1, "a\\f0", "9");
        if (other != "ok") throw new InvalidDataException("Matching policy rejected: " + other);
        return Row("policy_forge", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), Rebuild(fx, fx.Gen1),
            $"index built for policy 9; reader with the matching policy= {other}");
    }

    private static VerifyRow CaseForge(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1, new Forge(CaseRule: (byte)(Fmt.CaseRule ^ 1)));
        return Row("case_forge", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), Rebuild(fx, fx.Gen1), "flipped the case-rule byte");
    }

    private static VerifyRow PlatformForge(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1, new Forge(Platform: (byte)(Fmt.Platform ^ 1)));
        return Row("platform_forge", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), Rebuild(fx, fx.Gen1), "flipped the platform byte");
    }

    private static VerifyRow StoreFormatForge(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1, new Forge(StoreFormat: "Starry.Store/2/Windows"));
        return Row("storeformat_forge", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), Rebuild(fx, fx.Gen1), "claims a legacy v2 store format");
    }

    private static VerifyRow GenerationForge(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen0, new Forge(Generation: fx.Gen1.Value));
        return Row("generation_forge", Status(fx, fx.Gen0, "a\\f0"), V4(fx, fx.Gen0, "a\\f0", out _), Rebuild(fx, fx.Gen0),
            "file named for gen0 but header bound to gen1");
    }

    private static VerifyRow AncestorFlip(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        Flip(Manifest(fx, fx.Gen0), 40);
        return Row("ancestor_flip", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), "n/a",
            "one bit in the storage parent manifest; v4 rejects the same file");
    }

    private static VerifyRow TipFlip(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        Flip(Manifest(fx, fx.Gen1), 40);
        return Row("tip_flip", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), "n/a", "one bit in the tip manifest");
    }

    private static VerifyRow LeafFlip(string dir) => CorruptManifest(dir, "leaf_flip", 5 + 4 + Fmt.DigestSize);

    private static VerifyRow RootLength(string dir) => CorruptManifest(dir, "root_length", 8);

    private static VerifyRow CorruptManifest(string dir, string check, int offset)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        Flip(Manifest(fx, fx.Gen1), offset);
        string status = Status(fx, fx.Gen1, @"a\f0");
        string fallback = V4(fx, fx.Gen1, @"a\f0", out _);
        return Row(check, status, fallback, "n/a", $"bit flip at FFPG4 offset {offset}");
    }

    private static VerifyRow AncestorMissing(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        string manifest = Manifest(fx, fx.Gen0);
        File.SetAttributes(manifest, FileAttributes.Normal);
        File.Delete(manifest);
        return Row("ancestor_missing", Status(fx, fx.Gen1, "a\\f0"), V4(fx, fx.Gen1, "a\\f0", out _), "n/a",
            "parent manifest deleted while its data directory remains");
    }

    private static VerifyRow GcExpire(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen0);
        Build(fx, fx.Gen1);
        string files = Path.Combine(fx.StoreRoot, "generations", fx.Gen0.Value, "files");
        int before = Directory.EnumerateFiles(files, "*", SearchOption.AllDirectories).Count();
        fx.Store.CollectGarbage(new GcOptions { KeepLast = 1, KeepClosedWorkspaces = false });
        if (!fx.Store.GetRevision(fx.Gen0).DataReclaimed) throw new InvalidDataException("Expected gen0 to be expired.");
        int after = Directory.EnumerateFiles(files, "*", SearchOption.AllDirectories).Count();
        string status0 = Status(fx, fx.Gen0, "a\\f0");
        string expiredResult = V4(fx, fx.Gen0, "a\\f0", out _);
        string status1 = Status(fx, fx.Gen1, "a\\f0");
        string retainedResult = V4(fx, fx.Gen1, "a\\f0", out string? content);
        if (status1 != "ok" || retainedResult != "ok") throw new InvalidDataException("GC lost the retained generation.");
        return Row("gc_expire", status0, expiredResult, "n/a",
            $"gen0_files={before}->{after}; gen1_status={status1}; gen1_v4={retainedResult}; gen1_content={content}");
    }

    private static VerifyRow GcCurrentOnly(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen0);
        Build(fx, fx.Gen1);
        fx.Store.CollectGarbage(new GcOptions { CurrentOnly = true, KeepClosedWorkspaces = false });
        string status1 = Status(fx, fx.Gen1, "a\\f0");
        string status0 = Status(fx, fx.Gen0, "a\\f0");
        string v4 = V4(fx, fx.Gen1, "a\\f0", out string? content);
        string rebuilt = Rebuild(fx, fx.Gen1);
        string after = V4(fx, fx.Gen1, "a\\f0", out _);
        if (status0 != "chain_missing" || after != "ok") throw new InvalidDataException($"gc_currentonly: gen0={status0}, after={after}");
        var row = Row("gc_currentonly", status1, v4, rebuilt,
            $"gen0_status={status0}; rewritten tip manifest; v4_after_rebuild={after}; content={content}");
        return row;
    }

    private static VerifyRow SelfConsistentForge(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1, new Forge(Alter: row => row.Entry.RelativePath == "a\\f0"
            ? row with { Entry = row.Entry with { Length = row.Entry.Length + 7 } } : row));
        string status = Status(fx, fx.Gen1, "a\\f0");
        long tampered = 0, real = 0;
        using (var index = SidecarIndex.TryOpen(fx.StoreRoot, fx.SidecarDir, fx.Gen1, "1", out _))
            tampered = index?.Find("a\\f0")?.Entry.Length ?? -1;
        foreach (var row in StoreSidecar.Rows(fx.Store, fx.Gen1)) if (row.Entry.RelativePath == "a\\f0") real = row.Entry.Length;
        if (real != 6 || tampered != real + 7) throw new InvalidDataException("Unexpected forged or original length.");
        var result = Row("selfconsistent_forge", status, V4(fx, fx.Gen1, "a\\f0", out _), "n/a",
            $"forged_length={tampered}; v4_length={real}; re-signed with the real chain digests");
        return result;
    }

    private static VerifyRow MissingParent(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1, new Forge(Omit: row => row.Entry.RelativePath == "a"));
        string scan = ScanStatus(fx, fx.Gen1);
        string find = Status(fx, fx.Gen1, "a\\f0");
        string walk = Status(fx, fx.Gen1, "a\\f0", "1", walk: true);
        if (find != "ok" || walk != "not_found") throw new InvalidDataException($"missing_parent: find={find}, walk={walk}");
        return Row("missing_parent", scan, V4(fx, fx.Gen1, "a\\f0", out _), "n/a",
            $"directory entry a removed; scan={scan}; plain_find={find}; verified_find={walk}");
    }

    private static VerifyRow NewGeneration(string dir)
    {
        var fx = Create(dir);
        Build(fx, fx.Gen1);
        GenerationId gen2;
        using (var workspace = fx.Store.OpenWorkspace(fx.Source))
        {
            File.WriteAllText(Path.Combine(fx.Source, "top"), "top-2");
            gen2 = workspace.Checkpoint().Id;
            if (!fx.Store.Publish(workspace, "main", fx.Gen1).Published) throw new IOException("Publish failed.");
        }
        string old = Status(fx, fx.Gen1, "a\\f0");
        string oldV4 = V4(fx, fx.Gen1, "a\\f0", out string? oldContent);
        string fresh = Status(fx, gen2, "top");
        string freshV4 = V4(fx, gen2, "top", out string? newContent);
        Build(fx, gen2);
        string built = Status(fx, gen2, "top");
        if (old != "ok" || oldV4 != "ok") throw new InvalidDataException("Publishing lost the previous generation.");
        return Row("new_generation", fresh, freshV4, built,
            $"gen1_after_publish={old}; gen1_v4={oldV4}; old_content={oldContent}; new_content={newContent}; rebuilt_new={built}");
    }

    private static string Manifest(Fx fx, GenerationId generation) =>
        Path.Combine(fx.StoreRoot, "generations", generation.Value, "manifest.bin");

    private static void Flip(string path, long offset)
    {
        // Store manifests are sealed read-only; reopen normal, flip one bit and restore the attribute.
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        try
        {
            using var handle = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
            handle.Position = offset;
            int value = handle.ReadByte();
            if (value < 0) throw new InvalidDataException("Offset beyond the file: " + path);
            handle.Position = offset;
            handle.WriteByte((byte)(value ^ 1));
        }
        finally { File.SetAttributes(path, attributes); }
    }
}
