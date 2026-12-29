namespace Starry.Store;

public static partial class LocalBackup
{
    /// <summary>
    /// Restore a snapshot into a new, non-existent directory. Every file is streamed through
    /// <see cref="ChunkStore.CopyTo"/> (which verifies chunks, Merkle root and whole-file SHA-256), flushed
    /// and read back through the open handle for an independent length and digest check, gets its recorded
    /// timestamp and attributes, and is published by one directory rename. Before the rename the staged tree
    /// is opened as a <see cref="SnapshotStore"/> and re-planned to prove it is a usable store with no
    /// workspace bindings. A failed restore never leaves a partial destination and never follows links or
    /// manifest paths outside the restored layout. A null <paramref name="snapshotId"/> selects the newest snapshot.
    /// </summary>
    public static LocalBackupRestoreReport Restore(string backupRoot, string? snapshotId, string destination,
        CancellationToken ct = default)
    {
        string root = ExistingRoot(backupRoot);
        string target = Canonical(destination);
        if (Trees.Within(target, root) || Trees.Within(root, target))
            throw new IOException("The restore destination and local backup root must be disjoint.");
        string parent = Path.GetDirectoryName(target) ?? throw new IOException("Cannot restore to a filesystem root.");
        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException("The restore destination must not exist: " + target);
        using var guard = LockRoot(root, ct);
        string id = ResolveSnapshotId(root, snapshotId, ct);
        var manifest = LoadSnapshot(root, id);
        string staging = Path.Combine(parent, "." + Path.GetFileName(target) + ".restore-" + Guid.NewGuid().ToString("N"));
        Trees.PrivateDirectory(staging);
        try
        {
            var chunks = new ChunkStore(Path.Combine(root, ObjectsArea));
            var directories = new HashSet<string>(Trees.PathComparer) { staging };
            long bytes = 0;
            foreach (var entry in manifest.Metadata.Concat(manifest.Files))
            {
                ct.ThrowIfCancellationRequested();
                string file = Path.Combine(staging, entry.Path);
                if (!Trees.Within(file, staging)) throw new InvalidDataException("Restore path escapes the destination: " + entry.Path);
                EnsureParent(staging, entry.Path, directories);
                using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    chunks.CopyTo(entry.Receipt, output, ct);
                    output.Flush(flushToDisk: true);
                    output.Position = 0;
                    string digest = Trees.HashFile(output, ct, out long read);
                    if (read != entry.Receipt.Length || !string.Equals(digest, entry.Receipt.Sha256, StringComparison.Ordinal))
                        throw new InvalidDataException("Restored file verification failed: " + entry.Path);
                }
                ApplyEntry(file, entry);
                bytes = checked(bytes + entry.Receipt.Length);
            }
            ct.ThrowIfCancellationRequested();
            // Reopen the staged tree as a Store: this validates format, heads, pins, reachable manifests
            // and live payloads, and proves no workspace binding points at an original user directory.
            var staged = SnapshotStore.Open(staging);
            string workspaces = Path.Combine(staging, "workspaces");
            if (Directory.Exists(workspaces) && Directory.EnumerateFiles(workspaces, "*", SearchOption.AllDirectories).Any())
                throw new InvalidDataException("Restored store contains workspace bindings.");
            staged.VerifyRestoredPayloads(ct);
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(target) || File.Exists(target))
                throw new IOException("The restore destination appeared during restore: " + target);
            Directory.Move(staging, target);
            return new(id, target, manifest.Metadata.Length, manifest.Files.Length, bytes);
        }
        catch
        {
            try { if (Directory.Exists(staging)) Trees.DeleteDirectory(staging); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void EnsureParent(string staging, string relative, HashSet<string> created)
    {
        int end = relative.LastIndexOf(Path.DirectorySeparatorChar);
        if (end <= 0) return;
        string current = staging;
        foreach (string part in relative[..end].Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (!created.Add(current)) continue;
            Directory.CreateDirectory(current);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Restore path passes through a link: " + current);
        }
    }

    private static void ApplyEntry(string path, LocalBackupEntry entry)
    {
        // Set the timestamp while the fresh file is still writable, then apply the exact exported flags.
        File.SetLastWriteTimeUtc(path, new DateTime(entry.LastWriteUtcTicks, DateTimeKind.Utc));
        File.SetAttributes(path, entry.Attributes & PreservedAttributes);
    }
}

public sealed partial class SnapshotStore
{
    // Chunk receipts authenticate the restored bytes independently of the Store manifests. Check each
    // retained physical owner, including distinct copies of one digest, before publishing the tree.
    internal void VerifyRestoredPayloads(CancellationToken ct)
    {
        using var guard = Enter(ct, exclusive: true);
        var live = Trace(null, ct);
        string workspaces = Path.Combine(Root, "workspaces");
        if (live.Metadata.Any(path => Trees.Within(path, workspaces)))
            throw new InvalidDataException("Restored store contains workspace bindings.");
        foreach (var (path, item) in live.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Entry.Length < PayloadHash.Block)
            {
                VerifyOwner(item, null, ct);
                continue;
            }
            using var file = OpenOwner(item);
            long length = item.Entry.Length;
            var leaves = PayloadHash.Leaves(file.SafeFileHandle, length, ct);
            if (PayloadHash.Root(leaves, length) != item.Entry.Sha256)
                throw new InvalidDataException("Restored payload does not match its manifest: " + path);
            // USNs belong to the restored files. Rebuild only after applying the final timestamps and flags.
            PayloadHash.Save(Generation(item.Owner!.Value), item.SourcePath, length, leaves, file.SafeFileHandle);
        }
    }
}
