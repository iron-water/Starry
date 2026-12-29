using System.Diagnostics;

namespace Starry.Store;

public sealed partial class SnapshotStore
{
    private uint CrossLineageCluster(string root, ContentStore pool)
    {
        // Only borrow data extents. In particular, never use a metadata-copying clonefile
        // to move ACLs, xattrs or ownership from an unrelated import into a generation.
        if (Options.CloneOptions.Mode == CloneMode.PhysicalCopy ||
            !OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return 0;
        string target = Path.Combine(Root, "generations");
        uint cluster = Trees.ClusterForTree(root, target, CloneMode.Auto);
        return cluster != 0 && pool.CloneCluster(target) == cluster ? cluster : 0;
    }

    private sealed partial class ParallelCapture
    {
        // After policy, aliases and quotas are final, stage only new physical owners. Never
        // substitute the cache's hash, name, mode or identity in the revision or the live index.
        internal long ShareContent(string root, Revision revision, uint cluster, CancellationToken ct)
        {
            var options = store.FileOptions;
            long minimum = Math.Max((long)cluster, options.SmallFileBytes);
            bool Eligible(Item item) => item.Owner == revision.Id && item.OwnerPath == null &&
                item.Entry.Length >= minimum && (item.Attributes & (FileAttributes.SparseFile | FileAttributes.Encrypted)) == 0 &&
                (!OperatingSystem.IsWindows() || item.Entry.FileId.HasValue);
            if (!revision.Updates.Any(Eligible)) return 0;

            using var meter = store.Measure(StorePhase.Save);
            using var sources = store.Options.CrossLineageStore!.TryOpenCloneSources(ct);
            if (sources == null) return 0;
            string destination = Path.Combine(CreateStage(revision.Id), "files");
            using var copier = new Trees.ManifestCopyWorker(cluster, options);
            using var borrowed = new Trees.ManifestCopyWorker(cluster, options with { Mode = CloneMode.RequireBlockClone });
            var worker = new FileMeter();
            long cloned = 0;
            saved = new(ReferenceEqualityComparer.Instance);
            try
            {
                foreach (var item in revision.Updates)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Eligible(item)) continue;
                    string path = Trees.CheckedRelative(item.Path);
                    string staged = Path.Combine(destination, path);
                    Trees.PrivateDirectory(Path.GetDirectoryName(staged)!);
                    // v3 uses Merkle roots for large files. ContentStore uses flat SHA-256 at
                    // every size. A fresh guarded live read supplies the key for those files.
                    bool large = item.Entry.Length >= PayloadHash.Block;
                    string key = large ? LiveHash(root, item, meter, ct) : item.Entry.Sha256!;
                    if (sources.Reserve(key, item.Entry.Length) is { } blob)
                    {
                        // A hit must not bypass the normal second live-source check. For large
                        // files the verified flat key ties that read to this clone; readback below
                        // independently checks the original v3 digest and seals the leaf table.
                        if (!large && LiveHash(root, item, meter, ct) != key)
                            throw new IOException("Source changed during checkpoint: " + path);
                        long before = worker.ClonedBytes;
                        var cached = item with { Entry = item.Entry with { FileId = null } };
                        if (TryBorrow(cached, key, blob, staged)) cloned += worker.ClonedBytes - before;
                        else SaveFile(root, destination, item, copier, worker, ct);
                    }
                    else
                    {
                        long before = worker.ClonedBytes;
                        SaveFile(root, destination, item, copier, worker, ct);
                        // A successful probe need not imply that this particular file can
                        // be cloned. Do not populate the cache after a physical fallback.
                        if (worker.ClonedBytes != before) sources.Seed(key, staged);
                    }
                    saved.Add(item);
                }
            }
            finally { meter?.AddWorker(worker); }
            return cloned;

            bool TryBorrow(Item cached, string key, string blob, string staged)
            {
                for (int attempt = 0; ; attempt++)
                {
                    if (File.Exists(staged)) throw new IOException("Duplicate staging destination: " + cached.Path);
                    try
                    {
                        _ = CopyAndHash(root, destination, cached, borrowed, worker, ct, cloneSource: blob);
                        return true;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or System.ComponentModel.Win32Exception
                        { NativeErrorCode: 1 or 5 or 17 or 50 or 87 or 347 or 1314 })
                    {
                        // Only our new stage can have an incomplete destination here. Restore
                        // normal source-copy semantics if the cache cannot supply a clone.
                        ct.ThrowIfCancellationRequested();
                        // Errors writing a leaf table belong to the generation itself. Let the
                        // stage owner abort and remove it, never retry over an existing table.
                        if (cached.Entry.Length >= PayloadHash.Block && File.Exists(PayloadHash.Table(DirectoryName!, cached.Path))) throw;
                        if (File.Exists(staged)) Trees.DeleteSingleEntry(staged, false);
                        if (e is not System.ComponentModel.Win32Exception { NativeErrorCode: 347 }) return false;
                        worker.ReferenceLimitFallbacks++;
                        sources.Exhausted(key);
                        if (attempt != 0 || sources.Reserve(key, cached.Entry.Length) is not { } rotated) return false;
                        blob = rotated;
                    }
                }
            }
        }

        private static string LiveHash(string root, Item item, FileMeter? meter, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(root, item.Path);
            if (!OperatingSystem.IsWindows()) Trees.NoLinks(path);
            using var file = OperatingSystem.IsWindows()
                ? new FileStream(Native.OpenStoreFile(Native.LongPath(path)), FileAccess.Read, 1)
                : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            if (OperatingSystem.IsWindows() && item.Entry.FileId is Guid id && Native.TryFileIdentity(file.SafeFileHandle) != id)
                throw new IOException("Source replaced during checkpoint: " + item.Path);
            long start = meter == null ? 0 : Stopwatch.GetTimestamp();
            string key = Trees.HashFile(file, ct, out long bytes, HashBufferSize(item.Entry.Length));
            meter?.Hashed(start, bytes);
            if (bytes != item.Entry.Length) throw new IOException("Source length changed during checkpoint: " + item.Path);
            return key;
        }
    }
}
