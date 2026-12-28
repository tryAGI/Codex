using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Host-scoped atomic storage. Return true only after durable commit. A thrown write may
/// have committed; callers must inspect the same thread/call identity and must not dispatch on uncertainty.</summary>
public interface ICodexThreadStorage
{
    /// <summary>Returns the stored document, or <see langword="null"/> when the thread does not exist.</summary>
    Task<JsonElement?> ReadAsync(Guid threadId, CancellationToken cancellationToken);

    /// <summary>
    /// Stores <paramref name="document"/> only if the stored revision equals <paramref name="expectedRevision"/>
    /// (<see langword="null"/> means the thread must not exist yet). Returns <see langword="false"/> on a revision conflict.
    /// </summary>
    Task<bool> CompareExchangeAsync(Guid threadId, long? expectedRevision, JsonElement document, CancellationToken cancellationToken);
}

/// <summary>Optional host storage capability for a mutation based on the exact authenticated storage version.
/// The commit function must never refresh its observed version on retries and returns true only after durable commit.</summary>
public interface ICodexThreadMutationStorage : ICodexThreadStorage
{
    /// <summary>Read the document and its single-use, storage-version-bound commit authority.</summary>
    Task<CodexThreadMutationSnapshot?> ReadForMutationAsync(Guid threadId, CancellationToken cancellationToken);
}

/// <summary>An exact host storage read and the commit function bound to that read.</summary>
/// <param name="Body">Authenticated stored document.</param>
/// <param name="TryCommitAsync">Compare and commit against the original storage version.</param>
public sealed record CodexThreadMutationSnapshot(JsonElement Body,
    Func<JsonElement, CancellationToken, Task<bool>> TryCommitAsync);

/// <summary>Native continuation journal, not the App Server Thread/Turn wire projection.
/// Settings are already resolved by the trusted host. Reads never execute or resume work.</summary>
/// <param name="Format">Document format version.</param>
/// <param name="Id">Thread ID.</param>
/// <param name="AccountId">Account that owns the thread.</param>
/// <param name="Revision">Optimistic concurrency revision, incremented on every write.</param>
/// <param name="Settings">Resolved thread settings (model, instructions, tools, …).</param>
/// <param name="CreatedAt">Creation time.</param>
/// <param name="UpdatedAt">Last write time.</param>
/// <param name="Turns">Turns in order.</param>
/// <param name="ForkedFromId">Source thread of a fork.</param>
/// <param name="ForkedFromRevision">Source revision of a fork.</param>
public sealed partial record CodexThreadDocument(
    [property: JsonRequired] int Format,
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string AccountId,
    [property: JsonRequired] long Revision,
    [property: JsonRequired] JsonElement Settings,
    [property: JsonRequired] DateTimeOffset CreatedAt,
    [property: JsonRequired] DateTimeOffset UpdatedAt,
    [property: JsonRequired] CodexStoredTurn[] Turns,
    Guid? ForkedFromId = null, long? ForkedFromRevision = null) : IJsonOnDeserialized
{
    /// <summary>Model-only context from an authorized named spawn. Contains no runnable turns.</summary>
    public JsonElement[]? InheritedAgentHistory { get; init; }

    /// <summary>Optional durable logical realtime sessions; absent in older thread documents.</summary>
    public CodexStoredRealtimeSession[]? RealtimeSessions { get; init; }

    /// <summary>Saved model history inherited by a fork without inheriting live call ownership.</summary>
    public CodexStoredRealtimeCarryover[]? InheritedRealtimeCarryover { get; init; }

    /// <summary>Optional CAS-installed model-context projection; original turns remain authoritative.</summary>
    public CodexStoredCompactionCheckpoint? CompactionCheckpoint { get; init; }

    /// <summary>Completed pre-turn and speculative compaction accounting evidence, independent of
    /// checkpoint adoption. The original thread owns these reservations; forks never inherit them.</summary>
    public CodexStoredDetachedCompactionReceipt[]? DetachedCompactionReceipts { get; init; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        CodexNativeMailSampling.Validate(this);
        CodexDetachedCompactionAccounting.Validate(this);
    }
}

