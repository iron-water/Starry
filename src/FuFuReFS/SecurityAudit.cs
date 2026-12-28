using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

/// <summary>Outcome of one ACL or named-stream read in an explicit offline security audit.</summary>
public enum SecurityAuditStatus
{
    /// <summary>The requested metadata was read successfully.</summary>
    Ok,
    /// <summary>The caller lacks access to the requested metadata (ERROR_ACCESS_DENIED).</summary>
    AccessDenied,
    /// <summary>The entry or target path was not found.</summary>
    NotFound,
    /// <summary>The path is, or passes through, a reparse point; links are never followed or inspected.</summary>
    ReparsePoint,
    /// <summary>The result exceeded a configured size limit.</summary>
    TooLarge,
    /// <summary>The file system does not provide the requested metadata.</summary>
    Unsupported,
    /// <summary>Another failure occurred; the failure record carries the Win32 code when available.</summary>
    Error
}

/// <summary>Details of one failed ACL or ADS probe. A non-<see cref="SecurityAuditStatus.Ok"/> status means the entry
/// was not verified, so the containing report is neither complete nor clean.</summary>
public readonly record struct SecurityAuditFailure(SecurityAuditStatus Status, int ErrorCode, string Message);

/// <summary>One named data stream found on an entry. The name excludes the leading ':' and trailing ':$DATA' type
/// suffix (for example "Zone.Identifier"). The unnamed default stream is never listed.</summary>
public sealed record SecurityAuditStream(string Name, long Size);

/// <summary>Read-only ACL and named data stream findings for one file-system entry.</summary>
public sealed record SecurityAuditEntry
{
    /// <summary>Path relative to the audited root with platform separators; empty for the root itself.</summary>
    public required string RelativePath { get; init; }
    /// <summary>True when the entry is a directory (reparse-point directories keep their directory bit).</summary>
    public bool IsDirectory { get; init; }
    /// <summary>True when the entry is a reparse point that was deliberately not followed.</summary>
    public bool IsLink { get; init; }
    /// <summary>Outcome of the owner/group/DACL read on the protected handle.</summary>
    public SecurityAuditStatus AclStatus { get; init; }
    /// <summary>Outcome of the named data stream read on the protected handle.</summary>
    public SecurityAuditStatus StreamsStatus { get; init; }
    /// <summary>Owner SID string (for example "S-1-5-32-544"), or null when absent or unavailable.</summary>
    public string? Owner { get; init; }
    /// <summary>Primary group SID string, or null when absent or unavailable.</summary>
    public string? Group { get; init; }
    /// <summary>False when the descriptor has no DACL (including a NULL DACL, which grants everyone full access);
    /// null when the ACL could not be read.</summary>
    public bool? DaclPresent { get; init; }
    /// <summary>True when SE_DACL_PROTECTED is set on the descriptor; null when the ACL could not be read.</summary>
    public bool? DaclProtected { get; init; }
    /// <summary>Number of ACEs in the DACL (0 for an absent or empty DACL); null when unavailable.</summary>
    public int? DaclAceCount { get; init; }
    /// <summary>Uppercase SHA-256 of the raw DACL bytes for comparing ACLs across entries; null when unavailable.</summary>
    public string? DaclSha256 { get; init; }
    /// <summary>Named $DATA streams excluding the unnamed default stream.</summary>
    public IReadOnlyList<SecurityAuditStream> NamedStreams { get; init; } = [];
    public SecurityAuditFailure? AclFailure { get; init; }
    public SecurityAuditFailure? StreamsFailure { get; init; }
    /// <summary>Set on a directory whose children could not be fully listed.</summary>
    public SecurityAuditFailure? EnumerationFailure { get; init; }
    /// <summary>True only when ACL, streams and (for directories) enumeration all completed.</summary>
    public bool Complete => AclStatus == SecurityAuditStatus.Ok && StreamsStatus == SecurityAuditStatus.Ok &&
        EnumerationFailure is null;
    public bool HasNamedStreams => NamedStreams.Count != 0;
}

/// <summary>Boundaries for one explicit offline security audit.</summary>
public sealed record SecurityAuditOptions
{
    public const int DefaultMaxEntries = 1_000_000;
    public const int DefaultMaxDepth = 128;
    public const int DefaultMaxSecurityDescriptorBytes = 64 * 1024;
    public const int DefaultMaxStreamBufferBytes = 64 * 1024;

