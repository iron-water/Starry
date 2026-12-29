using System.Security.Cryptography;
using System.Text;
using Starry;
using Starry.Store;

// One flat namespace per input, different file names across inputs. No hard links or fixture clones.
internal sealed class Fixture
{
    internal string Branch { get; }
    internal string Root { get; }
    internal string Receipt { get; }
    internal Dictionary<string, string> Hashes { get; } = new(StringComparer.Ordinal);

    internal Fixture(string sandbox, string branch, int size, int count, int same)
    {
        Branch = branch;
        Root = Directory.CreateDirectory(Path.Combine(sandbox, "input-" + branch)).FullName;
        byte[] data = new byte[size];
        for (int i = 0; i < count; i++)
        {
            // A always uses seeds 1..count. Only the selected B prefix reuses those seeds.
            int seed = i + 1 + (branch == "b" && i >= same ? count : 0);
            new Random(seed).NextBytes(data);
            string name = $"{branch}-{i:D5}.bin";
            Hashes.Add(name, Convert.ToHexString(SHA256.HashData(data)));
            using var file = new FileStream(Path.Combine(Root, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(data);
            file.Flush(flushToDisk: true);
        }
        if (Hashes.Values.Distinct().Count() != count) throw new InvalidDataException("Duplicate within source.");
        var text = string.Concat(Hashes.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "\0" + x.Value + "\n"));
        Receipt = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    internal void VerifyInput()
    {
        var remaining = new Dictionary<string, string>(Hashes);
        foreach (string path in Directory.EnumerateFileSystemEntries(Root))
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Unexpected input entry.");
            using var file = File.OpenRead(path);
            Verify(remaining, Path.GetFileName(path), file);
        }
        if (remaining.Count != 0) throw new InvalidDataException("Missing input files.");
    }

    internal void VerifyHead(SnapshotStore store, GenerationId expected)
    {
        if (store.Head(Branch) != expected || store.Manifest(expected).Entries.Count != Hashes.Count)
            throw new InvalidDataException("Unexpected branch namespace.");
        var remaining = new Dictionary<string, string>(Hashes);
        store.VisitFiles(expected, (entry, file) => Verify(remaining, entry.RelativePath, file));
        if (remaining.Count != 0) throw new InvalidDataException("Missing snapshot files.");
    }

    private static void Verify(Dictionary<string, string> remaining, string name, Stream file)
    {
        if (!remaining.Remove(name, out var expected) || Convert.ToHexString(SHA256.HashData(file)) != expected)
            throw new InvalidDataException("Unexpected file or SHA-256 mismatch: " + name);
    }
}
