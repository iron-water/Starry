using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuReFS.Store;

public sealed partial class WarmPool
{
    // The signed document contains identities only. Never deserialize a path, index or payload
    // from the private directory. A fresh, verified generation supplies the canonical slot order.
    internal sealed record RestartTree(Guid Root, byte[] Ids);
    internal sealed record RestartDocument(int Version, Guid Store, Guid Parent, Guid Pool, string Branch,
        GenerationId Head, Guid HeadFile, string Policy, string RootHash, UsnCursor Cursor, RestartTree[] Trees);
    private const int MaxRestartBytes = 32 << 20;

    private static void CheckInventory(PoolRestartKey owner, string root, IEnumerable<RestartTree> trees)
    {
        var expected = trees.Select(t => t.Root).ToHashSet();
        DirectoryIdentities.Visit(root, entry =>
        {
            if (!entry.Directory || entry.Id is not Guid id || !expected.Remove(id) || entry.Name != owner.EntryName(id))
                throw new InvalidDataException("Unexpected item in the private pool.");
        }, default, rejectLinks: true);
        if (expected.Count != 0) throw new InvalidDataException("Missing private pool entry.");
    }

    private void SaveRestart(PoolRestartKey owner)
    {
        using var access = store.Enter();
        CheckRestartRoot(owner);
        var head = store.Head(branch);
        var headFile = store.RestartHeadFile(branch);
        using var journal = store.Options.OpenJournal(poolRoot!);
        var trees = new List<RestartTree>();
        string? digest = null;
        long total = 0;
        foreach (var entry in ready)
        {
            var index = entry.Index;
            if (entry.Baseline != head || entry.Recycled is not { } proof || proof.Basis.Id != head ||
                proof.Basis.PolicyVersion != store.Options.PolicyVersion || proof.Basis.Cursor is not UsnCursor since ||
                !ReferenceEquals(index, proof.Index) || index.Ambiguous || index.LinkCount != 0 ||
                index.Items.Count != index.Names.Count || (total += 16L * index.Items.Count) > MaxRestartBytes / 2)
                throw new InvalidDataException("Incomplete private pool proof.");
            CheckEntry(owner, entry.Path, proof.RootId);
            VerifyWindow(journal, since, proof.RootId, index);
            var tree = index.Tree();
            digest ??= tree.RootHash;
            if (digest != tree.RootHash) throw new InvalidDataException("Inconsistent idle baselines.");
            // Commit may have rebound individual files since the last lease's PendingIds vector.
            // Rebuild from the current verified index, in the exact order BindIdentities expects.
            var ids = new byte[checked(16 * tree.Entries.Count)];
            for (int i = 0; i < tree.Entries.Count; i++)
            {
                var item = tree.Entries[i];
                if (item.FileId is not Guid id || id == Guid.Empty || id == proof.RootId ||
                    !index.Names.TryGetValue(id, out var path) || path != item.RelativePath)
                    throw new InvalidDataException("Incomplete idle identity vector.");
                id.TryWriteBytes(ids.AsSpan(i * 16));
            }
            trees.Add(new(proof.RootId, ids));
        }
        CheckInventory(owner, poolRoot!, trees);
        if (trees.Count == 0 || store.Head(branch) != head || store.RestartHeadFile(branch) != headFile)
            throw new InvalidDataException("Stale pool head.");
        var document = new RestartDocument(1, owner.Store, owner.Parent, owner.Pool, branch, head, headFile,
            store.Options.PolicyVersion, digest!, journal.Cursor, trees.ToArray());
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(document, StoreJsonContext.Default.RestartDocument);
        if (body.Length > MaxRestartBytes - 32) throw new InvalidDataException("Restart proof exceeds its budget.");
        byte[] signingKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            byte[] signed = new byte[32 + body.Length];
            HMACSHA256.HashData(signingKey, body, signed.AsSpan(0, 32));
            body.CopyTo(signed, 32);
            CheckRestartRoot(owner);
            PoolRestartKey.WriteFile(RestartStatePath, signed);
            // Commit last. An interrupted write or an old copy of the state cannot issue a ticket.
            (owner with { SigningKey = signingKey, StateId = PoolRestartKey.FileId(RestartStatePath) }).Save(restartProfile!);
        }
        finally { CryptographicOperations.ZeroMemory(signingKey); }
    }

    private List<WarmEntry> RestoreRestart(PoolRestartKey owner, string root, byte[] signed)
    {
        if (owner.SigningKey == null || signed.Length <= 32 || !CryptographicOperations.FixedTimeEquals(
            signed.AsSpan(0, 32), HMACSHA256.HashData(owner.SigningKey, signed.AsSpan(32))))
            throw new InvalidDataException("Invalid restart signature.");
        var saved = JsonSerializer.Deserialize(signed.AsSpan(32), StoreJsonContext.Default.RestartDocument);
        using var access = store.Enter();
        if (saved is not { Version: 1, Trees.Length: > 0 } || saved.Store != owner.Store ||
            saved.Parent != owner.Parent || saved.Pool != owner.Pool || saved.Branch != branch ||
            saved.Head != store.Head(branch) || saved.HeadFile != store.RestartHeadFile(branch) ||
            saved.Policy != store.Options.PolicyVersion ||
            saved.Trees.Length > options.Capacity)
            throw new InvalidDataException("Stale restart record.");

        var result = new List<WarmEntry>(saved.Trees.Length);
        var seen = new HashSet<Guid>();
        using var journal = store.Options.OpenJournal(root);
        foreach (var tree in saved.Trees)
        {
            if (tree == null || tree.Ids == null || !seen.Add(tree.Root)) throw new InvalidDataException("Invalid idle entry.");
            string path = Path.Combine(root, owner.EntryName(tree.Root));
            CheckEntry(owner, path, tree.Root);
            var (tip, index) = store.AcquireIndex(saved.Head, forFork: true);
            if (tip.Id != saved.Head || tip.PolicyVersion != saved.Policy || index.LinkCount != 0 ||
                index.Tree().RootHash != saved.RootHash || !index.BindIdentities(tree.Ids, tree.Root))
                throw new InvalidDataException("Idle generation or identity vector mismatch.");
            VerifyWindow(journal, saved.Cursor, tree.Root, index, owner.Pool, saved.HeadFile, owner.StateId);
            CheckEntry(owner, path, tree.Root);
            index.PendingIds = tree.Ids;
            // Bind() still verifies every record after this frozen horizon, including the rent.
            var basis = tip with { RootId = tree.Root, Cursor = journal.Cursor, Fork = null };
            var proof = new RecycleProof(basis, index, store.Options);
            result.Add(new WarmEntry(path, tip.Id, index, null, proof, NextEpoch()));
        }
        CheckRestartRoot(owner);
        CheckInventory(owner, root, saved.Trees);
        if (store.Head(branch) != saved.Head || store.RestartHeadFile(branch) != saved.HeadFile)
            throw new InvalidDataException("Head changed during restart.");
        return result;
    }

    internal void VerifyWindow(ChangeJournal journal, UsnCursor since, Guid root, DirectoryIndex index,
        Guid? pool = null, Guid? pointer = null, Guid? state = null)
    {
        // Read checks VolumeId, JournalId, MaximumSize, oldest retained USN and the frozen upper
        // bound, and fails on incomplete V3 pages or scan overflow. At rest even a rename of the
        // root is forbidden. Ordinary in-process handoff permits that operation for its own move.
        if (since.JournalId == 0 || since.NextUsn < 0 || since.MaximumSize == 0 || string.IsNullOrEmpty(since.VolumeId))
            throw new InvalidDataException("Missing pool journal horizon.");
        bool sawCreation = false;
        journal.Read(since, (change, _) =>
        {
            // The atomically published state was created after the frozen cursor. Requiring its
            // exact ID in the window also detects a reset that reused the ID, size and USN range.
            if (change.FileId == state && (change.Reason & 0x100) != 0) sawCreation = true;
            if (change.FileId == root || change.ParentId == root || change.FileId == pointer ||
                change.FileId == pool || change.ParentId == pool ||
                index.Names.ContainsKey(change.FileId) || index.Names.ContainsKey(change.ParentId))
                throw new InvalidDataException("Private tree changed while idle.");
        }, default, store.Options.JournalScanLimit);
        if (state != null && !sawCreation) throw new InvalidDataException("Restart record missing from the journal.");
    }
}
