using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Native voice/reasoning feedback routing.</summary>
public enum CodexRealtimeReasoningChannelMode
{
    /// <summary>Use the provider's implicit Thinking channel.</summary>
    Thinking,
    /// <summary>Send backend output on Commentary.</summary>
    Commentary,
    /// <summary>Route BEM tagged analysis/commentary quietly and answers speakably.</summary>
    BemTags,
}

/// <summary>Host-selected orchestration policy. Reasoning credentials, tool authorization and
/// model options are separate from the voice transport. No filesystem scan is performed.</summary>
public sealed record CodexRealtimeCoordinatorOptions
{
    /// <summary>Host grant lifetime. Revocation stops admission, pumping and backing work.
    /// Explicit detach and end retain their own cleanup cancellation tokens.</summary>
    public CancellationToken Revoked { get; init; }

    /// <summary>Do not automatically run or emit feedback for client-managed delegations.</summary>
    public bool ClientManagedHandoffs { get; init; }
    /// <summary>Allow PCM on the control connection only when the host owns direct audio transport.</summary>
    public bool DirectAudio { get; init; }

    /// <summary>Optional direct PCM playback. Send local speech onset to the same buffer and
    /// call BeginResponse only after identifying a new response. Observers remain telemetry.</summary>
    public CodexRealtimePlayback? Playback { get; init; }

    /// <summary>Optional single-use host-authorized track for native V3 Astra delegation.
    /// Dispose the track on consent withdrawal. The coordinator owns it after binding.</summary>
    public CodexRealtimeVideoHandoff? Video { get; init; }

    /// <summary>Host-only verification of an existing authenticated media call and its
    /// current attachment. This never authorizes a tool or identifies a logical session.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<Guid, string, bool>? AttestExistingMediaCall { get; init; }
    /// <summary>Maximum inference requests in one native reasoning turn.</summary>
    public int MaximumReasoningRequests { get; init; } = 8;
    /// <summary>V3 reasoning feedback channel selection.</summary>
    public CodexRealtimeReasoningChannelMode ChannelMode { get; init; }
    /// <summary>Emit only explicitly authored reasoning status, never hidden reasoning.</summary>
    public bool BackendReasoningStatus { get; init; }
    /// <summary>Emit complete backend messages as conversation items rather than delegation updates.</summary>
    public bool ResponsesAsItems { get; init; }
    /// <summary>Optional prefix for complete backend conversation items.</summary>
    public string? ResponseItemPrefix { get; init; }
    /// <summary>Backing model's contextual instructions at logical realtime mode transitions.</summary>
    public CodexRealtimeModeInstructions? ModeInstructions { get; init; }
    /// <summary>Optional host BEM prefix overrides.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? ChannelPrefixes { get; init; }
}

/// <summary>Binds an already registered logical realtime session to the same native thread and
/// RPC catalog. Transport events, reasoning work, feedback, audio and host observers have
/// separate bounded lanes; no tool callback is awaited on the socket reader.</summary>
public sealed class CodexRealtimeCoordinator : IAsyncDisposable
{
    private readonly CodexThreadStore store;
    private readonly CodexThreadAgent agent;
    private readonly CodexThreadRpc rpc;
    private readonly CodexRealtimeSessionController controller;
    private readonly Guid threadId;
    private readonly string sessionId;
    private readonly string ownerId;
    private readonly string accountId;
    private readonly Func<CodexThreadDocument, CodexResponseOptions> reasoningOptions;
    private readonly Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute;
    private readonly CodexRealtimeCoordinatorOptions options;
    private readonly CancellationTokenSource lifetime;
    private readonly Lock gate = new();
    private readonly CodexRealtimeFeedbackStream stream;
    private RunState? current;
    private readonly TaskCompletionSource pumpReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task PumpReady => pumpReady.Task;
    private Binding? activeFeedback;
    private Task? ownedReasoning;
    private Exception? reasoningFailure;
    // Bound to this logical session, including replacement transports.
    private volatile bool handoffsRetired;
    private IReadOnlyList<CodexRealtimeQueueReport> lastQueueReport = [];
    private bool disposed;

