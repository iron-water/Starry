using System.Buffers.Binary;
using System.Text;
using Starry.Store;

namespace Starry.Client;

public sealed record DaemonLease(string Id, string Root, bool Warm);
public sealed record DaemonStatus(int Active, int Ready, long Adopted, long Recycled, int Restored,
    int PendingReclaims, bool IsLocal, int DrainErrors, long ColdRents, long Evicted,
    JournalTrackingStatistics Journal);

internal enum Verb : byte
{
    ReadFile = 1, Stat, List, Fork, Checkpoint, Return, Destroy, Status, Shutdown, Release, ReadFiles,
    Capabilities, CheckpointAndPublish
}

// One verified request at a time per persistent connection. V2 keeps its envelope and existing
// verb numbers. Negotiate optional verbs explicitly; never reinterpret an older mutation.
internal static class Protocol
{
    internal const byte Version = 2;
    internal sealed class RequestException(string message) : IOException(message);
    internal const int MaxReply = 128 << 20;
    private const int MaxOperand = 16 << 10, MaxBatch = 256;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string PipeName(string name) => name is { Length: > 0 and <= 128 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && name is not ("." or "..") &&
        !name.Equals("anonymous", StringComparison.OrdinalIgnoreCase) ? name : throw new ArgumentException("Invalid pipe name.");

    // NUL cannot occur in a path. Bound the aggregate before joining, even for in-process fallback.
    internal static string BatchOperand(string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Length is < 1 or > MaxBatch) throw new ArgumentOutOfRangeException(nameof(paths));
        var text = new StringBuilder();
        int remaining = MaxOperand - (paths.Length - 1);
        foreach (string path in paths)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (path.Length > remaining || (remaining -= Utf8.GetByteCount(path)) < 0)
                throw new ArgumentOutOfRangeException(nameof(paths));
            if (path.Contains('\0')) throw new ArgumentException("Invalid path.", nameof(paths));
            if (text.Length > 0) text.Append('\0');
            text.Append(path);
        }
        return text.ToString();
    }

    internal static string[] BatchPaths(string operand)
    {
        string[] paths = operand.Split('\0', MaxBatch + 1);
        if (paths.Length > MaxBatch || paths.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("Invalid batch.");
        return paths;
    }

    // The reply starts with a count and one int32 length per file, followed by their concatenated bytes.
    internal static int TableSize(int count) => sizeof(int) * (count + 1);

    internal static byte[][] Unpack(byte[] data, int count)
    {
        int offset = TableSize(count);
        if (count is < 1 or > MaxBatch || data.Length < offset || BinaryPrimitives.ReadInt32LittleEndian(data) != count)
            throw new InvalidDataException("Invalid batch count.");
        var files = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan((i + 1) * sizeof(int)));
            if ((uint)size > (uint)(data.Length - offset)) throw new InvalidDataException("Invalid file length.");
            files[i] = data.AsSpan(offset, size).ToArray();
            offset += size;
        }
        if (offset != data.Length) throw new InvalidDataException("Unexpected batch data.");
        return files;
    }

    internal static byte[] Request(Verb verb, string operand, Guid client)
    {
        int length = Utf8.GetByteCount(operand);
        if (length > MaxOperand) throw new ArgumentOutOfRangeException(nameof(operand));
        byte[] bytes = new byte[length + 20];
        bytes[0] = Version;
        bytes[1] = (byte)verb;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)length);
        client.TryWriteBytes(bytes.AsSpan(4));
        Utf8.GetBytes(operand, bytes.AsSpan(20));
        return bytes;
    }

    internal static async ValueTask<(Verb Verb, string Operand, Guid Client)?> TryReceive(Stream pipe,
        CancellationToken waitCt, CancellationToken stopCt)
    {
        byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(512);
        try
        {
            int got = await pipe.ReadAsync(buf.AsMemory(0, 512), waitCt).ConfigureAwait(false);
            if (got == 0) return null; // Clean peer close between keep-alive requests.
            CancellationTokenSource? bodyDeadline = null;
            try
            {
                CancellationToken BodyCt()
                {
                    if (bodyDeadline == null)
                    {
                        bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(stopCt);
                        bodyDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                    }
                    return bodyDeadline.Token;
                }
                if (got < 20)
                {
                    await pipe.ReadExactlyAsync(buf.AsMemory(got, 20 - got), BodyCt()).ConfigureAwait(false);
                    got = 20;
                }
                int size = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(2));
                if (buf[0] != Version || size > MaxOperand) throw new InvalidDataException("Invalid request.");
                var client = new Guid(buf.AsSpan(4, 16));
                if (client == Guid.Empty) throw new InvalidDataException("A client session is required.");
                var verb = (Verb)buf[1];
                int total = 20 + size;
                if (got > total) throw new InvalidDataException("Unexpected pipelined request bytes.");
                if (size == 0) return (verb, "", client);
                if (got == total) return (verb, Utf8.GetString(buf, 20, size), client);
                byte[] data = new byte[size];
                int have = got - 20;
                if (have > 0) buf.AsSpan(20, have).CopyTo(data);
                await pipe.ReadExactlyAsync(data.AsMemory(have), BodyCt()).ConfigureAwait(false);
                return (verb, Utf8.GetString(data), client);
            }
            finally { bodyDeadline?.Dispose(); }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
    }

    internal static async ValueTask Reply(Stream pipe, object? response, bool error, CancellationToken ct)
    {
        ReadOnlyMemory<byte> data = error ? Utf8.GetBytes((string)response!) : response is byte[] bytes ? bytes : Encode(response);
        if (data.Length > MaxReply)
        {
            error = true;
            data = "Reply exceeds the transfer limit."u8.ToArray();
        }
        // Send small control replies and FR1 in one write. Large files and batches already own their buffer.
        bool inline = data.Length <= 8192;
        byte[] header = new byte[sizeof(int) + (inline ? data.Length : 0)];
        BinaryPrimitives.WriteInt32LittleEndian(header, error ? -data.Length : data.Length);
        if (inline) data.CopyTo(header.AsMemory(sizeof(int)));
        await pipe.WriteAsync(header, ct).ConfigureAwait(false);
        if (!inline) await pipe.WriteAsync(data, ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]> Exchange(Stream pipe, byte[] request, CancellationToken ct)
    {
        await pipe.WriteAsync(request, ct).ConfigureAwait(false);
        byte[] first = System.Buffers.ArrayPool<byte>.Shared.Rent(8192 + sizeof(int));
        try
        {
            int got = await pipe.ReadAsync(first.AsMemory(0, 8192 + sizeof(int)), ct).ConfigureAwait(false);
            if (got == 0) throw new EndOfStreamException("Daemon closed the pipe.");
            if (got < 4)
            {
                await pipe.ReadExactlyAsync(first.AsMemory(got, 4 - got), ct).ConfigureAwait(false);
                got = 4;
            }
            int length = BinaryPrimitives.ReadInt32LittleEndian(first);
            if (length is < -MaxReply or > MaxReply) throw new InvalidDataException("Invalid reply length.");
            int abs = Math.Abs(length);
            int have = got - 4;
            if (have > abs) throw new InvalidDataException("Unexpected trailing reply bytes.");
            byte[] data = GC.AllocateUninitializedArray<byte>(abs);
            if (have > 0) first.AsSpan(4, have).CopyTo(data);
            if (have < abs) await pipe.ReadExactlyAsync(data.AsMemory(have), ct).ConfigureAwait(false);
            if (length < 0) throw new RequestException(Utf8.GetString(data));
            return data;
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(first); }
    }

    private static ReadOnlyMemory<byte> Encode(object? response)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Utf8);
        switch (response)
        {
            case DaemonStatus s:
                w.Write(s.Active); w.Write(s.Ready); w.Write(s.Adopted); w.Write(s.Recycled); w.Write(s.Restored);
                w.Write(s.PendingReclaims); w.Write(s.IsLocal); w.Write(s.DrainErrors); w.Write(s.ColdRents); w.Write(s.Evicted);
                var j = s.Journal;
                w.Write(j.Polls); w.Write(j.ActiveWindows); w.Write(j.IdleWindows); w.Write(j.ReplayedRecords);
                w.Write(j.Invalidations); w.Write(j.TrackedRoots); w.Write(j.BufferedRecords); w.Write(j.HasNames); w.Write(j.IdleViolations);
                break;
            case DaemonLease lease:
                w.Write(lease.Id); w.Write(lease.Root); w.Write(lease.Warm);
                break;
            case Checkpoint c: WriteCheckpoint(w, c); break;
            case DaemonCapabilities peer:
                w.Write(peer.ProtocolVersion); w.Write((uint)peer.Features); w.Write(peer.SessionId.ToByteArray());
                w.Write(peer.Branch); w.Write(peer.Head.Key);
                break;
            case DaemonPublishResult publication:
                w.Write(publication.OutcomeUnknown); w.Write(publication.Checkpoint != null);
                if (publication.Checkpoint != null) WriteCheckpoint(w, publication.Checkpoint);
                if (!publication.OutcomeUnknown)
                {
                    w.Write(publication.Head!.Value.Key); w.Write(publication.Published);
                    WriteOptional(w, publication.WorkspaceUpdateError);
                }
                break;
            case ReclaimReceipt r:
                w.Write(r.Queued); WriteOptional(w, r.Reason); w.Write(r.LogicalBytes);
                break;
            case bool flag: w.Write(flag); break;
            case null: w.Write(false); break;
            case TreeEntry entry: w.Write(true); WriteEntry(w, entry); break;
            case IReadOnlyList<TreeEntry> entries:
                w.Write(entries.Count);
                foreach (var item in entries)
                {
                    WriteEntry(w, item);
                    if (stream.Length > MaxReply) break;
                }
                break;
            default: throw new InvalidDataException("Unknown response type.");
        }
        return stream.GetBuffer().AsMemory(0, (int)stream.Length);
    }

    internal static object? Decode(Verb verb, byte[] data)
    {
        if (verb is Verb.ReadFile or Verb.ReadFiles) return data;
        using var stream = new MemoryStream(data, writable: false);
        using var r = new BinaryReader(stream, Utf8);
        object? result = verb switch
        {
            Verb.Status => new DaemonStatus(r.ReadInt32(), r.ReadInt32(), r.ReadInt64(), r.ReadInt64(), r.ReadInt32(),
                r.ReadInt32(), Flag(r), r.ReadInt32(), r.ReadInt64(), r.ReadInt64(),
                new JournalTrackingStatistics(r.ReadInt64(), r.ReadInt64(), r.ReadInt64(), r.ReadInt64(), r.ReadInt64(),
                    r.ReadInt32(), r.ReadInt32(), Flag(r)) { IdleViolations = r.ReadInt64() }),
            Verb.Fork => new DaemonLease(r.ReadString(), r.ReadString(), Flag(r)),
            Verb.Checkpoint => ReadCheckpoint(r),
            Verb.Capabilities => ReadCapabilities(r),
            Verb.CheckpointAndPublish => ReadPublication(r),
            Verb.Destroy => new ReclaimReceipt(Flag(r), Optional(r), r.ReadInt64()),
            Verb.Return or Verb.Shutdown or Verb.Release => Flag(r),
            Verb.Stat => Flag(r) ? ReadEntry(r) : null,
            Verb.List => ReadList(r),
            _ => throw new InvalidDataException("Unknown response.")
        };
        if (stream.Position != data.Length) throw new InvalidDataException("Unexpected response data.");
        return result;
    }

    private static void WriteCheckpoint(BinaryWriter w, Checkpoint c)
    {
        w.Write(c.Id.Key); w.Write(c.ChangedPaths); w.Write(c.Incremental); w.Write(c.JournalRecords);
        WriteOptional(w, c.FallbackReason);
        w.Write(c.SharedFiles); w.Write(c.HashedFiles); w.Write(c.ReusedHashes); w.Write(c.ScannedDirectories);
    }

    private static GenerationId ReadGeneration(BinaryReader r)
    {
        var id = new GenerationId(r.ReadString());
        _ = id.Key;
        return id;
    }

    private static Checkpoint ReadCheckpoint(BinaryReader r) =>
        new(ReadGeneration(r), r.ReadInt32(), Flag(r), r.ReadInt32(), Optional(r))
        {
            SharedFiles = r.ReadInt32(), HashedFiles = r.ReadInt32(), ReusedHashes = r.ReadInt32(), ScannedDirectories = r.ReadInt32()
        };

    private static DaemonCapabilities ReadCapabilities(BinaryReader r)
    {
        byte version = r.ReadByte();
        var features = (DaemonFeatures)r.ReadUInt32();
        var session = new Guid(r.ReadBytes(16));
        string branch = r.ReadString();
        if (session == Guid.Empty || string.IsNullOrWhiteSpace(branch)) throw new InvalidDataException("Invalid daemon capabilities.");
        return new(version, features, session, branch, ReadGeneration(r));
    }

    private static DaemonPublishResult ReadPublication(BinaryReader r)
    {
        bool unknown = Flag(r);
        var checkpoint = Flag(r) ? ReadCheckpoint(r) : null;
        if (unknown) return DaemonPublishResult.Unknown with { Checkpoint = checkpoint };
        var head = ReadGeneration(r);
        bool published = Flag(r);
        string? error = Optional(r);
        if (checkpoint == null || (published && checkpoint.Id != head) || (!published && error != null))
            throw new InvalidDataException("Invalid publication receipt.");
        return new(checkpoint, head, published, false, error);
    }

    private static void WriteOptional(BinaryWriter w, string? value)
    {
        w.Write(value != null);
        if (value != null) w.Write(value);
    }

    private static bool Flag(BinaryReader r) => r.ReadByte() switch
    {
        0 => false, 1 => true, _ => throw new InvalidDataException("Invalid flag.")
    };
    private static string? Optional(BinaryReader r) => Flag(r) ? r.ReadString() : null;

    private static void WriteEntry(BinaryWriter w, TreeEntry e)
    {
        w.Write(e.RelativePath); w.Write((byte)e.Kind); w.Write(e.Length); w.Write(e.LastWriteUtcTicks);
        w.Write(e.FileId.HasValue);
        if (e.FileId is { } id) w.Write(id.ToByteArray());
        WriteOptional(w, e.Sha256); WriteOptional(w, e.LinkTarget); w.Write(e.InternalAbsolute);
        w.Write(e.Mode.HasValue);
        if (e.Mode is { } mode) w.Write((int)mode);
        w.Write(e.SnapshotOnly);
    }

    private static TreeEntry ReadEntry(BinaryReader r)
    {
        string path = r.ReadString();
        byte kind = r.ReadByte();
        if (kind > (byte)EntryKind.Junction) throw new InvalidDataException("Invalid entry kind.");
        return new TreeEntry(path, (EntryKind)kind, r.ReadInt64(), r.ReadInt64(),
            Flag(r) ? new Guid(r.ReadBytes(16)) : null, Optional(r), Optional(r), Flag(r),
            Flag(r) ? (UnixFileMode)r.ReadInt32() : null) { SnapshotOnly = Flag(r) };
    }

    private static TreeEntry[] ReadList(BinaryReader r)
    {
        int count = r.ReadInt32();
        // At minimum, a string length, a kind, two int64 values and six flags per entry.
        if (count < 0 || count > (r.BaseStream.Length - r.BaseStream.Position) / 24)
            throw new InvalidDataException("Invalid entry count.");
        var entries = new TreeEntry[count];
        for (int i = 0; i < count; i++) entries[i] = ReadEntry(r);
        return entries;
    }
}
