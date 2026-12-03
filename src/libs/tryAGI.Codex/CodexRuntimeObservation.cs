using System.Threading.Channels;

namespace tryAGI.Codex;

/// <summary>Native journal transitions, independent of App Server RPC delivery.</summary>
public enum CodexRuntimeObservationKind
{
    /// <summary>A thread identity was registered, including a fork or import.</summary>
    ThreadRegistered,
    /// <summary>The thread's archive fence changed.</summary>
    ThreadArchiveChanged,
    /// <summary>A new turn or a changed turn status was committed.</summary>
    TurnStateChanged,
    /// <summary>An admission or settlement receipt changed.</summary>
    DispatchStateChanged,
    /// <summary>The logical realtime session or its attachment changed.</summary>
    RealtimeSessionStateChanged,
    /// <summary>A backing reasoning realtime mode transition was committed.</summary>
    RealtimeModeChanged,
    /// <summary>A committed realtime handoff admission or rejection.</summary>
    RealtimeHandoffStateChanged,
    /// <summary>Provider context counters committed with the turn.</summary>
    ContextWindowObserved,
    /// <summary>Provider usage or quota metadata, without billing or execution authority.</summary>
    ProviderUsageObserved,
    /// <summary>An explicit realtime provider lifecycle event, not a physical playback receipt.</summary>
    RealtimeProviderObserved,
    /// <summary>A committed mailbox operation in its independent revision domain.</summary>
    AgentMailboxChanged,
    /// <summary>A confirmed mutation of the native agent spawn graph.</summary>
    AgentGraphChanged,
    /// <summary>A local hook lifecycle receipt, independent of RPC notifications.</summary>
    HookLifecycleObserved,
}

/// <summary>Authority and revision domain of a runtime observation.</summary>
public enum CodexRuntimeObservationSource
{
    /// <summary>Native thread journal (durable unless explicitly ephemeral).</summary>
    ThreadJournal,
    /// <summary>Live Responses diagnostic metadata; not a committed journal or billing receipt.</summary>
    ResponsesProvider,
    /// <summary>Live realtime provider metadata; not a physical transport or playback acknowledgment.</summary>
    RealtimeProvider,
    /// <summary>Committed native mailbox mutation with its own revision.</summary>
    AgentMailbox,
    /// <summary>Committed native agent topology mutation.</summary>
    AgentGraph,
    /// <summary>Local hook lifecycle, not a durable execution or billing receipt.</summary>
    HookRuntime,
}

/// <summary>Observed provider context counters, never inferred from token billing.</summary>
/// <param name="InputTokens">Single-response sampled input.</param>
/// <param name="OutputTokens">Single-response sampled output.</param>
/// <param name="UsedTokens">Explicit active-context usage.</param>
/// <param name="WindowTokens">Explicit model context capacity.</param>
/// <param name="RemainingTokens">Explicit remaining context.</param>
public sealed record CodexRuntimeContextCounters(long? InputTokens, long? OutputTokens,
    long? UsedTokens, long? WindowTokens, long? RemainingTokens);

