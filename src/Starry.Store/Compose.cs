namespace Starry.Store;

public enum ComposeStatus { Composed, Conflicted, BaseUnknown }
public sealed record ComposeConflict(GenerationId Candidate, string Path);
public sealed record StateComposeResult(ComposeStatus Status, GenerationId? Head, StateId? State,
    IReadOnlyList<ComposeConflict> Conflicts);

public sealed partial class SnapshotStore
{
    /// <summary>Compose in order without changing any ref. Each step derives its own unique common
    /// ancestor from the current result and the incoming generation. Only a complete result has a head.
    /// As with any detached generation, pin the result before retention or install it with TryUpdateRef.</summary>
    public StateComposeResult Compose(GenerationId target, IReadOnlyList<GenerationId> candidates,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        using var access = Enter(ct);
        try
        {
            var head = MergeRoot(target, ct);
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (head.Header.Id == candidate) continue;
                var incoming = MergeRoot(candidate, ct);
                var step = MergePair(head, incoming, MergeRules.AutoText, ct, compose: true);
                if (!step.Published)
                    return new(ComposeStatus.Conflicted, null, null, step.Plan!.Entries
                        .Where(e => e.Strategy == MergeStrategy.Conflict)
                        .Select(e => new ComposeConflict(candidate, e.RelativePath)).ToArray());
                if (step.Head != head.Header.Id) head = step.Head == candidate ? incoming : ReadRoot(step.Head, ct);
            }
            return new(ComposeStatus.Composed, head.Header.Id, new StateId(head.TreeHash), []);
        }
        catch (UnknownMergeBaseException) { return new(ComposeStatus.BaseUnknown, null, null, []); }
    }

    private PageRoot MergeRoot(GenerationId id, CancellationToken ct)
    {
        if (File.Exists(ExpiredPath(id))) throw new UnknownMergeBaseException("Generation data was reclaimed: " + id);
        PageRoot root;
        try { root = ReadRoot(id, ct); }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { throw new UnknownMergeBaseException("Missing generation in merge history: " + id, ex); }
        if (root.Header.PolicyVersion != Options.PolicyVersion)
            throw new InvalidOperationException("Path policy changed. Recapture the tree first.");
        return root;
    }

    private GenerationId MergeBase(PageRoot left, PageRoot right, CancellationToken ct)
    {
        var ours = left.Header.Id;
        var theirs = right.Header.Id;
        if (ours == theirs || right.Header.LogicalParents.Contains(ours)) return ours;
        if (left.Header.LogicalParents.Contains(theirs)) return theirs;
        return MergeBase(ours, theirs, ct);
    }

    private PublishResult MergePair(PageRoot left, PageRoot right, MergeRules rules, CancellationToken ct, bool compose = false)
    {
        var ours = left.Header.Id;
        var theirs = right.Header.Id;
        var baseline = MergeBase(left, right, ct);
        if (baseline == theirs) return new(true, ours);
        if (baseline == ours && (compose || rules.Count == 0))
        {
            if (right.FileCount > Options.MaxFiles || right.LogicalBytes > Options.MaxLogicalBytes)
                throw new NotSupportedException("Merged tree exceeds configured store limits.");
            return new(true, theirs);
        }
        if (compose && File.Exists(ExpiredPath(baseline)))
            throw new UnknownMergeBaseException("The merge base was reclaimed.");
        var input = PlanDelta(baseline, left, right, rules, ct);
        if (input.Plan.HasConflicts && (!compose || input.Plan.ContentMergeCount == 0)) return new(false, ours, input.Plan);
        var id = GenerationId.New();
        var rejected = BuildMerge(id, left, theirs, input, rules, ct, collectConflicts: compose);
        return rejected == null ? new(true, id, input.Plan) : new(false, ours, rejected);
    }

    private sealed record MergeInputSet(DirectoryIndex Original, DirectoryIndex Ours, DirectoryIndex Theirs,
        Dictionary<string, Item> Before, MergePlan Plan);

    private MergeInputSet PlanDelta(GenerationId baseline, PageRoot left, PageRoot right, MergeRules rules,
        CancellationToken ct, bool normalizeMoves = true)
    {
        var ancestor = baseline == left.Header.Id ? left : baseline == right.Header.Id ? right : ReadRoot(baseline, ct);
        var names = DiffLogicalDelta(ancestor, left, ct).Names;
        names.UnionWith(DiffLogicalDelta(ancestor, right, ct).Names);
        // A delete or replacement of an ancestor must conflict with an insertion below it. Keep
        // the parent chain in the sparse view, without enumerating siblings in any of the trees.
        foreach (string name in names.ToArray())
            for (var p = Path.GetDirectoryName(name); !string.IsNullOrEmpty(p) && names.Add(p); p = Path.GetDirectoryName(p)) { }
        var original = Slice(ancestor);
        var ours = Slice(left);
        var theirs = Slice(right);
        // PlanNames normalizes moves in all three slices. Save the actual destination names so
        // the persisted delta removes the old locations, including additions that followed a move.
        var before = new Dictionary<string, Item>(ours.Items, Trees.PathComparer);
        var plan = normalizeMoves ? PlanNames(original, ours, theirs, rules, ct)
            : MergePlanner.PlanEntries(original.Items.Values, ours.Items.Values, theirs.Items.Values, rules);
        plan = GuardMerge(plan, rules, original, ours, theirs, File.Exists(ExpiredPath(baseline)), ct);
        return new(original, ours, theirs, before, plan);

        DirectoryIndex Slice(PageRoot root)
        {
            var index = new DirectoryIndex();
            var leaves = new Dictionary<int, Item[]>();
            foreach (string name in names)
            {
                ct.ThrowIfCancellationRequested();
                if (ReadRow(root, name, leaves, applyForkIds: false) is { } item) index.Set(item.Path, item);
            }
            return index;
        }
    }
}
