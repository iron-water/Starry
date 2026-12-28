using System.Security.Cryptography;
using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

// Store v3 payload hashes are not the external SHA-256 used by ReFS and cross-engine fixtures.
// Only use this adapter in verification, never to produce a benchmark's external input digest.
internal static class StoreVerification
{
    internal const int Block = 1 << 20;

    internal static string Digest(Stream input)
    {
        if (!input.CanSeek || input.Position != 0) throw new InvalidDataException("Expected the start of a full payload.");
        if (input.Length < Block) return Convert.ToHexString(SHA256.HashData(input));
        return input is FileStream file ? SnapshotStore.ContentDigest(file)
            : throw new InvalidDataException("Expected a file-backed large Store payload.");
    }

    // Keep the ordinary ReFS scan and its canonical metadata (including directories and links).
    // For a mixed tree replace only the large file digests and let TreeManifest hash the result.
    internal static string DiskRoot(string root, TreeManifest? disk = null)
    {
        disk ??= ReFS.CaptureManifest(root, hashContents: true);
        if (!disk.HashContents) throw new InvalidDataException("Verification needs content hashes.");
        if (!disk.Entries.Any(e => e.Kind == EntryKind.File && e.Length >= Block)) return disk.RootHash;

        TreeEntry ConvertEntry(TreeEntry entry)
        {
            if (entry.Kind != EntryKind.File || entry.Length < Block) return entry;
            using var file = File.OpenRead(Path.Combine(root, entry.RelativePath));
            if (file.Length != entry.Length) throw new InvalidDataException("File changed during verification: " + entry.RelativePath);
            return entry with { Sha256 = SnapshotStore.ContentDigest(file) };
        }

        using var document = new MemoryStream();
        JsonSerializer.Serialize(document, new
        {
            Version = 1, Windows = OperatingSystem.IsWindows(), HashContents = true,
            Entries = disk.Entries.Select(ConvertEntry)
        });
        document.Position = 0;
        return TreeManifest.Load(document).RootHash;
    }
}
