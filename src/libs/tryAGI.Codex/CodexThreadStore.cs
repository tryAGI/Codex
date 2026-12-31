using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Account-bound, optimistic native thread journal. No model, tool, filesystem effect,
/// cancellation callback or automatic replay is performed by this store. Execution leases and
/// authorization belong to the host; expected revisions fence all persisted transitions.</summary>
public sealed partial class CodexThreadStore
{
    /// <summary>Largest serialized thread document.</summary>
    public const int MaximumDocumentBytes = 16_777_216;
    private const int MaximumTurns = 4096;
    private const int MaximumItems = 32768;
    private readonly ICodexThreadStorage storage;
    // Bind commit authority to the exact decoded read, never to a thread ID or a refreshed revision.
    private readonly ConditionalWeakTable<CodexThreadDocument, CodexThreadMutationSnapshot> mutationReads = new();
    private readonly string accountId;
    private readonly TimeProvider time;
    private readonly object ephemeralGate = new();
    private readonly Dictionary<Guid, JsonElement> ephemeral = [];

    /// <summary>Threads kept only in memory (started with <c>ephemeral</c>).</summary>
    public IReadOnlyList<CodexThreadDocument> EphemeralThreads
    {
        get { lock (ephemeralGate) return ephemeral.Values.Select(Decode).ToArray(); }
    }

