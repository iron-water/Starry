namespace Starry.Store;

public sealed partial class SnapshotStore
{
    private byte[] WriteManifest(string path, Revision revision, CancellationToken ct = default, long? entryCount = null) =>
        WriteManifestCore(path, revision, ct, entryCount, null);

    private byte[] WriteManifestCore(string path, Revision revision, CancellationToken ct, long? entryCount, DirectoryIndex? liveIndex)
    {
        byte[] digest;
        var temp = path + ".pending";
        if (File.Exists(temp)) Trees.DeleteSingleEntry(temp, false);
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                digest = WritePages(output, revision, ct, entryCount, liveIndex);
                output.Flush(true);
            }
            File.SetAttributes(temp, File.GetAttributes(temp) | FileAttributes.ReadOnly);
            if (File.Exists(path)) File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            File.Move(temp, path, true);
            return digest;
        }
        finally
        {
            if (File.Exists(temp)) Trees.DeleteSingleEntry(temp, false);
            if (File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        }
    }

    internal void EnsureAvailable(GenerationId id)
    {
        if (File.Exists(ExpiredPath(id))) throw new InvalidOperationException($"Generation {id} has only metadata. Its data was reclaimed.");
    }

    internal DirectoryIndex LoadAvailable(GenerationId id) => LoadIndex(id, requireAvailable: true, out _);

    /// <summary>Reads ancestry and availability even when only the manifest is retained.</summary>
    public RevisionInfo GetRevision(GenerationId id)
    {
        using var access = Enter();
        return Info(ReadRevision(id));
    }

    private RevisionInfo Info(Revision r) => new(r.Id, r.StorageParent, r.Depth, Array.AsReadOnly(r.LogicalParents),
        r.CreatedUtc, r.HistoryTruncated, File.Exists(ExpiredPath(r.Id))) { Commit = r.Commit };

    /// <summary>Returns the unique best common ancestor. Incomplete, unrelated or ambiguous histories fail closed.</summary>
    public GenerationId FindMergeBase(GenerationId ours, GenerationId theirs, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        return MergeBase(ours, theirs, ct);
    }

    private sealed class UnknownMergeBaseException(string message, Exception? cause = null)
        : InvalidOperationException(message, cause);

    private GenerationId MergeBase(GenerationId ours, GenerationId theirs, CancellationToken ct)
    {
        // Ancestry is authenticated by the root. Decoding updates here would scan every
        // file at each compacted root, including the initial generation.
        var nodes = new Dictionary<GenerationId, Revision>();
        HashSet<GenerationId> Ancestors(GenerationId tip)
        {
            var found = new HashSet<GenerationId>();
            var todo = new Stack<GenerationId>();
            todo.Push(tip);
            while (todo.TryPop(out var id))
            {
                ct.ThrowIfCancellationRequested();
                if (!found.Add(id)) continue;
                if (!nodes.TryGetValue(id, out var info))
                {
                    try { nodes.Add(id, info = ReadLocalRoot(id).Header); }
                    catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    { throw new UnknownMergeBaseException("Missing generation in merge history: " + id, ex); }
                }
                foreach (var parent in info.LogicalParents) todo.Push(parent);
            }
            return found;
        }
        var left = Ancestors(ours);
        var right = Ancestors(theirs);
        // A known ancestor is sufficient even if the history behind that ancestor has been cut.
        if (left.Contains(theirs)) return theirs;
        if (right.Contains(ours)) return ours;
        left.IntersectWith(right);
        if (nodes.Values.Any(n => n.HistoryTruncated && !left.Contains(n.Id)))
            throw new UnknownMergeBaseException("Merge base is unknown because history was truncated.");
        // Every parent of a common node is itself common. Discard only those dominated candidates.
        var best = new HashSet<GenerationId>(left);
        foreach (var common in left) best.ExceptWith(nodes[common].LogicalParents);
        return best.Count switch
        {
            1 => best.First(),
            0 => throw new UnknownMergeBaseException("No common ancestor in the version graph."),
            _ => throw new UnknownMergeBaseException("Multiple best merge bases.")
        };
    }
}