    /// <summary>Upper bound for recorded entries (root included). Default 1,000,000. Exceeding it stops the scan and
    /// marks the report truncated.</summary>
    public int MaxEntries { get; init; } = DefaultMaxEntries;
    /// <summary>Deepest relative depth audited; the root is depth 0. Default 128. Entries below the limit are skipped
    /// and mark the report truncated.</summary>
    public int MaxDepth { get; init; } = DefaultMaxDepth;
    /// <summary>Largest security descriptor accepted, in bytes. Default 64 KiB.</summary>
    public int MaxSecurityDescriptorBytes { get; init; } = DefaultMaxSecurityDescriptorBytes;
    /// <summary>Largest buffer used to enumerate named streams, in bytes. Default 64 KiB.</summary>
    public int MaxStreamBufferBytes { get; init; } = DefaultMaxStreamBufferBytes;
}

/// <summary>Findings of one explicit offline ACL/ADS audit of a file or a directory tree.</summary>
public sealed record SecurityAuditReport
{
    public required string Root { get; init; }
    /// <summary>Audited entries in discovery order; the root entry is always first when present.</summary>
    public required IReadOnlyList<SecurityAuditEntry> Entries { get; init; }
    /// <summary>True when MaxEntries or MaxDepth stopped the scan before the tree was exhausted.</summary>
    public bool Truncated { get; init; }
    /// <summary>Explains truncation; null when no limit was hit.</summary>
    public string? IncompleteReason { get; init; }
    public long EntriesWithNamedStreams { get; init; }
    public long NamedStreams { get; init; }
    public long AclFailures { get; init; }
    public long StreamFailures { get; init; }
    public long EnumerationFailures { get; init; }
    public long Links { get; init; }
    /// <summary>Entries with readable ACL data whose descriptor has no DACL (including NULL DACL).</summary>
    public long NullDaclEntries { get; init; }
    /// <summary>Entries whose present DACL has zero ACEs (deny-all).</summary>
    public long EmptyDaclEntries { get; init; }
    public long Files => Entries.Count(e => !e.IsDirectory && !e.IsLink);
    public long Directories => Entries.Count(e => e.IsDirectory && !e.IsLink);
    /// <summary>True only when every entry was inspected for ACLs, named streams and directory listings without an
    /// error, denial, link skip or truncation. False explicitly means the tree cannot be presumed clean.</summary>
    public bool Complete => !Truncated && IncompleteReason is null && AclFailures == 0 && StreamFailures == 0 &&
        EnumerationFailures == 0;
    /// <summary>True only when <see cref="Complete"/> is true, every ACL has owner, group and a present non-empty DACL,
    /// and no named data stream exists. It does not judge whether an ACL matches a site default; compare
    /// <see cref="SecurityAuditEntry.DaclSha256"/> with an expected baseline for that.</summary>
    public bool Clean => Complete && NamedStreams == 0 && NullDaclEntries == 0 && EmptyDaclEntries == 0 &&
        Entries.All(e => e.Owner is not null && e.Group is not null);
}

public static partial class ReFS
{
    /// <summary>
    /// Explicit, read-only, offline audit of Windows owner/group/DACL and named data streams (ADS). This is a
    /// standalone compliance probe; it is never called by Clone, Sync, Fork, Checkpoint or any other hot path.
    /// <para>
    /// Each entry is opened once through <c>OBJ_DONT_REPARSE</c> with a read-only handle carrying
    /// <c>READ_CONTROL | FILE_READ_ATTRIBUTES</c> (plus <c>FILE_LIST_DIRECTORY</c> for directories). The owner,
    /// group and DACL are read from that same handle with <c>GetSecurityInfo</c>, and named data streams with
    /// <c>NtQueryInformationFile(FileStreamInformation)</c>; paths are never followed through links and no file data
    /// is read. Reparse points are recorded as <see cref="SecurityAuditStatus.ReparsePoint"/> and are not descended.
    /// </para>
    /// <para>
    /// Failures are never swallowed: a missing entry, access denial, sharing violation, unsupported file system,
    /// size limit or truncation is kept on the entry or report and leaves <see cref="SecurityAuditReport.Complete"/>
    /// and <see cref="SecurityAuditReport.Clean"/> false, so an incomplete audit can never be mistaken for a clean tree.
    /// Cancellation is observed between entries and while waiting for native buffers and throws
    /// <see cref="OperationCanceledException"/>. On non-Windows platforms this method throws
    /// <see cref="PlatformNotSupportedException"/>.
    /// </para>
    /// </summary>
    public static SecurityAuditReport AuditSecurity(string path, SecurityAuditOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Offline ACL and alternate data stream auditing requires Windows.");
        options ??= new SecurityAuditOptions();
        if (options.MaxEntries < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "SecurityAuditOptions.MaxEntries must be positive.");
        if (options.MaxDepth < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "SecurityAuditOptions.MaxDepth must not be negative.");
        if (options.MaxSecurityDescriptorBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "SecurityAuditOptions.MaxSecurityDescriptorBytes must be positive.");
        if (options.MaxStreamBufferBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "SecurityAuditOptions.MaxStreamBufferBytes must be positive.");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return new SecurityAuditScanner(root, options, cancellationToken).Run();
    }
}

