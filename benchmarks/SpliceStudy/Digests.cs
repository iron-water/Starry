using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SpliceStudy;

internal enum Method : byte { Flat, FixedFull, FixedDelta, Splice }
internal readonly record struct Receipt(Method Method, long Generation, int Length, int Count, string Root);
internal sealed record Commit(Receipt Receipt, byte[] Index);

// Counters include bytes actually passed to .NET for SHA-256, not padding, page reads or disk I/O.
internal sealed class HashWork
{
    internal const int LeafBytes = 1 << 20;
    private readonly byte[] scratch;
    internal long PayloadBytes, TreeBytes;
    internal int Reused;

    internal HashWork(byte[] scratch) => this.scratch = scratch;

    internal byte[] Part(Image image, int start, int n)
    {
        var data = scratch.AsSpan(0, n);
        image.Read(start, data);
        PayloadBytes += n;
        return SHA256.HashData(data);
    }

    internal byte[] Node(ReadOnlySpan<byte> bytes)
    {
        TreeBytes += bytes.Length;
        return SHA256.HashData(bytes);
    }

    internal byte[] Flat(Image image)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int at = 0; at < image.Length; at += LeafBytes)
        {
            var data = scratch.AsSpan(0, Math.Min(LeafBytes, image.Length - at));
            image.Read(at, data);
            hash.AppendData(data);
            PayloadBytes += data.Length;
        }
        return hash.GetHashAndReset();
    }
}

// This is NOT a Store v3 digest. All tree levels except the data digests are rebuilt each commit.
// The only way to get a reusable index is to reopen against an independent, trusted receipt and
// authenticate the complete byte stream. Reuse is then scoped to that exact immutable Image instance.
internal sealed class VerifiedIndex
{
    private const int Magic = 0x31535053; // SPS1
    internal const int Header = 4 + 1 + 8 + 4 + 4, Row = 4 + 32;
    private readonly record struct Part(int Length, byte[] Hash);
    private readonly object identity;
    private readonly Method method;
    private readonly Part[] parts;
    private readonly int length;

    private VerifiedIndex(Image image, Method method, Part[] parts)
    {
        identity = image.Identity;
        length = image.Length;
        this.method = method;
        this.parts = parts;
    }

    internal static Commit Build(Image image, Method method, VerifiedIndex? parent, HashWork work)
    {
        if (parent != null && (parent.identity != image.ParentIdentity || parent.method != method ||
            parent.length - image.Change.Drop + image.Change.Add != image.Length))
            throw new InvalidDataException("Attempted to reuse a digest from a different source.");

        var rows = new List<Part>();
        int cursor = 0;
        if (method == Method.Splice && parent != null)
        {
            int p = image.Change.At;
            AppendSlice(0, p);
            Fresh(image.Change.Add);
            AppendSlice(p + image.Change.Drop, parent.length);
        }
        else if (method != Method.Flat)
        {
            while (cursor < image.Length)
            {
                int n = Math.Min(HashWork.LeafBytes, image.Length - cursor);
                int old = image.Change.PreviousOffset(cursor, n);
                if (method == Method.FixedDelta && parent != null && old >= 0 && old % HashWork.LeafBytes == 0 &&
                    parent.parts[old / HashWork.LeafBytes] is var part && part.Length == n) Reuse(part);
                else Fresh(n);
            }
        }
        if (method != Method.Flat && cursor != image.Length) throw new InvalidDataException("Incomplete splice.");
        byte[] root = method == Method.Flat ? work.Flat(image) : Tree(method, image.Length, rows, work);
        var receipt = new Receipt(method, image.Generation, image.Length, rows.Count, Convert.ToHexString(root));
        using var stream = new MemoryStream(Header + rows.Count * Row + root.Length);
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic);
        writer.Write((byte)method);
        writer.Write(image.Generation);
        writer.Write(image.Length);
        writer.Write(rows.Count);
        foreach (var row in rows) { writer.Write(row.Length); writer.Write(row.Hash); }
        writer.Write(root);
        return new(receipt, stream.ToArray());

