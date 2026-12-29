namespace Starry.Store;

public sealed partial class SnapshotStore
{
    /// <summary>Visits matching regular files of an immutable snapshot using the asynchronous overlapped IOCP
    /// cold-batch pipeline (<see cref="Trees.ReadFilesBatch"/>). The generation is pinned for the duration of the
    /// call. By default every file's length and store digest (flat SHA-256 below 1 MiB, Merkle root at or above
    /// 1 MiB) are verified before invoking <paramref name="visit"/>. Callback delivery order may differ from path
    /// order when <see cref="BatchReadOptions.QueueDepth"/> &gt; 1.</summary>
    public void VisitFilesBatch(GenerationId id, Action<TreeEntry, ReadOnlySpan<byte>> visit,
        Func<TreeEntry, bool>? include = null, BatchReadOptions? options = null, bool verifyContents = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(visit);
        using var access = Enter(ct);
        EnsureAvailable(id);
        var items = ReadItems(id, ct);
        var selected = new List<TreeEntry>();
        var paths = new List<string>();
        var checkedDirs = new HashSet<string>(Trees.PathComparer);
        foreach (var item in items.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Entry.Kind != EntryKind.File || include?.Invoke(item.Entry) == false) continue;
            string file = Source(item);
            string? dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir) && checkedDirs.Add(dir)) Trees.NoLinks(dir);
            selected.Add(item.Entry);
            paths.Add(file);
        }
        if (paths.Count == 0) return;

        Trees.ReadFilesBatch(paths, (index, bytes) =>
        {
            var entry = selected[index];
            if (bytes.Length != entry.Length)
                throw new InvalidDataException("Snapshot length mismatch: " + entry.RelativePath);
            if (verifyContents && !string.Equals(ContentDigest(bytes), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Snapshot content mismatch: " + entry.RelativePath);
            visit(entry, bytes);
        }, options, ct);
    }
}
