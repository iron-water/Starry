using Starry;

internal static class VolumeFeatureChecks
{
    private const VolumeFeatures Clone = VolumeFeatures.FileClone | VolumeFeatures.RangeClone;
    private const VolumeFeatures Journal = VolumeFeatures.ChangeJournal | VolumeFeatures.ChangeStamp;

    internal static void Run(DirectoryInfo root)
    {
        var volume = Trees.Probe(root.FullName);
        Check(volume.SupportsBlockCloning == volume.Has(VolumeFeatures.FileClone), "legacy clone flag");
        var (_, _, _, blockClone, _, _) = volume;
        Check(blockClone == volume.SupportsBlockCloning, "six-value deconstruction");
        Check(!volume.Has(VolumeFeatures.DirectoryClone), "no recursive directory primitive enabled");
        if (OperatingSystem.IsWindows())
        {
            Check(volume.Has(VolumeFeatures.BatchRead) && !volume.Has(VolumeFeatures.TreeSnapshot), "Windows IOCP");
            if (volume.FileSystem == "ReFS" && volume.VolumeId?.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) == true)
                Check(volume.Has(Clone | Journal) && volume.SupportsUsn && volume.SupportsVerifiedRangeReuse, "local journal and range guarantees");
            else
                Check(!volume.SupportsUsn && !volume.SupportsVerifiedRangeReuse && !volume.Has(VolumeFeatures.ChangeJournal), "no unproven journal");
        }
        else
        {
            Check(!volume.Has(VolumeFeatures.BatchRead) && !volume.SupportsUsn && !volume.SupportsVerifiedRangeReuse,
                "portable backend cannot claim Windows guarantees");
            if (OperatingSystem.IsLinux())
            {
                var expected = volume.FileSystem switch
                {
                    "btrfs" or "bcachefs" or "ocfs2" => Clone,
                    "xfs" when Native.TryGetXfsReflink(root.FullName, out var reflink) && reflink => Clone,
                    _ => VolumeFeatures.None
                };
                if (volume.FileSystem == "btrfs" && Btrfs.TryProbe(root.FullName, out var info))
                {
                    expected |= VolumeFeatures.TreeSnapshot | VolumeFeatures.ChangeStamp;
                    if (info.CanTreeSearch) expected |= VolumeFeatures.ChangeJournal;
                }
                Check(volume.Features == expected, "Linux probe matrix");
            }
            if (OperatingSystem.IsMacOS())
                Check(volume.Features == (string.Equals(volume.FileSystem, "apfs", StringComparison.OrdinalIgnoreCase) &&
                    volume.ClusterBytes > 0 && volume.VolumeId != null ? VolumeFeatures.FileClone : VolumeFeatures.None),
                    "macOS whole-file matrix");
        }

        // Exercise classification on every CI host without implying that clonefile was tested there.
        var apfs = Trees.DarwinCapabilities(4096, "APFS", "/Volumes/data", "/dev/disk1s2");
        Check(apfs.Features == VolumeFeatures.FileClone && !apfs.SupportsUsn && !apfs.SupportsVerifiedRangeReuse &&
            Trees.ClusterForPair(apfs, apfs, CloneMode.Auto, range: true) == 0, "APFS does not imply recursive or range clone support");
        Check(Trees.DarwinCapabilities(0, "apfs", "/", "/dev/disk1s2").Features == VolumeFeatures.None &&
            Trees.DarwinCapabilities(4096, "apfs", "", "").Features == VolumeFeatures.None &&
            Trees.DarwinCapabilities(4096, "hfs", "/", "/dev/disk1s2").Features == VolumeFeatures.None,
            "missing identity, unknown block size or non-APFS disables Darwin cloning");
        Reject(() => { using var unavailable = new ChangeJournal(apfs); });

        // A filesystem name or advertised bits cannot authorize USN or skip Store readback.
        var alleged = new VolumeCapabilities("ReFS", "self-reported", 4096, true, null, null) { Features = Clone | Journal };
        Check(!alleged.SupportsUsn && !alleged.SupportsVerifiedRangeReuse, "untrusted flags do not grant fast-path proofs");
        Reject(() => { using var unavailable = new ChangeJournal(alleged); });
        Check(!(alleged with { Features = VolumeFeatures.ChangeStamp }).SupportsBlockCloning &&
            !(alleged with { SupportsBlockCloning = false }).Has(VolumeFeatures.RangeClone), "legacy API follows feature bits");
        var other = alleged with { VolumeId = "other" };
        Check(Trees.ClusterForPair(alleged, other, CloneMode.Auto) == 0 &&
            Trees.ClusterForPair(alleged, alleged with { VolumeId = null }, CloneMode.Auto) == 0 &&
            Trees.ClusterForPair(alleged, alleged with { ClusterBytes = 8192 }, CloneMode.Auto) == 0 &&
            Trees.ClusterForPair(alleged, alleged, CloneMode.PhysicalCopy) == 0, "cross-volume, missing identity, geometry and physical fallback");
        Reject(() => Trees.ClusterForPair(alleged, other, CloneMode.RequireBlockClone));
        var fileOnly = alleged with { Features = VolumeFeatures.FileClone };
        Check(Trees.ClusterForPair(alleged, fileOnly, CloneMode.Auto) == 4096 &&
            Trees.ClusterForPair(alleged, fileOnly, CloneMode.Auto, range: true) == 0, "both endpoints must support range clones");

