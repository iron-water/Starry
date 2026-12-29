namespace SpliceStudy;

// A controlled replacement. Neither timestamps nor equal physical addresses authorize digest reuse.
internal readonly record struct Change(int At, int Drop, int Add)
{
    internal int PreviousOffset(int at, int length) => at + length <= At ? at :
        at >= At + Add ? at - Add + Drop : -1;
}

// Each ID identifies private, immutable bytes until this toy mark/sweep collector releases them.
// The backing layout is shared by every digest strategy, including the flat baseline.
internal sealed class Pages
{
    private readonly Dictionary<int, byte[]> live = [];
    private int next;
    internal const int Size = 4096;

    internal int Add(ReadOnlySpan<byte> data)
    {
        live.Add(++next, data.ToArray());
        return next;
    }

    internal ReadOnlySpan<byte> this[int id] => live[id];

    internal int Collect(Image seed, Image head)
    {
        var keep = new HashSet<int>();
        seed.Mark(this, keep);
        head.Mark(this, keep);
        int before = live.Count;
        foreach (int id in live.Keys)
            if (!keep.Contains(id)) live.Remove(id);
        return before - live.Count;
    }
}

internal sealed class Image
{
    private readonly Pages pages;
    private readonly int[] ids;
    internal readonly int Length, ReusedPages;
    internal readonly long Generation;
    internal readonly object Identity = new();
    internal readonly object? ParentIdentity;
    internal readonly Change Change;
    internal int MapBytes => ids.Length * sizeof(int);

    private Image(Pages pages, int length, long generation)
    {
        this.pages = pages;
        Generation = generation;
        Length = length;
        ids = new int[(length + Pages.Size - 1) / Pages.Size];
    }

    internal static Image Import(Pages pages, ReadOnlySpan<byte> source, long generation)
    {
        var image = new Image(pages, source.Length, generation);
        for (int i = 0; i < image.ids.Length; i++)
        {
            int n = Math.Min(Pages.Size, source.Length);
            image.ids[i] = pages.Add(source[..n]);
            source = source[n..];
        }
        return image;
    }

    internal Image(Image parent, long generation, int at, int drop, ReadOnlySpan<byte> patch)
        : this(parent.pages, parent.Length - drop + patch.Length, generation)
    {
        if (generation <= parent.Generation || at < 0 || drop < 0 || at > parent.Length - drop)
            throw new ArgumentOutOfRangeException(nameof(at));
        ParentIdentity = parent.Identity;
        Change = new(at, drop, patch.Length);
        Span<byte> buffer = stackalloc byte[Pages.Size];
        for (int i = 0; i < ids.Length; i++)
        {
            int start = i * Pages.Size, n = Math.Min(Pages.Size, Length - start);
            int source = Change.PreviousOffset(start, n);
            if (source >= 0 && source % Pages.Size == 0 && n == Pages.Size)
            {
                ids[i] = parent.ids[source / Pages.Size];
                ReusedPages++;
                continue;
            }
            int prefix = Math.Clamp(at - start, 0, n);
            int end = Math.Clamp(at + patch.Length - start, 0, n);
            if (prefix > 0) parent.Read(start, buffer[..prefix]);
            if (end > prefix) patch.Slice(start + prefix - at, end - prefix).CopyTo(buffer[prefix..end]);
            if (end < n) parent.Read(start + end + drop - patch.Length, buffer[end..n]);
            ids[i] = pages.Add(buffer[..n]);
        }
    }

    internal void Read(int at, Span<byte> output)
    {
        if (at < 0 || at > Length - output.Length) throw new ArgumentOutOfRangeException(nameof(at));
        while (!output.IsEmpty)
        {
            var page = pages[ids[at / Pages.Size]][(at % Pages.Size)..];
            int n = Math.Min(page.Length, output.Length);
            page[..n].CopyTo(output);
            output = output[n..];
            at += n;
        }
    }

    internal void Compare(ReadOnlySpan<byte> reference)
    {
        if (reference.Length != Length) throw new InvalidDataException("Incorrect image length.");
        foreach (int id in ids)
        {
            var page = pages[id];
            if (!page.SequenceEqual(reference[..page.Length])) throw new InvalidDataException("Byte mismatch.");
            reference = reference[page.Length..];
        }
        if (!reference.IsEmpty) throw new InvalidDataException("Incomplete image.");
    }

    internal void Mark(Pages owner, HashSet<int> keep)
    {
        if (owner != pages) throw new InvalidOperationException("Wrong page arena.");
        keep.UnionWith(ids);
    }

    // Persist actual bytes instead of references into the live arena. Reopen under a new identity.
    internal void Backup(Stream stream)
    {
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(Generation);
        writer.Write(Length);
        foreach (int id in ids) writer.Write(pages[id]);
    }

    internal static Image Restore(Stream stream, long generation, int length)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadInt64() != generation || reader.ReadInt32() != length || stream.Length - stream.Position != length)
            throw new InvalidDataException("Unexpected payload identity or length.");
        var image = new Image(new Pages(), length, generation);
        Span<byte> buffer = stackalloc byte[Pages.Size];
        for (int i = 0; i < image.ids.Length; i++)
        {
            var part = buffer[..Math.Min(length, Pages.Size)];
            stream.ReadExactly(part);
            image.ids[i] = image.pages.Add(part);
            length -= part.Length;
        }
        return image;
    }
}
