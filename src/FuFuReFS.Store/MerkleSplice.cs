using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    private byte[] LiteralBlockHashes(byte[] data, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Options.CloneOptions.MaxParallelism == 1 || data.Length < 4 * PayloadHash.Block)
            return PayloadHash.Leaves(data);
        var leaves = new byte[PayloadHash.TableSize(data.Length)];
        ForRecipeLeaves(leaves.Length / SHA256.HashSizeInBytes, Options.CloneOptions.MaxParallelism, ct, i =>
        {
            ct.ThrowIfCancellationRequested();
            int offset = i * PayloadHash.Block;
            SHA256.HashData(data.AsSpan(offset, Math.Min(PayloadHash.Block, data.Length - offset)),
                leaves.AsSpan(i * SHA256.HashSizeInBytes, SHA256.HashSizeInBytes));
        });
        return leaves;
    }

    private static void ForRecipeLeaves(int count, int workers, CancellationToken ct, Action<int> process)
    {
        if (workers == 1 || count < 4)
        {
            for (int i = 0; i < count; i++) process(i);
            return;
        }
        int cursor = -1;
        PayloadHash.RunWorkers(count, workers, ct, _ =>
        {
            int index;
            while ((index = Interlocked.Increment(ref cursor)) < count) process(index);
        });
    }

    private Item WriteMerkleRecipe(string stage, FileStream output, Item item, FileRecipe recipe,
        long writeStart, FileMeter? meter, CancellationToken ct)
    {
        var source = recipe.Source;
        long length = item.Entry.Length, oldLength = source?.Entry.Length ?? 0;
        using var original = source == null ? null : OpenOwner(source);
        var input = original?.SafeFileHandle;
        var target = output.SafeFileHandle;
        long priorHash = meter?.HashTicks ?? 0;
        byte[]? oldLeaves = null;
        if (source != null)
        {
            // Authenticate even removed bytes, and keep this same handle through clone and readback.
            long start = meter == null ? 0 : Stopwatch.GetTimestamp();
            long read;
            if (oldLength >= PayloadHash.Block) oldLeaves = AuthenticatedLeaves(source, original!, ct, out read);
            else
            {
                string digest = PayloadHash.Digest(original!, ct, out read);
                if (read != oldLength || digest != source.Entry.Sha256)
                    throw new InvalidDataException("Damaged splice source: " + source.Path);
                oldLeaves = Convert.FromHexString(digest);
            }
            meter?.Hashed(start, read);
        }

        // Authentication on a cache miss can establish a fresh stamp itself.
        var stamp = input == null ? null : ReFS.TryReadFileVersion(input);
        long overlap = Math.Min(length, oldLength);
        uint cluster = overlap > 0 && overlap >= Options.CloneOptions.SmallFileBytes &&
            (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            ? ReFS.ClusterForTree(Root, stage, Options.CloneOptions.Mode) : 0;
        long cloned = cluster == 0 || PayloadHash.Block % cluster != 0 ? 0 : overlap - overlap % cluster;
        int fallbacks = 0;
        if (cloned > 0 && OperatingSystem.IsWindows() && source!.Attributes.HasFlag(FileAttributes.SparseFile))
            Native.TrySetSparse(target);
        output.SetLength(length);
        // An aligned insertion/deletion changes the logical offsets of the entire suffix.
        // Clone it at the new offset; treating it as a series of overwrites destroys sharing.
        using var reader = OperatingSystem.IsWindows() && input != null && recipe.Pieces.Count > 1
            ? Native.TryParallelRead(input) : null;
        var writer = new MerkleWriter(recipe, length, reader ?? input, oldLeaves, target, (int)cluster, ct);
        bool shifted = cloned > 0 && OperatingSystem.IsWindows() && writer.HasAlignedShift();
        if (shifted)
        {
            long dest = 0;
            foreach (var part in recipe.Pieces)
            {
                ct.ThrowIfCancellationRequested();
                if (part.Length > 0 && part.Input == null && part.Literal == null &&
                    !TryCloneSpliceRange(input!, target, part.Offset, dest, part.Length, length, dest == 0,
                        source!.Path, item.Path, ref fallbacks, ct))
                {
                    shifted = false;
                    cloned = 0;
                    output.SetLength(length);
                    break;
                }
                dest += part.Length;
            }
        }
        if (!shifted && cloned > 0 && !TryCloneSpliceRange(input!, target, 0, 0, cloned, length, true,
            source!.Path, item.Path, ref fallbacks, ct))
        {
            // A failed multi-range clone can leave a mapped prefix. Replace every byte on fallback.
            cloned = 0;
            output.SetLength(length);
        }
        // A successful ReFS clone shares the authenticated source's aligned prefix. The source
        // handle denies writes and deletion, and the new handle stays exclusive until sealed.
        // Other filesystems and partial/failed clone attempts require full readback.
        bool shared = cloned > 0 && OperatingSystem.IsWindows() &&
            ReFS.Probe(stage) is { SupportsBlockCloning: true, FileSystem: var fs, ClusterBytes: var unit } &&
            unit == cluster && string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
        writer.Stage(Options.CloneOptions.MaxParallelism, shifted, cloned);
        output.Flush(false);
        if (shared) Native.FlushPayload(target);
        long copied = writer.Copied;
        meter?.Copied(writeStart + (meter.HashTicks - priorHash), new(1, 0, 0, length - copied, copied, fallbacks));

        long verifyStart = meter == null ? 0 : Stopwatch.GetTimestamp();
        if (input != null && RandomAccess.GetLength(input) != oldLength)
            throw new InvalidDataException("Damaged splice source: " + source!.Path);
        long reread = 0;
        if (stamp != null && stamp != ReFS.TryReadFileVersion(input!))
        {
            shared = false;
            reread = oldLength;
            if (PayloadHash.Digest(original!, ct, out long read) != source!.Entry.Sha256 || read != oldLength)
                throw new InvalidDataException("Changed splice source: " + source!.Path);
        }
        string expected = writer.Verify(shared, out long verified);
        meter?.Hashed(verifyStart, verified + reread);
        if (recipe.LiteralDigest != null && recipe.LiteralDigest != expected)
            throw new InvalidDataException("Transaction input mismatch: " + item.Path);
        ct.ThrowIfCancellationRequested();
        SealRecipe(output, item);
        if (length >= PayloadHash.Block) PayloadHash.Save(stage, item.Path, length, writer.Leaves, target);
        return item with { Entry = item.Entry with { Sha256 = expected } };
    }

    // The output is partitioned by leaf. Each worker owns disjoint offsets in the private file,
    // the expected table and the byte counters. A recipe may be shared by sibling jobs.
    private sealed class MerkleWriter
    {
        private const int Block = PayloadHash.Block, HashSize = SHA256.HashSizeInBytes;
        private readonly FileRecipe recipe;
        private readonly long length, oldLength;
        private long cloned;
        private readonly SafeFileHandle? input;
        private readonly SafeFileHandle target;
        private readonly byte[]? oldLeaves;
        private readonly int cluster;
        private readonly CancellationToken ct;
        private readonly long[] ends;
        private readonly int[] written;
        internal byte[] Leaves { get; }
        internal long Copied => written.Sum(n => (long)n);

        internal MerkleWriter(FileRecipe recipe, long length, SafeFileHandle? input, byte[]? oldLeaves,
            SafeFileHandle target, int cluster, CancellationToken ct)
        {
            this.recipe = recipe;
            this.length = length;
            this.input = input;
            this.oldLeaves = oldLeaves;
            this.target = target;
            this.cluster = cluster;
            this.ct = ct;
            oldLength = recipe.Source?.Entry.Length ?? 0;
            ends = new long[recipe.Pieces.Count];
            long total = 0, cursor = 0;
            for (int i = 0; i < ends.Length; i++)
            {
                var p = recipe.Pieces[i];
                if (p.Length < 0 || p.Offset < 0 || p.Length > length - total)
                    throw new InvalidDataException("Invalid splice length.");
                if (p.Literal == null && p.Input == null)
                {
                    if (input == null || p.Offset < cursor || p.Offset > oldLength - p.Length)
                        throw new InvalidDataException("Invalid splice source range.");
                    cursor = p.Offset + p.Length;
                }
                ends[i] = total += p.Length;
            }
            if (total != length) throw new InvalidDataException("Invalid splice length.");
            Leaves = new byte[PayloadHash.TableSize(length)];
            written = new int[Leaves.Length / HashSize];
        }

        private bool shifted;
        private int lanes;
        internal bool HasAlignedShift()
        {
            long dest = 0;
            bool changedOffset = false;
            foreach (var part in recipe.Pieces)
            {
                if (part.Length % cluster != 0) return false;
                if (part.Literal == null && part.Input == null)
                {
                    if (part.Offset % cluster != 0) return false;
                    changedOffset |= part.Offset != dest;
                }
                dest += part.Length;
            }
            return changedOffset;
        }

        internal void Stage(int workers, bool shifted, long mappedLength)
        {
            this.shifted = shifted;
            cloned = mappedLength;
            lanes = workers;
            ForRecipeLeaves(written.Length, workers, ct, StageLeaf);
        }

        private void StageLeaf(int index)
        {
            ct.ThrowIfCancellationRequested();
            long position = (long)index * Block;
            int size = (int)Math.Min(Block, length - position);
            int mapped = (int)Math.Clamp(cloned - position, 0, size);
            int first = Array.BinarySearch(ends, position + 1);
            if (first < 0) first = ~first;
            var piece = recipe.Pieces[first];
            long offset = piece.Offset + position - (ends[first] - piece.Length);
            var digest = Leaves.AsSpan(index * HashSize, HashSize);
            bool known = false;
            if (ends[first] >= position + size && offset % Block == 0)
            {
                // A later splice can retain whole leaves from a Write or WriteStream too.
                var table = piece.Literal != null ? piece.LiteralLeaves : piece.Input != null ? piece.Input.Leaves : oldLeaves;
                long available = (piece.Literal?.LongLength ?? piece.Input?.Length ?? oldLength) - offset;
                if (table != null && Math.Min(available, Block) == size)
                {
                    table.AsSpan(checked((int)(offset / Block) * HashSize), HashSize).CopyTo(digest);
                    known = true;
                }
            }
            if (known && (shifted ? piece.Input == null && piece.Literal == null : mapped == size && MatchesOwner(index))) return;

            byte[] data = ArrayPool<byte>.Shared.Rent(Block);
            byte[]? prior = null;
            try
            {
                var block = data.AsSpan(0, size);
                int filled = 0;
                for (int i = first; filled < size; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var p = recipe.Pieces[i];
                    long at = i == first ? offset : p.Offset;
                    int n = (int)Math.Min(size - filled, ends[i] - position - filled);
                    var part = block.Slice(filled, n);
                    if (p.Literal != null) p.Literal.AsSpan((int)at, n).CopyTo(part);
                    else if (p.Input != null) p.Input.Read(at, part);
                    else PayloadHash.ReadExactly(input!, part, at);
                    if (shifted && (p.Literal != null || p.Input != null))
                    {
                        RandomAccess.Write(target, part, position + filled);
                        written[index] += n;
                    }
                    filled += n;
                }
                if (!known) SHA256.HashData(block, digest);
                if (shifted) return;
                if (mapped == 0)
                {
                    RandomAccess.Write(target, block, position);
                    written[index] = size;
                    return;
                }
                prior = ArrayPool<byte>.Shared.Rent(mapped);
                PayloadHash.ReadExactly(input!, prior.AsSpan(0, mapped), position);
                int run = 0;
                for (int at = 0; at < mapped; at += cluster)
                {
                    if (!block.Slice(at, cluster).SequenceEqual(prior.AsSpan(at, cluster))) continue;
                    if (at > run) RandomAccess.Write(target, block[run..at], position + run);
                    written[index] += at - run;
                    run = at + cluster;
                }
                // The unaligned EOF fragment and growth beyond the cloned prefix always need a write.
                if (run < size) RandomAccess.Write(target, block[run..], position + run);
                written[index] += size - run;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(data);
                if (prior != null) ArrayPool<byte>.Shared.Return(prior);
            }
        }

        private bool MatchesOwner(int index)
        {
            long position = (long)index * Block;
            return position < oldLength && Math.Min(Block, length - position) == Math.Min(Block, oldLength - position) &&
                Leaves.AsSpan(index * HashSize, HashSize).SequenceEqual(oldLeaves.AsSpan(index * HashSize, HashSize));
        }

        internal string Verify(bool shared, out long bytes)
        {
            ct.ThrowIfCancellationRequested();
            if (RandomAccess.GetLength(target) != length) throw new InvalidDataException("Invalid staged length.");
            bytes = length;
            // Dense rewrites benefit from the parallel readback path too.
            if (!shared || written.All(n => n != 0))
            {
                if (!PayloadHash.Leaves(target, length, ct).AsSpan().SequenceEqual(Leaves))
                    throw new InvalidDataException("Staged payload mismatch.");
            }
            else
            {
                long verified = 0;
                ForRecipeLeaves(written.Length, lanes, ct, i =>
                {
                    if (written[i] == 0 && MatchesOwner(i)) return;
                    var buffer = ArrayPool<byte>.Shared.Rent(Block);
                    Span<byte> digest = stackalloc byte[HashSize];
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        long position = (long)i * Block;
                        var block = buffer.AsSpan(0, (int)Math.Min(Block, length - position));
                        PayloadHash.ReadExactly(target, block, position);
                        SHA256.HashData(block, digest);
                        if (!digest.SequenceEqual(Leaves.AsSpan(i * HashSize, HashSize)))
                            throw new InvalidDataException("Staged splice block mismatch.");
                        Interlocked.Add(ref verified, block.Length);
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                });
                bytes = verified;
            }
            if (length == 0) return PayloadHash.Digest(ReadOnlySpan<byte>.Empty);
            return length < Block ? Convert.ToHexString(Leaves) : PayloadHash.Root(Leaves, length);
        }
    }
}