/// <summary>A content-free prospective receipt from the native journal. It is never an execution grant,
/// provider billing receipt, transport acknowledgement, or proof of audio playback.</summary>
/// <param name="Sequence">Monotonic sequence within one subscription; gaps indicate dropped events.</param>
/// <param name="EventId">Stable identity within the thread revision, independent of the subscription.</param>
/// <param name="Kind">Typed semantic edge.</param>
/// <param name="ThreadId">Exact thread identity within the subscribing account's store.</param>
/// <param name="ThreadRevision">Committed thread journal revision, or zero for another source domain. Concurrent observations may arrive out of revision order.</param>
/// <param name="ObservedAt">Timestamp recorded by the journal.</param>
/// <param name="State">Canonical journal status, not a raw provider message.</param>
/// <param name="IsDurable">True for a confirmed durable source mutation, false for ephemeral or prospective provider observations.</param>
/// <param name="TurnId">Correlated turn, if applicable.</param>
/// <param name="RootTurnId">Root turn of the steered sequence, if applicable.</param>
/// <param name="DispatchId">Correlated journal call ID, if applicable.</param>
/// <param name="DispatchKind">Journal dispatch kind, if applicable.</param>
/// <param name="SessionId">Logical realtime session identity, if applicable.</param>
public sealed record CodexRuntimeObservation(long Sequence, string EventId, CodexRuntimeObservationKind Kind,
    Guid ThreadId, long ThreadRevision, DateTimeOffset ObservedAt, string State, bool IsDurable,
    Guid? TurnId = null, Guid? RootTurnId = null, string? DispatchId = null,
    string? DispatchKind = null, string? SessionId = null)
{
    /// <summary>Version of this public receipt contract.</summary>
    public int Version => 1;
    /// <summary>Source domain; non-journal receipts must not be interpreted as thread revisions.</summary>
    public CodexRuntimeObservationSource Source { get; init; }
    /// <summary>Independent source revision, when available.</summary>
    public long? SourceRevision { get; init; }
    /// <summary>Exact logical handoff identity, without attachment or input authority.</summary>
    public string? HandoffId { get; init; }
    /// <summary>Provider event name from the bounded metadata projection.</summary>
    public string? ProviderEventType { get; init; }
    /// <summary>Observed token and quota counters, with no raw provider data.</summary>
    public CodexObservedUsage? Usage { get; init; }
    /// <summary>Quota buckets observed in response headers.</summary>
    public IReadOnlyList<CodexObservedQuota>? Quotas { get; init; }
    /// <summary>Local diagnostic request correlation, not a dispatch grant.</summary>
    public string? RequestId { get; init; }
    /// <summary>True when a provider event is stale for feedback.</summary>
    public bool StaleForFeedback { get; init; }
    /// <summary>Explicit context counters from a committed observation.</summary>
    public CodexRuntimeContextCounters? Context { get; init; }
    /// <summary>Agent tree root for a mailbox observation.</summary>
    public Guid? RootThreadId { get; init; }
    /// <summary>Pending mailbox message count after the commit, without contents.</summary>
    public int? PendingMailCount { get; init; }
    /// <summary>Parent thread identity for committed topology changes.</summary>
    public Guid? ParentThreadId { get; init; }
    /// <summary>Digest of the opaque graph revision against which the mutation committed.</summary>
    public string? GraphPreimageRevisionDigest { get; init; }
    /// <summary>Validated native hook event name.</summary>
    public string? HookEventName { get; init; }
    /// <summary>Local hook execution mode.</summary>
    public string? HookExecutionMode { get; init; }
    /// <summary>Opaque correlation digest shared by the lifecycle receipts of one hook invocation.</summary>
    public string? HookCorrelation { get; init; }
}

/// <summary>One opt-in account-bound, optionally thread-filtered observation subscription.
/// No host code executes in the journal writer. The reader owns delivery and cancellation.</summary>
public sealed class CodexRuntimeObservationSubscription : IDisposable
{
    private readonly Channel<CodexRuntimeObservation> channel;
    private Action<CodexRuntimeObservationSubscription>? detach;
    private long lastSequence;
    private long dropped;

    internal CodexRuntimeObservationSubscription(Guid? threadId, int capacity,
        Action<CodexRuntimeObservationSubscription> detach)
    {
        ThreadId = threadId;
        this.detach = detach;
        channel = Channel.CreateBounded<CodexRuntimeObservation>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
            SingleWriter = true,
            SingleReader = false,
        });
    }

    /// <summary>The optional exact thread filter, in the owning store's account.</summary>
    public Guid? ThreadId { get; }
    /// <summary>Last sequence assigned, including undelivered receipts.</summary>
    public long LastSequence => Interlocked.Read(ref lastSequence);
    /// <summary>Total receipts dropped because the bounded reader was not keeping up.</summary>
    public long DroppedCount => Interlocked.Read(ref dropped);

    /// <summary>Read retained receipts in observation order. This is a live stream, not journal replay.</summary>
    public ChannelReader<CodexRuntimeObservation> Reader => channel.Reader;

    internal void Offer(CodexRuntimeObservation item)
    {
        if (ThreadId is { } filter && filter != item.ThreadId) return;
        var sequence = Interlocked.Increment(ref lastSequence);
        if (!channel.Writer.TryWrite(item with { Sequence = sequence }))
            Interlocked.Increment(ref dropped);
    }

    internal void Complete() => channel.Writer.TryComplete();

    /// <summary>Unsubscribes and completes the reader; buffered receipts remain readable.</summary>
    public void Dispose() => Interlocked.Exchange(ref detach, null)?.Invoke(this);
}

