using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Starry.Store;

// Only Store payloads use this convention. ChunkStore object receipts and external byte
// streams retain their flat SHA-256. The length is part of the authenticated tree.
internal static class PayloadHash
{
    internal const int Block = 1 << 20;
    private const int DigestSize = 32;
    private static readonly int MaxWorkers = Math.Clamp(Environment.ProcessorCount, 1, 16);
    private static int spare = MaxWorkers - 1;

    internal static int TableSize(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        long count = bytes / Block + (bytes % Block == 0 ? 0 : 1);
        if (count > Array.MaxLength / DigestSize) throw new NotSupportedException("Store leaf table exceeds array limits.");
        return (int)count * DigestSize;
    }

    internal static string Root(byte[] leaves, long length)
    {
        if (leaves.Length != TableSize(length)) throw new InvalidDataException("Incorrect leaf count.");
        var tree = new ChunkStore.Merkle();
        Span<byte> leaf = stackalloc byte[4 + DigestSize];
        for (int i = 0; i < leaves.Length; i += DigestSize)
        {
            int size = (int)Math.Min(Block, length);
            BinaryPrimitives.WriteInt32LittleEndian(leaf, size);
            leaves.AsSpan(i, DigestSize).CopyTo(leaf[4..]);
            tree.Add(leaf);
            length -= size;
        }
        return tree.Root();
    }

    internal static byte[] Leaves(ReadOnlySpan<byte> data)
    {
        var leaves = new byte[TableSize(data.Length)];
        for (int i = 0; !data.IsEmpty; i += DigestSize)
        {
            int n = Math.Min(data.Length, Block);
            SHA256.HashData(data[..n], leaves.AsSpan(i, DigestSize));
            data = data[n..];
        }
        return leaves;
    }

    internal static string Digest(ReadOnlySpan<byte> data) => data.Length < Block
        ? Convert.ToHexString(SHA256.HashData(data)) : Root(Leaves(data), data.Length);

    internal static string Digest(string path, CancellationToken ct) => Digest(path, ct, out _);

    internal static string Digest(string path, CancellationToken ct, out long bytes)
    {
        if (!OperatingSystem.IsWindows()) Trees.NoLinks(path);
        using var file = OperatingSystem.IsWindows()
            ? new FileStream(Native.OpenStoreFile(Native.LongPath(path)), FileAccess.Read, 1)
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        return Digest(file, ct, out bytes);
    }

    internal static string Digest(FileStream file, CancellationToken ct, out long bytes)
    {
        ct.ThrowIfCancellationRequested();
        bytes = file.Length;
        if (bytes >= Block) return Root(Leaves(file.SafeFileHandle, bytes, ct), bytes);
        file.Position = 0;
        return Trees.HashFile(file, ct, out bytes);
    }

    internal static void ReadExactly(SafeFileHandle handle, Span<byte> data, long offset)
    {
        while (!data.IsEmpty)
        {
            int n = RandomAccess.Read(handle, data, offset);
            if (n <= 0) throw new EndOfStreamException("File truncated during authentication.");
            data = data[n..];
            offset += n;
        }
    }

    // Borrow only spare lanes. A worker already inside a parallel file batch never waits
    // for a nested pool to make progress. The calling thread can always do the work itself.
    internal static byte[] Leaves(SafeFileHandle h, long length, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (RandomAccess.GetLength(h) != length) throw new IOException("Payload length changed before authentication.");
        var leaves = new byte[TableSize(length)];
        int count = leaves.Length / DigestSize;
        int cursor = -1;
        using var parallel = OperatingSystem.IsWindows() && count > 1 && !h.IsAsync ? Native.TryParallelRead(h) : null;
        var reader = parallel ?? h;
        RunWorkers(count, MaxWorkers, ct, Worker);
        if (RandomAccess.GetLength(h) != length) throw new IOException("Payload length changed during authentication.");
        return leaves;

        void Worker(int _)
        {
            var data = ArrayPool<byte>.Shared.Rent(Block);
            try
            {
                int i;
                while ((i = Interlocked.Increment(ref cursor)) < count)
                {
                    ct.ThrowIfCancellationRequested();
                    long offset = (long)i * Block;
                    Span<byte> part = data.AsSpan(0, (int)Math.Min(Block, length - offset));
                    ReadExactly(reader, part, offset);
                    SHA256.HashData(part, leaves.AsSpan(i * DigestSize, DigestSize));
                }
            }
            finally { ArrayPool<byte>.Shared.Return(data); }
        }
    }

