using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Starry;

/// <summary>Tuning for explicit asynchronous cold batch file reads (<see cref="Trees.ReadFilesBatch"/>).
/// Intended for bulk scans of freshly cloned or cold-identity trees; keep single-file hot paths synchronous.</summary>
public sealed record BatchReadOptions
{
    /// <summary>Maximum overlapped file reads kept in flight simultaneously on Windows IOCP (1–1024).
    /// Default 64 matches empirical ReFS/NVMe saturation for cold-identity batch reads.</summary>
    public int QueueDepth { get; init; } = 64;

    /// <summary>Opt in to <c>FILE_FLAG_NO_BUFFERING</c> on Windows to bypass the OS page cache.
    /// Default false keeps buffered IOCP reads, which achieve similar cold throughput without losing cache reuse.</summary>
    public bool NoBuffering { get; init; }

    /// <summary>Maximum per-slot native buffer size in bytes (at least 4096, default 1 MiB).
    /// Files larger than this limit are read synchronously so pinned native memory stays strictly bounded.</summary>
    public int MaxBufferBytes { get; init; } = 1 << 20;
}

public static partial class Trees
{
    /// <summary>Reads a batch of regular files, invoking <paramref name="onFile"/> once per input index on the
    /// calling thread. On Windows with <see cref="BatchReadOptions.QueueDepth"/> &gt; 1, uses an overlapped IOCP
    /// pipeline for ~3× faster cold-identity scans; callback delivery order may differ from input order, while
    /// the integer index always matches <paramref name="paths"/>. Links and directories are rejected.</summary>
    public static void ReadFilesBatch(IReadOnlyList<string> paths, Action<int, ReadOnlySpan<byte>> onFile,
        BatchReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(onFile);
        options ??= new();
        if (options.QueueDepth is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(options), "QueueDepth must be between 1 and 1024.");
        if (options.MaxBufferBytes is < 4096 or > (64 << 20))
            throw new ArgumentOutOfRangeException(nameof(options), "MaxBufferBytes must be between 4096 and 64 MiB.");
        if (paths.Count == 0) return;

        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && (options.QueueDepth > 1 || options.NoBuffering))
            ReadFilesBatchWindows(paths, onFile, options.NoBuffering, options.QueueDepth, options.MaxBufferBytes, 0, 0, cancellationToken);
        else
            ReadFilesBatchSequential(paths, onFile, options.MaxBufferBytes, cancellationToken);
    }

    private static void ReadFilesBatchSequential(IReadOnlyList<string> paths, Action<int, ReadOnlySpan<byte>> onFile,
        int maxBufferBytes, CancellationToken ct)
    {
        byte[]? rented = null;
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string path = paths[i];
                ArgumentException.ThrowIfNullOrWhiteSpace(path);
                NoLinks(path);
                var attrs = File.GetAttributes(path);
                if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Expected a regular file without links: " + path);
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long length = stream.Length;
                if (length == 0)
                {
                    onFile(i, ReadOnlySpan<byte>.Empty);
                    continue;
                }
                if (length > Array.MaxLength)
                    throw new IOException($"File exceeds maximum span length ({length} bytes): {path}");
                int len = (int)length;
                if (len <= maxBufferBytes)
                {
                    if (rented == null || rented.Length < len)
                    {
                        if (rented != null) ArrayPool<byte>.Shared.Return(rented);
                        rented = ArrayPool<byte>.Shared.Rent(len);
                    }
                    stream.ReadExactly(rented.AsSpan(0, len));
                    onFile(i, rented.AsSpan(0, len));
                }
                else
                {
                    byte[] large = GC.AllocateUninitializedArray<byte>(len);
                    stream.ReadExactly(large);
                    onFile(i, large);
                }
            }
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [SupportedOSPlatform("windows")]
    private unsafe struct BatchSlot
    {
        internal nint Handle;
        internal byte* Buffer;
        internal int Capacity;
        internal NativeOverlapped* Overlapped;
        internal int Index;
        internal int FileLength;
        internal int ReadLength;
        internal int ReadSoFar;
        internal bool InFlight;
        internal bool Pending;
        internal long ReservedBytes;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe void ReadFilesBatchWindows(IReadOnlyList<string> paths, Action<int, ReadOnlySpan<byte>> onFile,
        bool noBuf, int queueDepth, int maxBufferBytes, long maxInFlightBytes, int maxInFlightHandles, CancellationToken ct)
    {
        const uint fileReadData = 0x00000001, fileReadAttributes = 0x00000080;
        const uint shareAll = 0x00000007, openExisting = 3;
        const uint overlappedFlag = 0x40000000, noBufferingFlag = 0x20000000, openReparsePoint = 0x00200000;
        const byte skipCompletionPortOnSuccess = 1;
        const int errorIoPending = 997, errorHandleEof = 38, waitTimeout = 258;

        int n = paths.Count;
        int depth = Math.Min(queueDepth, n);
        if (maxInFlightHandles > 0) depth = Math.Min(depth, maxInFlightHandles);
        if (depth < 1) depth = 1;
        int maxBuf = AlignUp(maxBufferBytes, 4096);
        uint flags = overlappedFlag | openReparsePoint | (noBuf ? noBufferingFlag : 0u);

        nint iocp = BatchNative.CreateIoCompletionPort(new nint(-1), 0, 0, 0);
        if (iocp == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateIoCompletionPort");

        var slots = new BatchSlot[depth];
        for (int s = 0; s < depth; s++)
        {
            slots[s].Handle = -1;
            slots[s].Index = -1;
            slots[s].Overlapped = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
        }

        int next = 0, completed = 0, inFlight = 0;
        long inFlightBytes = 0;

        static int AlignUp(int value, int align) => (value + align - 1) & ~(align - 1);

        void CloseSlot(ref BatchSlot slot)
        {
            if (slot.ReservedBytes > 0)
            {
                inFlightBytes -= slot.ReservedBytes;
                slot.ReservedBytes = 0;
            }
            if (slot.Handle != -1)
            {
                BatchNative.CloseHandle(slot.Handle);
                slot.Handle = -1;
            }
            slot.Index = -1;
            slot.FileLength = 0;
            slot.ReadLength = 0;
            slot.ReadSoFar = 0;
            slot.InFlight = false;
            slot.Pending = false;
        }

        void EnsureCapacity(ref BatchSlot slot, int required)
        {
            if (slot.Capacity >= required) return;
            int alloc = AlignUp(Math.Max(required, Math.Min(65536, maxBuf)), 4096);
            byte* nextBuf = (byte*)NativeMemory.AlignedAlloc((nuint)alloc, 4096);
            if (slot.Buffer != null) NativeMemory.AlignedFree(slot.Buffer);
            slot.Buffer = nextBuf;
            slot.Capacity = alloc;
        }

        static bool SubmitRead(ref BatchSlot slot, out uint immediateBytes, out int error)
        {
            NativeMemory.Clear(slot.Overlapped, (nuint)sizeof(NativeOverlapped));
            slot.Overlapped->OffsetLow = slot.ReadSoFar;
            slot.Overlapped->OffsetHigh = 0;
            uint remaining = (uint)(slot.ReadLength - slot.ReadSoFar);
            if (BatchNative.ReadFile(slot.Handle, slot.Buffer + slot.ReadSoFar, remaining, out immediateBytes, slot.Overlapped))
            {
                error = 0;
                return true;
            }
            error = Marshal.GetLastPInvokeError();
            return false;
        }

        void FinishSlot(int s, uint bytes)
        {
            ref var slot = ref slots[s];
            int index = slot.Index;
            slot.ReadSoFar = checked(slot.ReadSoFar + (int)bytes);
            while (slot.ReadSoFar < slot.FileLength)
            {
                if (bytes == 0)
                {
                    CloseSlot(ref slot);
                    throw new IOException($"Unexpected end of file while reading: {paths[index]}");
                }
                if (SubmitRead(ref slot, out bytes, out int err))
                {
                    slot.ReadSoFar = checked(slot.ReadSoFar + (int)bytes);
                    continue;
                }
                if (err == errorIoPending)
                {
                    slot.InFlight = true;
                    inFlight++;
                    return;
                }
                CloseSlot(ref slot);
                if (err == errorHandleEof) throw new IOException($"Unexpected end of file while reading: {paths[index]}");
                throw new Win32Exception(err, "ReadFile " + paths[index]);
            }
            int fileLen = slot.FileLength;
            byte* buf = slot.Buffer;
            CloseSlot(ref slot);
            completed++;
            onFile(index, new ReadOnlySpan<byte>(buf, fileLen));
        }

        bool TryIssue(int s)
        {
            ref var slot = ref slots[s];
            if (!slot.Pending) return false;
            if (maxInFlightBytes > 0 && slot.ReservedBytes == 0 && inFlightBytes > 0 &&
                inFlightBytes + slot.ReadLength > maxInFlightBytes)
                return false;
            if (slot.ReservedBytes == 0)
            {
                slot.ReservedBytes = slot.ReadLength;
                inFlightBytes += slot.ReservedBytes;
            }
            slot.Pending = false;
            if (SubmitRead(ref slot, out uint immediate, out int readErr))
            {
                FinishSlot(s, immediate);
                return true;
            }
            if (readErr == errorIoPending)
            {
                slot.InFlight = true;
                inFlight++;
                return true;
            }
            int failedIndex = slot.Index;
            CloseSlot(ref slot);
            if (readErr == errorHandleEof) throw new IOException($"Unexpected end of file while reading: {(failedIndex >= 0 ? paths[failedIndex] : "?")}");
            throw new Win32Exception(readErr, "ReadFile " + (failedIndex >= 0 ? paths[failedIndex] : "?"));
        }

        void Pump(int s)
        {
            while (next < n)
            {
                ct.ThrowIfCancellationRequested();
                ref var slot = ref slots[s];
                if (slot.Handle != -1) return;
                int index = next++;
                string path = paths[index];
                ArgumentException.ThrowIfNullOrWhiteSpace(path);
                string longPath = Native.LongPath(path);
                nint handle = BatchNative.CreateFileW(longPath, fileReadData | fileReadAttributes, shareAll, 0, openExisting, flags, 0);
                if (handle == -1)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err == 5 /* ERROR_ACCESS_DENIED */)
                    {
                        uint attr = BatchNative.GetFileAttributesW(longPath);
                        if (attr != uint.MaxValue && ((FileAttributes)attr & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                            throw new IOException("Expected a regular file without links: " + path);
                    }
                    throw new Win32Exception(err, path);
                }

                FileAttributes attrs;
                long length;
                if (!BatchNative.TryQueryOpenInfo(handle, out attrs, out length))
                {
                    int err = Marshal.GetLastPInvokeError();
                    BatchNative.CloseHandle(handle);
                    throw new Win32Exception(err, "QueryFileInfo " + path);
                }
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                {
                    BatchNative.CloseHandle(handle);
                    throw new IOException("Expected a regular file without links: " + path);
                }
                if (length == 0)
                {
                    BatchNative.CloseHandle(handle);
                    completed++;
                    onFile(index, ReadOnlySpan<byte>.Empty);
                    continue;
                }
                if (length > maxBuf)
                {
                    BatchNative.CloseHandle(handle);
                    NoLinks(path);
                    if (length > Array.MaxLength)
                        throw new IOException($"File exceeds maximum span length ({length} bytes): {path}");
                    byte[] large = GC.AllocateUninitializedArray<byte>((int)length);
                    using (var fs = new FileStream(longPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        fs.ReadExactly(large);
                    completed++;
                    onFile(index, large);
                    continue;
                }

                int fileLen = (int)length;
                int readLen = noBuf ? AlignUp(fileLen, 4096) : fileLen;
                if (BatchNative.CreateIoCompletionPort(handle, iocp, (nuint)s, 0) == 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    BatchNative.CloseHandle(handle);
                    throw new Win32Exception(err, "CreateIoCompletionPort " + path);
                }
                if (!BatchNative.SetFileCompletionNotificationModes(handle, skipCompletionPortOnSuccess))
                {
                    int err = Marshal.GetLastPInvokeError();
                    BatchNative.CloseHandle(handle);
                    throw new Win32Exception(err, "SetFileCompletionNotificationModes " + path);
                }

                EnsureCapacity(ref slot, readLen);
                slot.Handle = handle;
                slot.Index = index;
                slot.FileLength = fileLen;
                slot.ReadLength = readLen;
                slot.ReadSoFar = 0;
                slot.InFlight = false;
                slot.Pending = true;
                slot.ReservedBytes = 0;

                if (!TryIssue(s)) return;
                if (slots[s].Handle != -1) return;
            }
        }

        try
        {
            for (int s = 0; s < depth && next < n; s++) Pump(s);
            while (completed < n)
            {
                ct.ThrowIfCancellationRequested();
                bool progressed = false;
                for (int s = 0; s < depth; s++)
                {
                    if (!slots[s].Pending) continue;
                    if (TryIssue(s))
                    {
                        progressed = true;
                        if (slots[s].Handle == -1 && next < n) Pump(s);
                    }
                }
                if (completed >= n) break;
                if (progressed) continue;
                if (inFlight == 0)
                {
                    bool pumped = false;
                    for (int s = 0; s < depth && next < n; s++)
                    {
                        if (slots[s].Handle != -1) continue;
                        Pump(s);
                        pumped = true;
                    }
                    if (completed >= n) break;
                    if (inFlight == 0 && !pumped)
                        throw new InvalidOperationException("Batch read pipeline stalled without in-flight work.");
                    continue;
                }
                bool ok = BatchNative.GetQueuedCompletionStatus(iocp, out uint bytes, out nuint key, out NativeOverlapped* overlapped, 100);
                if (!ok)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (overlapped == null && err == waitTimeout)
                    {
                        ct.ThrowIfCancellationRequested();
                        continue;
                    }
                    if (overlapped != null && key < (nuint)depth && slots[(int)key].InFlight)
                    {
                        slots[(int)key].InFlight = false;
                        inFlight--;
                        int failedIdx = slots[(int)key].Index;
                        CloseSlot(ref slots[(int)key]);
                        throw new Win32Exception(err, failedIdx >= 0 ? paths[failedIdx] : "GetQueuedCompletionStatus");
                    }
                    throw new Win32Exception(err, "GetQueuedCompletionStatus");
                }
                int doneSlot = (int)key;
                if ((uint)doneSlot >= (uint)depth || !slots[doneSlot].InFlight || slots[doneSlot].Overlapped != overlapped)
                    throw new InvalidDataException("Unexpected IOCP completion packet.");
                slots[doneSlot].InFlight = false;
                inFlight--;
                FinishSlot(doneSlot, bytes);
                if (!slots[doneSlot].InFlight && slots[doneSlot].Handle == -1 && next < n) Pump(doneSlot);
            }
        }
        finally
        {
            // Never free overlapped structs or DMA buffers while kernel I/O is still pending on them.
            if (inFlight > 0)
            {
                for (int s = 0; s < depth; s++)
                    if (slots[s].InFlight && slots[s].Handle != -1)
                        _ = BatchNative.CancelIoEx(slots[s].Handle, slots[s].Overlapped);
                while (inFlight > 0)
                {
                    bool ok = BatchNative.GetQueuedCompletionStatus(iocp, out _, out nuint key, out NativeOverlapped* ov, 0xFFFFFFFF);
                    if (ov == null && !ok) break;
                    if (key < (nuint)depth && slots[(int)key].InFlight)
                    {
                        slots[(int)key].InFlight = false;
                        inFlight--;
                    }
                }
            }
            for (int s = 0; s < depth; s++)
            {
                if (slots[s].Handle != -1) BatchNative.CloseHandle(slots[s].Handle);
                if (slots[s].Buffer != null) NativeMemory.AlignedFree(slots[s].Buffer);
                if (slots[s].Overlapped != null) NativeMemory.Free(slots[s].Overlapped);
            }
            BatchNative.CloseHandle(iocp);
        }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe class BatchNative
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatusBlock { internal nint Status; internal nuint Information; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NetworkOpenInfo
        {
            internal long CreationTime, LastAccessTime, LastWriteTime, ChangeTime, AllocationSize, EndOfFile;
            internal FileAttributes Attributes;
            internal uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            internal long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
            internal FileAttributes Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StandardInfo
        {
            internal long AllocationSize, EndOfFile;
            internal uint NumberOfLinks;
            internal byte DeletePending, Directory;
        }

        internal static bool TryQueryOpenInfo(nint handle, out FileAttributes attributes, out long length)
        {
            const int fileNetworkOpenInformation = 34;
            int status = NtQueryInformationFile(handle, out var io, out var info, sizeof(NetworkOpenInfo), fileNetworkOpenInformation);
            if (status == 0 && io.Information >= 52)
            {
                attributes = info.Attributes;
                length = info.EndOfFile;
                return true;
            }
            if (GetFileInformationByHandleEx(handle, 0 /* FileBasicInfo */, out BasicInfo basic, sizeof(BasicInfo)) &&
                GetFileInformationByHandleEx(handle, 1 /* FileStandardInfo */, out StandardInfo std, sizeof(StandardInfo)))
            {
                attributes = basic.Attributes;
                length = std.EndOfFile;
                return true;
            }
            attributes = default;
            length = 0;
            return false;
        }

        [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern nint CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
        [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint GetFileAttributesW(string name);
        [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
        internal static extern bool ReadFile(nint handle, byte* buffer, uint toRead, out uint read, NativeOverlapped* overlapped);
        [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
        internal static extern bool CloseHandle(nint handle);
        [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
        internal static extern nint CreateIoCompletionPort(nint fileHandle, nint existingCompletionPort, nuint completionKey, uint concurrency);
        [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
        internal static extern bool GetQueuedCompletionStatus(nint port, out uint bytes, out nuint key, out NativeOverlapped* overlapped, uint timeout);
        [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
        internal static extern bool SetFileCompletionNotificationModes(nint handle, byte flags);
        [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
        internal static extern bool CancelIoEx(nint handle, NativeOverlapped* overlapped);
        [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(nint handle, int infoClass, out BasicInfo info, int size);
        [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(nint handle, int infoClass, out StandardInfo info, int size);
        [DllImport("ntdll", ExactSpelling = true)]
        private static extern int NtQueryInformationFile(nint handle, out IoStatusBlock io, out NetworkOpenInfo info, int size, int infoClass);
    }
}