/// <summary>One stored turn.</summary>
/// <param name="Id">Turn ID.</param>
/// <param name="RootTurnId">First turn of a steered sequence; equals <paramref name="Id"/> otherwise.</param>
/// <param name="OwnerId">Host process or worker that owns the running turn.</param>
/// <param name="Status">Turn status, for example <c>running</c> or <c>completed</c>.</param>
/// <param name="StartedAt">Start time.</param>
/// <param name="Input">Input items of the turn.</param>
/// <param name="Output">Output items, including encrypted reasoning.</param>
/// <param name="Dispatches">Tool calls dispatched during the turn.</param>
/// <param name="CompletedAt">Completion time.</param>
/// <param name="ClientUserMessageIds">Client message IDs, for deduplicating retried submissions.</param>
/// <param name="TurnTrigger">Optional token describing what started the turn.</param>
public sealed record CodexStoredTurn(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] Guid RootTurnId,
    [property: JsonRequired] string OwnerId,
    [property: JsonRequired] string Status,
    [property: JsonRequired] DateTimeOffset StartedAt,
    [property: JsonRequired] JsonElement[] Input,
    [property: JsonRequired] JsonElement[] Output,
    [property: JsonRequired] CodexStoredDispatch[] Dispatches,
    DateTimeOffset? CompletedAt = null, string?[]? ClientUserMessageIds = null, string? TurnTrigger = null) : IJsonOnDeserialized
{
    /// <summary>Commit order of public timeline sources. Absent on legacy turns and inherited fork prefixes.</summary>
    public CodexTurnCommitOrder? CommitOrder { get; init; }

    /// <summary>Observed non-success outcome supplied by the execution owner.</summary>
    public CodexAgentStop? AgentStop { get; init; }

    /// <summary>Successful tool that ended this turn without another inference.</summary>
    public string? DirectToolCallId { get; init; }

    /// <summary>Host-authorized automatic goal continuation, not a user-originated message.</summary>
    public CodexGoalContinuationBinding? GoalContinuation { get; init; }

    /// <summary>Original local goal generation for terminal lifecycle accounting.</summary>
    public CodexGoalTurnBinding? GoalLifecycle { get; init; }

    /// <summary>Observed terminal reason that stopped the original goal, when applicable.</summary>
    public CodexGoalStopReason? GoalStopReason { get; init; }

    /// <summary>Host-authored goal context captured at native sampling boundaries.</summary>
    public CodexStoredGoalSteeringTransition[]? GoalSteeringTransitions { get; init; }

    /// <summary>Immutable original root goal attribution for this descendant turn.</summary>
    public CodexDescendantGoalAttribution? DescendantGoal { get; init; }

    /// <summary>Durable steering inputs subsequently interleaved with model output in the turn timeline.</summary>
    public int[]? RealtimeSteeringInputIndices { get; init; }

    /// <summary>Durable model-visible realtime mode changes, indexed into the stored output timeline.</summary>
    public CodexStoredRealtimeModeTransition[]? RealtimeModeTransitions { get; init; }

    /// <summary>Last matching context-window observation of the completed reasoning turn.</summary>
    public CodexStoredContextWindowObservation? ContextWindowObservation { get; init; }

    /// <summary>Host-observed canonical backing items that are not model continuation input.</summary>
    public CodexStoredNativeBackingArtifact[]? NativeBackingArtifacts { get; init; }

    /// <summary>Trusted host retention sidecars bound to exact original history items.
    /// These are journal metadata, never provider request content or tool authority.</summary>
    public CodexStoredRetainedContextMetadata[]? RetainedContextMetadata { get; init; }

    // This invariant is local to the turn, including when it is deserialized outside the store.
    void IJsonOnDeserialized.OnDeserialized()
    {
        CodexRetainedJournalMetadata.Validate(this);
        CodexInferenceRecovery.Validate(this);
        CodexDetachedCompactionAccounting.ValidateInline(this);
        CodexAbnormalInferenceAccounting.Validate(this);
    }
}

