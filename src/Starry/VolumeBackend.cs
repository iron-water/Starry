using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace Starry;

public static partial class Trees
{
    // Select the implementation once. A probe of both endpoints still decides whether the
    // operation may use it; no per-entry filesystem probes in a directory worker.
    private static readonly IVolumeBackend CopyBackend = new PhysicalCopy();
    private static readonly IVolumeBackend PlatformBackend = OperatingSystem.IsWindows() ? new WindowsBlockClone()
        : OperatingSystem.IsLinux() ? new LinuxReflink()
        : OperatingSystem.IsMacOS() ? new DarwinClone() : CopyBackend;

    private static IVolumeBackend FileBackend(uint cluster, CloneMode mode) =>
        cluster == 0 || mode == CloneMode.PhysicalCopy ? CopyBackend : PlatformBackend;

    private readonly record struct RangeRequest(SafeFileHandle Source, SafeFileHandle Destination,
        long SourceOffset, long DestinationOffset, long Length, long OutputLength, bool AllowIntegritySync,
        string SourceName, string DestinationName, CloneOptions Options);

    private interface IVolumeBackend
    {
        VolumeCapabilities Probe(string path);
        CloneReport CopyFile(in FileMeta file, uint cluster, CloneOptions options, ref byte[]? buffer,
            bool verifyExactSize, Meter? meter, CancellationToken ct);
        // False requires overwriting the entire attempted range, including any mapped prefix.
        bool TryCloneRange(in RangeRequest request, ref int fallbacks, CancellationToken ct) => false;
        // Directory copy is distinct from snapshotting. No platform currently advertises it.
        // A declining implementation leaves the destination absent so the normal walker owns it.
        CloneReport? TryCloneDirectory(string source, string destination, CloneOptions options, CancellationToken ct) => null;
        IChangeSource? OpenChangeSource(VolumeCapabilities volume, bool tryNames, bool decodeNames) => null;
    }

    // Snapshot operations require a backend-specific identity proof (including the expected
    // source for a subsequent fork). No untyped filesystem name or generation comparison.
    private interface ISnapshotBackend<TIdentity> : IVolumeBackend where TIdentity : struct
    {
        bool TrySnapshot(string source, string destination, bool readOnly, out TIdentity created, TIdentity? expectedSource);
    }

    internal static bool TrySnapshot(string source, string destination, bool readOnly, out BtrfsInfo created,
        BtrfsInfo? expectedSource = null)
    {
        created = default;
        return PlatformBackend is ISnapshotBackend<BtrfsInfo> snapshots &&
            snapshots.TrySnapshot(source, destination, readOnly, out created, expectedSource);
    }

    // USN APIs require a real journal. Other consumers must do a verified full scan when
    // unavailable; a change stamp, candidate list or failed open is never an empty journal.
    internal static IChangeSource OpenChangeSource(VolumeCapabilities volume, bool tryNames = false, bool decodeNames = true) =>
        PlatformBackend.OpenChangeSource(volume, tryNames, decodeNames) ??
        throw new NotSupportedException("No complete change journal is available for this volume.");

    internal static uint RangeClusterForTree(string source, string destination, CloneMode mode) =>
        Cluster(source, Path.Combine(destination, "entry"), mode, range: true);

    internal static bool TryCloneSpliceRange(CloneOptions options, SafeFileHandle source, SafeFileHandle destination,
        long sourceOffset, long destinationOffset, long aligned, long totalOutputLength, bool allowIntegritySync,
        string sourceName, string destName, ref int fallbacks, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (options.Mode == CloneMode.PhysicalCopy || aligned <= 0) return false;
        var request = new RangeRequest(source, destination, sourceOffset, destinationOffset, aligned, totalOutputLength,
            allowIntegritySync, sourceName, destName, options);
        return PlatformBackend.TryCloneRange(request, ref fallbacks, ct);
    }

    private sealed class WindowsBlockClone : IVolumeBackend
    {
        public VolumeCapabilities Probe(string path) => Native.ProbeWindows(path);

        public IChangeSource? OpenChangeSource(VolumeCapabilities volume, bool tryNames, bool decodeNames) =>
            volume.SupportsUsn ? new UsnChangeSource(volume.VolumeId!, tryNames, decodeNames) : null;