public sealed partial class CodexThreadStore
{
    private readonly object runtimeObservationGate = new();
    private CodexRuntimeObservationSubscription[] runtimeObservationSubscribers = [];

    /// <summary>Observe future local journal commits for this account, without exposing settings, prompts,
    /// transcripts, audio, tool arguments/results, credentials, or transport ownership tokens.
    /// No historical events are synthesized. At most eight subscriptions may be active per store.</summary>
    /// <param name="threadId">Optional exact thread filter.</param>
    /// <param name="capacity">Maximum retained receipts, from 1 to 4096. Overflow is counted, never blocks a commit.</param>
    public CodexRuntimeObservationSubscription SubscribeRuntimeObservations(Guid? threadId = null, int capacity = 256)
    {
        if (threadId == Guid.Empty) throw new ArgumentException("An exact thread identity is required.", nameof(threadId));
        if (capacity is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(capacity));
        lock (runtimeObservationGate)
        {
            if (runtimeObservationSubscribers.Length >= 8)
                throw new InvalidOperationException("Native runtime observation subscription capacity exhausted.");
            var subscription = new CodexRuntimeObservationSubscription(threadId, capacity, RemoveRuntimeObservation);
            Volatile.Write(ref runtimeObservationSubscribers, [.. runtimeObservationSubscribers, subscription]);
            return subscription;
        }
    }

    private void RemoveRuntimeObservation(CodexRuntimeObservationSubscription subscription)
    {
        lock (runtimeObservationGate)
        {
            Volatile.Write(ref runtimeObservationSubscribers,
                runtimeObservationSubscribers.Where(item => !ReferenceEquals(item, subscription)).ToArray());
            subscription.Complete();
        }
    }

    internal bool HasRuntimeObservationSubscriber(Guid threadId) =>
        Volatile.Read(ref runtimeObservationSubscribers).Any(item => item.ThreadId is null || item.ThreadId == threadId);

    private void EmitRuntimeObservation(CodexRuntimeObservation observation)
    {
        lock (runtimeObservationGate)
            foreach (var subscriber in runtimeObservationSubscribers) subscriber.Offer(observation);
    }

    // Keep provider metadata independent of the journal revision and remove caller-owned identity
    // and diagnostic schema details before exposing it to runtime subscribers.
    private static CodexObservedUsage? RuntimeUsage(CodexObservedUsage? usage) =>
        usage is null ? null : usage with { Identity = null, Schema = null, ReasoningRemovals = null };

    internal void ObserveRuntimeResponseDiagnostic(Guid threadId, Guid turnId, CodexResponseDiagnostic diagnostic)
    {
        if (!HasRuntimeObservationSubscriber(threadId) ||
            (diagnostic.Usage is null && diagnostic.Quotas is not { Count: > 0 })) return;
        EmitRuntimeObservation(new(0, Guid.NewGuid().ToString("N"), CodexRuntimeObservationKind.ProviderUsageObserved,
            threadId, 0, diagnostic.Usage?.ObservedAt ?? time.GetUtcNow(), "observed", false, TurnId: turnId)
        {
            Source = CodexRuntimeObservationSource.ResponsesProvider,
            ProviderEventType = diagnostic.Usage?.EventType ?? "response.quota_headers",
            RequestId = diagnostic.RequestId,
            Usage = RuntimeUsage(diagnostic.Usage),
            Quotas = diagnostic.Quotas is { Count: > 0 } quotas ? Array.AsReadOnly(quotas.ToArray()) : null,
        });
    }

