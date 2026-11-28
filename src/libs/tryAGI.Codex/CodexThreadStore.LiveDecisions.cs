using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Durable admission of a local decision route, not evidence that its action ran.
/// The original attachment and content digests remain immutable across recovery.</summary>
public sealed record CodexStoredRealtimeDecisionAdmission(
    [property: JsonRequired] string SourceEventId,
    [property: JsonRequired] string SourceEventType,
    [property: JsonRequired] string TriggerId,
    [property: JsonRequired] Guid AttachmentId,
    [property: JsonRequired] CodexLiveDecisionRoute Route,
    [property: JsonRequired] string SourceSha256,
    [property: JsonRequired] string DecisionSha256);

/// <summary>Only a newly admitted, still-current route may be considered by the host for dispatch.
/// A repeat or ambiguous write never grants authority to replay an effect.</summary>
public sealed record CodexLiveDecisionAdmission(bool Admitted, CodexStoredRealtimeDecisionAdmission Receipt);

public sealed partial class CodexThreadStore
{
    private const int MaximumLiveDecisionAdmissions = 4096;

    internal async Task<CodexLiveDecisionAdmission> AdmitLiveDecisionAsync(Guid threadId, long revision,
        string sessionId, string ownerId, Guid attachmentId, CodexLiveDecisionSelection selected, CancellationToken ct)
    {
        var before = await CurrentAsync(threadId, revision, ct).ConfigureAwait(false);
        var session = FindRealtimeSession(before, sessionId, ownerId);
        RequireRealtimeAttachment(session, attachmentId);
        if (session.Protocol != "v3" || session.EndOperationId is not null)
            throw new InvalidOperationException("Live decision attachment is not open.");
        var receipts = session.LiveDecisionAdmissions ?? [];
        var candidate = new CodexStoredRealtimeDecisionAdmission(selected.SourceEventId, selected.SourceEventType,
            selected.TriggerId, attachmentId, selected.Route, selected.SourceSha256, selected.DecisionSha256);
        if (!ValidLiveDecisionAdmission(session, candidate))
            throw new ArgumentException("Invalid Live decision admission.", nameof(selected));
        if (receipts.FirstOrDefault(r => r.SourceEventId == selected.SourceEventId && r.TriggerId == selected.TriggerId) is { } prior)
        {
            if (prior != (candidate with { AttachmentId = prior.AttachmentId }))
                throw new InvalidOperationException("Live decision identity was reused with conflicting evidence.");
            return new(false, prior);
        }
        if (receipts.Length >= MaximumLiveDecisionAdmissions)
            throw new InvalidOperationException("Live decision journal capacity exhausted.");
        var updated = ReplaceRealtimeSession(before, session with { LiveDecisionAdmissions = [.. receipts, candidate] });
        await PublishAsync(before.Revision, updated with
        {
            Revision = checked(before.Revision + 1), UpdatedAt = time.GetUtcNow(),
        }, ct).ConfigureAwait(false);
        return new(true, candidate);
    }

    private static bool ValidLiveDecisionAdmission(CodexStoredRealtimeSession session, CodexStoredRealtimeDecisionAdmission receipt)
    {
        static bool Digest(string? value) => value is { Length: 64 } &&
            value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
        return session.Protocol == "v3" && receipt is not null &&
            CodexLiveFeatures.Identifier(receipt.SourceEventId) && CodexLiveFeatures.Identifier(receipt.TriggerId) &&
            receipt.SourceEventType == "session.input_transcript.delta" &&
            receipt.AttachmentId != Guid.Empty && session.UsedAttachmentIds?.Contains(receipt.AttachmentId) == true &&
            Enum.IsDefined(receipt.Route) && Digest(receipt.SourceSha256) && Digest(receipt.DecisionSha256);
    }

    private static void ValidateLiveDecisionAdmissions(CodexStoredRealtimeSession session)
    {
        if (session.LiveDecisionAdmissions is not { } receipts) return;
        var identities = new HashSet<(string, string)>();
        if (receipts.Length > MaximumLiveDecisionAdmissions ||
            receipts.Any(r => !ValidLiveDecisionAdmission(session, r) || !identities.Add((r.SourceEventId, r.TriggerId))))
            throw new InvalidDataException("Invalid durable Live decision admission journal.");
    }
}