    private sealed record Handoff(CodexRealtimeEvent Event, Guid Attachment, CodexRealtimeConnection Connection,
        CodexRealtimeVideoHandoff.Snapshot? Video = null);
    private sealed record Binding(CodexRealtimeFeedbackHandoff Handoff, Guid TurnId,
        CodexRealtimeConnection Connection, CodexRealtimeConnection.FeedbackAdmission Admission, RunState Run, string? WireHandoffId)
    {
        internal CodexRealtimeFeedbackDelivery Delivery { get; init; } = new();
        // Accessed under the coordinator gate. A replayed provider item must not
        // reopen streaming or enqueue a second final after Finish removed its buffer.
        internal HashSet<string> FinishedItems { get; } = new(StringComparer.Ordinal);
        internal bool Completed;
    }
    private sealed record Feedback(Binding Binding, string Text, string? Channel, CodexRealtimeFeedbackKind Kind = CodexRealtimeFeedbackKind.Progress, string? WireId = null);
    private sealed record Control(string Text, string Role, CodexRealtimeConnection.FeedbackAdmission? SpeechAdmission);

    private sealed class RunState(CodexRealtimeConnection connection)
    {
        internal CodexNativeRealtimeOrigin Origin { get; init; } = CodexNativeRealtimeOrigin.Unknown;
        internal CodexRealtimeConnection Connection { get; } = connection;
        internal readonly CodexRealtimeBoundedQueue<Handoff> Handoffs = new(64, 4 * 1024 * 1024, "handoff");
        internal readonly CodexRealtimeBoundedQueue<CodexRealtimeEvent> Events = new(256, 8 * 1024 * 1024, "observer");
        internal readonly CodexRealtimeBoundedQueue<(CodexRealtimeEvent Event, CodexRealtimeAudio Audio)> AudioEvents = new(256, 8 * 1024 * 1024, "audio observer");
        internal readonly CodexRealtimeBoundedQueue<byte[]> Audio = new(256, 8 * 1024 * 1024, "audio");
        internal readonly CodexRealtimeBoundedQueue<Control> Control = new(64, 1024 * 1024, "control");
        internal readonly CodexRealtimeBoundedQueue<Feedback> Feedback = new(64, 1024 * 1024, "feedback");
    }