    internal void ObserveRuntimeRealtimeProvider(Guid threadId, string sessionId, CodexRealtimeEvent item)
    {
        // The provider event type is the evidence; do not manufacture listening or speaking
        // states from audio chunks, text deltas, or the absence of a provider event.
        if (item.Type is not ("session.started" or "session.created" or "session.updated" or "session.closed" or
            "input_audio_buffer.speech_started" or "input_audio_buffer.speech_stopped" or "turn.done" or
            "response.created" or "response.cancelled" or "response.done" or "response.completed" or
            "response.incomplete" or "response.failed" or "session.usage.updated" or "codex.rate_limits" or
            "token_count" or "error") || !HasRuntimeObservationSubscriber(threadId)) return;
        var now = time.GetUtcNow();
        var usage = RuntimeUsage(CodexObservedUsage.Read(item, observedAt: now));
        var providerId = CodexRealtimeProtocol.Text(item.Payload, "event_id");
        var eventId = providerId is { Length: > 0 and <= 500 } && !providerId.Any(char.IsControl)
            ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant(
                    $"{threadId:D}:{sessionId.Length}:{sessionId}:{providerId}"))))
            : Guid.NewGuid().ToString("N");
        EmitRuntimeObservation(new(0, eventId, CodexRuntimeObservationKind.RealtimeProviderObserved,
            threadId, 0, now, "observed", false, SessionId: sessionId)
        {
            Source = CodexRuntimeObservationSource.RealtimeProvider,
            ProviderEventType = item.Type,
            Usage = usage,
            StaleForFeedback = item.StaleForFeedback,
        });
    }

    private void NotifyRuntimeMailboxCommit(CodexAgentMailbox next, CodexAgentMailboxOperation operation)
    {
        if (!HasRuntimeObservationSubscriber(next.RecipientThreadId)) return;
        EmitRuntimeObservation(new(0, FormattableString.Invariant(
            $"{next.RootThreadId:D}:{next.RecipientThreadId:D}:mailbox:{next.Revision}"),
            CodexRuntimeObservationKind.AgentMailboxChanged, next.RecipientThreadId, 0, time.GetUtcNow(),
            operation.ToString(), true, TurnId: next.Claim?.TurnId)
        {
            Source = CodexRuntimeObservationSource.AgentMailbox,
            SourceRevision = next.Revision,
            RootThreadId = next.RootThreadId,
            PendingMailCount = next.Pending.Count,
        });
    }

    private static string RuntimeObservationDigest(string value) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(value)));

    private void NotifyRuntimeGraphCommit(Guid rootThreadId, string preimageRevision, Guid parentThreadId,
        Guid childThreadId, CodexThreadSpawnEdgeStatus status)
    {
        if (!HasRuntimeObservationSubscriber(childThreadId)) return;
        var revisionDigest = RuntimeObservationDigest(preimageRevision);
        EmitRuntimeObservation(new(0, RuntimeObservationDigest(FormattableString.Invariant(
            $"graph:{rootThreadId:D}:{revisionDigest}:{parentThreadId:D}:{childThreadId:D}:{status}")),
            CodexRuntimeObservationKind.AgentGraphChanged, childThreadId, 0, time.GetUtcNow(), status.ToString(), true)
        {
            Source = CodexRuntimeObservationSource.AgentGraph,
            RootThreadId = rootThreadId,
            ParentThreadId = parentThreadId,
            GraphPreimageRevisionDigest = revisionDigest,
        });
    }

    internal void ObserveRuntimeHook(CodexHookInvocation invocation, string state, DateTimeOffset observedAt)
    {
        var context = invocation.Context;
        if (!string.Equals(context.AccountId, accountId, StringComparison.Ordinal) ||
            !Guid.TryParse(context.ThreadId, out var threadId) || threadId == Guid.Empty ||
            !HasRuntimeObservationSubscriber(threadId)) return;
        var turnId = Guid.TryParse(context.TurnId, out var turn) && turn != Guid.Empty ? (Guid?)turn : null;
        // Only the exact invocation's correlation is retained, never hook paths, commands,
        // environment, arguments, output, or permission advice.
        var correlation = RuntimeObservationDigest(FormattableString.Invariant(
            $"{threadId:D}:{context.ConnectionId.Length}:{context.ConnectionId}:{context.EventId.Length}:{context.EventId}:{invocation.Definition.Id}"));
        EmitRuntimeObservation(new(0, RuntimeObservationDigest($"hook:{correlation}:{state}"),
            CodexRuntimeObservationKind.HookLifecycleObserved, threadId, 0, observedAt, state, false, TurnId: turnId)
        {
            Source = CodexRuntimeObservationSource.HookRuntime,
            HookEventName = context.EventName,
            HookExecutionMode = invocation.Definition.ExecutionMode,
            HookCorrelation = correlation,
        });
    }

    private void NotifyRuntimeObservationCommit(CodexThreadDocument? before, CodexThreadDocument value, bool durable)
    {
        if (Volatile.Read(ref runtimeObservationSubscribers).Length == 0) return;
        lock (runtimeObservationGate)
        {
            var subscribers = runtimeObservationSubscribers;
            if (!subscribers.Any(item => item.ThreadId is null || item.ThreadId == value.Id)) return;
            var ordinal = 0;
            void Emit(CodexRuntimeObservationKind kind, string state, CodexStoredTurn? turn = null,
                CodexStoredDispatch? dispatch = null, string? sessionId = null,
                CodexStoredRealtimeHandoffAdmission? handoff = null, CodexRuntimeContextCounters? context = null)
            {
                var eventId = FormattableString.Invariant($"{value.Id:D}:{value.Revision}:{++ordinal}");
                var receipt = new CodexRuntimeObservation(0, eventId, kind, value.Id, value.Revision,
                    value.UpdatedAt, state, durable, turn?.Id ?? handoff?.TurnId, turn?.RootTurnId, dispatch?.CallId, dispatch?.Kind, sessionId)
                { HandoffId = handoff?.HandoffId, Context = context };
                foreach (var subscriber in subscribers) subscriber.Offer(receipt);
            }

            if (before is null)
            {
                Emit(CodexRuntimeObservationKind.ThreadRegistered, "registered");
                return; // Forks and imports never re-emit inherited history as fresh events.
            }
            if ((before.ArchivedAt is null) != (value.ArchivedAt is null))
                Emit(CodexRuntimeObservationKind.ThreadArchiveChanged, value.ArchivedAt is null ? "unarchived" : "archived");

            for (var index = 0; index < value.Turns.Length; index++)
            {
                var turn = value.Turns[index];
                var prior = index < before.Turns.Length && before.Turns[index].Id == turn.Id
                    ? before.Turns[index] : before.Turns.FirstOrDefault(item => item.Id == turn.Id);
                if (ReferenceEquals(turn, prior)) continue;
                if (prior?.Status != turn.Status)
                    Emit(CodexRuntimeObservationKind.TurnStateChanged, turn.Status, turn);
                if (!ReferenceEquals(prior?.Dispatches, turn.Dispatches))
                {
                    var priorStates = prior?.Dispatches.ToDictionary(item => item.CallId, item => item.State, StringComparer.Ordinal);
                    foreach (var dispatch in turn.Dispatches)
                        if (priorStates is null || !priorStates.TryGetValue(dispatch.CallId, out var state) || state != dispatch.State)
                            Emit(CodexRuntimeObservationKind.DispatchStateChanged, dispatch.State, turn, dispatch);
                }
                if (turn.ContextWindowObservation is { } context && context != prior?.ContextWindowObservation)
                    Emit(CodexRuntimeObservationKind.ContextWindowObserved, "observed", turn, context:
                        new(context.SampledInputTokens, context.SampledOutputTokens, context.UsedTokens,
                            context.ModelContextWindow, context.RemainingTokens));
                var oldModeCount = prior?.RealtimeModeTransitions?.Length ?? 0;
                foreach (var mode in (turn.RealtimeModeTransitions ?? []).Skip(oldModeCount))
                    Emit(CodexRuntimeObservationKind.RealtimeModeChanged, mode.Active ? "active" : "inactive", turn, sessionId: mode.SessionId);
            }

            if (!ReferenceEquals(before.RealtimeSessions, value.RealtimeSessions))
                foreach (var session in value.RealtimeSessions ?? [])
                {
                    var prior = before.RealtimeSessions?.FirstOrDefault(item => item.SessionId == session.SessionId);
                    if (prior is null || prior.State != session.State || prior.AttachmentId != session.AttachmentId)
                        Emit(CodexRuntimeObservationKind.RealtimeSessionStateChanged, session.State, sessionId: session.SessionId);
                    if (!ReferenceEquals(prior?.HandoffAdmissions, session.HandoffAdmissions))
                    {
                        var priorHandoffs = prior?.HandoffAdmissions?.ToDictionary(item => item.HandoffId, item => item.State, StringComparer.Ordinal);
                        foreach (var handoff in session.HandoffAdmissions ?? [])
                            if (priorHandoffs is null || !priorHandoffs.TryGetValue(handoff.HandoffId, out var state) || state != handoff.State)
                                Emit(CodexRuntimeObservationKind.RealtimeHandoffStateChanged, handoff.State,
                                    sessionId: session.SessionId, handoff: handoff);
                    }
                }
        }
    }
}
