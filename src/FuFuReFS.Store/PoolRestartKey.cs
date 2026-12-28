using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuReFS.Store;

// Never accept key material from the store or a pipe client. The service account's profile holds
// one DPAPI-protected ownership record per store and branch. Only a clean shutdown adds a fresh
// one-use signing key. A running instance leaves ownership information for reclamation only.
internal sealed record PoolRestartKey(string Scope, ulong Volume, Guid Store, Guid Parent, Guid PoolName, Guid Pool,
    byte[] OwnerKey, byte[]? SigningKey = null, Guid? StateId = null)
{
    // Consume the sole permission to restore before touching any pool directory. The replacement
    // is atomic, so a subsequent crash leaves either the unopened ticket or a cleanup receipt.
    internal static PoolRestartKey? Start(string path, string scope)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        var previous = Load(path, scope);
        if (previous.SigningKey != null) (previous with { SigningKey = null, StateId = null }).Save(path);
        return previous;
    }

    internal static string ProfileFile(string scope)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(profile)) throw new IOException("Service profile unavailable.");
        string directory = Path.Combine(profile, "FuFuReFS", "Daemon", "pools");
        // A test harness can isolate all of its daemon processes in one disposable directory.
        // This is a process setting, never a client parameter. Accept only a fresh namespace
        // directly under this account's temporary directory and keep the same DPAPI protection.
        if (Environment.GetEnvironmentVariable("FUFUREFS_DAEMON_TEST_PROFILE") is { } test)
        {
            const string prefix = "ff-b2-";
            string leaf = Path.GetFileName(test);
            if (!Path.IsPathFullyQualified(test) || !leaf.StartsWith(prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(leaf.AsSpan(prefix.Length), "N", out Guid id) || id == Guid.Empty ||
                !ReFS.PathComparer.Equals(test, Path.Combine(Path.GetTempPath(), prefix + id.ToString("N"))))
                throw new IOException("Invalid isolated daemon test profile.");
            directory = test;
        }
        return Path.Combine(ReFS.PrivateDirectory(directory), scope + ".key");
    }

    internal static Guid DirectoryId(string path) => DirectoryId(path, out _);

    internal static Guid DirectoryId(string path, out ulong volume)
    {
        using var handle = Native.OpenStoreDirectory(path);
        return Native.TryFileIdentity(handle, out volume) ?? throw new InvalidDataException("Missing private directory identity.");
    }

    internal static Guid FileId(string path)
    {
        using var file = Native.OpenStoreFile(Native.LongPath(path), out _, out _);
        return Native.TryFileIdentity(file) ?? throw new InvalidDataException("Missing restart file identity.");
    }

    internal static byte[] ReadFile(string path, int limit, Guid? consume = null)
    {
        byte[] data;
        Guid id;
        using (var file = Native.OpenStoreFile(Native.LongPath(path), out _, out long size))
        {
            id = Native.TryFileIdentity(file) ?? throw new InvalidDataException("Missing restart record identity.");
            if (consume != null && id != consume) throw new InvalidDataException("Restart file was replaced.");
            if (size < 1 || size > limit) throw new InvalidDataException("Invalid restart record length.");
            data = new byte[(int)size];
            using var input = new FileStream(file, FileAccess.Read, 1);
            input.ReadExactly(data);
        }
        if (consume != null) Native.DeleteVerified(path, id, directory: false);
        return data;
    }

    internal static void WriteFile(string path, byte[] data)
    {
        string directory = Path.GetDirectoryName(path)!;
        Guid parent = DirectoryId(directory);
        AtomicFiles.Write(path, stream => stream.Write(data), publish: (temp, target) =>
        {
            if (DirectoryId(directory) != parent) throw new IOException("Restart record directory replaced.");
            File.Move(temp, target, overwrite: true);
        });
    }

    internal static PoolRestartKey Load(string path, string scope)
    {
        byte[] bytes = Protect(ReadFile(path, 16384), decrypt: true);
        try
        {
            var key = JsonSerializer.Deserialize(bytes, StoreJsonContext.Default.PoolRestartKey);
            if (key == null || key.Scope != scope || key.PoolName == Guid.Empty || key.Pool == Guid.Empty ||
                key.OwnerKey is not { Length: 32 } || key.SigningKey is { Length: not 32 } ||
                (key.SigningKey == null) != (key.StateId == null) || key.StateId == Guid.Empty)
                throw new InvalidDataException("Invalid private pool key.");
            return key;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Save(string path)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(this, StoreJsonContext.Default.PoolRestartKey);
        try { WriteFile(path, Protect(bytes, decrypt: false)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void RemoveReceipt(string profile)
    {
        Guid id = FileId(profile);
        var current = Load(profile, Scope);
        try
        {
            if (current.SigningKey == null && current.Store == Store && current.Volume == Volume &&
                current.Pool == Pool && current.PoolName == PoolName &&
                CryptographicOperations.FixedTimeEquals(current.OwnerKey, OwnerKey))
                Native.DeleteVerified(profile, id, directory: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(current.OwnerKey);
            if (current.SigningKey != null) CryptographicOperations.ZeroMemory(current.SigningKey);
        }
    }

    // The directory name doubles as a crash-safe ownership receipt. A stray or substituted
    // directory cannot be swept by matching an entry-* wildcard. No per-return sidecar writes.
    internal string EntryName(Guid root)
    {
        Span<byte> identity = stackalloc byte[32];
        Pool.TryWriteBytes(identity);
        root.TryWriteBytes(identity[16..]);
        return "entry-" + Convert.ToHexString(HMACSHA256.HashData(OwnerKey, identity));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { internal int Size; internal nint Data; }

    // CRYPTPROTECT_UI_FORBIDDEN only. Never use CRYPTPROTECT_LOCAL_MACHINE or a plaintext fallback.
    private static byte[] Protect(byte[] value, bool decrypt)
    {
        var pin = GCHandle.Alloc(value, GCHandleType.Pinned);
        Blob output = default;
        try
        {
            var input = new Blob { Size = value.Length, Data = pin.AddrOfPinnedObject() };
            bool ok = decrypt ? CryptUnprotectData(ref input, 0, 0, 0, 0, 1, out output)
                              : CryptProtectData(ref input, 0, 0, 0, 0, 1, out output);
            if (!ok) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (output.Size is <= 0 or > 16384 || output.Data == 0) throw new CryptographicException();
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            pin.Free();
            if (output.Data != 0)
            {
                if (decrypt && output.Size is > 0 and <= 16384) Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
    }

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob input, nint description, nint entropy, nint reserved,
        nint prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved,
        nint prompt, int flags, out Blob output);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);
}
