using Starry.Store;

namespace Starry.Client;

[Flags]
public enum DaemonFeatures : uint
{
    None = 0,
    CheckpointAndPublish = 1
}

/// <summary>Capabilities and head of the daemon's bound branch, observed at negotiation time.
/// SessionId changes whenever the service restarts. It is not a lease credential.</summary>
public sealed record DaemonCapabilities(byte ProtocolVersion, DaemonFeatures Features, Guid SessionId,
    string Branch, GenerationId Head)
{
    public bool SupportsCheckpointAndPublish => ProtocolVersion == Protocol.Version &&
        (Features & DaemonFeatures.CheckpointAndPublish) != 0;
}

/// <summary>Receipt at the original publication attempt, not a new read of the current head.
/// A known conflict leaves Candidate private. A workspace update error does not undo publication.
/// If OutcomeUnknown, Published=false is not proof of failure; query the original request or reconcile.</summary>
public sealed record DaemonPublishResult(Checkpoint? Checkpoint, GenerationId? Head, bool Published,
    bool OutcomeUnknown, string? WorkspaceUpdateError)
{
    public GenerationId? Candidate => Checkpoint?.Id;
    internal static DaemonPublishResult Unknown { get; } = new(null, null, false, true, null);
}

// The only generation supplied by the client is a CAS expectation. Never open it or use it
// to select payloads, and never take a branch name or a candidate generation from the wire.
internal readonly record struct PublicationRequest(string Lease, GenerationId Expected, Guid RequestId,
    Guid SessionId, bool QueryOnly)
{
    // One mode byte and four fixed-width canonical identifiers within the V2 UTF-8 operand.
    internal string Encode() => $"{(QueryOnly ? 'Q' : 'P')}{Lease}{Expected.Key}{RequestId:N}{SessionId:N}";

    internal static PublicationRequest Parse(string operand)
    {
        if (operand.Length != 129 || operand[0] is not ('P' or 'Q'))
            throw new InvalidDataException("Invalid publication request.");
        var expected = new GenerationId(operand[33..65]);
        _ = expected.Key;
        string lease = operand[1..33];
        _ = Identifier(lease);
        return new(lease, expected, Identifier(operand[65..97]), Identifier(operand[97..]), operand[0] == 'Q');
    }

    private static Guid Identifier(string value) =>
        Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value
            ? id : throw new InvalidDataException("Invalid publication identifier.");
}

internal sealed class PublicationSession
{
    private readonly Guid sessionId = Guid.NewGuid();
    internal DaemonCapabilities Capabilities(SnapshotStore store, string branch) =>
        new(Protocol.Version, DaemonFeatures.CheckpointAndPublish, sessionId, branch, store.Head(branch));
    internal bool Owns(PublicationRequest request) => sessionId == request.SessionId;
}

// One history per live lease, accessed under StoreSession's per-lease exclusion and root pin.
// Never evict and silently turn an old retry into a new mutation. Lease release ends replay.
internal sealed class PublicationHistory
{
    internal const int Limit = 4096;
    private readonly Dictionary<Guid, (GenerationId Expected, DaemonPublishResult Result)> receipts = [];

    internal DaemonPublishResult Execute(PublicationRequest request, SnapshotStore store, string branch, Workspace workspace,
        SessionTrace? trace = null)
    {
        if (receipts.TryGetValue(request.RequestId, out var prior))
        {
            if (prior.Expected != request.Expected) throw new InvalidDataException("Publication request ID was reused.");
            return prior.Result;
        }
        if (request.QueryOnly) return DaemonPublishResult.Unknown;
        if (receipts.Count >= Limit) throw new InvalidOperationException("Publication history is full. Use a new lease.");

        // Reserve before any mutation. An exception or a failed reply must never authorize a second capture.
        receipts.Add(request.RequestId, (request.Expected, DaemonPublishResult.Unknown));
        trace?.StartWork();
        var checkpoint = workspace.Checkpoint();
        // Scan fallback details may include a host path from a native error. Keep receipts bounded.
        if (checkpoint.FallbackReason != null) checkpoint = checkpoint with { FallbackReason = "Full scan required." };
        trace?.StartPublish();
        var result = DaemonPublishResult.Unknown with { Checkpoint = checkpoint };
        receipts[request.RequestId] = (request.Expected, result);
        try
        {
            // The direct API allows explicit replacement. A lease must still have the expected
            // baseline, even when a stale writer already knows the new branch head.
            var publication = workspace.Base == request.Expected
                ? store.Publish(workspace, branch, request.Expected)
                : new PublishResult(false, store.Head(branch));
            result = new(checkpoint, publication.Head, publication.Published, false,
                publication.WorkspaceUpdateError == null ? null : "Workspace resume record update failed.");
            receipts[request.RequestId] = (request.Expected, result);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // A storage error during pointer exchange is not a confirmed conflict. Keep the candidate
            // for reconciliation and do not expose native error details or host paths to the client.
        }
        return result;
    }
}
