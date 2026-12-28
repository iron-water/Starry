using System.Security.Cryptography;

namespace FuFuReFS.Store;

// ChunkStore.Put pulls bytes and CopyTo pushes them. Hash the very same bytes in fixed Store blocks
// independently of the chunk boundaries, without buffering the file or trusting a prior leaf table.
internal sealed class PayloadDigestStream(long length, CancellationToken ct, Stream? input = null) : Stream
{
    private readonly byte[] leaves = new byte[PayloadHash.TableSize(length)];
    private readonly IncrementalHash block = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long consumed;
    private int next;

    // PlanBackup exposes the flat hash. Merge needs both the flat readback and the verified Store leaves.
    internal static (string Sha256, string Digest, byte[]? Leaves) HashFile(FileStream file, long length, CancellationToken ct)
    {
        if (length < PayloadHash.Block)
        {
            string flat = ReFS.HashFile(file, ct, out long read);
            if (read != length) throw new InvalidDataException("Payload length mismatch: " + file.Name);
            return (flat, flat, null);
        }
        using var blocks = new PayloadDigestStream(length, ct, file);
        string sha = Convert.ToHexString(SHA256.HashData(blocks));
        return (sha, blocks.Finish(), blocks.leaves);
    }

    internal string Finish()
    {
        ct.ThrowIfCancellationRequested();
        if (consumed != length || next != leaves.Length) throw new InvalidDataException("Incomplete payload stream.");
        return PayloadHash.Root(leaves, length);
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (data.Length > length - consumed) throw new InvalidDataException("Payload exceeds its recorded length.");
        while (!data.IsEmpty)
        {
            int count = Math.Min(data.Length, PayloadHash.Block - (int)(consumed % PayloadHash.Block));
            block.AppendData(data[..count]);
            data = data[count..];
            consumed += count;
            if (consumed == length || consumed % PayloadHash.Block == 0)
                next += block.GetHashAndReset(leaves.AsSpan(next));
        }
    }

    public override int Read(Span<byte> buffer)
    {
        if (input == null) throw new NotSupportedException();
        ct.ThrowIfCancellationRequested();
        int read = input.Read(buffer);
        Append(buffer[..read]);
        return read;
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (input != null) throw new NotSupportedException();
        ct.ThrowIfCancellationRequested();
        Append(buffer);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override bool CanRead => input != null;
    public override bool CanWrite => input == null;
    public override bool CanSeek => false;
    public override long Length => length;
    public override long Position { get => consumed; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) block.Dispose();
        base.Dispose(disposing);
    }
}
