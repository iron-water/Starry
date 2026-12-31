namespace Starry.Store;

public sealed partial class SnapshotStore
{
    private sealed record DeltaNames(HashSet<string> Names, GenerationId? Common, int LeftCount, int RightCount);

    // ReadRoot has authenticated the storage chains. The shared suffix contains no changed
    // paths, even when its last manifest holds every entry in a very large initial import.
    private DeltaNames DiffLogicalDelta(PageRoot left, PageRoot right, CancellationToken ct)
    {
        var names = new HashSet<string>(Trees.PathComparer);
        int a = left.Chain.Length, b = right.Chain.Length;
        while (a > 0 && b > 0 && left.Chain[a - 1].Id == right.Chain[b - 1].Id) { a--; b--; }
        using var scan = new PageReader(this);
        if (a == left.Chain.Length)
        {
            // Compaction severs storage parentage while preserving the logical DAG. Compare
            // immediate children only in directories whose authenticated digest differs.
            if (left.TreeHash != right.TreeHash) CompareDirectories();
            return new(names, null, 0, 0);
        }
        Fold(left, a);
        Fold(right, b);
        return new(names, left.Chain[a].Id, a, b);

        void Fold(PageRoot tip, int count)
        {
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var root = i == 0 ? tip : ReadLocalRoot(tip.Chain[i].Id);
                var local = ReadRows(root, scan, includeInherited: false, null, ct);
                foreach (var item in local.Updates) names.Add(item.Path);
                names.UnionWith(local.Removed);
            }
        }

        void CompareDirectories()
        {
            var before = ReadDirHashes(left, scan);
            var after = ReadDirHashes(right, scan);
            foreach (string dir in before.Keys.Union(after.Keys, Trees.PathComparer))
            {
                ct.ThrowIfCancellationRequested();
                bool was = before.TryGetValue(dir, out var oldHash);
                bool now = after.TryGetValue(dir, out var newHash);
                if (was && now && oldHash.AsSpan().SequenceEqual(newHash)) continue;
                var children = was ? CollectDirectChildren(left.Pages, dir, null, ct, scan)
                    .ToDictionary(e => e.RelativePath, Trees.PathComparer) : new(Trees.PathComparer);
                if (now)
                {
                    foreach (var child in CollectDirectChildren(right.Pages, dir, null, ct, scan))
                    {
                        if (!children.Remove(child.RelativePath, out var old) || !old.SameContent(child))
                            names.Add(child.RelativePath);
                    }
                }
                names.UnionWith(children.Keys);
            }
        }
    }
}