internal sealed class SecurityAuditScanner
{
    private const int DirectoryBufferBytes = 64 * 1024;
    private readonly string _root;
    private readonly SecurityAuditOptions _options;
    private readonly CancellationToken _ct;
    private readonly List<SecurityAuditEntry> _entries = [];
    private readonly Queue<PendingDirectory> _pending = new();
    private readonly byte[] _directoryBuffer = new byte[DirectoryBufferBytes];
    private bool _truncated;
    private bool _stop;
    private string? _incompleteReason;

    internal SecurityAuditScanner(string root, SecurityAuditOptions options, CancellationToken ct)
    {
        _root = root;
        _options = options;
        _ct = ct;
    }

    private readonly record struct PendingDirectory(string LongPath, string RelativePath, int Depth);

    internal SecurityAuditReport Run()
    {
        string longRoot = Native.LongPath(_root);
        if (SecurityAuditNative.TryOpen(longRoot, directory: false, out var fileHandle, out var failure, out bool wrongType))
        {
            using (fileHandle) AuditOpen(fileHandle, longRoot, "", isDirectory: false, depth: 0);
            return BuildReport();
        }
        if (!wrongType)
        {
            AddFailureEntry("", isDirectory: false, isLink: failure.Status == SecurityAuditStatus.ReparsePoint, failure);
            return BuildReport();
        }
        if (!SecurityAuditNative.TryOpen(longRoot, directory: true, out var rootHandle, out failure, out _))
        {
            AddFailureEntry("", isDirectory: true, isLink: failure.Status == SecurityAuditStatus.ReparsePoint, failure);
            return BuildReport();
        }
        using (rootHandle) AuditOpen(rootHandle, longRoot, "", isDirectory: true, depth: 0);
        while (_pending.Count > 0 && !_stop)
        {
            _ct.ThrowIfCancellationRequested();
            var directory = _pending.Dequeue();
            if (SecurityAuditNative.TryOpen(directory.LongPath, directory: true, out var handle, out var openFailure, out bool typeChanged))
            {
                using (handle) AuditOpen(handle, directory.LongPath, directory.RelativePath, isDirectory: true, depth: directory.Depth);
                continue;
            }
            var reported = openFailure;
            if (typeChanged)
            {
                if (SecurityAuditNative.TryOpen(directory.LongPath, directory: false, out var file, out var fileFailure, out _))
                {
                    using (file) AuditOpen(file, directory.LongPath, directory.RelativePath, isDirectory: false, depth: directory.Depth);
                    continue;
                }
                reported = fileFailure;
            }
            AddFailureEntry(directory.RelativePath, isDirectory: true,
                isLink: reported.Status == SecurityAuditStatus.ReparsePoint, reported);
        }
        return BuildReport();
    }

