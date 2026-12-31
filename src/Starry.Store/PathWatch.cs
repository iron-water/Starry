namespace Starry.Store;

/// <summary>Literal relative files and directory subtrees. The empty directory name or "." selects the root.</summary>
public sealed record PathWatchQuery(IReadOnlyList<string> Files, IReadOnlyList<string> Directories);

public sealed partial class SnapshotStore
{
    /// <summary>Return changed tracked names in ordinal order, once per name. A directory includes
    /// the directory entry itself and all its descendants. Use DiffFile to compare individual lines.</summary>
    public IReadOnlyList<string> ChangedPaths(GenerationId from, GenerationId to, PathWatchQuery query,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.Files);
        ArgumentNullException.ThrowIfNull(query.Directories);
        ct.ThrowIfCancellationRequested();
        var files = new HashSet<string>(Trees.PathComparer);
        var directories = new HashSet<string>(Trees.PathComparer);
        foreach (string file in query.Files) files.Add(Trees.CheckedRelative(file));
        foreach (string directory in query.Directories)
        {
            ArgumentNullException.ThrowIfNull(directory);
            directories.Add(directory is "" or "." ? "" : Trees.CheckedRelative(Path.TrimEndingDirectorySeparator(directory)));
        }
        if (files.Count == 0 && directories.Count == 0) return [];
        using var access = Enter(ct);
        var left = ReadRoot(from, ct);
        var right = from == to ? left : ReadRoot(to, ct);
        if (left.TreeHash == right.TreeHash) return [];
        // Point queries need only the requested leaves. Subtree queries first restrict the fold
        // to watched names. Neither query needs the physical identity vector of a fork.
        bool all = directories.Contains("");
        var paths = directories.Count == 0 ? files.AsEnumerable() : DiffLogicalDelta(left, right, ct).Names.Where(Watched);
        return CompareNamesAt(left, right, paths, includeSnapshotOnly: false, withFileIds: false, ct)
            .Select(change => change.RelativePath).ToArray();

        bool Watched(string path)
        {
            ct.ThrowIfCancellationRequested();
            if (all || files.Contains(path)) return true;
            for (string? current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                if (directories.Contains(current)) return true;
            return false;
        }
    }
}