    /// <summary>Construct an account-bound coordinator over the existing thread store, agent,
    /// RPC host and lifecycle controller. Their identities must refer to the same journal.</summary>
    public CodexRealtimeCoordinator(CodexThreadStore store, CodexThreadAgent agent, CodexThreadRpc rpc,
        CodexRealtimeSessionController controller, Guid threadId, string sessionId, string ownerId,
        string expectedAccountId, Func<CodexThreadDocument, CodexResponseOptions> reasoningOptions,
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute,
        CodexRealtimeCoordinatorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(rpc);
        ArgumentNullException.ThrowIfNull(controller);
        if (!agent.IsBoundTo(store) || !rpc.IsBoundTo(store) || !controller.IsBoundTo(store, threadId, sessionId, ownerId))
            throw new ArgumentException("Realtime coordinator requires the exact existing thread journal and lifecycle binding.");
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountId);
        this.store = store; this.agent = agent; this.rpc = rpc; this.controller = controller;
        this.threadId = threadId; this.sessionId = sessionId; this.ownerId = ownerId; accountId = expectedAccountId;
        this.reasoningOptions = reasoningOptions ?? throw new ArgumentNullException(nameof(reasoningOptions));
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.options = options ?? new();
        if (this.options.MaximumReasoningRequests is < 1 or > 32 || !Enum.IsDefined(this.options.ChannelMode))
            throw new ArgumentOutOfRangeException(nameof(options));
        if (this.options.Video is not null && (this.options.ClientManagedHandoffs || !this.options.Revoked.CanBeCanceled))
            throw new ArgumentException("Native video requires a revocable host-owned handoff.", nameof(options));
        stream = new((CodexRealtimeFeedbackMode)this.options.ChannelMode,
            clientManagedHandoffs: this.options.ClientManagedHandoffs, responsesAsItems: this.options.ResponsesAsItems,
            backendReasoningStatus: this.options.BackendReasoningStatus, channelPrefixes: this.options.ChannelPrefixes);
        this.options.Video?.BindNative(sessionId);
        lifetime = this.options.Revoked.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(this.options.Revoked)
            : new CancellationTokenSource();
    }

    /// <summary>The exact backing reasoning thread.</summary>
    public Guid ThreadId => threadId;
    /// <summary>The persisted logical voice session.</summary>
    public string SessionId => sessionId;
    /// <summary>Ownership of the enrolled voice transport.</summary>
    public CodexRealtimeTransportKind TransportKind => controller.TransportKind;
    internal bool IsBoundTo(CodexThreadRpc host) => ReferenceEquals(rpc, host);
    internal string? Protocol => controller.Connection?.Protocol;
    /// <summary>Last owned reasoning failure, if any. No remote action is automatically replayed.</summary>
    public Exception? ReasoningFailure { get { lock (gate) return reasoningFailure; } }

    /// <summary>Accounting from the last finished attachment pump, including abandoned
    /// admitted items. Processed callbacks do not imply provider or client delivery.</summary>
    public IReadOnlyList<CodexRealtimeQueueReport> LastQueueReport
    {
        get { lock (gate) return lastQueueReport; }
    }

    /// <summary>Attach to the registered call after validating its thread/account ownership.</summary>
    public async Task<CodexRealtimeLifecycleStatus> AttachAsync(CancellationToken ct = default)
    {
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = admission.Token;
        ct.ThrowIfCancellationRequested();
        var thread = await ReadBoundAsync(ct).ConfigureAwait(false);
        if (options.ModeInstructions is { } instructions)
        {
            var session = thread.RealtimeSessions!.Single(s => s.SessionId == sessionId);
            if (session.ModeInstructions != instructions)
                await store.ConfigureRealtimeModeInstructionsAsync(threadId, thread.Revision, sessionId, ownerId, instructions, ct).ConfigureAwait(false);
        }
        return await controller.AttachAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Queue direct PCM without awaiting reasoning or storage. False means not accepted.
    /// Audio sent through WebRTC must not also be queued here.</summary>
    public bool TryAppendAudio(ReadOnlyMemory<byte> pcm16)
    {
        if (!options.DirectAudio) throw new InvalidOperationException("The host did not enroll direct audio transport.");
        if (pcm16.IsEmpty || pcm16.Length > 64 * 1024 || pcm16.Length % 2 != 0)
            throw new ArgumentException("A bounded PCM16 frame is required.", nameof(pcm16));
        lock (gate) return !disposed && !lifetime.IsCancellationRequested && current?.Audio.TryWrite(pcm16.ToArray(), pcm16.Length) == true;
    }

    /// <summary>Queue typed user input on the independent control lane.</summary>
    public bool TryAppendText(string text) => TryControl(text, false, "user");

    /// <summary>Queue role-bearing realtime input. Frameless transport does not carry the role on the wire.</summary>
    public bool TryAppendText(string text, string role)
    {
        if (role is not ("user" or "assistant" or "developer")) throw new ArgumentException("Unsupported realtime text role.", nameof(role));
        return TryControl(text, false, role);
    }

    /// <summary>Queue explicit standalone speech without manufacturing a user message.</summary>
    public bool TryAppendSpeech(string text) => TryControl(text, true, "developer");

    /// <summary>Admit an explicitly selected Live decision against the exact observed source
    /// event and current attachment generation. This records only a routing intent; it does not
    /// grant tool or paid-provider authorization, fabricate a delegation, or dispatch reasoning.
    /// A stale generation returns null; an already admitted source returns Admitted=false.
    /// Never dispatch after a failed or ambiguous admission.</summary>
    public async Task<CodexLiveDecisionAdmission?> AdmitLiveDecisionAsync(CodexLiveDecisionPolicy policy,
        CodexRealtimeEvent source, CodexRealtimeEvent completed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(completed);
        var selected = policy.Select(source, completed);
        if (selected is null || source.StaleForFeedback || completed.StaleForFeedback ||
            source.Admission is not { } original || completed.Admission is not { } decision ||
            !ReferenceEquals(original.Stamp, decision.Stamp)) return null;

        RunState run;
        Guid attachment;
        lock (gate)
        {
            if (disposed || lifetime.IsCancellationRequested || current is not { } active || controller.AttachmentId is not { } attached ||
                !active.Connection.IsFeedbackAdmissionCurrent(original) ||
                !active.Connection.IsFeedbackAdmissionCurrent(decision)) return null;
            run = active;
            attachment = attached;
        }

        bool Current()
        {
            lock (gate)
                return !disposed && !lifetime.IsCancellationRequested && current == run && controller.AttachmentId == attachment &&
                    run.Connection.IsFeedbackAdmissionCurrent(original) &&
                    run.Connection.IsFeedbackAdmissionCurrent(decision);
        }

        for (var attempt = 0; ; attempt++)
        {
            var thread = await ReadBoundAsync(ct).ConfigureAwait(false);
            if (!Current()) return null;
            try
            {
                var admission = await store.AdmitLiveDecisionAsync(thread.Id, thread.Revision,
                    sessionId, ownerId, attachment, selected, ct).ConfigureAwait(false);
                // A committed decision may become stale before the owner receives its receipt.
                // Keep it consumed and never release an action for that retired generation.
                return Current() ? admission : null;
            }
            catch (CodexThreadConflictException) when (attempt < 3) { }
            catch (CodexThreadConflictException error)
            {
                lock (gate) reasoningFailure = error;
                throw;
            }
        }
    }

    /// <summary>Queue explicitly authored quiet reasoning status if the current V3 handoff permits it.</summary>
    public bool TryAppendReasoningStatus(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (gate)
        {
            if (disposed || lifetime.IsCancellationRequested || activeFeedback is not { Completed: false, WireHandoffId: not null } binding || binding.Connection.Protocol != "v3" ||
                stream.Status(binding.Handoff, text) is not { } chunk) return false;
            return binding.Run.Feedback.TryWrite(new(binding, chunk.Text, chunk.Channel, CodexRealtimeFeedbackKind.Status), Encoding.UTF8.GetByteCount(chunk.Text));
        }
    }

    private bool TryControl(string text, bool speech, string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > 16 * 1024) throw new ArgumentException("Realtime control text exceeds its bound.", nameof(text));
        lock (gate)
        {
            if (disposed || lifetime.IsCancellationRequested || current is not { } run) return false;
            var admission = speech ? run.Connection.CaptureFeedbackAdmission() : null;
            if (admission is not null && !run.Connection.IsFeedbackAdmissionCurrent(admission)) return false;
            return run.Control.TryWrite(new(text, role, admission), bytes);
        }
    }

    /// <summary>Interrupt the backing native turn without waiting for an already admitted tool.</summary>
    public void InterruptReasoning() => rpc.InterruptRealtimeReasoning(threadId);

    /// <summary>Run the sole transport reader with independent bounded consumers. An overload
    /// or consumer failure is observable; durable pending history is never silently replayed.</summary>
    public Task<CodexRealtimeLifecycleStatus> RunAsync(
        Func<CodexRealtimeEvent, CancellationToken, Task>? observer = null,
        Func<CodexRealtimeEvent, CancellationToken, Task>? audioObserver = null,
        CancellationToken ct = default)
        => RunCoreAsync(observer, audioObserver is null ? null : (item, _, cancel) => audioObserver(item, cancel), false, ct);

    // The native RPC host already has an exclusive decoded-audio observer. Preserve the
    // public all-event observer contract for other callers, but do not double-queue RPC audio.
    internal Task<CodexRealtimeLifecycleStatus> RunRpcAsync(
        Func<CodexRealtimeEvent, CancellationToken, Task> observer,
        Func<CodexRealtimeEvent, CodexRealtimeAudio, CancellationToken, Task> audioObserver,
        CancellationToken ct = default)
        => RunCoreAsync(observer, audioObserver, true, ct);

    private async Task<CodexRealtimeLifecycleStatus> RunCoreAsync(
        Func<CodexRealtimeEvent, CancellationToken, Task>? observer,
        Func<CodexRealtimeEvent, CodexRealtimeAudio, CancellationToken, Task>? audioObserver,
        bool exclusiveAudio, CancellationToken ct)
    {
        var boundThread = await ReadBoundAsync(ct).ConfigureAwait(false);
        var connection = controller.Connection ?? throw new InvalidOperationException("Attach the realtime session first.");
        var attachment = controller.AttachmentId ?? throw new InvalidOperationException("Missing attachment fence.");
        var boundSession = boundThread.RealtimeSessions?.SingleOrDefault(s => s.SessionId == sessionId);
        var origin = !options.DirectAudio && boundSession is
            { State: "attached", TransportKind: CodexRealtimeTransportKind.ExistingCall, CallId: { Length: > 0 } callId }
            && boundSession.AttachmentId == attachment && options.AttestExistingMediaCall?.Invoke(attachment, callId) == true
            ? CodexNativeRealtimeOrigin.Attested(callId) : CodexNativeRealtimeOrigin.Unknown;
        var run = new RunState(connection) { Origin = origin };
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            lifetime.Token.ThrowIfCancellationRequested();
            if (current is not null) throw new InvalidOperationException("A realtime coordinator pump is already running.");
            rpc.RegisterRealtimeObserver(threadId, this);
            options.Video?.BeginAttachment();
            current = run;
            pumpReady.TrySetResult();
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        var token = stop.Token;
        var workers = new[]
        {
            run.Handoffs.RunAsync((handoff, cancel) => RouteAsync(run, handoff, cancel), token),
            run.Audio.RunAsync((bytes, cancel) => connection.AppendAudioAsync(bytes, cancel), token),
            run.Control.RunAsync((command, cancel) => command.SpeechAdmission is { } admission
                ? connection.SendReasoningFeedbackAsync(admission, CodexRealtimeFeedbackKind.Speech,
                    command.Text, null, "speakable", null, cancel)
                : connection.AppendRoleTextAsync(command.Text, command.Role, cancel), token),
            run.Feedback.RunAsync((feedback, cancel) => SendFeedbackAsync(feedback, cancel), token),
            run.Events.RunAsync((item, cancel) => observer is null ? Task.CompletedTask : observer(item, cancel).WaitAsync(cancel), token),
            run.AudioEvents.RunAsync((item, cancel) => audioObserver is null ? Task.CompletedTask :
                audioObserver(item.Event, item.Audio, cancel).WaitAsync(cancel), token),
            FlushAsync(run, token),
        };
        Task<CodexRealtimeLifecycleStatus>? pump = null;
        try
        {
            pump = controller.PumpAsync((item, _) =>
        {
            token.ThrowIfCancellationRequested();
            var delegation = item.Delegation;
            var playback = options.Playback;
            if (playback is not null && !item.StaleForFeedback && item.SpeechStarted is not null)
                playback.SpeechStarted();
            var writer = playback?.Current;
            var audio = audioObserver is null && writer is null ? null : item.Audio;
            if (audio is not null && !item.StaleForFeedback) writer?.Write(audio);
            var observe = observer is not null && (!exclusiveAudio || audio is null);
            var observeAudio = audioObserver is not null && audio is not null && (!exclusiveAudio || !item.StaleForFeedback);
            if (delegation is null && !observe && !observeAudio) return Task.CompletedTask;
            var bytes = Encoding.UTF8.GetByteCount(item.Payload.GetRawText());
            if (delegation is not null)
            {
                var video = options.Video?.TakeNative(sessionId, item);
                run.Handoffs.Write(new(item, attachment, connection, video), checked(bytes + (video?.EncodedBytes ?? 0)));
            }
            if (observeAudio)
                run.AudioEvents.Write((item, audio!), checked(bytes + audio!.Pcm16.Length));
            if (observe) run.Events.Write(item, bytes);
            return Task.CompletedTask;
            }, token);
            var ended = await Task.WhenAny(workers.Append(pump)).ConfigureAwait(false);
            if (ended != pump) await ended.ConfigureAwait(false);
            return await pump.ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                if (activeFeedback?.Run == run) { stream.Retire(activeFeedback.Handoff); activeFeedback = null; }
                if (current == run)
                {
                    rpc.UnregisterRealtimeObserver(threadId, this);
                    options.Video?.RetireAttachment();
                    current = null;
                }
            }
            // Stop admitting new commands before cancelling consumers. The transport's
            // admission token remains the final authority for any command already in flight.
            await stop.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(pump is null ? workers : workers.Append(pump)).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally
            {
                lock (gate) lastQueueReport = Array.AsReadOnly(new[]
                {
                    run.Handoffs.Report, run.Audio.Report, run.Control.Report, run.Feedback.Report,
                    run.Events.Report, run.AudioEvents.Report,
                });
            }
        }
    }

    private async Task<CodexThreadDocument> ReadBoundAsync(CancellationToken ct)
    {
        var thread = await store.ReadAsync(threadId, ct).ConfigureAwait(false);
        if (thread.AccountId != accountId || thread.RealtimeSessions?.Any(s => s.SessionId == sessionId && s.OwnerId == ownerId) != true)
            throw new CodexRealtimeAccountMismatchException();
        return thread;
    }

    private async Task RouteAsync(RunState run, Handoff handoff, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await RouteOnceAsync(run, handoff, ct).ConfigureAwait(false); return; }
            catch (CodexThreadConflictException) when (attempt < 3) { }
            catch (CodexThreadConflictException error)
            {
                lock (gate) reasoningFailure = error;
                throw;
            }
        }
    }

    private async Task RouteOnceAsync(RunState run, Handoff handoff, CancellationToken ct)
    {
        var id = handoff.Event.Delegation?.Id ?? throw new InvalidOperationException("Missing delegation identity.");
        var thread = await ReadBoundAsync(ct).ConfigureAwait(false);
        if (await rpc.WaitForTerminalReleaseAsync(thread, ct).ConfigureAwait(false))
            thread = await ReadBoundAsync(ct).ConfigureAwait(false);
        var session = thread.RealtimeSessions!.Single(s => s.SessionId == sessionId);
        if (session.EndOperationId is not null || session.HandoffAdmissions?.Any(r => r.HandoffId == id) == true) return;
        if (session.AttachmentId != handoff.Attachment) throw new InvalidOperationException("Realtime attachment changed before handoff admission.");
        var input = CodexThreadStore.PrepareRealtimeHandoffInput(session, id);
        var submission = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(threadId + "\n" + sessionId + "\n" + id)).AsSpan(0, 16));
        if (handoffsRetired || input is null || options.ClientManagedHandoffs || handoff.Event.StaleForFeedback)
        {
            await store.RejectRealtimeHandoffAsync(thread.Id, thread.Revision, sessionId, ownerId, handoff.Attachment,
                id, submission, input?.Text ?? "", cancellationToken: ct).ConfigureAwait(false);
            return;
        }
        var request = new CodexRealtimeHandoffRequest(sessionId, ownerId, handoff.Attachment, id, submission, input.Text) { Video = handoff.Video, Origin = run.Origin };
        var active = thread.Turns.LastOrDefault(t => t.Status == "inProgress");
        if (active is not null)
        {
            var steered = await rpc.SteerRealtimeAsync(threadId, request, ct, () => Activate(run, handoff, active.Id)).ConfigureAwait(false);
            if (steered is null)
                throw new InvalidOperationException("The active reasoning turn is not owned by this native RPC host.");
            return;
        }

        var resolved = reasoningOptions(thread);
        var identity = resolved.Identity ?? new CodexResponsesIdentity(
            CodexRealtimeProtocol.Text(thread.Settings, "nativeSessionId") ?? threadId.ToString(), threadId.ToString(), submission.ToString());
        if (identity.ThreadId != threadId.ToString()) throw new InvalidOperationException("Reasoning options refer to another thread.");
        resolved = resolved with { Identity = identity with { TurnId = submission.ToString(), RootTurnId = submission.ToString(), VoiceSessionId = sessionId } };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owned = rpc.RunOwnedAsync(thread, submission, resolved, [input.ToResponseItem()], async (native, notifyStarted, cancel) =>
        {
            try
            {
                var result = await agent.RunRealtimeHandoffAsync(threadId, native.Thread.Revision, native.OwnerId, request,
                    native.Options, native.Control, execute, options.MaximumReasoningRequests,
                    async (snapshot, _) =>
                    {
                        Activate(run, handoff, submission);
                        await notifyStarted(snapshot).ConfigureAwait(false);
                        started.TrySetResult();
                    },
                    native.ValidatedItem, null, cancel).ConfigureAwait(false);
                return result.Thread;
            }
            catch (CodexProtocolException error) when (error is { StatusCode: 403, RealtimeError.Code: "misalignment_policy_violation" })
            {
                // Fence before RPC releases the terminal turn. Keep receiving and
                // journaling provider events, but do not start another voice turn.
                handoffsRetired = true;
                throw;
            }
        }, lifetime.Token);
        var task = SettlePromptAsync(owned, request);
        lock (gate) ownedReasoning = task;
        _ = ObserveCompletionAsync(task, started);
        try { await started.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch (CodexThreadConflictException)
        {
            // Only a definite pre-admission CAS rejection can be reconsidered.
            await task.ConfigureAwait(false);
            throw;
        }
    }

    private async Task<CodexThreadDocument> SettlePromptAsync(Task<CodexThreadDocument> owned,
        CodexRealtimeHandoffRequest request)
    {
        try { return await owned.ConfigureAwait(false); }
        catch (CodexRealtimePromptRefusedException)
        {
            // Only the negative decision is durable. A concurrent closure can already
            // own the transcript tail. Do not reopen or reattach after that boundary.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            for (var attempt = 0; ; attempt++)
            {
                var currentThread = await ReadBoundAsync(deadline.Token).ConfigureAwait(false);
                var session = currentThread.RealtimeSessions?.SingleOrDefault(s => s.SessionId == sessionId);
                if (session is null || session.AttachmentId != request.AttachmentId ||
                    session.EndOperationId is not null || session.State == "ended") return currentThread;
                try
                {
                    var rejected = await store.RejectRealtimeHandoffAsync(threadId, currentThread.Revision, sessionId,
                        ownerId, request.AttachmentId, request.HandoffId, request.SubmissionId,
                        request.ContextualInput, cancellationToken: deadline.Token).ConfigureAwait(false);
                    return rejected.Thread;
                }
                catch (CodexThreadConflictException)
                {
                    if (attempt >= 3)
                        throw new CodexProtocolException("Realtime prompt rejection could not be committed.");
                }
            }
        }
    }

    private async Task ObserveCompletionAsync(Task<CodexThreadDocument> task, TaskCompletionSource started)
    {
        try
        {
            await task.ConfigureAwait(false);
            started.TrySetResult();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The router owns retries before admission. A rejected attempt must not
            // poison a later successful handoff, or erase a previous real failure.
            if (error is CodexThreadConflictException && started.TrySetException(error)) return;
            lock (gate) reasoningFailure = error;
            started.TrySetException(error);
        }
    }

    private void Activate(RunState run, Handoff handoff, Guid turn)
    {
        lock (gate)
        {
            if (current != run) return;
            var token = stream.Activate(handoff.Event.Delegation!.Id);
            var prior = activeFeedback;
            var admission = handoff.Event.Admission ?? handoff.Connection.CaptureFeedbackAdmission();
            var steer = handoff.Connection.Protocol == "v2" && prior is { Completed: false, WireHandoffId: not null } &&
                prior.TurnId == turn && prior.Run == run &&
                ReferenceEquals(prior.Admission.Stamp, admission.Stamp) &&
                handoff.Connection.IsFeedbackAdmissionCurrent(prior.Admission);
            var binding = new Binding(token, turn, handoff.Connection, admission, run,
                steer ? prior!.WireHandoffId : token.Id)
            {
                Delivery = steer ? prior!.Delivery : new(),
            };
            activeFeedback = binding;
            if (steer) Queue(binding, "", null, CodexRealtimeFeedbackKind.SteerAck, token.Id);
        }
    }

    // Both ordinary RPC turns and delegated turns use this same request-bound observer.
    // A standalone local binding never manufactures a provider delegation identifier.
    internal CodexRealtimeReasoningObserver? CaptureReasoningObserver(Guid turn)
    {
        lock (gate)
        {
            if (disposed || lifetime.IsCancellationRequested || current is not { } run || options.ClientManagedHandoffs) return null;
            if (activeFeedback is not { Completed: false } binding || binding.TurnId != turn || binding.Run != run)
            {
                binding = new Binding(stream.Activate("standalone:" + turn), turn, run.Connection,
                    run.Connection.CaptureFeedbackAdmission(), run, null);
                activeFeedback = binding;
            }
            return new(item => ObserveReasoning(binding, item), item => Validated(binding, item));
        }
    }

    internal void CompleteReasoning(Guid turn, string status)
    {
        lock (gate)
        {
            if (activeFeedback is not { Completed: false } binding || binding.TurnId != turn) return;
            binding.Completed = true;
            if (status != "completed")
            {
                stream.Retire(binding.Handoff);
                return;
            }
            if (binding.WireHandoffId is not null && binding.Connection.Protocol == "v2")
                Queue(binding, options.ResponsesAsItems ? "" : "complete", null, CodexRealtimeFeedbackKind.Complete);
        }
    }

    private void ObserveReasoning(Binding currentBinding, CodexResponseEvent item)
    {
        lock (gate)
        {
            if (currentBinding.Completed || !stream.IsCurrent(currentBinding.Handoff) ||
                currentBinding.Connection.Protocol != "v3") return;
            if (item.Type == "response.output_item.added" && item.Payload.TryGetProperty("item", out var message) &&
                CodexRealtimeProtocol.Text(message, "role") == "assistant" && CodexRealtimeProtocol.Text(message, "type") == "message" &&
                CodexRealtimeProtocol.Text(message, "id") is { } id && !currentBinding.FinishedItems.Contains(id))
                stream.Register(currentBinding.Handoff, id, Phase(message), MessageText(message));
            else if (item.Type == "response.output_text.delta" && CodexRealtimeProtocol.Text(item.Payload, "item_id") is { } deltaId &&
                CodexRealtimeProtocol.Text(item.Payload, "delta") is { } delta)
                stream.Push(currentBinding.Handoff, deltaId, delta);
        }
    }

    private void Validated(Binding binding, JsonElement item)
    {
        if (CodexRealtimeProtocol.Text(item, "type") != "message" || CodexRealtimeProtocol.Text(item, "role") != "assistant") return;
        lock (gate)
        {
            if (binding.Completed || !stream.IsCurrent(binding.Handoff)) return;
            var id = CodexRealtimeProtocol.Text(item, "id");
            if (id is { Length: > 0 })
            {
                if (binding.FinishedItems.Contains(id)) return;
                if (id.Length > 1024 || binding.FinishedItems.Count >= 4096)
                    throw new CodexProtocolException("Realtime message identity bound exceeded for this turn.");
                binding.FinishedItems.Add(id);
            }
            var completed = id is not null ? stream.Finish(binding.Handoff, id) : default;
            if (completed.Chunk is { } chunk) Queue(binding, chunk.Text, chunk.Channel);
            if (!completed.HasOutput)
            {
                var text = MessageText(item);
                if (text.Length != 0)
                {
                    var channel = options.ChannelMode == CodexRealtimeReasoningChannelMode.Thinking ? null
                        : options.ChannelMode == CodexRealtimeReasoningChannelMode.Commentary || Phase(item) == CodexRealtimeMessagePhase.Commentary
                            ? "commentary" : "speakable";
                    var kind = options.ResponsesAsItems ? CodexRealtimeFeedbackKind.Item :
                        Phase(item) is CodexRealtimeMessagePhase.Commentary or CodexRealtimeMessagePhase.PartialAnswer
                            ? CodexRealtimeFeedbackKind.Progress : CodexRealtimeFeedbackKind.Final;
                    Queue(binding, CodexRealtimeStartupContext.Truncate(text, 1000), channel, kind);
                }
            }
        }
    }

    private static CodexRealtimeMessagePhase? Phase(JsonElement item) => CodexRealtimeProtocol.Text(item, "phase") switch
    {
        "commentary" => CodexRealtimeMessagePhase.Commentary,
        "partial_answer" => CodexRealtimeMessagePhase.PartialAnswer,
        "final_answer" => CodexRealtimeMessagePhase.FinalAnswer,
        _ => null,
    };

    private static string MessageText(JsonElement item) => item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
        ? string.Concat(content.EnumerateArray().Where(x => CodexRealtimeProtocol.Text(x, "type") == "output_text")
            .Select(x => CodexRealtimeProtocol.Text(x, "text") ?? ""))
        : "";

    private void Queue(Binding binding, string text, string? channel,
        CodexRealtimeFeedbackKind kind = CodexRealtimeFeedbackKind.Progress, string? wireId = null)
    {
        binding.Run.Feedback.Write(new(binding, text, channel, kind, wireId), Encoding.UTF8.GetByteCount(text));
    }

    private async Task FlushAsync(RunState run, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(CodexRealtimeFeedbackStream.FlushInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            lock (gate)
            {
                if (activeFeedback is not { } binding || binding.Run != run) continue;
                foreach (var chunk in stream.DrainDue(binding.Handoff)) Queue(binding, chunk.Text, chunk.Channel);
            }
        }
    }

    private async Task SendFeedbackAsync(Feedback feedback, CancellationToken ct)
    {
        var binding = feedback.Binding;
        bool streamCurrent;
        lock (gate)
        {
            if (current != binding.Run) return;
            streamCurrent = stream.IsCurrent(binding.Handoff);
        }
        await binding.Delivery.SendAsync(binding.Connection, binding.Admission, feedback.Kind, feedback.Text,
            feedback.WireId ?? binding.WireHandoffId, feedback.Channel, options.ResponseItemPrefix, streamCurrent, ct).ConfigureAwait(false);
    }

    /// <summary>Detach transport without ending the logical call or backing reasoning turn.</summary>
    public Task<CodexRealtimeLifecycleStatus> DetachAsync(CancellationToken ct = default) => controller.DetachAsync(ct);

    /// <summary>End the logical call through the existing durable lifecycle controller.</summary>
    public Task<CodexRealtimeLifecycleStatus> EndAsync(Guid operationId,
        Func<CodexRealtimeConnection?, CancellationToken, Task>? endProvider = null, CancellationToken ct = default)
        => controller.EndAsync(operationId, endProvider, ct);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Task? reasoning;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            reasoning = ownedReasoning;
        }
        options.Video?.Dispose();
        await lifetime.CancelAsync().ConfigureAwait(false);
        await controller.DisposeAsync().ConfigureAwait(false);
        if (reasoning is not null)
            try { await reasoning.ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException) { lock (gate) reasoningFailure = error; }
        lifetime.Dispose();
    }
}
