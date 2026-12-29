using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Starry.Store;

public sealed partial class SnapshotStore
{
    // The work file is never trusted by metadata. Compare every byte via its ordered Merkle leaves.
    // Only a sealed, verified immutable owner can supply the clean prefix of the new generation.
    private string StageDelta(PendingFile file, FileStream input, string stage, uint cluster,
        FileMeter? scan, CancellationToken ct)
    {
        long length = file.Info.Length;
        var source = input.SafeFileHandle;
        long start = scan == null ? 0 : Stopwatch.GetTimestamp();
        byte[] current = PayloadHash.Leaves(source, length, ct);
        string digest = PayloadHash.Root(current, length);
        scan?.Hashed(start, length);
        if (SamePayload(file.Prior) || SamePayload(file.Old)) return digest;
        bool SamePayload(Item? other) => other?.Entry.Length == length && other.Entry.Sha256 == digest;

        var previous = file.Prior!;
        long oldLength = previous.Entry.Length;
        using var meter = Measure(StorePhase.Save);
        using var owner = OpenOwner(previous);
        var old = owner.SafeFileHandle;
        long auth = meter == null ? 0 : Stopwatch.GetTimestamp();
        var prior = AuthenticatedLeaves(previous, owner, ct, out long hashed);
        meter?.Hashed(auth, hashed);
        var stamp = Trees.TryReadFileVersion(old);
        string relative = Trees.CheckedRelative(file.Path);
        string path = Path.Combine(stage, "files", relative);
        Trees.PrivateDirectory(Path.GetDirectoryName(path)!);
        start = meter == null ? 0 : Stopwatch.GetTimestamp();
        using var target = Native.CreateNewWrite(Native.LongPath(path), readBack: true);
        Native.SetEndOfFile(target, length);
        long overlap = Math.Min(oldLength, length);
        long cloned = overlap - overlap % cluster;
        int fallbacks = 0;
        if (!TryCloneSpliceRange(old, target, 0, 0, cloned, length, true, previous.Path, file.Path, ref fallbacks, ct))
        {
            cloned = 0;
            Native.SetEndOfFile(target, length);
        }
        long copied = 0;
        const int block = PayloadHash.Block;
        int unit = checked((int)cluster);
        byte[] desired = ArrayPool<byte>.Shared.Rent(block), original = ArrayPool<byte>.Shared.Rent(block);
        try
        {
            var dirtyLeaves = new List<int>();
            for (int index = 0; index < current.Length / SHA256.HashSizeInBytes; index++)
            {
                long offset = (long)index * block;
                int count = (int)Math.Min(block, length - offset);
                if (!Keep(index * SHA256.HashSizeInBytes, offset, count)) dirtyLeaves.Add(index);
            }
            int runEnd = 0;
            bool replaceRun = false;
            for (int i = 0; i < dirtyLeaves.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                long offset = (long)dirtyLeaves[i] * block;
                int count = (int)Math.Min(block, length - offset);
                if (i == runEnd)
                {
                    runEnd++;
                    while (runEnd < dirtyLeaves.Count && dirtyLeaves[runEnd] == dirtyLeaves[runEnd - 1] + 1) runEnd++;
                    // Dense edits (including a shifted suffix) are already present in the work file.
                    // Preserve the original mapping elsewhere and authenticate EVERY copied leaf below.
                    long end = Math.Min(length, (dirtyLeaves[runEnd - 1] + 1L) * block);
                    long span = end - end % unit - offset;
                    replaceRun = span >= 8L * block && cloned > 0;
                    if (replaceRun && TryCloneSpliceRange(source, target, offset, offset, span, length, false,
                        file.Path, file.Path, ref fallbacks, ct))
                    {
                        int tail = (int)(end % unit);
                        if (tail != 0)
                        {
                            PayloadHash.ReadExactly(source, desired.AsSpan(0, tail), end - tail);
                            RandomAccess.Write(target, desired.AsSpan(0, tail), end - tail);
                            copied += tail;
                        }
                        i = runEnd - 1;
                        continue;
                    }
                }
                PayloadHash.ReadExactly(source, desired.AsSpan(0, count), offset);
                // A rejected multi-extent clone may already have changed part of this run.
                int aligned = replaceRun ? 0 : (int)Math.Clamp(cloned - offset, 0, count);
                if (aligned != 0) PayloadHash.ReadExactly(old, original.AsSpan(0, aligned), offset);
                // Coalesce adjacent changes. The final partial cluster is always written explicitly.
                int from = -1;
                for (int j = 0; j < count; j += unit)
                {
                    bool dirty = j >= aligned || !desired.AsSpan(j, unit).SequenceEqual(original.AsSpan(j, unit));
                    if (dirty && from < 0) from = j;
                    if (from < 0 || dirty && j + unit < count) continue;
                    int n = (dirty ? count : j) - from;
                    RandomAccess.Write(target, desired.AsSpan(from, n), offset + from);
                    copied += n;
                    from = -1;
                }
            }
            Native.FlushPayload(target);
            meter?.Copied(start, new(1, 0, 0, length - copied, copied, fallbacks));
            start = meter == null ? 0 : Stopwatch.GetTimestamp();
            if (RandomAccess.GetLength(source) != length || RandomAccess.GetLength(target) != length ||
                RandomAccess.GetLength(old) != oldLength || stamp.HasValue && Trees.TryReadFileVersion(old) != stamp)
                throw new IOException("Capture source changed during staging: " + relative);
            long verified = 0;
            ForRecipeLeaves(dirtyLeaves.Count, Options.CloneOptions.MaxParallelism, ct, i =>
            {
                int index = dirtyLeaves[i];
                long offset = (long)index * block;
                int count = (int)Math.Min(block, length - offset);
                ct.ThrowIfCancellationRequested();
                var buffer = i == 0 ? original : ArrayPool<byte>.Shared.Rent(block);
                try
                {
                    Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
                    PayloadHash.ReadExactly(target, buffer.AsSpan(0, count), offset);
                    SHA256.HashData(buffer.AsSpan(0, count), hash);
                    if (!hash.SequenceEqual(current.AsSpan(index * hash.Length, hash.Length)))
                        throw new InvalidDataException("Staged leaf does not match work file: " + relative);
                    Interlocked.Add(ref verified, count);
                }
                finally { if (i != 0) ArrayPool<byte>.Shared.Return(buffer); }
            });
            meter?.Hashed(start, verified);
        }
        finally { ArrayPool<byte>.Shared.Return(desired); ArrayPool<byte>.Shared.Return(original); }
        var flags = (File.GetAttributes(target) & ~FileAttributes.Normal) | FileAttributes.ReadOnly;
        Native.SetLastWriteTime(target, new DateTime(file.Info.UtcTicks, DateTimeKind.Utc).ToFileTimeUtc(), flags);
        PayloadHash.Save(stage, relative, length, current, target);
        return digest;

        bool Keep(int i, long offset, int count) => offset + count <= cloned &&
            count == Math.Min(block, oldLength - offset) && current.AsSpan(i, 32).SequenceEqual(prior.AsSpan(i, 32));
    }
}
