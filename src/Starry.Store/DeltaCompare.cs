namespace Starry.Store;

/// <summary>How one generational logical diff was answered.</summary>
public enum GenerationDeltaMode
{
    /// <summary>Both ends were folded to their common storage ancestor, so only the change paths of the two
    /// storage deltas were read. Neither side was replayed into a complete directory index.</summary>
    Delta = 0,
    /// <summary>The query needed a logical comparison across compacted roots or an identity overlay.
    /// <see cref="GenerationDeltaResult.Fallback"/> names the reason.</summary>
    Full = 1
}

/// <summary>Why a query needed more than the update masks of the two storage chains.</summary>
public enum GenerationDeltaFallback
{
    /// <summary>The fold answered; no complete comparison was needed.</summary>
    None = 0,
    /// <summary>The two storage chains share no generation, so no common ancestor bounds the change paths.</summary>
    DisjointStorageChains = 1,
    /// <summary>An endpoint carries a fork identity overlay. Resolve the rebound identities from its page index.</summary>
    ForkIdentityOverlay = 2
}

/// <summary>Bounds for one delta-accelerated logical diff.</summary>
public sealed record GenerationDeltaOptions
{
    /// <summary>Also report snapshot-only entries, exactly like <see cref="SnapshotStore.DiffLogical"/>.
    /// Default false.</summary>
    public bool IncludeSnapshotOnly { get; init; }
}

/// <summary>Outcome of one delta-accelerated logical diff between two generations. The changes are the same
/// list <see cref="SnapshotStore.DiffLogical"/> returns: same entries, names, order and snapshot-only rule.
/// Mode distinguishes a simple fold from directory comparison or fork identity resolution.</summary>
public sealed record GenerationDeltaResult
{
    /// <summary>First generation; its entries are the <see cref="TreeChange.Before"/> side.</summary>
    public required GenerationId From { get; init; }
    /// <summary>Second generation; its entries are the <see cref="TreeChange.After"/> side.</summary>
    public required GenerationId To { get; init; }
    public required IReadOnlyList<TreeChange> Changes { get; init; }
    public required GenerationDeltaMode Mode { get; init; }
    /// <summary><see cref="GenerationDeltaFallback.None"/> exactly when <see cref="Mode"/> is Delta.</summary>
    public required GenerationDeltaFallback Fallback { get; init; }
    /// <summary>Explains the fallback in one sentence; null when the fold answered.</summary>
    public string? FallbackReason { get; init; }
    /// <summary>Deepest generation present on both storage chains, or null when the chains never meet.</summary>
    public GenerationId? CommonAncestor { get; init; }
    /// <summary>Generations folded for <see cref="From"/> down to the common ancestor, excluding that ancestor.
    /// Zero when Mode is Full.</summary>
    public int FromGenerations { get; init; }
    /// <summary>Generations folded for <see cref="To"/> down to the common ancestor, excluding that ancestor.
    /// Zero when Mode is Full.</summary>
    public int ToGenerations { get; init; }
    /// <summary>Distinct names either folded generation changed, including names whose value equals the other
    /// end again afterwards. Zero when Mode is Full.</summary>
    public int FoldedPaths { get; init; }
}

public sealed partial class SnapshotStore
{
    /// <summary>Compare authenticated storage deltas. Resolve only the affected names on each side.
    /// Across compacted roots, equal directory hashes prune subtrees. Physical identities are read
    /// from the endpoints, including fork overlays, and never participate in content equality.</summary>
    public GenerationDeltaResult DiffLogicalDelta(GenerationId from, GenerationId to,
        GenerationDeltaOptions? options = null, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        var left = ReadRoot(from, ct);
        var right = from == to ? left : ReadRoot(to, ct);
        var delta = DiffLogicalDelta(left, right, ct);
        var changes = CompareNamesAt(left, right, delta.Names, options?.IncludeSnapshotOnly == true, withFileIds: true, ct);
        bool disjoint = delta.Common == null;
        bool overlay = left.ForkIdsLength > 0 || right.ForkIdsLength > 0 ||
            left.Header.Fork?.ParentIds != null || right.Header.Fork?.ParentIds != null;
        bool full = disjoint || overlay;
        return new GenerationDeltaResult
        {
            From = from, To = to, Changes = changes.AsReadOnly(), CommonAncestor = delta.Common,
            Mode = full ? GenerationDeltaMode.Full : GenerationDeltaMode.Delta,
            Fallback = disjoint ? GenerationDeltaFallback.DisjointStorageChains :
                overlay ? GenerationDeltaFallback.ForkIdentityOverlay : GenerationDeltaFallback.None,
            FallbackReason = disjoint ? "Disjoint storage chains required comparing directory hashes." :
                overlay ? "Fork identities were resolved from the endpoint indexes." : null,
            FromGenerations = full ? 0 : delta.LeftCount, ToGenerations = full ? 0 : delta.RightCount,
            FoldedPaths = full ? 0 : delta.Names.Count
        };
    }

    private List<TreeChange> CompareNamesAt(PageRoot left, PageRoot right, IEnumerable<string> names,
        bool includeSnapshotOnly, bool withFileIds, CancellationToken ct)
    {
        var changes = new List<TreeChange>();
        var beforeLeaves = new Dictionary<int, Item[]>();
        var afterLeaves = new Dictionary<int, Item[]>();
        using var scan = new PageReader(this);
        var beforeIds = withFileIds ? ReadForkIds(left, scan) : null;
        var afterIds = withFileIds ? ReadForkIds(right, scan) : null;
        foreach (string path in names)
        {
            ct.ThrowIfCancellationRequested();
            var before = ReadRow(left, path, beforeLeaves, withFileIds, beforeIds)?.Entry;
            var after = ReadRow(right, path, afterLeaves, withFileIds, afterIds)?.Entry;
            if (!includeSnapshotOnly && (before?.SnapshotOnly == true || after?.SnapshotOnly == true)) continue;
            if (before == null ? after != null : !before.SameContent(after))
                changes.Add(new(before?.RelativePath ?? after!.RelativePath, before, after));
        }
        changes.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return changes;
    }
}