    private void AuditOpen(SafeFileHandle handle, string longPath, string relativePath, bool isDirectory, int depth)
    {
        bool aclOk = SecurityAuditNative.TryQueryAcl(handle, _options.MaxSecurityDescriptorBytes, out var acl, out var aclFailure);
        bool streamsOk = SecurityAuditNative.TryQueryStreams(handle, _options.MaxStreamBufferBytes, _ct,
            out var streams, out var streamsFailure);
        var entry = new SecurityAuditEntry
        {
            RelativePath = relativePath,
            IsDirectory = isDirectory,
            AclStatus = aclOk ? SecurityAuditStatus.Ok : aclFailure.Status,
            StreamsStatus = streamsOk ? SecurityAuditStatus.Ok : streamsFailure.Status,
            Owner = aclOk ? acl.Owner : null,
            Group = aclOk ? acl.Group : null,
            DaclPresent = aclOk ? acl.DaclPresent : null,
            DaclProtected = aclOk ? acl.DaclProtected : null,
            DaclAceCount = aclOk ? acl.DaclAceCount : null,
            DaclSha256 = aclOk ? acl.DaclSha256 : null,
            NamedStreams = streams,
            AclFailure = aclOk ? (SecurityAuditFailure?)null : aclFailure,
            StreamsFailure = streamsOk ? (SecurityAuditFailure?)null : streamsFailure
        };
        _entries.Add(entry);
        if (!isDirectory) return;
        int index = _entries.Count - 1;
        var enumFailure = ListChildren(handle, longPath, relativePath, depth);
        if (enumFailure is not null) _entries[index] = entry with { EnumerationFailure = enumFailure };
    }

    private SecurityAuditFailure? ListChildren(SafeFileHandle handle, string parentLongPath, string parentRelative, int parentDepth)
    {
        int childDepth = parentDepth + 1;
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            if (!SecurityAuditNative.TryReadDirectory(handle, _directoryBuffer, out int error))
            {
                if (error == 18) return null; // ERROR_NO_MORE_FILES
                return SecurityAuditNative.FromWin32(error);
            }
            int offset = 0;
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                int remaining = DirectoryBufferBytes - offset;
                if (offset < 0 || remaining < 88) return MalformedDirectory();
                int next = BitConverter.ToInt32(_directoryBuffer, offset);
                int nameBytes = BitConverter.ToInt32(_directoryBuffer, offset + 60);
                uint attributeBits = BitConverter.ToUInt32(_directoryBuffer, offset + 56);
                if (nameBytes <= 0 || (nameBytes & 1) != 0 || nameBytes > remaining - 88 ||
                    next != 0 && (next < 88 + nameBytes || next > remaining - 88))
                    return MalformedDirectory();
                var chars = MemoryMarshal.Cast<byte, char>(_directoryBuffer.AsSpan(offset + 88, nameBytes));
                string name = new string(chars);
                if (name != "." && name != "..")
                {
                    if (!VisitChild(name, (FileAttributes)attributeBits, parentLongPath, parentRelative, childDepth))
                        return null;
                }
                if (next == 0) break;
                offset += next;
            }
        }
    }

    private bool VisitChild(string name, FileAttributes attributes, string parentLongPath, string parentRelative, int depth)
    {
        _ct.ThrowIfCancellationRequested();
        if (depth > _options.MaxDepth)
        {
            MarkTruncated($"Maximum depth ({_options.MaxDepth}) reached; deeper entries were not audited.", stop: false);
            return false;
        }
        if (_entries.Count + _pending.Count >= _options.MaxEntries)
        {
            MarkTruncated($"Maximum entries ({_options.MaxEntries}) reached; the scan stopped.", stop: true);
            return false;
        }
        string relative = parentRelative.Length == 0 ? name : parentRelative + Path.DirectorySeparatorChar + name;
        string longPath = parentLongPath[^1] == '\\' ? parentLongPath + name : parentLongPath + "\\" + name;
        bool isDirectory = (attributes & FileAttributes.Directory) != 0;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            AddLinkEntry(relative, isDirectory);
            return true;
        }
        if (isDirectory)
        {
            _pending.Enqueue(new(longPath, relative, depth));
            return true;
        }
        AuditChildFile(longPath, relative, depth);
        return true;
    }

    private void AuditChildFile(string longPath, string relativePath, int depth)
    {
        if (SecurityAuditNative.TryOpen(longPath, directory: false, out var handle, out var failure, out bool wrongType))
        {
            using (handle) AuditOpen(handle, longPath, relativePath, isDirectory: false, depth: depth);
            return;
        }
        if (wrongType)
        {
            // The entry changed from a file to a directory between listing and open.
            _pending.Enqueue(new(longPath, relativePath, depth));
            return;
        }
        AddFailureEntry(relativePath, isDirectory: false, isLink: failure.Status == SecurityAuditStatus.ReparsePoint, failure);
    }

    private void AddLinkEntry(string relativePath, bool isDirectory)
    {
        var failure = new SecurityAuditFailure(SecurityAuditStatus.ReparsePoint, 0, "Reparse points are not followed or inspected.");
        _entries.Add(new SecurityAuditEntry
        {
            RelativePath = relativePath,
            IsDirectory = isDirectory,
            IsLink = true,
            AclStatus = SecurityAuditStatus.ReparsePoint,
            StreamsStatus = SecurityAuditStatus.ReparsePoint,
            AclFailure = failure,
            StreamsFailure = failure
        });
    }

    private void AddFailureEntry(string relativePath, bool isDirectory, bool isLink, SecurityAuditFailure failure)
    {
        _entries.Add(new SecurityAuditEntry
        {
            RelativePath = relativePath,
            IsDirectory = isDirectory,
            IsLink = isLink,
            AclStatus = failure.Status,
            StreamsStatus = failure.Status,
            AclFailure = failure,
            StreamsFailure = failure
        });
    }

    private void MarkTruncated(string reason, bool stop)
    {
        _truncated = true;
        _incompleteReason ??= reason;
        if (stop) _stop = true;
    }

    private static SecurityAuditFailure MalformedDirectory() =>
        new(SecurityAuditStatus.Error, 13, "Malformed FILE_ID_EXTD_DIR_INFO.");

    private SecurityAuditReport BuildReport()
    {
        long aclFailures = 0, streamFailures = 0, enumerationFailures = 0, withStreams = 0, namedStreams = 0;
        long links = 0, nullDacl = 0, emptyDacl = 0;
        foreach (var entry in _entries)
        {
            if (entry.AclStatus != SecurityAuditStatus.Ok) aclFailures++;
            if (entry.StreamsStatus != SecurityAuditStatus.Ok) streamFailures++;
            if (entry.EnumerationFailure is not null) enumerationFailures++;
            if (entry.NamedStreams.Count != 0)
            {
                withStreams++;
                namedStreams += entry.NamedStreams.Count;
            }
            if (entry.IsLink) links++;
            if (entry.DaclPresent is false) nullDacl++;
            else if (entry.DaclPresent is true && entry.DaclAceCount == 0) emptyDacl++;
        }
        return new SecurityAuditReport
        {
            Root = _root,
            Entries = _entries.AsReadOnly(),
            Truncated = _truncated,
            IncompleteReason = _incompleteReason,
            EntriesWithNamedStreams = withStreams,
            NamedStreams = namedStreams,
            AclFailures = aclFailures,
            StreamFailures = streamFailures,
            EnumerationFailures = enumerationFailures,
            Links = links,
            NullDaclEntries = nullDacl,
            EmptyDaclEntries = emptyDacl
        };
    }
}

