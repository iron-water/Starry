using System.Buffers.Binary;
using System.Diagnostics;
using Starry;

internal sealed class Corpus(int files)
{
    internal const int Bytes = 1024;
    private const int Width = 1000;
    internal long LogicalBytes => (long)files * Bytes;

    private static string Group(string root, int index) => Path.Combine(root, $"d{index / Width:D4}");
    private static string Name(string group, int index) => Path.Combine(group, $"f{index:D6}.bin");

    // SplitMix64, seeded separately per pathname. Generate an oracle instead of accepting two
    // identical, but wrong, outputs. Avoid repeated or all-zero pages in a compressed filesystem.
    private static void Fill(Span<byte> buffer, int index)
    {
        ulong state = ((ulong)index << 32) | 0x53544152UL;
        for (int i = 0; i < Bytes; i += sizeof(ulong))
        {
            ulong word = state += 0x9e3779b97f4a7c15UL;
            word = (word ^ (word >> 30)) * 0xbf58476d1ce4e5b9UL;
            word = (word ^ (word >> 27)) * 0x94d049bb133111ebUL;
            BinaryPrimitives.WriteUInt64LittleEndian(buffer[i..], word ^ (word >> 31));
        }
    }

    internal void Write(string root)
    {
        Native.NewDirectory(root);
        Span<byte> bytes = stackalloc byte[Bytes];
        for (int start = 0; start < files; start += Width)
        {
            string dir = Group(root, start);
            Native.NewDirectory(dir);
            for (int i = start; i < start + Width; i++)
            {
                Fill(bytes, i);
                using var file = File.OpenHandle(Name(dir, i), FileMode.CreateNew, FileAccess.Write);
                RandomAccess.Write(file, bytes, 0);
            }
        }
    }

    private static void Read(string path, Span<byte> bytes)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException("Unexpected length: " + path);
    }

    internal double FirstRead(string root, int round)
    {
        int i = files * round / 4;
        var path = Name(Group(root, i), i);
        Span<byte> actual = stackalloc byte[Bytes], expected = stackalloc byte[Bytes];
        Fill(expected, i);
        long begin = Stopwatch.GetTimestamp();
        Read(path, actual);
        double ms = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        if (!actual.SequenceEqual(expected)) throw new InvalidDataException("First read mismatch: " + path);
        return ms;
    }

    internal void Verify(string root, BtrfsInfo identity)
    {
        if (!(identity.IsRoot ? Btrfs.IsSimpleTree(root, identity) : Btrfs.IsSimpleDirectory(root, identity)) ||
            Directory.EnumerateFileSystemEntries(root).Count() != files / Width)
            throw new InvalidDataException("Incorrect root, topology or directory count: " + root);
        Span<byte> actual = stackalloc byte[Bytes], expected = stackalloc byte[Bytes];
        for (int start = 0; start < files; start += Width)
        {
            string dir = Group(root, start);
            if (Directory.EnumerateFileSystemEntries(dir).Count() != Width)
                throw new InvalidDataException("Wrong number of entries in " + dir);
            for (int i = start; i < start + Width; i++)
            {
                string path = Name(dir, i);
                Fill(expected, i);
                Read(path, actual);
                if (!actual.SequenceEqual(expected)) throw new InvalidDataException("Content mismatch: " + path);
            }
        }
    }
}
