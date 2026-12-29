using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SpliceStudy;

internal static class Checks
{
    internal static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    internal static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static int Run()
    {
        int rejected = 0;
        var scratch = new byte[HashWork.LeafBytes];
        var data = new byte[2 * HashWork.LeafBytes + 37];
        new Random(711).NextBytes(data);
        var original = Image.Import(new Pages(), data, 7);
        var other = Image.Import(new Pages(), data, 7);
        var child = new Image(other, 8, 1, 0, [42]);
        data[^1] ^= 1;
        var corrupt = Image.Import(new Pages(), data, 7);
        data[^1] ^= 1;
        var swapped = data.ToArray();
        data.AsSpan(0, HashWork.LeafBytes).CopyTo(swapped.AsSpan(HashWork.LeafBytes));
        data.AsSpan(HashWork.LeafBytes, HashWork.LeafBytes).CopyTo(swapped);
        var reordered = Image.Import(new Pages(), swapped, 7);

        foreach (var method in Enum.GetValues<Method>())
        {
            var good = VerifiedIndex.Build(original, method, null, new(scratch));
            var certificate = VerifiedIndex.Reopen(original, good.Receipt, good.Index, new(scratch));
            Reject(() => VerifiedIndex.Build(child, method, certificate, new(scratch)), "different parent with identical bytes and generation");
            Reject(() => VerifiedIndex.Reopen(corrupt, good.Receipt, good.Index, new(scratch)), "changed payload");
            Reject(() => VerifiedIndex.Reopen(reordered, good.Receipt, good.Index, new(scratch)), "reordered payload");
            var replacement = VerifiedIndex.Build(corrupt, method, null, new(scratch));
            Reject(() => VerifiedIndex.Reopen(corrupt, good.Receipt, replacement.Index, new(scratch)), "replacement with its own new root");
            RejectIndex(good.Index[..^1]);
            RejectIndex([.. good.Index, 0]);
            foreach (int at in new[] { 0, 4, 5, 13, 17, good.Index.Length - 1 })
            {
                var changed = good.Index.ToArray();
                changed[at] ^= 1;
                RejectIndex(changed);
            }
            if (method != Method.Flat)
            {
                const int pos = VerifiedIndex.Header, width = VerifiedIndex.Row;
                var changed = good.Index.ToArray();
                good.Index.AsSpan(pos, width).CopyTo(changed.AsSpan(pos + width));
                good.Index.AsSpan(pos + width, width).CopyTo(changed.AsSpan(pos));
                RejectIndex(changed);
                changed = good.Index.ToArray();
                changed[pos + sizeof(int)] ^= 1;
                RejectIndex(changed);
                // Keep the total length valid while shifting the boundary between the last two parts.
                changed = good.Index.ToArray();
                BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(pos + width), HashWork.LeafBytes - 1);
                BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(pos + 2 * width), 38);
                RejectIndex(changed);
            }

            var empty = new Image(original, 9, 0, original.Length, []);
            var index = VerifiedIndex.Build(empty, method, certificate, new(scratch));
            var verified = VerifiedIndex.Reopen(empty, index.Receipt, index.Index, new(scratch));
            var tiny = new Image(empty, 10, 0, 0, [1]);
            var one = VerifiedIndex.Build(tiny, method, verified, new(scratch));
            VerifiedIndex.Reopen(tiny, one.Receipt, one.Index, new(scratch));
            tiny.Compare([1]);

            void RejectIndex(byte[] bytes) => Reject(() => VerifiedIndex.Reopen(original, good.Receipt, bytes, new(scratch)), "altered index");
        }

        using var backup = new MemoryStream();
        original.Backup(backup);
        backup.Position = 0;
        var recovered = Image.Restore(backup, 7, data.Length);
        var source = VerifiedIndex.Build(original, Method.Splice, null, new(scratch));
        var prior = VerifiedIndex.Reopen(original, source.Receipt, source.Index, new(scratch));
        var current = VerifiedIndex.Reopen(recovered, source.Receipt, source.Index, new(scratch));
        var next = new Image(recovered, 8, data.Length, 0, [71]);
        Reject(() => VerifiedIndex.Build(next, Method.Splice, prior, new(scratch)), "stale certificate after restore");
        var append = VerifiedIndex.Build(next, Method.Splice, current, new(scratch));
        VerifiedIndex.Reopen(next, append.Receipt, append.Index, new(scratch));
        next.Compare([.. data, 71]);
        // The framing and receipt stay untouched; a changed byte inside the backup must still fail.
        backup.GetBuffer()[12 + HashWork.LeafBytes + 1] ^= 1;
        backup.Position = 0;
        var damaged = Image.Restore(backup, 7, data.Length);
        Reject(() => VerifiedIndex.Reopen(damaged, source.Receipt, source.Index, new(scratch)), "damaged backup contents");
        backup.Position = 0;
        Reject(() => Image.Restore(backup, 8, data.Length), "wrong payload generation");
        backup.Position = 0;
        backup.SetLength(backup.Length - 1);
        Reject(() => Image.Restore(backup, 7, data.Length), "short backup");
        return rejected;

        void Reject(Action action, string name)
        {
            try { action(); }
            catch (InvalidDataException) { rejected++; return; }
            throw new InvalidOperationException("Unexpected acceptance: " + name);
        }
    }
}