    /// <summary>Creates a store for one account.</summary>
    /// <param name="storage">Durable storage.</param>
    /// <param name="accountId">Account that owns every thread in this store.</param>
    /// <param name="timeProvider">Clock for timestamps.</param>
    public CodexThreadStore(ICodexThreadStorage storage, string accountId, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        Token(accountId);
        this.storage = storage; this.accountId = accountId; time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The caller retains the proposed ID before awaiting creation, including uncertain writes.</summary>
    public Task<CodexThreadDocument> CreateAsync(Guid threadId, JsonElement effectiveSettings,
        CancellationToken cancellationToken = default)
        => CreateInProjectAsync(threadId, effectiveSettings, null, cancellationToken);

    internal async Task<CodexThreadDocument> CreateInProjectAsync(Guid threadId, JsonElement effectiveSettings,
        string? projectId, CancellationToken cancellationToken, bool? daybreakEnabled = null)
    {
        Id(threadId);
        if (effectiveSettings.ValueKind != JsonValueKind.Object) throw new ArgumentException("Resolved thread settings must be an object.", nameof(effectiveSettings));
        var now = time.GetUtcNow();
        if (projectId is not null)
        {
            if (projectId.Length == 0) throw new ArgumentException("Project ID must not be empty.");
            await RequireProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        }
        if (daybreakEnabled.HasValue && effectiveSettings.TryGetProperty("ephemeral", out var ephemeral) &&
            ephemeral.ValueKind == JsonValueKind.True)
            throw new ArgumentException("Daybreak preferences require a persistent thread.");
        var next = new CodexThreadDocument(1, threadId, accountId, 1, effectiveSettings.Clone(), now, now, [])
        {
            ProjectId = projectId, DaybreakEnabled = daybreakEnabled
        };
        return await PublishAsync(null, next, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a thread.</summary>
    /// <exception cref="KeyNotFoundException">The thread does not exist.</exception>
    public async Task<CodexThreadDocument> ReadAsync(Guid threadId, CancellationToken cancellationToken = default)
    {
        Id(threadId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (ephemeralGate)
            if (ephemeral.TryGetValue(threadId, out var memory)) return Decode(memory);
        var body = await storage.ReadAsync(threadId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Native thread not found.");
        var value = Decode(body);
        if (value.Id != threadId) throw new InvalidDataException("Native thread identity mismatch.");
        return value;
    }

    /// <summary>Records a new turn. Fails when another turn is in progress.</summary>
    public Task<CodexThreadDocument> StartTurnAsync(Guid threadId, long expectedRevision, Guid turnId,
        string ownerId, IReadOnlyList<JsonElement> input, Guid? rootTurnId = null, CancellationToken cancellationToken = default,
        string?[]? clientUserMessageIds = null, string? turnTrigger = null, Guid? goalContinuationId = null)
        => StartTurnWithGoalAttributionAsync(threadId, expectedRevision, turnId, ownerId, input, rootTurnId, cancellationToken,
            clientUserMessageIds, turnTrigger, goalContinuationId, null);

    internal Task<CodexThreadDocument> StartTurnWithGoalAttributionAsync(Guid threadId, long expectedRevision, Guid turnId,
        string ownerId, IReadOnlyList<JsonElement> input, Guid? rootTurnId, CancellationToken cancellationToken,
        string?[]? clientUserMessageIds, string? turnTrigger, Guid? goalContinuationId, CodexDescendantGoalAttribution? descendantGoal)
        => ChangeAsync(threadId, expectedRevision, document =>
        {
            Id(turnId); Token(ownerId);
            RequireUnarchived(document);
            if (document.Turns.Any(t => t.Id == turnId) || document.Turns.LastOrDefault()?.Status == "inProgress")
                throw new InvalidOperationException("Thread already has this turn or another active turn.");
            if (descendantGoal is not null && (descendantGoal.OriginThreadId != document.Id || goalContinuationId is not null))
                throw new ArgumentException("Descendant goal attribution does not belong to the admitted child.");
            if (descendantGoal is not null) RequireDurableThread(document);
            document = PrepareGoalTurn(document, turnTrigger, goalContinuationId);
            document = ConsumeQueuedSubmission(document, turnId, clientUserMessageIds, turnTrigger);
            document = SealRealtimeBeforeTurn(document, turnId);
            var turn = new CodexStoredTurn(turnId, rootTurnId ?? turnId, ownerId, "inProgress", time.GetUtcNow(),
                Items(input), [], [], ClientUserMessageIds: clientUserMessageIds?.ToArray(), TurnTrigger: turnTrigger)
            { GoalContinuation = goalContinuationId is { } goal ? new(document.Id, goal) : null, DescendantGoal = descendantGoal,
                GoalLifecycle = CaptureTurnGoal(document) };
            return BeginGoalExecutionClock(BindRealtimePresentation(document with { Turns = [.. document.Turns, turn] },
                turnId, PresentationSession(document)?.SessionId), turnId);
        }, cancellationToken);

    /// <summary>Records client message IDs for the turn's user inputs. Existing IDs cannot be rewritten.</summary>
    public Task<CodexThreadDocument> RecordInputClientsAsync(Guid threadId, long expectedRevision, Guid turnId,
        string ownerId, string?[] clients, CancellationToken cancellationToken = default)
        => ChangeTurnAsync(threadId, expectedRevision, turnId, ownerId, turn =>
        {
            var previous = turn.ClientUserMessageIds ?? [];
            if (clients.Length < previous.Length || !previous.SequenceEqual(clients.Take(previous.Length)))
                throw new InvalidOperationException("User message correlation cannot be rewritten.");
            return turn with { ClientUserMessageIds = clients.ToArray() };
        }, cancellationToken);

    /// <summary>Appends steering input to a running turn.</summary>
    public Task<CodexThreadDocument> AppendInputAsync(Guid threadId, long expectedRevision, Guid expectedTurnId,
        string ownerId, IReadOnlyList<JsonElement> input, CancellationToken cancellationToken = default)
        => ChangeTurnAsync(threadId, expectedRevision, expectedTurnId, ownerId,
            turn => turn with { Input = [.. turn.Input, .. Items(input)] }, cancellationToken);

    /// <summary>Replace host-resolved defaults only while idle. Running captures stay immutable.</summary>
    public Task<CodexThreadDocument> UpdateSettingsAsync(Guid threadId, long expectedRevision, JsonElement settings,
        CancellationToken cancellationToken = default)
        => ChangeAsync(threadId, expectedRevision, document =>
        {
            RequireUnarchived(document);
            if (document.Turns.LastOrDefault()?.Status == "inProgress")
                throw new InvalidOperationException("Cannot replace defaults of an active native thread.");
            if (settings.ValueKind != JsonValueKind.Object) throw new ArgumentException("Resolved settings must be an object.");
            return document with { Settings = settings.Clone() };
        }, cancellationToken);

    /// <summary>Host-validated generated history may grow, never replace an observed prefix.
    /// This does not authorize tools or validate provider output on the caller's behalf.</summary>
    public Task<CodexThreadDocument> SynchronizeOutputAsync(Guid threadId, long expectedRevision, Guid expectedTurnId,
        string ownerId, IReadOnlyList<JsonElement> output, CancellationToken cancellationToken = default)
        => SynchronizeOutputCoreAsync(threadId, expectedRevision, expectedTurnId, ownerId, output, null, cancellationToken);

    internal Task<CodexThreadDocument> SynchronizeOutputCoreAsync(Guid threadId, long expectedRevision, Guid expectedTurnId,
        string ownerId, IReadOnlyList<JsonElement> output, CodexRealtimeModeCapture? mode, CancellationToken cancellationToken,
        CodexGoalSteeringCapture? goalContext = null)
        => ChangeAsync(threadId, expectedRevision, document =>
        {
            var turn = Active(document, expectedTurnId, ownerId);
            var next = Items(output);
            if (next.Length < turn.Output.Length || turn.Output.Where((item, index) => !JsonElement.DeepEquals(item, next[index])).Any())
                throw new InvalidOperationException("Observed native thread output cannot be rewritten.");
            // Format 1 readers reject active output. Signal the changed invariant explicitly;
            // old snapshots remain readable, and older writers fail closed on this format.
            if (mode is not null)
            {
                var index = mode.Transition.OutputIndex;
                if (index < turn.Output.Length || index >= next.Length ||
                    !JsonElement.DeepEquals(next[index], mode.Message))
                    throw new InvalidOperationException("Realtime mode capture was not retained in the exact native input.");
                turn = turn with { RealtimeModeTransitions = [.. turn.RealtimeModeTransitions ?? [], mode.Transition] };
            }
            if (goalContext is not null)
            {
                RequireGoalSteeringKey(document, goalContext.Key);
                var index = goalContext.Transition.OutputIndex;
                if (index < turn.Output.Length || index >= next.Length || !JsonElement.DeepEquals(next[index], goalContext.Message))
                    throw new InvalidOperationException("Goal context was not retained in the exact native input.");
                turn = turn with { GoalSteeringTransitions = [.. turn.GoalSteeringTransitions ?? [], goalContext.Transition] };
            }
            var updated = turn with { Output = next };
            return PromoteRealtimeArtifacts(Replace(document, updated) with { Format = 2 }, turn, updated,
                reobserveOutput: next.Length == turn.Output.Length);
        }, cancellationToken);

    /// <summary>Only a true durable admission permits dispatch. A repeated call ID never grants
    /// another dispatch, even if its prior outcome is unknown. Changed bytes/kind are a conflict.</summary>
    public Task<CodexThreadAdmission> AdmitAsync(Guid threadId, long expectedRevision, Guid turnId,
        string ownerId, string callId, string kind, JsonElement request, CancellationToken cancellationToken = default)
        => AdmitCoreAsync(threadId, expectedRevision, turnId, ownerId, callId, kind, request, null, cancellationToken);

    internal Task<CodexThreadAdmission> AdmitGoalToolAsync(Guid threadId, long revision, Guid turnId, string owner,
        CodexToolCall call, CancellationToken ct)
    {
        if (!CodexNativeGoalTools.IsGoalCall(call)) throw new ArgumentException("Invalid native goal tool.");
        return AdmitCoreAsync(threadId, revision, turnId, owner, call.Id, "tool", CodexNativeGoalTools.Request(call), call.Name, ct);
    }

    internal Task<CodexThreadAdmission> AdmitSteeredInferenceAsync(Guid threadId, long revision, Guid turnId, string owner,
        string callId, JsonElement request, CodexGoalSteeringKey key, CancellationToken ct, CodexStoredGoalWrapUp? wrapUp = null)
        => AdmitCoreAsync(threadId, revision, turnId, owner, callId, "inference", request, null, ct, key, wrapUp);

    internal Task<CodexThreadAdmission> AdmitSteeredToolAsync(Guid threadId, long revision, Guid turnId, string owner,
        CodexToolCall call, CodexGoalSteeringKey key, bool nativeGoal, bool terminalOnly, CancellationToken ct)
        => AdmitCoreAsync(threadId, revision, turnId, owner, call.Id, "tool", CodexNativeGoalTools.Request(call),
            nativeGoal ? call.Name : null, ct, key, steeredTool: call, terminalOnly: terminalOnly);

    private async Task<CodexThreadAdmission> AdmitCoreAsync(Guid threadId, long expectedRevision, Guid turnId,
        string ownerId, string callId, string kind, JsonElement request, string? nativeGoalTool, CancellationToken cancellationToken,
        CodexGoalSteeringKey? goalKey = null, CodexStoredGoalWrapUp? wrapUp = null,
        CodexToolCall? steeredTool = null, bool terminalOnly = false)
    {
        Token(callId);
        if (kind is not ("inference" or "tool")) throw new ArgumentException("Invalid dispatch kind.", nameof(kind));
        var hash = Digest(request);
        var before = await CurrentAsync(threadId, expectedRevision, cancellationToken).ConfigureAwait(false);
        var active = Active(before, turnId, ownerId);
        var prior = before.Turns.SelectMany(t => t.Dispatches).FirstOrDefault(d => d.CallId == callId);
        if (prior is not null)
        {
            if (prior.Kind != kind || prior.RequestSha256 != hash) throw new InvalidOperationException("Dispatch identity is already bound to different request bytes.");
            return new(false, before);
        }
        var suppression = steeredTool is not null && goalKey is not null
            ? SuppressSteeredTool(before, active, goalKey, nativeGoalTool, terminalOnly) : null;
        if (suppression is null)
        {
            if (steeredTool is null) RequireGoalSteeringKey(before, goalKey);
            if (wrapUp is not null) RequireGoalWrapUp(before, active, request, goalKey, wrapUp);
            else RequireGoalContinuationDispatch(before, active, nativeGoalTool);
        }
        var goalNotice = CaptureGoalNotice(before, turnId);
        var original = before;
        before = ObserveGoalExecutionTime(before, turnId, true);
        var dispatch = suppression is not null
            ? new CodexStoredDispatch(callId, kind, hash, "failed", SuppressedGoalToolResult(steeredTool!, suppression))
                { GoalToolSuppression = suppression }
            : new CodexStoredDispatch(callId, kind, hash, "dispatching")
                { GoalInference = CaptureGoalInference(before, active, kind, wrapUp is not null), GoalWrapUp = wrapUp,
                    GoalToolAttempt = CaptureGoalToolAttempt(before, kind, request) };
        var turn = active with { Dispatches = [.. active.Dispatches, dispatch],
            GoalLifecycle = active.GoalLifecycle ?? (active.GoalContinuation is null ? CaptureTurnGoal(before) : null) };
        var next = Replace(before, turn) with { Revision = checked(before.Revision + 1), UpdatedAt = time.GetUtcNow() };
        return new(true, await PublishMutationAsync(original, next, cancellationToken, goalNotice).ConfigureAwait(false));
    }

    /// <summary>Records the outcome of a dispatch: <c>succeeded</c>, <c>failed</c> or <c>unknown</c>.</summary>
    public Task<CodexThreadDocument> SettleAsync(Guid threadId, long expectedRevision, Guid turnId,
        string ownerId, string callId, string outcome, JsonElement? result = null, CancellationToken cancellationToken = default)
        => SettleWithToolOutcomeAsync(threadId, expectedRevision, turnId, ownerId, callId, outcome, result, cancellationToken);

    internal Task<CodexThreadDocument> SettleWithToolOutcomeAsync(Guid threadId, long expectedRevision, Guid turnId,
        string ownerId, string callId, string outcome, JsonElement? result, CancellationToken cancellationToken,
        CodexToolOutcome? toolOutcome = null)
        => ChangeAsync(threadId, expectedRevision, document =>
        {
            var turn = document.Turns.FirstOrDefault(t => t.Id == turnId && t.OwnerId == ownerId)
                ?? throw new InvalidOperationException("Recorded turn owner does not match.");
            if (outcome is not ("succeeded" or "failed" or "unknown")) throw new ArgumentException("Invalid dispatch outcome.", nameof(outcome));
            var prior = turn.Dispatches.FirstOrDefault(d => d.CallId == callId)
                ?? throw new KeyNotFoundException("Native dispatch receipt not found.");
            if (prior.State is "succeeded" or "failed" || prior.AbnormalAccounting is not null)
                throw new InvalidOperationException("An observed terminal dispatch result cannot be replaced.");
            if (toolOutcome is { } observed && (!Enum.IsDefined(observed) || prior.Kind != "tool" || outcome != "succeeded" || result is null))
                throw new ArgumentException("A tool outcome requires an observed returned tool result.");
            var attempt = prior.GoalToolAttempt is { } captured ? captured with { Outcome = toolOutcome } : null;
            var updated = turn with { Dispatches = turn.Dispatches.Select(d => d.CallId == callId
                ? d with { State = outcome, Result = result?.Clone(), GoalToolAttempt = attempt } : d).ToArray() };
            var next = Replace(document, updated);
            if (outcome == "succeeded" && result is { } evidence)
                next = AccountGoalInference(next, prior, turnId, evidence);
            else next = ObserveGoalExecutionTime(next, turnId, true);
            if (attempt is { Outcome: CodexToolOutcome.CompletedSuccess })
                next = ResetGoalExecutionFailures(next, attempt.OriginThreadId, attempt.GoalId);
            return PromoteRealtimeArtifacts(next, turn, updated);
        }, cancellationToken);

    /// <summary>Completes a turn with its final status and output items.</summary>
    public Task<CodexThreadDocument> CompleteAsync(Guid threadId, long expectedRevision, Guid turnId,
        string ownerId, string status, IReadOnlyList<JsonElement> output, CancellationToken cancellationToken = default)
        => CompleteWithContextAsync(threadId, expectedRevision, turnId, ownerId, status, output, null, cancellationToken);

    /// <summary>Record a host-observed agent stop under the active turn owner. Only supply
    /// a public, model-visible diagnostic. Never pass private exception details.</summary>
    public Task<CodexThreadDocument> StopNamedAgentTurnAsync(Guid threadId, long expectedRevision,
        Guid turnId, string ownerId, CodexAgentStop stop, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stop);
        if (!stop.Valid) throw new ArgumentException("Invalid agent stop evidence.", nameof(stop));
        return ChangeAsync(threadId, expectedRevision, document =>
        {
            var turn = Active(document, turnId, ownerId);
            if (turn.Dispatches.Any(d => d.State == "dispatching"))
                throw new InvalidOperationException("Settle active dispatches before stopping an agent.");
            var output = RecoverGoalToolOutputs(turn, CodexInferenceRecovery.RecoverOutput(turn));
            return CompleteCore(document, turn, stop.Status, output, null, false, null, stop, null);
        }, cancellationToken);
    }

    // The optional provider observation and the ordinary terminal transition share one CAS.
    internal Task<CodexThreadDocument> CompleteWithContextAsync(Guid threadId, long expectedRevision, Guid turnId,
        string ownerId, string status, IReadOnlyList<JsonElement> output, CodexStoredContextWindowObservation? context,
        CancellationToken cancellationToken, bool usageLimited = false,
        CodexStoredRetainedContextMetadata[]? retention = null, string? directToolCallId = null, CodexAgentStop? observedStop = null)
        => ChangeAsync(threadId, expectedRevision, document =>
            CompleteCore(document, Active(document, turnId, ownerId), status, output, context, usageLimited,
                retention, observedStop, directToolCallId), cancellationToken);

    private CodexThreadDocument CompleteCore(CodexThreadDocument document, CodexStoredTurn turn,
        string status, IReadOnlyList<JsonElement> output, CodexStoredContextWindowObservation? context,
        bool usageLimited, CodexStoredRetainedContextMetadata[]? retention, CodexAgentStop? stop, string? directToolCallId)
    {
        var turnId = turn.Id;
        if (usageLimited && status != "failed") throw new ArgumentException("Usage-limit evidence requires a failed turn.");
        if (status is not ("completed" or "failed" or "interrupted")) throw new ArgumentException("Invalid terminal turn status.", nameof(status));
        if (turn.Dispatches.Any(d => d.State == "dispatching") ||
            status == "completed" && turn.Dispatches.Any(d => d.State == "unknown"))
            throw new InvalidOperationException("Unsettled dispatches prevent this terminal transition.");
        var updated = turn with
        {
            Status = status, Output = Items(output), CompletedAt = time.GetUtcNow(),
            ContextWindowObservation = context,
            AgentStop = stop, DirectToolCallId = directToolCallId,
            RetainedContextMetadata = retention,
        };
        if (context is not null) CodexContextWindow.Validate(updated, context);
        document = ObserveGoalExecutionTime(document, turnId, true) with { GoalExecutionClock = null };
        var next = ApplyGoalTerminal(Replace(document, updated), updated, usageLimited);
        return PublishTerminalReadAttention(PromoteRealtimeArtifacts(next, turn, updated), updated);
    }

    /// <summary>Call only after the host proves the recorded execution owner is lost. A read alone
    /// is not that proof. Preserve known results and mark unobserved dispatches unknown; never replay.</summary>
    public Task<CodexThreadDocument> RecoverInterruptedAsync(Guid threadId, long expectedRevision, Guid turnId,
        string lostOwnerId, CancellationToken cancellationToken = default)
        => ChangeAsync(threadId, expectedRevision, document =>
        {
            var turn = Active(document, turnId, lostOwnerId);
            // Recovery proves a lost owner, not how long it was executing after its last checkpoint.
            return Replace(document, turn with
            {
                Status = "interrupted", CompletedAt = time.GetUtcNow(),
                Output = RecoverGoalToolOutputs(turn, CodexInferenceRecovery.RecoverOutput(turn)),
                Dispatches = turn.Dispatches.Select(d => d.State == "dispatching" ? d with { State = "unknown" } : d).ToArray()
            }) with { GoalExecutionClock = null };
        }, cancellationToken);

    /// <summary>Fork one observed source revision. Inclusive last/exclusive before are mutually
    /// exclusive. A selected active turn is refused; copied call identities remain non-dispatchable.</summary>
    public async Task<CodexThreadDocument> ForkAsync(Guid sourceId, long expectedSourceRevision, Guid destinationId,
        Guid? lastTurnId = null, Guid? beforeTurnId = null, CancellationToken cancellationToken = default,
        JsonElement? effectiveSettings = null, bool deferGoalContinuation = false)
    {
        Id(destinationId);
        if (sourceId == destinationId || lastTurnId is not null && beforeTurnId is not null)
            throw new ArgumentException("Fork requires distinct identity and one cutoff at most.");
        var source = await CurrentAsync(sourceId, expectedSourceRevision, cancellationToken).ConfigureAwait(false);
        if (effectiveSettings is { ValueKind: not JsonValueKind.Object }) throw new ArgumentException("Fork settings must be an object.");
        var goal = ForkGoal(source, effectiveSettings ?? source.Settings);
        if (deferGoalContinuation && (effectiveSettings ?? source.Settings).TryGetProperty("ephemeral", out var transient)
            && transient.ValueKind == JsonValueKind.True)
            throw new ArgumentException("deferGoalContinuation cannot be combined with ephemeral.");
        var count = source.Turns.Length;
        var cutoff = lastTurnId ?? beforeTurnId;
        if (cutoff is { } turnId)
        {
            var index = Array.FindIndex(source.Turns, t => t.Id == turnId);
            if (index < 0) throw new KeyNotFoundException("Fork cutoff turn not found.");
            count = index + (lastTurnId is not null ? 1 : 0);
        }
        var selected = source.Turns.Take(count).Select(turn => turn with { ContextWindowObservation = null, CommitOrder = null }).ToArray();
        if (selected.Any(t => t.Status == "inProgress")) throw new InvalidOperationException("Cannot fork an active turn.");
        var now = time.GetUtcNow();
        return await PublishAsync(null, source with { Id = destinationId, Revision = 1, CreatedAt = now, UpdatedAt = now,
            ForkedFromId = source.Id, ForkedFromRevision = source.Revision, Turns = selected, RealtimeSessions = null, ArchivedAt = null,
            InheritedRealtimeCarryover = ForkRealtimeCarryover(source, count, cutoff is null), CompactionCheckpoint = null,
            DetachedCompactionReceipts = null,
            ReadReceipt = null, SectionMembership = null, QueuedSubmissions = null, Goal = goal,
            DeferredGoalId = deferGoalContinuation ? goal?.Id : null, GoalExecutionClock = null,
            Attachments = ForkAttachments(source, effectiveSettings ?? source.Settings, now),
            Settings = effectiveSettings?.Clone() ?? source.Settings }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CodexThreadDocument> ReadForMutationAsync(Guid threadId, CancellationToken ct)
    {
        if (storage is not ICodexThreadMutationStorage mutationStorage)
            return await ReadAsync(threadId, ct).ConfigureAwait(false);
        Id(threadId);
        ct.ThrowIfCancellationRequested();
        lock (ephemeralGate)
            if (ephemeral.TryGetValue(threadId, out var memory)) return Decode(memory);
        var snapshot = await mutationStorage.ReadForMutationAsync(threadId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Native thread not found.");
        var value = Decode(snapshot.Body);
        if (value.Id != threadId) throw new InvalidDataException("Native thread identity mismatch.");
        mutationReads.Add(value, snapshot);
        return value;
    }

    private async Task<CodexThreadDocument> CurrentAsync(Guid threadId, long expected, CancellationToken ct)
    {
        var value = await ReadForMutationAsync(threadId, ct).ConfigureAwait(false);
        if (expected < 1 || value.Revision != expected) throw new CodexThreadConflictException();
        return value;
    }
    private async Task<CodexThreadDocument> ChangeAsync(Guid threadId, long revision,
        Func<CodexThreadDocument, CodexThreadDocument> update, CancellationToken ct)
    {
        var before = await CurrentAsync(threadId, revision, ct).ConfigureAwait(false);
        var goalNotice = CaptureGoalNotice(before, before.Turns.LastOrDefault() is { Status: "inProgress" } activeTurn ? activeTurn.Id : null);
        return await PublishMutationAsync(before, InvalidateChangedCompactionPrefix(update(before)) with { Revision = checked(before.Revision + 1),
            UpdatedAt = time.GetUtcNow() }, ct, goalNotice).ConfigureAwait(false);
    }
    private Task<CodexThreadDocument> ChangeTurnAsync(Guid threadId, long revision, Guid turnId, string ownerId,
        Func<CodexStoredTurn, CodexStoredTurn> update, CancellationToken ct)
        => ChangeAsync(threadId, revision, value => Replace(value, update(Active(value, turnId, ownerId))), ct);
    private static CodexStoredTurn Active(CodexThreadDocument value, Guid turnId, string ownerId)
    {
        var turn = value.Turns.LastOrDefault();
        if (turn is null || turn.Id != turnId || turn.Status != "inProgress" || turn.OwnerId != ownerId)
            throw new InvalidOperationException("Expected live turn and execution owner do not match.");
        return turn;
    }
    private static CodexThreadDocument Replace(CodexThreadDocument value, CodexStoredTurn turn)
        => value with { Turns = value.Turns.Select(t => t.Id == turn.Id ? turn : t).ToArray() };
    private Task<CodexThreadDocument> PublishMutationAsync(CodexThreadDocument before, CodexThreadDocument value,
        CancellationToken ct, CodexGoalNotice? goalNotice = null)
        => PublishAsync(before, value, ct, goalNotice);

    // The observed document, not a caller-supplied revision, identifies the
    // single-use commit authority. Only creation has no predecessor.
    private async Task<CodexThreadDocument> PublishAsync(CodexThreadDocument? before, CodexThreadDocument value,
        CancellationToken ct, CodexGoalNotice? goalNotice = null)
    {
        ct.ThrowIfCancellationRequested();
        var expected = before?.Revision;
        CodexThreadMutationSnapshot? snapshot = null;
        if (before is not null)
        {
            if (value.Id != before.Id) throw new InvalidOperationException("Native thread mutation changed identity.");
            if (mutationReads.TryGetValue(before, out snapshot) && !mutationReads.Remove(before))
                throw new CodexThreadConflictException();
        }
        if (value.Revision != checked((expected ?? 0) + 1)) throw new InvalidOperationException("Invalid next native thread revision.");
        // Archive is a durable execution fence, including writers entering through other hosts.
        if (value.ArchivedAt is not null) RequireSettledArchiveWriter(value);
        if (before is not null && value.Turns.LastOrDefault() is { } latest)
        {
            var prior = before.Turns.LastOrDefault();
            if (prior?.Id != latest.Id && value.Turns.Length > before.Turns.Length ||
                prior?.Id == latest.Id && prior.Status == "inProgress" && prior.CommitOrder is not null)
            {
                var old = prior?.Id == latest.Id ? prior.CommitOrder : null;
                long[] Extend(long[]? revisions, int count)
                {
                    if (revisions is not null && revisions.Length == count) return revisions;
                    var result = new long[count];
                    Array.Fill(result, value.Revision);
                    if (revisions is not null) Array.Copy(revisions, result, Math.Min(count, revisions.Length));
                    return result;
                }
                var order = new CodexTurnCommitOrder(old?.Start ?? value.Revision,
                    Extend(old?.Input, latest.Input.Length), Extend(old?.Output, latest.Output.Length),
                    Extend(old?.Artifacts, latest.NativeBackingArtifacts?.Length ?? 0),
                    latest.Status == "inProgress" ? null : value.Revision);
                value = Replace(value, latest with { CommitOrder = order });
            }
        }
        // Round-trip validation produces an owned copy before handing bytes to storage.
        var body = Encode(value, reserveRealtimeClosure: true); var next = Decode(body);
        if (value.Settings.TryGetProperty("ephemeral", out var transient) && transient.ValueKind == JsonValueKind.True)
        {
            ct.ThrowIfCancellationRequested();
            lock (ephemeralGate)
            {
                long? revision = ephemeral.TryGetValue(value.Id, out var previous) ? previous.GetProperty("revision").GetInt64() : null;
                if (revision != expected) throw new CodexThreadConflictException();
                if (expected is null && ephemeral.Count >= 64 || ephemeral.Where(x => x.Key != value.Id)
                    .Sum(x => (long)Encoding.UTF8.GetByteCount(x.Value.GetRawText())) + Encoding.UTF8.GetByteCount(body.GetRawText()) > MaximumDocumentBytes)
                    throw new InvalidOperationException("Ephemeral thread memory capacity exhausted; no durable fallback.");
                ephemeral[value.Id] = body.Clone();
                NotifyRuntimeObservationCommit(before, value, durable: false);
                return next;
            }
        }
        if (value.ProjectId is not null && storage is not ICodexThreadProjectStorage)
            throw new InvalidOperationException("Storage cannot verify project membership.");
        if (expected is not null && storage is ICodexThreadMutationStorage && snapshot is null)
            throw new CodexThreadConflictException();
        var committed = before is null && value.ForkedFromId is { } parent &&
            value.ForkedFromRevision is { } parentRevision &&
            storage is CodexSegmentedThreadStorage { SupportsAtomicFork: true } segmented
            ? await segmented.CreateForkAsync(parent, parentRevision, value.Id, body, ct).ConfigureAwait(false)
            : snapshot is null
            ? await storage.CompareExchangeAsync(value.Id, expected, body, ct).ConfigureAwait(false)
            : await snapshot.TryCommitAsync(body, ct).ConfigureAwait(false);
        if (!committed) throw new CodexThreadConflictException();
        NotifyRuntimeObservationCommit(before, value, durable: true);
        NotifyGoalCommit(next, goalNotice);
        NotifyRealtimeCommit(next, body);
        return next;
    }
    /// <summary>Serializes a thread document, enforcing <see cref="MaximumDocumentBytes"/>.</summary>
    public static JsonElement Encode(CodexThreadDocument value) => Encode(value, reserveRealtimeClosure: false);

    private static JsonElement Encode(CodexThreadDocument value, bool reserveRealtimeClosure)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, CodexThreadJson.Default.CodexThreadDocument);
        if (bytes.Length > MaximumDocumentBytes) throw new InvalidDataException("Native thread journal is full; source must be archived before continuing.");
        if (reserveRealtimeClosure) EnsureRealtimeClosureByteCapacity(value, bytes.Length);
        using var parsed = JsonDocument.Parse(bytes); return parsed.RootElement.Clone();
    }
    /// <summary>Parses and validates a stored document without writing it.</summary>
    public CodexThreadDocument ValidateSnapshot(JsonElement body) => Decode(body);

    /// <summary>Returns every tool call ID ever admitted on the thread.</summary>
    public static IReadOnlyCollection<string> DispatchedToolCallIds(CodexThreadDocument document)
        => document.Turns.SelectMany(t => t.Dispatches).Where(d => d.Kind == "tool").Select(d => d.CallId).ToArray();

    /// <summary>All call IDs unavailable for reuse, including search calls observed before
    /// an interruption or hidden by compaction. Search does not count as a tool dispatch.</summary>
    public static IReadOnlyCollection<string> ReservedToolCallIds(CodexThreadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var ids = DispatchedToolCallIds(document).ToHashSet(StringComparer.Ordinal);
        foreach (var turn in document.Turns)
        {
            foreach (var item in turn.Output)
            {
                if (CodexRealtimeProtocol.Text(item, "type") is not ("tool_search_call" or "tool_search_output"))
                    continue;
                if (CodexRealtimeProtocol.Text(item, "call_id") is not { } id || string.IsNullOrWhiteSpace(id))
                    throw new InvalidDataException("Missing tool discovery call identity.");
                ids.Add(id);
            }
        }
        return ids;
    }

    private CodexThreadDocument Decode(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(body.GetRawText()) > MaximumDocumentBytes)
            throw new InvalidDataException("Native thread journal is invalid or exceeds its bound.");
        var value = body.Deserialize(CodexThreadJson.Default.CodexThreadDocument)
            ?? throw new InvalidDataException("Native thread journal is missing.");
        if (value.Format is not (1 or 2) || value.Id == Guid.Empty || value.AccountId != accountId || value.Revision < 1 ||
            value.ProjectId is { Length: 0 } ||
            value.Settings.ValueKind != JsonValueKind.Object || value.Turns is null || value.Turns.Length > MaximumTurns ||
            value.CreatedAt == default || value.UpdatedAt == default ||
            (value.ForkedFromId is null) != (value.ForkedFromRevision is null) || value.ForkedFromRevision is < 1)
            throw new InvalidDataException("Native thread identity, revision or history is invalid.");
        ValidateReadReceipt(value.ReadReceipt);
        ValidateQueue(value);
        ValidateGoal(value.Goal);
        if (value.DeferredGoalId is { } deferred && (deferred == Guid.Empty || value.Goal?.Id != deferred || value.ForkedFromId is null))
            throw new InvalidDataException("Invalid native deferred goal continuation.");
        ValidateAttachments(value.Attachments);
        ValidateRealtimeSessions(value.RealtimeSessions);
        ValidateRealtimeHistoryProjection(value);
        var turnIds = new HashSet<Guid>(); var callIds = new HashSet<string>(StringComparer.Ordinal); var active = false;
        var goalInferenceIds = new HashSet<Guid>();
        foreach (var turn in value.Turns)
        {
            if (turn is null || active || turn.Id == Guid.Empty || turn.RootTurnId == Guid.Empty || !turnIds.Add(turn.Id) ||
                turn.AgentStop is { } stop && (!stop.Valid || stop.Status != turn.Status) ||
                turn.DirectToolCallId is { } terminal && (turn.Status != "completed" ||
                    turn.Dispatches is null || !turn.Dispatches.Any(d => d is { Kind: "tool", State: "succeeded", Result: not null } && d.CallId == terminal)) ||
                !ValidToken(turn.OwnerId) || turn.Status is not ("inProgress" or "completed" or "failed" or "interrupted") ||
                turn.StartedAt == default || (turn.Status == "inProgress") != (turn.CompletedAt is null) ||
                turn.Input is null || turn.Output is null || turn.Dispatches is null || turn.Dispatches.Length > MaximumItems)
                throw new InvalidDataException("Native turn history is invalid.");
            active = turn.Status == "inProgress";
            if (active && value.Format == 1 && turn.Output.Length != 0 || turn.CompletedAt == default(DateTimeOffset))
                throw new InvalidDataException("Native terminal history is invalid.");
            if (turn.CommitOrder is { } order)
            {
                var end = order.End ?? value.Revision;
                bool Valid(long[]? stamps, int size)
                {
                    if (stamps is null || stamps.Length != size) return false;
                    var previous = order.Start;
                    foreach (var stamp in stamps)
                    {
                        if (stamp < previous || stamp > end) return false;
                        previous = stamp;
                    }
                    return true;
                }
                if (order.Start < 1 || order.Start > end || end > value.Revision || active != (order.End is null) ||
                    !Valid(order.Input, turn.Input.Length) || !Valid(order.Output, turn.Output.Length) ||
                    !Valid(order.Artifacts, turn.NativeBackingArtifacts?.Length ?? 0))
                    throw new InvalidDataException("Invalid native turn commit order.");
            }
            _ = Items(turn.Input); _ = Items(turn.Output);
            ValidateRealtimeModeTransitions(turn);
            ValidateGoalContinuation(turn);
            ValidateGoalLifecycle(turn);
            ValidateGoalSteeringTransitions(turn);
            ValidateGoalWrapUpAndSuppression(turn);
            ValidateDescendantGoalAttribution(turn);
            if (turn.ClientUserMessageIds is { } clients && (clients.Length > MaximumItems || clients.Any(c => c is not null && !ValidToken(c)))
                || turn.TurnTrigger is { } trigger && !ValidToken(trigger))
                throw new InvalidDataException("Invalid native user message correlation.");
            foreach (var receipt in turn.Dispatches)
            {
                if (receipt is null || !ValidToken(receipt.CallId) || !callIds.Add(receipt.CallId) ||
                    receipt.Kind is not ("inference" or "tool") || receipt.State is not ("dispatching" or "succeeded" or "failed" or "unknown") ||
                    receipt.RequestSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
                    receipt.Result is { ValueKind: JsonValueKind.Undefined } ||
                    !active && receipt.State == "dispatching" || turn.Status == "completed" && receipt.State == "unknown")
                    throw new InvalidDataException("Native dispatch history is invalid.");
                ValidateGoalInference(turn, receipt, goalInferenceIds);
                ValidateGoalToolResult(receipt);
                ValidateGoalToolAttempt(receipt);
            }
            ValidateNativeBackingArtifacts(value.Id, turn);
        }
        ValidateGoalExecutionClock(value);
        ValidateRealtimeHandoffTurnInputs(value);
        ValidateRealtimePromotions(value);
        if (value.CompactionCheckpoint is { } checkpoint) CodexThreadCompaction.Validate(value, checkpoint);
        return value;
    }
    private static JsonElement[] Items(IReadOnlyList<JsonElement> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count > MaximumItems || items.Any(x => x.ValueKind != JsonValueKind.Object))
            throw new ArgumentException("Native history requires bounded object items.", nameof(items));
        return items.Select(x => x.Clone()).ToArray();
    }
    private static string Digest(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object) throw new ArgumentException("Dispatch request must be an object.", nameof(request));
        var bytes = Encoding.UTF8.GetBytes(request.GetRawText());
        if (bytes.Length > MaximumDocumentBytes) throw new ArgumentException("Dispatch request exceeds its bound.", nameof(request));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
    private static bool ValidToken(string? value) => value is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    private static void Token(string value) { if (!ValidToken(value)) throw new ArgumentException("Identity must be bounded and contain no control characters."); }
    private static void Id(Guid value) { if (value == Guid.Empty) throw new ArgumentException("A nonempty thread/turn identity is required."); }
}
