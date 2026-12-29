using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Starry.Store;

// Count allocated cluster IDs as sets, not file lengths, VCN-aligned prefixes or sum of allocations.
// Our fixtures are intentionally small enough to keep the exact sets in memory.
internal sealed class Inventory(uint cluster)
{
    private sealed class Group
    {
        public readonly HashSet<long> Lcns = [];
        public long Files, Logical, Allocated, Invisible;
        public bool Same(Group other) => (Files, Logical, Allocated, Invisible) ==
            (other.Files, other.Logical, other.Allocated, other.Invisible) && Lcns.SetEquals(other.Lcns);
    }

    private readonly Group db = new(), cache = new(), a = new(), b = new();
    private readonly byte[] page = new byte[16 * 1024];
    private long Bytes(int count) => (long)count * cluster;
    private long Overlap(Group left, Group right) => Bytes(left.Lcns.Count(right.Lcns.Contains));
    internal long Total => Bytes(db.Lcns.Count + cache.Lcns.Count) - Overlap(db, cache);
    internal bool Stable { get; private set; }

    internal void Report(Dictionary<string, object?> row, string prefix)
    {
        void Add(string name, long value) => row.Add(prefix + "_" + name, value);
        Add("stable", Stable ? 1 : 0);
        Add("files", db.Files + cache.Files);
        Add("logical_b", db.Logical + cache.Logical);
        Add("allocation_sum_b", db.Allocated + cache.Allocated);
        Add("unmapped_logical_b", db.Invisible + cache.Invisible);
        Add("store_unique_lcn_b", Bytes(db.Lcns.Count));
        Add("cache_unique_lcn_b", Bytes(cache.Lcns.Count));
        Add("cache_logical_b", cache.Logical);
        Add("store_cache_overlap_lcn_b", Overlap(db, cache));
        Add("total_unique_lcn_b", Total);
        Add("a_payload_lcn_b", Bytes(a.Lcns.Count));
        Add("b_payload_lcn_b", Bytes(b.Lcns.Count));
        Add("payload_unmapped_logical_b", a.Invisible + b.Invisible);
        Add("ab_overlap_lcn_b", Overlap(a, b));
    }

    internal static Inventory Measure(string store, string? pool, GenerationId? left, GenerationId right, int count, uint cluster)
    {
        string? first = left is { } x ? Payload(x) : null;
        string second = Payload(right);
        string Payload(GenerationId id) => Path.Combine(store, "generations", id.Value, "files") + "\\";
        Inventory Scan(bool flush)
        {
            var result = new Inventory(cluster);
            void Add(string path, Group group)
            {
                Group? payload = first != null && path.StartsWith(first, StringComparison.OrdinalIgnoreCase) ? result.a :
                    path.StartsWith(second, StringComparison.OrdinalIgnoreCase) ? result.b : null;
                result.Read(path, group, payload, flush);
            }
            foreach (string path in Files(store)) Add(path, result.db);
            if (pool != null) foreach (string path in Files(pool)) Add(path, result.cache);
            if (result.a.Files != (left.HasValue ? count : 0) || result.b.Files != count)
                throw new InvalidDataException("Unexpected v3 generation payload layout.");
            return result;
        }
        var firstPass = Scan(true);
        var last = Scan(false);
        last.Stable = last.db.Same(firstPass.db) && last.cache.Same(firstPass.cache) &&
            last.a.Same(firstPass.a) && last.b.Same(firstPass.b);
        return last;
    }

    private static IEnumerable<string> Files(string root)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(root))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Unexpected reparse point.");
            if ((attributes & FileAttributes.Directory) == 0) yield return entry;
            else foreach (string path in Files(entry)) yield return path;
        }
    }

    private void Read(string path, Group group, Group? payload, bool flush)
    {
        bool writable = flush && (File.GetAttributes(path) & FileAttributes.ReadOnly) == 0;
        using var file = File.OpenHandle(path, FileMode.Open, writable ? FileAccess.ReadWrite : FileAccess.Read, FileShare.Read);
        if (writable) RandomAccess.FlushToDisk(file);
        if (!GetFileInformationByHandleEx(file, 1, out var info, Marshal.SizeOf<StandardInfo>()))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (info.Links != 1 || info.Length < 0 || info.Allocation < 0) throw new InvalidDataException("Expected a private regular file.");
        long visible = 0, request = 0;
        while (info.Length != 0 || info.Allocation != 0)
        {
            bool ok = DeviceIoControl(file, 0x00090073 /* FSCTL_GET_RETRIEVAL_POINTERS */, ref request, 8,
                page, page.Length, out int size, 0);
            int error = ok ? 0 : Marshal.GetLastPInvokeError();
            if (error == 38 && request == 0) break; // No retrieval pointers, e.g. resident data.
            if (error != 0 && error != 234 /* ERROR_MORE_DATA */) throw new Win32Exception(error);
            int n = BitConverter.ToInt32(page);
            long vcn = BitConverter.ToInt64(page, 8);
            if (size < 16 || n < 1 || n > (size - 16) / 16 || vcn < 0 || vcn > request)
                throw new InvalidDataException("Invalid retrieval-pointer page.");
            for (int i = 0; i < n; i++)
            {
                long next = BitConverter.ToInt64(page, 16 + i * 16);
                long lcn = BitConverter.ToInt64(page, 24 + i * 16);
                if (next <= vcn || lcn < -1) throw new InvalidDataException("Invalid extent run.");
                // The kernel can round the requested starting VCN down to an earlier run boundary.
                long start = Math.Max(vcn, request);
                if (lcn >= 0 && next > start)
                {
                    visible += Math.Max(0, Math.Min(next * cluster, info.Length) - start * cluster);
                    for (long j = start; j < next; j++)
                    {
                        long physical = lcn + (j - vcn);
                        group.Lcns.Add(physical);
                        payload?.Lcns.Add(physical);
                    }
                }
                vcn = next;
            }
            if (ok) break;
            if (vcn <= request) throw new InvalidDataException("Retrieval pointers did not advance.");
            request = vcn;
        }
        void Count(Group scope)
        {
            scope.Files++;
            scope.Logical += info.Length;
            scope.Allocated += info.Allocation;
            scope.Invisible += info.Length - visible;
        }
        Count(group);
        if (payload != null) Count(payload);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo { public long Allocation, Length; public uint Links; public byte DeletePending, Directory; }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out StandardInfo info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, ref long start, int inputSize,
        [Out] byte[] page, int capacity, out int returned, nint overlapped);
}
