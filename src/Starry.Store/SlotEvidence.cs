using System.Text.Json;

namespace Starry.Store;

public sealed record Evidence(StateId Before, StateId After, string Command, string Environment, int ExitCode,
    string OutputDigest, string SlotId, bool CleanSlot, DateTimeOffset At);

// Replaying a log written before the input guards must not revive a stale hot pass.
internal sealed record EvidenceRecord(Evidence Fact, string Toolchain, DerivedPolicy Policy, bool Guarded = false);

// Only a live lease can append. Replaying a complete record also replays all its
// invalidations, policy changes and rechecks, so a crash cannot publish half a decision.
internal sealed class SlotEvidence(string root)
{
    private readonly record struct Key(StateId State, string Command, string Environment);
    private readonly Dictionary<Key, List<EvidenceRecord>> byKey = [];
    private readonly Dictionary<string, List<Evidence>> bySlot = [];
    private readonly Dictionary<string, DerivedPolicy> floors = [];
    private readonly Dictionary<Key, Evidence> pending = [];
    private readonly HashSet<StateId> flaky = [];
    private readonly HashSet<string> invalid = [];
    private readonly string log = Path.Combine(root, "evidence.ndjson");
    private readonly object gate = new();
    private long position;

    private static Key Index(Evidence fact) => new(fact.Before, fact.Command, fact.Environment);
    private static bool External(string environment) => environment.StartsWith("external:", StringComparison.OrdinalIgnoreCase);

    internal Evidence? Find(StateId state, string command, string environment, bool clean) => Query(() =>
        flaky.Contains(state) || External(environment) ? null : byKey.GetValueOrDefault(new(state, command, environment))?
            .LastOrDefault(r => r.Fact.ExitCode == 0 && (r.Fact.CleanSlot || !clean && r.Guarded && !invalid.Contains(r.Fact.SlotId)))?.Fact);
    internal bool Flaky(StateId state) => Query(() => flaky.Contains(state));
    internal bool Invalid(string slot) => Query(() => invalid.Contains(slot));
    internal Evidence[] Pending() => Query(() => pending.Values.ToArray());
    internal DerivedPolicy Policy(string toolchain, DerivedPolicy requested) => Query(() =>
        (DerivedPolicy)Math.Max((int)requested, (int)floors.GetValueOrDefault(toolchain)));

    internal void Append(EvidenceRecord record)
    {
        lock (gate)
        {
            using var guard = AtomicFiles.Lock(Path.Combine(root, "evidence.lock"), default);
            using var stream = new FileStream(log, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            Replay(stream);
            if (stream.Length != position) stream.SetLength(position); // interrupted last append
            stream.Position = position;
            JsonSerializer.Serialize(stream, record, StoreJsonContext.Default.EvidenceRecord);
            stream.WriteByte((byte)'\n');
            stream.Flush(flushToDisk: true);
            Apply(record);
            position = stream.Position;
        }
    }

    private T Query<T>(Func<T> result)
    {
        lock (gate)
        {
            using var guard = AtomicFiles.Lock(Path.Combine(root, "evidence.lock"), default);
            if (File.Exists(log))
            {
                using var stream = File.OpenRead(log);
                Replay(stream);
            }
            else if (position != 0) throw new InvalidDataException("Missing evidence log.");
            return result();
        }
    }

    private void Replay(FileStream stream)
    {
        if (stream.Length < position) throw new InvalidDataException("Truncated evidence log.");
        if (stream.Length == position) return;
        stream.Position = position;
        using var line = new MemoryStream();
        for (int b; (b = stream.ReadByte()) != -1;)
        {
            if (b != '\n') { line.WriteByte((byte)b); continue; }
            var row = JsonSerializer.Deserialize(line.GetBuffer().AsSpan(0, checked((int)line.Length)),
                StoreJsonContext.Default.EvidenceRecord) ?? throw new InvalidDataException("Missing evidence record.");
            Apply(row);
            position = stream.Position;
            line.SetLength(0);
        }
    }

    private void Apply(EvidenceRecord record)
    {
        var fact = record.Fact;
        if (fact.Before != fact.After || External(fact.Environment)) return;
        var key = Index(fact);
        if (!byKey.TryGetValue(key, out var history)) byKey.Add(key, history = []);
        if (!fact.CleanSlot)
        {
            if (!bySlot.TryGetValue(fact.SlotId, out var batch)) bySlot.Add(fact.SlotId, batch = []);
            batch.Add(fact);
            if (invalid.Contains(fact.SlotId)) pending[key] = fact;
        }
        foreach (var previous in history)
        {
            if ((previous.Fact.ExitCode == 0) == (fact.ExitCode == 0)) continue;
            flaky.Add(fact.Before);
            if (previous.Fact.CleanSlot == fact.CleanSlot) continue;
            var hot = fact.CleanSlot ? previous : record;
            if (!invalid.Add(hot.Fact.SlotId)) continue;
            var lower = (DerivedPolicy)Math.Min((int)DerivedPolicy.CleanAll, (int)hot.Policy + 1);
            if (lower > floors.GetValueOrDefault(hot.Toolchain)) floors[hot.Toolchain] = lower;
            foreach (var affected in bySlot[hot.Fact.SlotId])
                pending[Index(affected)] = affected;
        }
        history.Add(record);
        if (fact.CleanSlot) pending.Remove(key);
    }
}