/// <summary>Request digest binds a call ID to its exact input bytes. Unknown outcomes remain
/// non-dispatchable, including after fork; this is not a provider billing or rollback receipt.</summary>
/// <param name="CallId">Provider call ID.</param>
/// <param name="Kind">Dispatch kind, for example <c>tool</c>.</param>
/// <param name="RequestSha256">SHA-256 of the exact call input.</param>
/// <param name="State"><c>dispatching</c>, <c>succeeded</c>, <c>failed</c> or <c>unknown</c>.</param>
/// <param name="Result">Recorded result, when known.</param>
public sealed record CodexStoredDispatch(
    [property: JsonRequired] string CallId,
    [property: JsonRequired] string Kind,
    [property: JsonRequired] string RequestSha256,
    [property: JsonRequired] string State,
    JsonElement? Result = null)
{
    /// <summary>Exact agent-mail occurrences observed by a validated normal inference.
    /// This is sampling evidence, not mailbox delivery authority or provider billing.</summary>
    public CodexStoredMailSampling? MailSampling { get; init; }

    /// <summary>Validated normal terminal output for crash recovery, not permission to replay or execute tools.</summary>
    public CodexStoredInferenceCompletion? InferenceCompletion { get; init; }

    /// <summary>Validated inline compaction accounting, never a normal inference output or sampling proof.</summary>
    public CodexStoredInferenceAccounting? CompactionAccounting { get; init; }

    /// <summary>Correlated accounting-only evidence. Billed unvalidated terminals retain the raw
    /// response; incomplete observations retain the raw event. Neither proves executable output.</summary>
    public CodexStoredInferenceAccounting? AbnormalAccounting { get; init; }

    /// <summary>Original active goal generation captured when inference was admitted.</summary>
    public CodexGoalInferenceBinding? GoalInference { get; init; }

    /// <summary>Single host-authorized, tool-free budget wrap-up inference.</summary>
    public CodexStoredGoalWrapUp? GoalWrapUp { get; init; }

    /// <summary>Local goal fence rejection; this tool was never physically dispatched.</summary>
    public string? GoalToolSuppression { get; init; }

    /// <summary>Exact goal generation and known host-observed tool outcome, if available.</summary>
    public CodexStoredGoalToolAttempt? GoalToolAttempt { get; init; }

    /// <summary>Exact settled native goal tool result, atomically committed with goal state.</summary>
    public CodexStoredGoalToolResult? GoalToolResult { get; init; }
}

/// <summary>Result of <see cref="CodexThreadStore.AdmitAsync"/>.</summary>
/// <param name="Admitted">The turn was newly admitted; <see langword="false"/> when it already existed.</param>
/// <param name="Thread">The thread after admission.</param>
public sealed record CodexThreadAdmission(bool Admitted, CodexThreadDocument Thread);

/// <summary>The stored revision changed since it was read. Re-read before deciding the next action.</summary>
public sealed class CodexThreadConflictException() : InvalidOperationException("Native thread revision conflict; re-read before deciding the next action.");

/// <summary>Source-generated JSON metadata for <see cref="CodexThreadDocument"/> (camelCase, unknown members rejected).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(CodexThreadDocument))]
public partial class CodexThreadJson : JsonSerializerContext;


/// <summary>Journal revisions for merging durable conversation and voice history, never wall-clock estimates.</summary>
/// <param name="Start">First turn write.</param>
/// <param name="Input">First write for each input.</param>
/// <param name="Output">First write for each output.</param>
/// <param name="Artifacts">First write for each native artifact.</param>
/// <param name="End">Terminal write, absent while running.</param>
public sealed record CodexTurnCommitOrder(long Start, long[] Input, long[] Output, long[] Artifacts, long? End);