internal static unsafe class SecurityAuditNative
{
    private const uint ObjCaseInsensitive = 0x40, ObjDontReparse = 0x1000;
    private const uint FileListDirectory = 0x00000001, FileReadAttributes = 0x00000080;
    private const uint ReadControl = 0x00020000, Synchronize = 0x00100000;
    private const uint FileShareAll = 0x00000007, FileAttributeNormal = 0x80;
    private const uint OpenExisting = 1;
    private const uint DirectoryFile = 0x00000001, SynchronousIoNonAlert = 0x00000020, NonDirectoryFile = 0x00000040;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint OwnerSecurityInformation = 0x1, GroupSecurityInformation = 0x2, DaclSecurityInformation = 0x4;
    private const int SeFileObject = 1;
    private const int FileBasicInformation = 0, FileIdExtdDirectoryInfo = 19, FileStreamInformation = 22;
    private const int FileBasicInfoSize = 40;
    private const int StreamHeaderBytes = 24;
    private const int AclSizeInformationClass = 2;

    private const int StatusReparse = 0x00000104;
    private const int StatusFileIsDirectory = unchecked((int)0xC00000BA);
    private const int StatusNotADirectory = unchecked((int)0xC0000103);
    private const int StatusReparsePointEncountered = unchecked((int)0xC000050B);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);
    private const int StatusNoMoreFiles = unchecked((int)0x80000006);
    private const int StatusEndOfFile = unchecked((int)0xC0000011);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeName
    {
        internal ushort Length, Capacity;
        internal char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        internal uint Size;
        internal nint Root;
        internal UnicodeName* Name;
        internal uint Attributes;
        internal nint Security, QualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    // FILE_BASIC_INFO is 40 bytes (4 LARGE_INTEGERs, ULONG attributes, 4 bytes padding).
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct FileBasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AclSizeInformation
    {
        public uint AceCount, AclBytesInUse, AclBytesFree;
    }

    internal readonly record struct AclData(string? Owner, string? Group, bool DaclPresent, bool DaclProtected,
        int DaclAceCount, string? DaclSha256);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes,
        nint* ioStatus, nint allocationSize, uint fileAttributes, uint share, uint disposition, uint options, nint ea, uint eaSize);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int RtlNtStatusToDosError(int status);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatusBlock io, byte* info, int length, int infoClass);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, byte* info, int size);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInfo,
        out nint sidOwner, out nint sidGroup, out nint dacl, out nint sacl, out nint securityDescriptor);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool ConvertSidToStringSidW(nint sid, out nint stringSid);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetSecurityDescriptorDacl(nint securityDescriptor, out int daclPresent, out nint dacl, out int daclDefaulted);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetSecurityDescriptorControl(nint securityDescriptor, out ushort control, out uint revision);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetSecurityDescriptorLength(nint securityDescriptor);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetAclInformation(nint acl, out AclSizeInformation info, uint length, int infoClass);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);

    internal static SecurityAuditFailure FromWin32(int error)
    {
        var status = error switch
        {
            5 => SecurityAuditStatus.AccessDenied,
            2 or 3 or 21 => SecurityAuditStatus.NotFound,
            1 or 50 or 87 or 124 => SecurityAuditStatus.Unsupported,
            _ => SecurityAuditStatus.Error
        };
        string message = error > 0 ? new Win32Exception(error).Message : "The operation failed without a Win32 error code.";
        return new(status, error, message);
    }

    internal static bool TryOpen(string longPath, bool directory, out SafeFileHandle handle,
        out SecurityAuditFailure failure, out bool wrongType)
    {
        handle = null!;
        failure = default;
        wrongType = false;
        if (longPath.Length is < 7 or > 32767 || !longPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            failure = new(SecurityAuditStatus.Error, 206, "The path is outside the supported NT path length.");
            return false;
        }
        Span<char> name = longPath.Length <= 512 ? stackalloc char[longPath.Length] : new char[longPath.Length];
        longPath.AsSpan().CopyTo(name);
        name[1] = '?'; // extended Win32 prefix -> NT object path
        fixed (char* ptr = name)
        {
            ushort bytes = checked((ushort)(name.Length * 2));
            var text = new UnicodeName { Length = bytes, Capacity = bytes, Buffer = ptr };
            var request = new ObjectAttributes
            {
                Size = (uint)sizeof(ObjectAttributes),
                Name = &text,
                Attributes = ObjCaseInsensitive | ObjDontReparse
            };
            nint* ioStatus = stackalloc nint[2];
            uint access = Synchronize | FileReadAttributes | ReadControl | (directory ? FileListDirectory : 0u);
            uint options = SynchronousIoNonAlert | OpenReparsePoint | (directory ? DirectoryFile : NonDirectoryFile);
            int status = NtCreateFile(out var created, access, ref request, ioStatus, 0, FileAttributeNormal,
                FileShareAll, OpenExisting, options, 0, 0);
            if (status == 0)
            {
                if (!TryGetAttributes(created, out var attributes, out int attributeError))
                {
                    created.Dispose();
                    failure = FromWin32(attributeError);
                    return false;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    created.Dispose();
                    failure = new(SecurityAuditStatus.ReparsePoint, 0, "Reparse points are not followed or inspected.");
                    return false;
                }
                if (((attributes & FileAttributes.Directory) != 0) != directory)
                {
                    created.Dispose();
                    wrongType = true;
                    failure = new(SecurityAuditStatus.Error, 267, "The entry type does not match the requested open.");
                    return false;
                }
                handle = created;
                return true;
            }
            created.Dispose();
            if (status == StatusReparsePointEncountered || status == StatusReparse)
            {
                failure = new(SecurityAuditStatus.ReparsePoint, 0, "The path is, or passes through, a reparse point.");
                return false;
            }
            if (status == StatusFileIsDirectory || status == StatusNotADirectory)
            {
                wrongType = true;
                failure = new(SecurityAuditStatus.Error, 267, "The entry type does not match the requested open.");
                return false;
            }
            failure = FromWin32(RtlNtStatusToDosError(status));
            return false;
        }
    }

    private static bool TryGetAttributes(SafeFileHandle handle, out FileAttributes attributes, out int error)
    {
        FileBasicInfo info = default;
        if (GetFileInformationByHandleEx(handle, FileBasicInformation, (byte*)&info, FileBasicInfoSize))
        {
            attributes = (FileAttributes)info.FileAttributes;
            error = 0;
            return true;
        }
        attributes = 0;
        error = Marshal.GetLastPInvokeError();
        return false;
    }

    internal static bool TryQueryAcl(SafeFileHandle handle, int maxDescriptorBytes, out AclData data,
        out SecurityAuditFailure failure)
    {
        data = default;
        failure = default;
        uint error = GetSecurityInfo(handle, SeFileObject,
            OwnerSecurityInformation | GroupSecurityInformation | DaclSecurityInformation,
            out nint owner, out nint group, out _, out _, out nint descriptor);
        if (error != 0)
        {
            failure = FromWin32(unchecked((int)error));
            return false;
        }
        try
        {
            uint length = GetSecurityDescriptorLength(descriptor);
            if (length == 0)
            {
                failure = new(SecurityAuditStatus.Error, 13, "The security descriptor has no valid length.");
                return false;
            }
            if (length > (uint)maxDescriptorBytes)
            {
                failure = new(SecurityAuditStatus.TooLarge, 0,
                    $"The security descriptor is {length} bytes, above the configured limit of {maxDescriptorBytes} bytes.");
                return false;
            }
            if (!GetSecurityDescriptorControl(descriptor, out ushort control, out _))
            {
                failure = FromWin32(Marshal.GetLastPInvokeError());
                return false;
            }
            if (!GetSecurityDescriptorDacl(descriptor, out int present, out nint dacl, out _))
            {
                failure = FromWin32(Marshal.GetLastPInvokeError());
                return false;
            }
            bool hasDacl = present != 0 && dacl != 0;
            int aceCount = 0;
            string? daclHash = null;
            if (hasDacl)
            {
                if (!GetAclInformation(dacl, out var acl, (uint)sizeof(AclSizeInformation), AclSizeInformationClass))
                {
                    failure = FromWin32(Marshal.GetLastPInvokeError());
                    return false;
                }
                uint bytesInUse = acl.AclBytesInUse;
                if (bytesInUse < 8 || bytesInUse > length)
                {
                    failure = new(SecurityAuditStatus.Error, 13, "The DACL reports an invalid byte length.");
                    return false;
                }
                aceCount = checked((int)acl.AceCount);
                Span<byte> digest = stackalloc byte[32];
                SHA256.HashData(new ReadOnlySpan<byte>((byte*)dacl, (int)bytesInUse), digest);
                daclHash = Convert.ToHexString(digest);
            }
            string? ownerSid = null, groupSid = null;
            if (owner != 0 && !TrySidToString(owner, out ownerSid))
            {
                failure = FromWin32(Marshal.GetLastPInvokeError());
                return false;
            }
            if (group != 0 && !TrySidToString(group, out groupSid))
            {
                failure = FromWin32(Marshal.GetLastPInvokeError());
                return false;
            }
            data = new(ownerSid, groupSid, hasDacl, (control & 0x1000) != 0, aceCount, daclHash);
            return true;
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }

    private static bool TrySidToString(nint sid, out string? value)
    {
        value = null;
        if (!ConvertSidToStringSidW(sid, out nint buffer)) return false;
        try { value = Marshal.PtrToStringUni(buffer); }
        finally { _ = LocalFree(buffer); }
        return value is not null;
    }

    internal static bool TryQueryStreams(SafeFileHandle handle, int maxBufferBytes, CancellationToken ct,
        out IReadOnlyList<SecurityAuditStream> streams, out SecurityAuditFailure failure)
    {
        streams = Array.Empty<SecurityAuditStream>();
        failure = default;
        if (maxBufferBytes < StreamHeaderBytes)
        {
            failure = new(SecurityAuditStatus.TooLarge, 0,
                $"The stream buffer limit ({maxBufferBytes} bytes) cannot hold one FILE_STREAM_INFORMATION header.");
            return false;
        }
        int capacity = Math.Min(1024, maxBufferBytes);
        byte[]? buffer = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (buffer is null || buffer.Length < capacity)
                {
                    if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
                    buffer = ArrayPool<byte>.Shared.Rent(capacity);
                }
                int status;
                IoStatusBlock io;
                byte[] current = buffer!;
                fixed (byte* ptr = current)
                    status = NtQueryInformationFile(handle, out io, ptr, capacity, FileStreamInformation);
                if (status == 0)
                {
                    long written = (long)io.Information;
                    if (written < 0 || written > capacity)
                    {
                        failure = new(SecurityAuditStatus.Error, 13, "The named stream query returned an invalid length.");
                        return false;
                    }
                    return TryParseStreams(current, (int)written, ct, out streams, out failure);
                }
                if (status == StatusBufferOverflow || status == StatusInfoLengthMismatch || status == StatusBufferTooSmall)
                {
                    long required = (long)io.Information;
                    long next = Math.Max((long)capacity * 2, required);
                    if (next <= capacity) next = capacity + 1L;
                    if (next > maxBufferBytes)
                    {
                        failure = new(SecurityAuditStatus.TooLarge, 0,
                            $"The named stream list exceeds the configured buffer limit of {maxBufferBytes} bytes.");
                        return false;
                    }
                    capacity = (int)next;
                    continue;
                }
                if (status == StatusEndOfFile || status == StatusNoMoreFiles)
                    return true; // No streams on this entry (common for directories).
                failure = FromWin32(RtlNtStatusToDosError(status));
                return false;
            }
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool TryParseStreams(byte[] buffer, int length, CancellationToken ct,
        out IReadOnlyList<SecurityAuditStream> streams, out SecurityAuditFailure failure)
    {
        streams = Array.Empty<SecurityAuditStream>();
        failure = default;
        if (length == 0) return true;
        var found = new List<SecurityAuditStream>();
        int offset = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (offset < 0 || offset > length - StreamHeaderBytes)
            {
                failure = new(SecurityAuditStatus.Error, 13, "Malformed FILE_STREAM_INFORMATION.");
                return false;
            }
            int next = BitConverter.ToInt32(buffer, offset);
            int nameBytes = BitConverter.ToInt32(buffer, offset + 4);
            long size = BitConverter.ToInt64(buffer, offset + 8);
            if (nameBytes <= 0 || (nameBytes & 1) != 0 || nameBytes > length - offset - StreamHeaderBytes)
            {
                failure = new(SecurityAuditStatus.Error, 13, "Malformed FILE_STREAM_INFORMATION.");
                return false;
            }
            string raw = Encoding.Unicode.GetString(buffer, offset + StreamHeaderBytes, nameBytes);
            if (TryGetNamedStreamName(raw, out string? name))
                found.Add(new SecurityAuditStream(name!, size));
            if (next == 0) break;
            if (next < StreamHeaderBytes + nameBytes || next > length - offset)
            {
                failure = new(SecurityAuditStatus.Error, 13, "Malformed FILE_STREAM_INFORMATION.");
                return false;
            }
            offset += next;
        }
        streams = found;
        return true;
    }

    private static bool TryGetNamedStreamName(string raw, out string? name)
    {
        name = null;
        const string suffix = ":$DATA";
        if (raw.Length <= suffix.Length + 1 || raw[0] != ':') return false;
        if (!raw.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return false;
        if (raw.Equals("::$DATA", StringComparison.OrdinalIgnoreCase)) return false;
        string candidate = raw[1..^suffix.Length];
        if (candidate.Length == 0) return false;
        name = candidate;
        return true;
    }

    internal static bool TryReadDirectory(SafeFileHandle handle, byte[] buffer, out int error)
    {
        fixed (byte* ptr = buffer)
        {
            if (GetFileInformationByHandleEx(handle, FileIdExtdDirectoryInfo, ptr, buffer.Length))
            {
                error = 0;
                return true;
            }
        }
        error = Marshal.GetLastPInvokeError();
        return false;
    }
}