    // Hashing and staging share the same bounded pool of additional workers across stores.
    internal static void RunWorkers(int count, int limit, CancellationToken ct, Action<int> worker)
    {
        ct.ThrowIfCancellationRequested();
        int extra, available;
        do
        {
            available = Volatile.Read(ref spare);
            extra = Math.Min(available, Math.Max(0, Math.Min(limit, count) - 1));
        } while (Interlocked.CompareExchange(ref spare, available - extra, available) != available);
        try
        {
            if (extra == 0) worker(0);
            else Parallel.For(0, extra + 1, new ParallelOptions { MaxDegreeOfParallelism = extra + 1, CancellationToken = ct }, worker);
        }
        catch (AggregateException e) when (e.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException!);
        }
        finally { Interlocked.Add(ref spare, extra); }
    }

    // Only certificates obtained in this process after a successful verification are usable.
    // An on-disk table alone cannot authorize reuse. A restart, missing journal or eviction
    // costs one extra authenticated read of the immutable owner.
    private static readonly Dictionary<FileVersionStamp, string> Verified = [];
    private static readonly Queue<FileVersionStamp> Order = [];
    private static void Remember(SafeFileHandle file, string digest)
    {
        if (!OperatingSystem.IsWindows() || Trees.TryEstablishFileVersion(file) is not { } stamp) return;
        lock (Verified)
        {
            if (!Verified.ContainsKey(stamp)) Order.Enqueue(stamp);
            Verified[stamp] = digest;
            if (Order.Count > 4096) Verified.Remove(Order.Dequeue());
        }
    }

    internal static string Table(string generation, string relative) =>
        Path.Combine(generation, "merkle", SnapshotStore.Key(relative) + ".bin");

    internal static void Save(string stage, string relative, long length, byte[] leaves, SafeFileHandle sealedHandle)
    {
        if (length < Block || leaves.Length != TableSize(length) || RandomAccess.GetLength(sealedHandle) != length)
            throw new InvalidDataException("Invalid large payload or leaf count.");
        string path = Table(stage, relative);
        Trees.PrivateDirectory(Path.GetDirectoryName(path)!);
        using var file = OperatingSystem.IsWindows()
            ? Native.OpenStoreFile(Native.LongPath(path), create: true)
            : File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        RandomAccess.Write(file, leaves, 0);
        Remember(sealedHandle, Root(leaves, length));
    }

    internal static byte[] Authenticate(string generation, Item item, SafeFileHandle owner, CancellationToken ct, out long bytes)
    {
        bytes = 0;
        ct.ThrowIfCancellationRequested();
        long length = item.Entry.Length;
        if (length < Block || RandomAccess.GetLength(owner) != length || !Trees.IsDigest(item.Entry.Sha256))
            throw new InvalidDataException("Invalid owner length or digest: " + item.Path);
        bool known = false;
        if (Trees.TryReadFileVersion(owner) is { } stamp)
            lock (Verified) known = Verified.TryGetValue(stamp, out string? root) && root == item.Entry.Sha256;
        if (known)
        {
            try
            {
                using var file = Native.OpenStoreFile(Native.LongPath(Table(generation, item.SourcePath)));
                int size = TableSize(length);
                if (RandomAccess.GetLength(file) != size) throw new InvalidDataException("Incorrect stored leaf count.");
                var table = new byte[size];
                ReadExactly(file, table, 0);
                if (Root(table, length) != item.Entry.Sha256) throw new InvalidDataException("Invalid stored leaf hashes.");
                return table;
            }
            // These tables are rebuildable hints. Reject a bad table, then authenticate every
            // byte against the manifest. Never repair a published generation in place.
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or
                EndOfStreamException or InvalidDataException) { }
        }
        var leaves = Leaves(owner, length, ct);
        bytes = length;
        if (Root(leaves, length) != item.Entry.Sha256) throw new InvalidDataException("Damaged owner: " + item.Path);
        Remember(owner, item.Entry.Sha256!);
        return leaves;
    }
}

public sealed partial class SnapshotStore
{
    /// <summary>Compute the v3 TreeEntry.Sha256 value for a complete payload. Files of at least
    /// 1 MiB use a length-bound SHA-256 Merkle root. Smaller files use flat SHA-256.</summary>
    public static string ContentDigest(ReadOnlySpan<byte> data) => PayloadHash.Digest(data);

    /// <summary>Compute the v3 content digest of the entire file, preserving the caller's position.
    /// The caller must provide a readable seekable file and exclude concurrent changes.</summary>
    public static string ContentDigest(FileStream file, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.CanRead || !file.CanSeek) throw new ArgumentException("Expected a readable, seekable file.", nameof(file));
        long position = file.Position;
        try { return PayloadHash.Digest(file, ct, out _); }
        finally { file.Position = position; }
    }

    private byte[] AuthenticatedLeaves(Item item, FileStream original, CancellationToken ct) =>
        AuthenticatedLeaves(item, original, ct, out _);

    private byte[] AuthenticatedLeaves(Item item, FileStream original, CancellationToken ct, out long bytes) =>
        PayloadHash.Authenticate(Generation(item.Owner!.Value), item, original.SafeFileHandle, ct, out bytes);
}
