using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Starry;

// The caller owns the pre-existing parent. Never enumerate, initialize or clean that parent.
internal static class Sandbox
{
    private const string Prefix = @"R:\ff-dev-";

    public static void Run(string parent, Action<string, VolumeCapabilities> action)
    {
        if (!OperatingSystem.IsWindows() || !parent.StartsWith(Prefix, StringComparison.Ordinal) ||
            parent.Length != Prefix.Length + 32 || !Guid.TryParseExact(parent.AsSpan(Prefix.Length), "N", out var token) || token == Guid.Empty)
            throw new ArgumentException(@"Expected an existing, operator-created R:\ff-dev-<32hex> directory.");
        using var mutex = new Mutex(false, @"Local\Starry.Lineage." + token.ToString("N"));
        if (!mutex.WaitOne(0)) throw new IOException("This experiment root is in use.");
        try
        {
            using var pin = OpenDirectory(parent);
            var caps = Trees.Probe(parent);
            if (!string.Equals(caps.FileSystem, "ReFS", StringComparison.OrdinalIgnoreCase) ||
                !caps.Has(VolumeFeatures.FileClone | VolumeFeatures.RangeClone) || caps.ClusterBytes == 0)
                throw new NotSupportedException("This experiment requires a local, block-clone-capable ReFS volume.");
            string child = Path.Combine(parent, "lineage-" + Guid.NewGuid().ToString("N"));
            if (!CreateDirectoryW(child, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            (ulong Volume, Guid File)? id = null;
            try
            {
                using var owned = OpenDirectory(child);
                id = Identity(owned);
                if (id.Value.Volume != Identity(pin).Volume) throw new IOException("Unexpected volume change.");
                action(child, caps);
            }
            finally
            {
                // Refuse recursive deletion if the name was substituted or ownership cannot be proved.
                using (var check = OpenDirectory(child))
                    if (id is null || Identity(check) != id) throw new IOException("Sandbox identity changed. Cleanup refused.");
                Trees.DeleteDirectory(child);
                if (Path.Exists(child)) throw new IOException("Sandbox cleanup incomplete.");
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static SafeFileHandle OpenDirectory(string path)
    {
        // OPEN_REPARSE_POINT | BACKUP_SEMANTICS. Omit FILE_SHARE_DELETE to pin this directory.
        var handle = CreateFileW(path, 0x80, 3, 0, 3, 0x02200000, 0);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var name = new char[512];
            uint n = GetFinalPathNameByHandleW(handle, name, (uint)name.Length, 0);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                n == 0 || n >= name.Length || !string.Equals(new string(name, 0, (int)n), @"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Expected a real, non-redirected directory.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static (ulong Volume, Guid File) Identity(SafeFileHandle directory)
    {
        byte[] info = new byte[24]; // FILE_ID_INFO: volume serial followed by a 128-bit file reference.
        if (!GetFileInformationByHandleEx(directory, 18, info, info.Length)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return (BitConverter.ToUInt64(info), new Guid(info.AsSpan(8, 16)));
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, nint security);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint mode, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, [Out] byte[] output, int size);
}