        var bytes = new byte[checked((int)Math.Max(65536, volume.ClusterBytes) * 2 + 37)];
        new Random(155).NextBytes(bytes);
        var source = root.CreateSubdirectory("feature-source");
        string file = Path.Combine(source.FullName, "payload"), fast = Path.Combine(root.FullName, "feature-auto"),
            slow = Path.Combine(root.FullName, "feature-physical");
        File.WriteAllBytes(file, bytes);
        var auto = Trees.CloneDirectory(source.FullName, fast);
        var copied = Trees.CloneDirectory(source.FullName, slow, new() { Mode = CloneMode.PhysicalCopy });
        Check(copied.CopiedBytes == bytes.Length && !copied.UsedBlockCloning &&
            auto.ClonedBytes + auto.CopiedBytes == bytes.Length && (!auto.UsedBlockCloning || volume.SupportsBlockCloning) &&
            File.ReadAllBytes(Path.Combine(fast, "payload")).SequenceEqual(bytes) &&
            File.ReadAllBytes(Path.Combine(slow, "payload")).SequenceEqual(bytes), "automatic and forced copy agree byte for byte");
        if (!volume.SupportsBlockCloning && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
        {
            // Simulate a stale positive result at the boundary between selecting a tree and
            // copying its first entry. A failed native call must replace the whole destination.
            using var worker = new Trees.ManifestCopyWorker(4096, new());
            string stale = Path.Combine(root.FullName, "feature-stale");
            worker.Copy(file, stale, new("payload", EntryKind.File, bytes.Length, File.GetLastWriteTimeUtc(file).Ticks),
                File.GetAttributes(file), default);
            Check(File.ReadAllBytes(stale).SequenceEqual(bytes), "optimistic probe preserves all bytes");
        }
        if (volume.Has(VolumeFeatures.RangeClone)) CheckRange(root, file, bytes, checked((int)volume.ClusterBytes));
        CheckTracking(root, source, volume);
        Console.WriteLine($"PASS volume features {volume.FileSystem} ({volume.Features})");
    }

    private static void CheckRange(DirectoryInfo root, string file, byte[] bytes, int unit)
    {
        string path = Path.Combine(root.FullName, "feature-span");
        using var input = File.OpenHandle(file);
        using var output = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite);
        var expected = new byte[bytes.Length];
        Array.Fill(expected, (byte)0xa5);
        RandomAccess.Write(output, expected, 0);
        int fallbacks = 0;
        bool cloned = Trees.TryCloneSpliceRange(new(), input, output, unit, 0, unit, bytes.Length, false,
            file, path, ref fallbacks, default);
        if (!cloned) RandomAccess.Write(output, bytes.AsSpan(unit, unit), 0);
        bytes.AsSpan(unit, unit).CopyTo(expected);
        var actual = new byte[bytes.Length];
        int read = 0;
        while (read < actual.Length)
        {
            int n = RandomAccess.Read(output, actual.AsSpan(read), read);
            if (n == 0) throw new EndOfStreamException();
            read += n;
        }
        Check(actual.SequenceEqual(expected) && RandomAccess.GetLength(output) == expected.Length, "range offsets and untouched suffix");
    }

    private static void CheckTracking(DirectoryInfo root, DirectoryInfo source, VolumeCapabilities volume)
    {
        string path = Path.Combine(root.FullName, "feature-mirror");
        int opens = 0;
        bool lost = false;
        var tracker = new SyncTracker
        {
            OpenChanges = (caps, names) =>
            {
                // After baseline and the next dirty read, lose access while taking the new cursor.
                if (++opens == 3)
                {
                    lost = true;
                    throw new UnauthorizedAccessException("Injected closing window failure.");
                }
                return Trees.OpenChangeSource(caps, names);
            }
        };
        var options = new CloneOptions { Tracker = tracker, CollectTimings = true };
        string from = Path.Combine(source.FullName, "small"), to = Path.Combine(path, "small");
        File.WriteAllText(from, "before");
        Trees.SyncDirectory(source.FullName, path, options);
        bool indexed = tracker.Cursor != null;
        File.WriteAllText(to, "broken");
        File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
        var result = Trees.SyncDirectory(source.FullName, path, options);
        Check(File.ReadAllBytes(from).SequenceEqual(File.ReadAllBytes(to)), "metadata-preserving rewrite repaired");
        if (!volume.SupportsUsn) Check(opens == 0 && result.Tracking is { Incremental: false, FallbackReason: not null }, "verified scan without journal");
        if (indexed)
        {
            Check(lost && tracker.Cursor == null && result.Tracking is { Incremental: false, FallbackReason: not null } &&
                result.Timings is { BytesCompared: > 65536 }, "lost closing permission rechecks even the untouched payload");
            Trees.SyncDirectory(source.FullName, path, options);
            Check(tracker.Cursor != null, "restored permissions allow a fresh baseline");
        }
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (NotSupportedException) { return; }
        throw new InvalidOperationException("Expected an unsupported volume or operation.");
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("Volume feature check failed: " + name);
    }
}
