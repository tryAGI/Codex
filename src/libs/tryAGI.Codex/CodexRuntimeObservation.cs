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
}

/// <summary>A content-free prospective receipt from the native journal. It is never an execution grant,
/// provider billing receipt, transport acknowledgement, or proof of audio playback.</summary>
/// <param name="Sequence">Monotonic sequence within one subscription; gaps indicate dropped events.</param>
/// <param name="EventId">Stable identity within the thread revision, independent of the subscription.</param>
/// <param name="Kind">Typed semantic edge.</param>
/// <param name="ThreadId">Exact thread identity within the subscribing account's store.</param>
/// <param name="ThreadRevision">Committed journal revision; concurrent notifications may arrive out of revision order.</param>
/// <param name="ObservedAt">Timestamp recorded by the journal.</param>
/// <param name="State">Canonical journal status, not a raw provider message.</param>
/// <param name="IsDurable">False only for an explicitly ephemeral thread.</param>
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

    private void NotifyRuntimeObservationCommit(CodexThreadDocument? before, CodexThreadDocument value, bool durable)
    {
        if (Volatile.Read(ref runtimeObservationSubscribers).Length == 0) return;
        lock (runtimeObservationGate)
        {
            var subscribers = runtimeObservationSubscribers;
            if (!subscribers.Any(item => item.ThreadId is null || item.ThreadId == value.Id)) return;
            var ordinal = 0;
            void Emit(CodexRuntimeObservationKind kind, string state, CodexStoredTurn? turn = null,
                CodexStoredDispatch? dispatch = null, string? sessionId = null)
            {
                var eventId = FormattableString.Invariant($"{value.Id:D}:{value.Revision}:{++ordinal}");
                var receipt = new CodexRuntimeObservation(0, eventId, kind, value.Id, value.Revision,
                    value.UpdatedAt, state, durable, turn?.Id, turn?.RootTurnId, dispatch?.CallId, dispatch?.Kind, sessionId);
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
                }
        }
    }
}
