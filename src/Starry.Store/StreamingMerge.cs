using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Starry.Store;

public sealed partial class SnapshotStore
{
    private FileStream ReadContent(Item item)
    {
        string path = Source(item);
        Trees.NoLinks(path);
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, System.IO.FileOptions.SequentialScan);
        if (input.Length == item.Entry.Length) return input;
        input.Dispose();
        throw new InvalidDataException("Invalid merge input: " + item.Path);
    }

    internal static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private bool IsText(Item item, CancellationToken ct)
    {
        using var input = ReadContent(item);
        var decoder = StrictUtf8.GetDecoder();
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        var chars = ArrayPool<char>.Shared.Rent(65538);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = input.Read(buffer, 0, 65536);
                if (buffer.AsSpan(0, n).Contains((byte)0)) return false;
                decoder.GetChars(buffer, 0, n, chars, 0, flush: n == 0);
                if (n == 0) return true;
            }
        }
        catch (DecoderFallbackException) { return false; }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    private MergePlan GuardMerge(MergePlan plan, MergeRules rules, DirectoryIndex original, DirectoryIndex ours,
        DirectoryIndex theirs, bool reclaimed, CancellationToken ct)
    {
        MergePlanEntry[]? revised = null;
        for (int i = 0; i < plan.Entries.Count; i++)
        {
            var entry = plan.Entries[i];
            if (entry.Strategy != MergeStrategy.ContentMerge || rules.Decision(entry.RelativePath)?.Content != null) continue;
            ct.ThrowIfCancellationRequested();
            string? detail = null;
            var path = entry.RelativePath;
            if (reclaimed && entry.Base != null) detail = "The merge base content was reclaimed.";
            else if (entry.Base?.Length > rules.MaxContentBytes || entry.Ours!.Length > rules.MaxContentBytes || entry.Theirs!.Length > rules.MaxContentBytes)
                detail = "Input exceeds MaxContentBytes.";
            else if (entry.Base != null && !IsText(original.Items[path], ct) || !IsText(ours.Items[path], ct) || !IsText(theirs.Items[path], ct))
                detail = "Binary or non-UTF-8 input.";
            if (detail == null) continue;
            revised ??= plan.Entries.ToArray();
            revised[i] = entry with { Strategy = MergeStrategy.Conflict, Detail = detail };
        }
        return revised == null ? plan : new(Array.AsReadOnly(revised));
    }

    private MergePlan? BuildMerge(GenerationId id, PageRoot left, GenerationId theirsId,
        MergeInputSet input, MergeRules rules, CancellationToken ct, bool collectConflicts)
    {
        var (original, ours, theirs, before, plan) = input;
        // All entries outside this sparse slice survive unchanged. Include them in both quotas.
        long inheritedFiles = left.FileCount, inheritedBytes = left.LogicalBytes;
        foreach (var item in before.Values)
            if (item.Entry.Kind == EntryKind.File) { inheritedFiles--; inheritedBytes -= item.Entry.Length; }
        long maxFiles = Options.MaxFiles - inheritedFiles;
        long maxBytes = Options.MaxLogicalBytes - inheritedBytes;
        MergePlan? rejected = plan.HasConflicts ? plan : null;
        var declined = new Dictionary<string, string>(Trees.PathComparer);
        Stage(id, stage =>
        {
            var merged = new DirectoryIndex();
            foreach (var entry in plan.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string path = entry.RelativePath;
                if (entry.Strategy is MergeStrategy.Regenerate or MergeStrategy.ContentMerge or MergeStrategy.Conflict) continue;
                var side = entry.Strategy == MergeStrategy.Ours ? ours : theirs;
                if (side.Items.TryGetValue(path, out var chosen) && chosen.Policy == EntryPolicy.Track)
                    merged.Set(chosen.Path, chosen);
            }
            foreach (var item in ours.Items.Values.Where(i => i.Policy == EntryPolicy.SnapshotOnly).OrderBy(i => i.Path.Length))
            {
                var parent = Path.GetDirectoryName(item.Path)!;
                if ((parent.Length == 0 || merged.Items.GetValueOrDefault(parent)?.Entry.Kind == EntryKind.Directory) &&
                    rules.Match(item.Path) != MergeStrategy.Regenerate && !merged.Items.ContainsKey(item.Path))
                    merged.Set(item.Path, item);
            }
            if (merged.FileCount > maxFiles || merged.Bytes > maxBytes)
                throw new NotSupportedException("Merged tree exceeds configured store limits.");
            foreach (var e in plan.Entries.Where(e => e.Strategy == MergeStrategy.ContentMerge))
            {
                ct.ThrowIfCancellationRequested();
                string path = e.RelativePath;
                string destination = Path.Combine(stage, "files", Trees.CheckedRelative(path));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var decisionBytes = rules.Decision(path);
                var bytes = decisionBytes?.Content;
                if (bytes == null)
                {
                    if (e.Base != null) VerifyOwner(original.Items[path], null, ct);
                    VerifyOwner(ours.Items[path], null, ct);
                    VerifyOwner(theirs.Items[path], null, ct);
                }
                using var baseInput = e.Base == null || bytes != null ? null : ReadContent(original.Items[path]);
                using var left = bytes == null ? ReadContent(ours.Items[path]) : null;
                using var right = bytes == null ? ReadContent(theirs.Items[path]) : null;
                long limit = Math.Min(rules.MaxContentBytes, maxBytes - merged.Bytes);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                MergeOutput decision;
                string detail = "Content merger declined this path.";
                using (var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using var output = new MergeSink(file, hash, limit, ct);
                    try
                    {
                        if (bytes != null) { output.Write(bytes); decision = MergeOutput.Written; }
                        else decision = rules.MergeContent(new(path, baseInput, left!, right!, output, ct));
                    }
                    catch (MergeLimitException) { decision = MergeOutput.Conflict; }
                    ct.ThrowIfCancellationRequested();
                    if (output.Exceeded)
                    {
                        decision = MergeOutput.Conflict;
                        detail = "Output exceeds MaxContentBytes or the store's remaining byte budget.";
                    }
                    if (decision == MergeOutput.Written) file.Flush(true);
                }
                if (decision == MergeOutput.Conflict)
                {
                    declined.Add(path, detail);
                    if (!collectConflicts) break;
                    continue;
                }
                if (decision == MergeOutput.Delete) { File.Delete(destination); continue; }
                if (merged.FileCount >= maxFiles) throw new NotSupportedException("Merged tree exceeds file count limit.");
                if (decision != MergeOutput.Written) throw new InvalidDataException("Unknown content merge decision.");
                // Merge session receipts use whole-file SHA-256. Verify the emitted bytes against the
                // sealed file, deriving the manifest digest and leaf table in that same readback.
                string flat = Convert.ToHexString(hash.GetHashAndReset());
                if (bytes != null && (bytes.LongLength != decisionBytes!.Length || flat != decisionBytes.Sha256))
                    throw new InvalidDataException("Damaged explicit merge resolution: " + path);
                var info = new FileInfo(destination);
                File.SetAttributes(destination, info.Attributes | FileAttributes.ReadOnly);
                using var sealedFile = File.OpenRead(destination);
                var hashes = PayloadDigestStream.HashFile(sealedFile, info.Length, ct);
                if (hashes.Sha256 != flat) throw new InvalidDataException("Staged merge mismatch: " + path);
                if (hashes.Leaves != null) PayloadHash.Save(stage, path, info.Length, hashes.Leaves, sealedFile.SafeFileHandle);
                var template = ours.Items.GetValueOrDefault(path) is { Entry.Kind: EntryKind.File } mine ? mine :
                    theirs.Items.GetValueOrDefault(path) is { Entry.Kind: EntryKind.File } other ? other :
                    new Item(new TreeEntry(path, EntryKind.File), id, FileAttributes.Normal, EntryPolicy.Track) { LogicalId = Guid.NewGuid() };
                // A mode-only edit on one side must survive a content edit on the other.
                var mode = e.Base != null && e.Ours?.ExecuteBits == e.Base.ExecuteBits && e.Theirs != null
                    ? e.Theirs.Mode : template.Entry.Mode;
                var stored = template.Entry with { RelativePath = path, FileId = null, Length = info.Length,
                    LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks, Sha256 = hashes.Digest, Mode = mode };
                merged.Set(path, template with { Entry = stored, Owner = id, OwnerPath = null });
            }
            if (declined.Count != 0)
                rejected = new MergePlan(plan.Entries.Select(e => declined.TryGetValue(e.RelativePath, out var detail)
                    ? e with { Strategy = MergeStrategy.Conflict, Detail = detail } : e).ToList().AsReadOnly());
            if (rejected != null) return null;
            var identities = new HashSet<Guid>();
            foreach (var item in merged.Items.Values)
                if (!identities.Add(item.Identity)) throw new InvalidDataException("Duplicate merged identity: " + item.Path);
            _ = merged.Tree(); // Validate parent/child structure within the affected namespace.
            var updates = merged.Items.Values.Where(item => !before.TryGetValue(item.Path, out var old) ||
                item.Identity != old.Identity || !item.SameContent(old)).OrderBy(i => i.Path, StringComparer.Ordinal).ToArray();
            var removed = before.Keys.Where(p => !merged.Items.ContainsKey(p)).Order(StringComparer.Ordinal).ToArray();
            // Even identical content on divergent tips needs a logical join. The ordinary page
            // writer inherits untouched leaves and recomputes the dirty directories' hashes.
            return new Revision(id, left.Header.Id, checked(left.Header.Depth + 1), null, null, Options.PolicyVersion,
                updates, removed, [left.Header.Id, theirsId], DateTime.UtcNow) { Commit = rules.AuditMetadata };
        }, ct);
        return rejected;
    }

    private sealed class MergeLimitException() : IOException("Merge output exceeds the configured limit.");
    private sealed class MergeSink(FileStream file, IncrementalHash hash, long limit, CancellationToken ct) : Stream
    {
        internal bool Exceeded { get; private set; }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ct.ThrowIfCancellationRequested();
            if (buffer.Length > limit - file.Position) { Exceeded = true; throw new MergeLimitException(); }
            file.Write(buffer);
            hash.AppendData(buffer);
        }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => file.Position;
        public override long Position { get => file.Position; set => throw new NotSupportedException(); }
        public override void Flush() => file.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
