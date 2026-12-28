using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

/// <summary>Position in an existing volume journal. A checkpoint becomes invalid if the journal is replaced or truncated.</summary>
public readonly record struct UsnCursor(string VolumeId, ulong JournalId, long NextUsn)
{
    /// <summary>Capacity observed at capture. ReFS can reset numbering without changing the journal ID
    /// on resize. Legacy cursors without this observation must rebaseline. Not an epoch: after an
    /// external same-size reset, explicitly discard any outstanding cursors.</summary>
    public ulong MaximumSize { get; init; }
}
public readonly record struct UsnChange(Guid FileId, Guid ParentId, uint Reason, FileAttributes Attributes);
public sealed record UsnBatch(UsnCursor Next, IReadOnlyList<UsnChange> Records);

public static partial class ReFS
{
    /// <summary>Reads a checkpoint without changing the volume's journal settings.</summary>
    public static UsnCursor GetUsnCursor(string path)
    {
        using var journal = new ChangeJournal(Full(path));
        return journal.Cursor;
    }

    /// <summary>Reads volume-wide V3 changes up to a fixed high-water mark. Names may be hidden by Windows.</summary>
    public static UsnBatch ReadUsnChanges(string path, UsnCursor since, CancellationToken cancellationToken = default)
    {
        using var journal = new ChangeJournal(Full(path));
        var records = new List<UsnChange>();
        try { journal.Read(since, (change, _) => records.Add(change), cancellationToken); }
        catch (JournalGapException e) { throw new InvalidDataException(e.Message, e); }
        return new(journal.Cursor, records.AsReadOnly());
    }
}

internal sealed class JournalGapException(string message) : IOException(message);

internal sealed class ChangeJournal : IDisposable
{
    private const uint QueryJournal = 0x900f4, ReadJournal = 0x900bb, ReadUnprivileged = 0x903ab;
    private const int AccessDenied = 5;
    private enum Permission { Unknown, Allowed, Denied }
    private sealed class NamedVolume(string id)
    {
        internal readonly string Path = id.TrimEnd('\\');
        internal volatile Permission State;
    }

    // Cache only the decision. Each reader opens its own handle under the current token.
    private static readonly ConcurrentDictionary<string, NamedVolume> Volumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly NamedVolume? named;
    private readonly bool decodeNames;
    private SafeFileHandle handle;
    private readonly long oldest;
    internal UsnCursor Cursor { get; }
    internal bool HasNames { get; private set; }
    internal bool TriedNamedOpen { get; private set; }
    internal static bool? CachedNamedAccess(string id) => Volumes.TryGetValue(id, out var volume) ? volume.State switch
    {
        Permission.Allowed => true,
        Permission.Denied => false,
        _ => null
    } : null;

    internal ChangeJournal(string path) : this(ReFS.Probe(path)) { }

    internal ChangeJournal(VolumeCapabilities volume, bool tryNames = false, bool decodeNames = true)
    {
        if (!OperatingSystem.IsWindows() || volume.FileSystem != "ReFS" || volume.VolumeId == null)
            throw new NotSupportedException("USN tracking requires a Windows ReFS volume.");
        this.decodeNames = decodeNames;
        if (tryNames) named = Volumes.GetOrAdd(volume.VolumeId, static id => new(id));
        byte[] header = new byte[128];
        var raw = named == null ? null : OpenNamed(named, header);
        HasNames = raw != null;
        handle = raw ?? OpenRoot(volume.VolumeId, header);
        (Cursor, oldest) = ParseHeader(volume.VolumeId, header);
    }

    private SafeFileHandle? OpenNamed(NamedVolume volume, byte[] header)
    {
        // Serialize only the first probe on this volume. A transient failure remains retryable.
        if (volume.State == Permission.Unknown)
            lock (volume) return TryOpen();
        return TryOpen();

        SafeFileHandle? TryOpen()
        {
            if (volume.State == Permission.Denied) return null;
            TriedNamedOpen = true;
            var raw = CreateFileW(volume.Path, 0x80000000, 7, 0, 3, 0, 0);
            if (raw.IsInvalid || !DeviceIoControl(raw, QueryJournal, null, 0, header, header.Length, out int size, 0))
            {
                if (Marshal.GetLastPInvokeError() == AccessDenied) volume.State = Permission.Denied;
                raw.Dispose();
                return null;
            }
            if (size < 48) { raw.Dispose(); return null; }
            if (volume.State == Permission.Unknown) volume.State = Permission.Allowed;
            return raw;
        }
    }

    private static SafeFileHandle OpenRoot(string id, byte[] header)
    {
        var root = CreateFileW(id, 0x80, 7, 0, 3, 0x02000000, 0);
        try
        {
            if (root.IsInvalid || !DeviceIoControl(root, QueryJournal, null, 0, header, header.Length, out int size, 0))
                throw new Win32Exception();
            if (size < 48) throw new InvalidDataException("Incomplete USN journal header.");
            return root;
        }
        catch { root.Dispose(); throw; }
    }