        public CloneReport CopyFile(in FileMeta file, uint cluster, CloneOptions options, ref byte[]? buffer,
            bool verifyExactSize, Meter? meter, CancellationToken ct) =>
            CopyFileWindows(file.SourcePath, file.DestPath, file.Length, file.FileTimeUtc, file.IsSparse,
                cluster, options, ref buffer, verifyExactSize, meter, ct, creationFileTime: file.CreationFileTime);

        public bool TryCloneRange(in RangeRequest request, ref int fallbacks, CancellationToken ct)
        {
            bool tryIntegrity = request.AllowIntegritySync && request.DestinationOffset == 0;
            while (true)
            {
                try
                {
                    Native.CloneRanges(request.Source, request.Destination, request.Length, ct,
                        request.SourceOffset, request.DestinationOffset, request.Options.AtomicSourceClone,
                        request.Options.FlushSourceBeforeClone);
                    return true;
                }
                catch (Win32Exception ex)
                {
                    // Integrity can only be changed before the first span: synchronization truncates
                    // the destination. Never discard an earlier piece to retry a later clone.
                    if (tryIntegrity && ex.NativeErrorCode is 50 or 87 &&
                        Native.TrySyncIntegrityInformation(request.Source, request.Destination))
                    {
                        tryIntegrity = false;
                        Native.SetEndOfFile(request.Destination, request.OutputLength);
                        continue;
                    }
                    if (request.Options.Mode != CloneMode.Auto || ex.NativeErrorCode is not (1 or 5 or 17 or 50 or 87 or 347 or 1314))
                        throw;
                    if (ex.NativeErrorCode == 347) fallbacks++;
                    return false;
                }
            }
        }
    }

    private sealed class LinuxReflink : ISnapshotBackend<BtrfsInfo>
    {
        public VolumeCapabilities Probe(string path) => ProbeLinux(path);

        public CloneReport CopyFile(in FileMeta file, uint cluster, CloneOptions options, ref byte[]? buffer,
            bool verifyExactSize, Meter? meter, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            return CopyFileLinux(file.SourcePath, file.DestPath, file.LastWriteUtc, options, cluster, buffer, meter, ct);
        }

        public bool TryCloneRange(in RangeRequest request, ref int fallbacks, CancellationToken ct)
        {
            if (Native.TryCloneRangeLinux(request.Source, request.Destination, request.SourceOffset,
                    request.DestinationOffset, request.Length, out int errno)) return true;
            if (request.Options.Mode == CloneMode.Auto && IsLinuxCloneFallback(errno)) return false;
            throw CloneFailure(errno, request.SourceName, request.DestinationName, linux: true);
        }

        public bool TrySnapshot(string source, string destination, bool readOnly, out BtrfsInfo created, BtrfsInfo? expectedSource) =>
            Btrfs.TrySnapshot(source, destination, readOnly, out created, expectedSource);
    }

    private sealed class DarwinClone : IVolumeBackend
    {
        public VolumeCapabilities Probe(string path) => ProbeDarwin(path);

        public CloneReport CopyFile(in FileMeta file, uint cluster, CloneOptions options, ref byte[]? buffer,
            bool verifyExactSize, Meter? meter, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
            return CopyFileDarwin(file.SourcePath, file.DestPath, file.LastWriteUtc, options, cluster, buffer, meter, ct);
        }
    }

    private sealed class PhysicalCopy : IVolumeBackend
    {
        public VolumeCapabilities Probe(string path) => new(null, null, 0, false, null,
            "Native block cloning is only implemented on Windows, Linux and macOS.");

        public CloneReport CopyFile(in FileMeta file, uint cluster, CloneOptions options, ref byte[]? buffer,
            bool verifyExactSize, Meter? meter, CancellationToken ct) =>
            OperatingSystem.IsWindows()
                ? CopyFileWindows(file.SourcePath, file.DestPath, file.Length, file.FileTimeUtc, file.IsSparse,
                    0, options, ref buffer, verifyExactSize, meter, ct, creationFileTime: file.CreationFileTime)
                : CopyFilePhysicalPortable(file.SourcePath, file.DestPath, file.LastWriteUtc, options, buffer, meter, ct);
    }
}