        void AppendSlice(int start, int end)
        {
            int pos = 0;
            foreach (var part in parent!.parts)
            {
                if (pos >= end) break;
                int stop = pos + part.Length;
                int n = Math.Min(stop, end) - Math.Max(pos, start);
                if (n == part.Length) Reuse(part);
                else if (n > 0) Fresh(n);
                pos = stop;
            }
        }

        void Reuse(Part part)
        {
            rows.Add(part);
            work.Reused++;
            cursor += part.Length;
        }

        void Fresh(int n)
        {
            while (n > 0)
            {
                int take = Math.Min(n, HashWork.LeafBytes);
                rows.Add(new(take, work.Part(image, cursor, take)));
                cursor += take;
                n -= take;
            }
        }
    }

    internal static VerifiedIndex Reopen(Image image, Receipt receipt, byte[] index, HashWork work)
    {
        // The receipt comes from the caller, never from the backup being checked. Validate sizes
        // against that reference before allocating rows or trusting input offsets.
        if (image.Generation != receipt.Generation || image.Length != receipt.Length ||
            index.Length != Header + Row * receipt.Count + 32) throw new InvalidDataException("Wrong image or index length.");
        using var reader = new BinaryReader(new MemoryStream(index, writable: false));
        if (reader.ReadInt32() != Magic || reader.ReadByte() != (byte)receipt.Method ||
            reader.ReadInt64() != receipt.Generation || reader.ReadInt32() != receipt.Length || reader.ReadInt32() != receipt.Count)
            throw new InvalidDataException("Wrong index header.");
        var parts = new Part[receipt.Count];
        int offset = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            int n = reader.ReadInt32();
            if (n <= 0 || n > HashWork.LeafBytes || n > image.Length - offset ||
                (receipt.Method != Method.Splice && n != Math.Min(HashWork.LeafBytes, image.Length - offset)))
                throw new InvalidDataException("Invalid segment length.");
            parts[i] = new(n, reader.ReadBytes(32));
            offset += n;
        }
        bool flat = receipt.Method == Method.Flat;
        if (flat ? parts.Length != 0 : offset != image.Length) throw new InvalidDataException("Invalid coverage.");
        byte[] root = flat ? work.Flat(image) : Tree(receipt.Method, image.Length, parts, work);
        if (Convert.ToHexString(root) != receipt.Root || !root.AsSpan().SequenceEqual(reader.ReadBytes(32)))
            throw new InvalidDataException("Untrusted root.");
        offset = 0;
        foreach (var part in parts)
        {
            if (!work.Part(image, offset, part.Length).AsSpan().SequenceEqual(part.Hash))
                throw new InvalidDataException("Payload differs from authenticated leaf.");
            offset += part.Length;
        }
        return new(image, receipt.Method, parts);
    }

    private static byte[] Tree(Method method, int length, IReadOnlyList<Part> rows, HashWork work)
    {
        Span<byte> envelope = stackalloc byte[42];
        envelope[0] = 2;
        envelope[1] = method == Method.Splice ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(envelope[2..], length);
        BinaryPrimitives.WriteInt32LittleEndian(envelope[6..], rows.Count);
        if (rows.Count == 0) return work.Node(envelope[..10]);
        Subtree(0, rows.Count).Hash.CopyTo(envelope[10..]);
        return work.Node(envelope);

        Part Subtree(int at, int count)
        {
            Span<byte> node = stackalloc byte[73];
            if (count == 1)
            {
                node[0] = 0;
                Encode(node[1..37], rows[at]);
                return new(rows[at].Length, work.Node(node[..37]));
            }
            int split = count / 2;
            var left = Subtree(at, split);
            var right = Subtree(at + split, count - split);
            node[0] = 1;
            Encode(node[1..37], left);
            Encode(node[37..], right);
            return new(left.Length + right.Length, work.Node(node));
        }

        static void Encode(Span<byte> dest, Part part)
        {
            BinaryPrimitives.WriteInt32LittleEndian(dest, part.Length);
            part.Hash.CopyTo(dest[4..]);
        }
    }
}