    private static (UsnCursor Cursor, long Oldest) ParseHeader(string id, byte[] q) =>
        (new UsnCursor(id, BitConverter.ToUInt64(q), BitConverter.ToInt64(q, 16)) { MaximumSize = BitConverter.ToUInt64(q, 40) },
            Math.Max(BitConverter.ToInt64(q, 8), BitConverter.ToInt64(q, 24)));

    // The public batch and visitors that might accumulate per-record state keep the smaller ceiling.
    // Only bounded streaming visitors should opt in to a larger window.
    internal int Read(UsnCursor since, Action<UsnChange, string?> visit, CancellationToken ct, int limit = 1_000_000)
    {
        ct.ThrowIfCancellationRequested();
        if (since.VolumeId != Cursor.VolumeId || since.JournalId != Cursor.JournalId ||
            since.MaximumSize == 0 || since.MaximumSize != Cursor.MaximumSize ||
            since.NextUsn < oldest || since.NextUsn > Cursor.NextUsn)
            throw new JournalGapException("USN cursor lost continuity.");
        long at = since.NextUsn;
        if (at == Cursor.NextUsn) return 0;
        byte[] output = ArrayPool<byte>.Shared.Rent(Cursor.NextUsn - at >= 1 << 20 ? 256 * 1024 : 65536);
        // A later page can switch to the ordinary reader. Earlier pages may still contain volume names.
        bool clear = HasNames;
        try { return ReadPages(at, visit, output, ct, limit); }
        finally { ArrayPool<byte>.Shared.Return(output, clearArray: clear); }
    }

    private int ReadPages(long at, Action<UsnChange, string?> visit, byte[] output, CancellationToken ct, int limit)
    {
        byte[] input = new byte[48];
        Array.Fill(input, (byte)0xff, 8, 4);
        BitConverter.TryWriteBytes(input.AsSpan(32), Cursor.JournalId);
        input[40] = 2;
        input[42] = 3;
        int count = 0;
        while (at < Cursor.NextUsn)
        {
            ct.ThrowIfCancellationRequested();
            BitConverter.TryWriteBytes(input, at);
            int size = ReadPage(input, output, at);
            if (size < 8 || BitConverter.ToInt64(output) <= at) throw new InvalidDataException("USN read did not advance.");
            for (int pos = 8, length; pos < size; pos += length)
            {
                if (size - pos < 76 || BitConverter.ToUInt16(output, pos + 4) != 3)
                    throw new InvalidDataException("Expected USN_RECORD_V3.");
                length = BitConverter.ToInt32(output, pos);
                if (length < 76 || length > size - pos) throw new InvalidDataException("Invalid USN record length.");
                if (BitConverter.ToInt64(output, pos + 40) >= Cursor.NextUsn) return count;
                if (count == limit) throw new JournalGapException("USN batch exceeds the scan budget.");
                count++;
                uint reason = BitConverter.ToUInt32(output, pos + 56);
                string? name = null;
                if (decodeNames && HasNames && (reason & NamespaceChange) != 0)
                {
                    int bytes = BitConverter.ToUInt16(output, pos + 72), offset = BitConverter.ToUInt16(output, pos + 74);
                    if (bytes > 0 && (bytes & 1) == 0 && offset >= 76 && offset <= length - bytes)
                    {
                        var chars = MemoryMarshal.Cast<byte, char>(output.AsSpan(pos + offset, bytes));
                        if (chars.IndexOfAny('\\', '/', ':') < 0 && !chars.Contains('\0') && chars[^1] is not ('.' or ' '))
                            name = new string(chars);
                    }
                }
                visit(new(new Guid(output.AsSpan(pos + 8, 16)), new Guid(output.AsSpan(pos + 24, 16)),
                    reason, (FileAttributes)BitConverter.ToUInt32(output, pos + 68)), name);
            }
            at = BitConverter.ToInt64(output);
        }
        return count;
    }

    internal const uint NamespaceChange = 0x100 | 0x200 | 0x1000 | 0x2000;

    public void Dispose() => handle.Dispose();

    private int ReadPage(byte[] input, byte[] output, long at)
    {
        int used;
        if (HasNames)
        {
            if (DeviceIoControl(handle, ReadJournal, input, input.Length, output, output.Length, out used, 0)) return used;
            int error = Marshal.GetLastPInvokeError();
            if (error != AccessDenied) throw new Win32Exception(error);
            named!.State = Permission.Denied;
            HasNames = false;
            handle.Dispose();
            // Retry just this page under the original high-water mark. Never replay visited records.
            byte[] header = new byte[128];
            handle = OpenRoot(Cursor.VolumeId, header);
            var (current, first) = ParseHeader(Cursor.VolumeId, header);
            if (current.JournalId != Cursor.JournalId || current.MaximumSize != Cursor.MaximumSize ||
                current.NextUsn < Cursor.NextUsn || first > at)
                throw new JournalGapException("USN cursor lost continuity.");
        }
        if (!DeviceIoControl(handle, ReadUnprivileged, input, input.Length, output, output.Length, out used, 0))
            throw new Win32Exception();
        return used;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputSize,
        [Out] byte[] output, int size, out int used, nint overlapped);
}
