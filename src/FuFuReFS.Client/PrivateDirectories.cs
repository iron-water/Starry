using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuReFS.Store;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Client;

[JsonSerializable(typeof(PrivateDirectories.Registration))]
internal partial class ClientJsonContext : JsonSerializerContext;

// SnapshotStore.CheckRoot requires disjoint trees. One exclusive registration IN the store
// binds a fixed sibling and both of its subdirectories by volume and file identity. Never
// adopt a pre-existing sibling on first use, even if it happens to have the right name.
[SupportedOSPlatform("windows")]
internal sealed class PrivateDirectories : IDisposable
{
    internal string Root { get; }
    internal string Work { get; }
    internal string Pool { get; }
    internal string Trash => Path.Combine(Root, "reclaims");
    private readonly List<SafeFileHandle> pins = [];
    private readonly List<(string Path, FileId Identity)> guarded = [];
    internal readonly record struct Registration(FileId Store, FileId Home, FileId Work, FileId Pool);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FileId(ulong Volume, Guid Id);

    private readonly List<(string Path, FileId Identity)> temporary = [];

    internal PrivateDirectories(string root, PipeIdentity owner, bool local)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Path.IsPathFullyQualified(root) || Root.Length < 4 || !char.IsAsciiLetter(Root[0]) || Root[1..3] != @":\" ||
            Root.AsSpan(3).Contains(':') || new DriveInfo(Root[..3]).DriveType != DriveType.Fixed)
            throw new ArgumentException("Expected a local store on a fixed drive.", nameof(root));
        // A direct client may have a different token, or the service may be busy. Never
        // borrow its pool, singleton registration, or integrity label for a local session.
        string home = local ? Root + ".direct-" + Guid.NewGuid().ToString("N") : Root + ".daemon";
        Work = Path.Combine(home, "work");
        Pool = Path.Combine(home, "pools");
        try
        {
            // Pin all movable ancestors. All opens, including the marker and the singleton
            // lock, fail closed on any reparse component. No path-only native fallback.
            for (string? p = Path.GetDirectoryName(Root); p is { Length: > 3 }; p = Path.GetDirectoryName(p))
                pins.Add(Open(p, true, OpenExisting, FileShare.ReadWrite));
            var store = Pin(Root);
            // Reject foreign stores before even creating daemon.lock. Check the same no-follow
            // handle that denies writes and replacement for the lifetime of either transport.
            var marker = Open(Path.Combine(Root, "format"), false, OpenExisting, FileShare.Read);
            pins.Add(marker);
            long length = RandomAccess.GetLength(marker);
            if (length is <= 0 or > 4096) throw new InvalidDataException("Invalid store marker length.");
            Span<byte> bytes = stackalloc byte[(int)length];
            if (RandomAccess.Read(marker, bytes, 0) != bytes.Length || !SnapshotStore.HasCurrentFormat(bytes))
                throw new InvalidDataException("Incompatible snapshot store format.");
            foreach (string area in new[] { "locks", "generations", "heads", "workspaces", "pins" })
                Pin(Path.Combine(Root, area));
            if (local)
            {
                byte[] acl = PrivateAcl(owner);
                foreach (string path in new[] { home, Work, Pool }) temporary.Add((path, Pin(path, acl)));
                Pin(Trash, disposition: OpenOrCreate);
                return;
            }
            var writer = Open(Path.Combine(Root, "locks", "daemon.lock"), false, OpenOrCreate, FileShare.None);
            pins.Add(writer);
            string record = Path.Combine(Root, "locks", "daemon.owner");
            Registration? known = null;
            try
            {
                using var file = Open(record, false, OpenExisting, FileShare.Read);
                known = ReadRegistration(file);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { }

            var security = known == null ? PrivateAcl(owner) : null;
            var actual = new Registration(store, Pin(home, security), Pin(Work, security), Pin(Pool, security));
            if (known != null && known != actual) throw new IOException("Daemon directory registration mismatch.");
            if (known == null)
            {
                using var file = Open(record, false, CreateNew, FileShare.None);
                RandomAccess.Write(file, JsonSerializer.SerializeToUtf8Bytes(actual, ClientJsonContext.Default.Registration), 0);
                RandomAccess.FlushToDisk(file);
            }
            Pin(Trash, disposition: OpenOrCreate);
        }
        catch { Dispose(); throw; }
    }

    private static byte[] PrivateAcl(PipeIdentity owner)
    {
        // Do not change permissions on the registered store or any existing object.
        string label = owner.Elevated == 0 ? "" : "S:(ML;OICI;NW;;;HI)";
        return PipeIdentity.SecurityDescriptorFromSddl($"D:P(A;OICI;FA;;;{owner.UserSid})" + label);
    }

    private static Registration ReadRegistration(SafeFileHandle handle)
    {
        long length = RandomAccess.GetLength(handle);
        if (length is <= 0 or > 4096) throw new InvalidDataException("Invalid registration length.");
        byte[] bytes = new byte[(int)length];
        if (RandomAccess.Read(handle, bytes, 0) != bytes.Length) throw new EndOfStreamException();
        return JsonSerializer.Deserialize(bytes, ClientJsonContext.Default.Registration);
    }

    private FileId Pin(string path, byte[]? security = null, uint disposition = OpenExisting)
    {
        var handle = Open(path, true, security == null ? disposition : CreateNew, FileShare.ReadWrite, security);
        pins.Add(handle);
        var id = Identity(handle);
        guarded.Add((path, id));
        return id;
    }

    internal void Verify()
    {
        foreach (var (path, original) in guarded)
            if (Inspect(path) != original) throw new IOException("Managed directory was replaced.");
    }

    internal static FileId Inspect(string path)
    {
        using var handle = Open(path, true, OpenExisting, FileShare.ReadWrite | FileShare.Delete);
        return Identity(handle);
    }

    // A checkpoint never needs to rename its root. Prevent replacement for the entire
    // capture and publication transaction, even when another process knows the path.
    internal static SafeFileHandle Hold(string path, FileId expected)
    {
        var handle = Open(path, true, OpenExisting, FileShare.Read);
        try
        {
            if (Identity(handle) != expected) throw new IOException("Workspace was replaced.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static FileId Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out var value, Marshal.SizeOf<FileId>()) || value.Id == Guid.Empty)
            throw new IOException("Missing directory identity.");
        return value;
    }

    public void Dispose()
    {
        for (int i = pins.Count - 1; i >= 0; i--) pins[i].Dispose();
        pins.Clear();
        for (int i = temporary.Count - 1; i >= 0; i--)
        {
            var (path, id) = temporary[i];
            try { SnapshotStore.RemoveEmptyPrivateDirectory(path, id.Volume, id.Id); }
            // Abandoned work belongs to the caller. Never recursively sweep a local session.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception) { }
        }
        temporary.Clear();
    }

    private const uint OpenExisting = 1, CreateNew = 2, OpenOrCreate = 3;
    private static unsafe SafeFileHandle Open(string path, bool directory, uint disposition, FileShare share, byte[]? security = null)
    {
        const uint caseInsensitive = 0x40, dontReparse = 0x1000, synchronous = 0x20, directoryOnly = 1, nonDirectory = 0x40;
        const uint read = 0x100081; // SYNCHRONIZE | FILE_READ_ATTRIBUTES | FILE_LIST_DIRECTORY/FILE_READ_DATA
        uint access = !directory && disposition == CreateNew ? read | 2u : read;
        string ntPath = @"\??\" + path;
        fixed (char* pointer = ntPath)
        fixed (byte* descriptor = security)
        {
            ushort bytes = checked((ushort)(ntPath.Length * 2));
            var name = new UnicodeName { Length = bytes, Capacity = bytes, Buffer = pointer };
            var attributes = new ObjectAttributes { Size = sizeof(ObjectAttributes), Name = &name,
                Flags = caseInsensitive | dontReparse, Security = descriptor };
            nint* statusBlock = stackalloc nint[2];
            int status = NtCreateFile(out var file, access, &attributes, statusBlock, 0, 0x80, (uint)share, disposition,
                synchronous | (directory ? directoryOnly : nonDirectory), 0, 0);
            if (status != 0)
            {
                file.Dispose();
                throw new Win32Exception(RtlNtStatusToDosError(status));
            }
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("A managed path traverses a link.");
                return file;
            }
            catch { file.Dispose(); throw; }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UnicodeName { internal ushort Length, Capacity; internal char* Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ObjectAttributes
    {
        internal int Size;
        internal nint Root;
        internal UnicodeName* Name;
        internal uint Flags;
        internal void* Security;
        internal nint Quality;
    }
    [DllImport("ntdll", ExactSpelling = true)]
    private static extern unsafe int NtCreateFile(out SafeFileHandle file, uint access, ObjectAttributes* attributes,
        nint* status, nint allocation, uint fileAttributes, uint share, uint disposition, uint options, nint ea, uint size);
    [DllImport("ntdll", ExactSpelling = true)]
    private static extern int RtlNtStatusToDosError(int status);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileId id, int size);
}
