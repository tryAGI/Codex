using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>One live turn's bounded mailbox. Updates affect subsequent request captures only.
/// Interruption fences new tools while allowing already-admitted callbacks to finish.</summary>
public sealed class CodexAgentControl : IDisposable
{
    private readonly object gate = new();
    private sealed record PendingInput(JsonElement Item, string? ClientId, bool Durable = false, bool Retain = false,
        string? ContextSet = null, CodexRealtimeVideoHandoff.Snapshot? Video = null,
        CodexNativeRealtimeOrigin? Origin = null);
    private readonly CodexTurnInputOrigin inputOrigin = new();
    private CodexNativeRealtimeOrigin capturedOrigin = CodexNativeRealtimeOrigin.Unknown;

    internal CodexNativeRealtimeOrigin CapturedOrigin { get { lock (gate) return capturedOrigin; } }

    internal void RecordTranscript(CodexNativeRealtimeOrigin origin)
    {
        lock (gate) inputOrigin.Record(origin, transcript: true);
    }
    private string? videoSession;
    private readonly List<(JsonElement Question, CodexRealtimeVideoHandoff.Snapshot Frames)> video = new();

    internal void BindRealtimeTurn(CodexRealtimeHandoffRequest handoff)
    {
        lock (gate)
        {
            inputOrigin.Record(handoff.Origin);
            videoSession = handoff.SessionId;
            if (handoff.Video is { } frames)
                video.Add((new CodexRealtimeDelegationInput(handoff.ContextualInput, []).ToResponseItem(), frames));
        }
    }

    // Work on a separate request array after hooks, compaction and journal admission.
    // Never add frame data to the durable input, hook payload, replay seed or tool history.
    internal IReadOnlyList<JsonElement> TakeVideoInput(CodexResponseOptions options, IReadOnlyList<JsonElement> history)
    {
        (JsonElement Question, CodexRealtimeVideoHandoff.Snapshot Frames)[] batch;
        lock (gate)
        {
            if (video.Count == 0) return history;
            batch = video.ToArray();
            video.Clear();
            if (interrupted || options.Identity?.VoiceSessionId != videoSession ||
                options.Model != "gpt-6.3-astra") return history;
        }

        JsonElement[]? wire = null;
        foreach (var (question, frames) in batch)
        {
            var samples = frames.Current();
            if (samples.Length == 0) continue;
            // If compaction removed the question, or two identical questions are in scope,
            // omit the images rather than associating media with the wrong delegation.
            var index = -1;
            for (var i = history.Count - 1; i >= 0; i--)
            {
                if (!JsonElement.DeepEquals(history[i], question)) continue;
                if (index >= 0) { index = -1; break; }
                index = i;
            }
            if (index < 0) continue;
            var content = new System.Text.Json.Nodes.JsonArray
            {
                (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "input_text", ["text"] = question.GetProperty("content").GetString()
                }
            };
            foreach (var sample in samples)
                content.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject { ["type"] = "input_image", ["image_url"] = sample.Url });
            var message = new System.Text.Json.Nodes.JsonObject { ["role"] = "user", ["content"] = content };
            using var document = JsonDocument.Parse(message.ToJsonString());
            wire ??= history.ToArray();
            wire[index] = document.RootElement.Clone();
        }
        return wire ?? history;
    }
    private List<CodexStoredRetainedContextMetadata>? retained;

    private void Annotate(bool output, int index, JsonElement item, bool retain, string? contextSet)
    {
        if (!retain && contextSet is null) return;
        if (retain && !CodexRetainedJournalMetadata.IsStandalone(item))
            throw new InvalidOperationException("Only standalone tool results may request retention.");
        var data = new System.Text.Json.Nodes.JsonObject();
        if (retain) data["retain_across_windows"] = true;
        if (contextSet is not null) data["additional_context_set"] = contextSet;
        if (contextSet?.StartsWith("k:", StringComparison.Ordinal) == true) data["client_authored"] = true;
        using var metadata = JsonDocument.Parse(data.ToJsonString());
        (retained ??= []).Add(CodexStoredRetainedContextMetadata.Create(output, index, item, metadata.RootElement));
    }

    internal CodexStoredRetainedContextMetadata[]? RetentionForCompletion(int seedCount)
    {
        lock (gate)
        {
            // Steering is captured in full request history. The journal stores only its suffix.
            return retained?.Select(entry => entry.Output ? entry with { Index = entry.Index - seedCount } : entry).ToArray();
        }
    }
    private readonly SemaphoreSlim realtimeGate = new(1, 1);
    private Func<CodexRealtimeHandoffRequest, CancellationToken, Task<CodexRealtimeHandoffAdmission>>? realtimeAdmission;
    private bool reservingRealtime;
    private Func<CodexRealtimeReasoningObserver?>? captureRealtimeObserver;
    private CodexRealtimeReasoningObserver? capturedRealtimeObserver;
    private Func<List<JsonElement>, CancellationToken, Task>? captureRealtimeMode;

    internal void BindRealtimeMode(Func<List<JsonElement>, CancellationToken, Task> capture)
        => captureRealtimeMode = capture;

    internal Func<CancellationToken, Task>? PublishNativeCommand { get; set; }

    internal void BindRealtimeObserver(Func<CodexRealtimeReasoningObserver?> capture)
        => captureRealtimeObserver = capture;

    internal void ObserveRealtimeProvider(CodexResponseEvent item) => capturedRealtimeObserver?.Provider(item);
    internal void ObserveRealtimeValidated(JsonElement item) => capturedRealtimeObserver?.Validated(item);
    private TaskCompletionSource<bool>? inputActivity;

    // Subscribe under the queue lock. A completed signal is reused until capture drains
    // the batch. An interrupt must release a wait even while ToolAsync defers cancellation.
    internal Task<bool> ObservePendingInput()
    {
        lock (gate)
        {
            if (closed || interrupted) return Task.FromResult(false);
            if (input.Count != 0) return Task.FromResult(true);
            return (inputActivity ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private readonly Queue<PendingInput> input = new();
    private readonly List<string?> clientIds = [];
    private bool inputInitialized;
    internal string? TurnTrigger { get; private set; }
    internal Guid? GoalContinuationId { get; private set; }
    internal CodexGoalToolPolicy? GoalTools { get; set; }
    internal bool GoalSteeringEnabled { get; set; }
    internal Func<CodexGoalBudgetWrapUpContext, CancellationToken, Task<bool>>? GoalWrapUpAuthority { get; set; }
    internal Guid? DescendantGoalRootThreadId { get; private set; }
    internal CodexDescendantGoalAttribution? CapturedDescendantGoal { get; set; }

    /// <summary>Opts this descendant turn into root goal accounting. The runner validates
    /// the account, open named graph path and parent identity before capturing the root goal.</summary>
    public void EnableDescendantGoalAccounting(Guid rootThreadId)
    {
        if (rootThreadId == Guid.Empty) throw new ArgumentException("Root thread identity is required.", nameof(rootThreadId));
        lock (gate)
        {
            if (inputInitialized || closed || DescendantGoalRootThreadId is not null)
                throw new InvalidOperationException("Configure descendant goal accounting before turn initialization.");
            DescendantGoalRootThreadId = rootThreadId;
        }
    }
    internal string?[] ClientIds { get { lock (gate) return clientIds.ToArray(); } }

    private HashSet<string> activeContext = new(StringComparer.Ordinal);

    // Called once before the running turn becomes visible to steering.
    internal JsonElement[] PrepareContext(CodexThreadDocument thread, JsonElement[] items, ref string[]? members)
    {
        activeContext = CodexContextDelta.Restore(thread);
        if (members is null) return items;
        var filtered = CodexContextDelta.Filter(items, activeContext, members, out var tags);
        activeContext = members.ToHashSet(StringComparer.Ordinal);
        members = tags;
        return filtered;
    }

    internal void InitializeInput(IReadOnlyList<JsonElement> items, string? clientId = null, string? turnTrigger = null,
        Guid? goalContinuationId = null, bool retain = false, string[]? contextSet = null,
        CodexNativeRealtimeOrigin? origin = null, bool realtimeHandoff = false)
    {
        lock (gate)
        {
            if (inputInitialized) return;
            if (!realtimeHandoff)
                inputOrigin.Record(items.Any(IsUser) ? origin ?? CodexNativeRealtimeOrigin.Unknown : CodexNativeRealtimeOrigin.Unknown);
            for (var i = 0; i < items.Count; i++)
            {
                var last = i == items.Count - 1;
                Annotate(false, i, items[i], retain && last, contextSet?[i]);
                if (IsUser(items[i])) clientIds.Add(clientId);
            }
            TurnTrigger = turnTrigger; GoalContinuationId = goalContinuationId; inputInitialized = true;
        }
    }
    // The RPC may have annotated the original input before the host prepended
    // settled hook messages. Keep hashes bound to the same items at their new positions.
    internal void PrependHookContext(int count)
    {
        lock (gate)
        {
            if (retained is null) return;
            for (var i = 0; i < retained.Count; i++)
                if (!retained[i].Output) retained[i] = retained[i] with { Index = checked(retained[i].Index + count) };
        }
    }

    private static bool IsUser(JsonElement item) => item.TryGetProperty("role", out var role) && role.GetString() == "user";
    private readonly CancellationTokenSource lifetime = new();
    private CodexResponseOptions? next;
    private bool closed, interrupted, disposed;
    private int tools, queuedBytes, cancelers;
    /// <summary>Cancelled when the turn is interrupted and no tool is still running.</summary>
    public CancellationToken Token => lifetime.Token;

    /// <summary>Queues extra user input for the running turn; it is sent with the next model request.</summary>
    /// <param name="items">Input items, at most 128.</param>
    /// <param name="clientUserMessageId">Client ID of the message, for deduplication.</param>
    /// <exception cref="InvalidOperationException">The turn no longer accepts input.</exception>
    public void Steer(IReadOnlyList<JsonElement> items, string? clientUserMessageId = null)
        => Steer(items, clientUserMessageId, false);

    internal void Steer(IReadOnlyList<JsonElement> items, string? clientUserMessageId, bool retain, string[]? contextSet = null,
        CodexNativeRealtimeOrigin? origin = null)
    {
        if (items.Count == 0 || items.Count > 128) throw new ArgumentException("Steering requires bounded nonempty input.");
        var bytes = items.Sum(x => System.Text.Encoding.UTF8.GetByteCount(x.GetRawText()));
        lock (gate)
        {
            if (closed || interrupted) throw new InvalidOperationException("Turn no longer accepts input.");
            if (reservingRealtime) throw new InvalidOperationException("A durable realtime steering admission is in progress.");
            var members = contextSet;
            if (members is not null)
            {
                items = CodexContextDelta.Filter(items, activeContext, members, out var tags);
                contextSet = tags;
                bytes = items.Sum(x => System.Text.Encoding.UTF8.GetByteCount(x.GetRawText()));
            }
            if (input.Count + items.Count > 128 || queuedBytes + bytes > 1_048_576)
                throw new ArgumentException("Pending steering exceeds its bound.");
            for (var i = 0; i < items.Count; i++)
            {
                var last = i == items.Count - 1;
                input.Enqueue(new(items[i].Clone(), clientUserMessageId, Retain: retain && last,
                    ContextSet: contextSet?[i], Origin: last ? origin ?? CodexNativeRealtimeOrigin.Unknown : null));
            }
            if (input.Count != 0) inputActivity?.TrySetResult(true);
            // Only admitted batches advance the FIFO comparison baseline.
            if (members is not null) activeContext = members.ToHashSet(StringComparer.Ordinal);
            queuedBytes += bytes;
        }
    }

    /// <summary>Changes the options used by the turn's next model requests.</summary>
    /// <param name="update">Produces the new options from the current ones.</param>
    /// <param name="initial">Options to start from when no update was made yet.</param>
    /// <returns><see langword="false"/> when the turn has already ended or been interrupted.</returns>
    public bool Update(Func<CodexResponseOptions, CodexResponseOptions> update, CodexResponseOptions initial)
    {
        lock (gate)
        {
            if (closed || interrupted) return false;
            next = update(next ?? initial);
            return true;
        }
    }

    internal void BindRealtimeAdmission(Func<CodexRealtimeHandoffRequest, CancellationToken, Task<CodexRealtimeHandoffAdmission>> admit)
    {
        lock (gate) realtimeAdmission = admit;
    }

    internal async Task<CodexRealtimeHandoffAdmission> SteerRealtimeAsync(CodexRealtimeHandoffRequest request,
        CancellationToken ct, Action? onAdmitted = null)
    {
        await realtimeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Func<CodexRealtimeHandoffRequest, CancellationToken, Task<CodexRealtimeHandoffAdmission>> admit;
            var item = new CodexRealtimeDelegationInput(request.ContextualInput, []).ToResponseItem();
            var frames = request.SessionId == videoSession ? request.Video : null;
            var bytes = checked(System.Text.Encoding.UTF8.GetByteCount(item.GetRawText()) + (frames?.EncodedBytes ?? 0));
            lock (gate)
            {
                if (closed || interrupted) throw new InvalidOperationException("Turn no longer accepts input.");
                if (input.Any(i => !i.Durable))
                    throw new InvalidOperationException("Ordinary pending steering must be captured before durable realtime steering.");
                if (input.Count >= 128 || bytes > 1_048_576 - queuedBytes)
                    throw new InvalidOperationException("Pending steering exceeds its bound.");
                admit = realtimeAdmission ?? throw new InvalidOperationException("This turn has no native durable steering executor.");
                reservingRealtime = true;
            }
            var receipt = await admit(request, ct).ConfigureAwait(false);
            lock (gate)
            {
                // The receipt remains durable if interruption wins before the next capture.
                if (receipt.Admitted && !closed && !interrupted)
                {
                    input.Enqueue(new(item, request.SubmissionId.ToString(), true, Video: frames, Origin: request.Origin));
                    inputActivity?.TrySetResult(true);
                    queuedBytes += bytes;
                }
            }
            // Publish the new feedback generation before capture can acquire realtimeGate.
            if (receipt.Admitted) onAdmitted?.Invoke();
            return receipt;
        }
        finally
        {
            lock (gate) reservingRealtime = false;
            realtimeGate.Release();
        }
    }

    internal async Task<CodexResponseOptions> CaptureAsync(CodexResponseOptions initial, List<JsonElement> history, CancellationToken ct)
    {
        await realtimeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = Capture(initial, history);
            if (captureRealtimeMode is not null) await captureRealtimeMode(history, ct).ConfigureAwait(false);
            // Capture the exact voice generation with the input, before a later steer can replace it.
            lock (gate) capturedOrigin = inputOrigin.ForTools;
            capturedRealtimeObserver = captureRealtimeObserver?.Invoke();
            return settings;
        }
        finally { realtimeGate.Release(); }
    }

    internal async Task<bool> TryFinishAsync(CancellationToken ct)
    {
        await realtimeGate.WaitAsync(ct).ConfigureAwait(false);
        try { return TryFinish(); }
        finally { realtimeGate.Release(); }
    }

    internal CodexResponseOptions Capture(CodexResponseOptions initial, List<JsonElement> history)
    {
        lock (gate)
        {
            Token.ThrowIfCancellationRequested();
            while (input.TryDequeue(out var item))
            {
                Annotate(true, history.Count, item.Item, item.Retain, item.ContextSet);
                history.Add(item.Item);
                if (item.Origin is { } origin) inputOrigin.Record(origin);
                if (item.Video is { } frames) video.Add((item.Item, frames));
                if (IsUser(item.Item)) clientIds.Add(item.ClientId);
            }
            if (inputActivity?.Task.IsCompleted == true) inputActivity = null;
            queuedBytes = 0;
            return next ?? initial;
        }
    }

    internal bool TryFinish()
    {
        lock (gate)
        {
            if (input.Count != 0 && !interrupted) return false;
            closed = true;
            return true;
        }
    }

    internal void Seal() { lock (gate) closed = true; }

    /// <summary>Stops the turn: no new tool starts, and the current request is cancelled once running tools finish.</summary>
    public void Interrupt()
    {
        bool cancel;
        lock (gate) { if (closed) return; interrupted = true; inputActivity?.TrySetResult(false); cancel = tools == 0; }
        if (cancel) Cancel();
    }

    internal async Task<T> ToolAsync<T>(Func<CancellationToken, Task<T>> callback, CancellationToken ct)
    {
        lock (gate)
        {
            if (closed || interrupted) throw new OperationCanceledException(Token);
            ct.ThrowIfCancellationRequested();
            tools++;
        }
        try { return await callback(ct).ConfigureAwait(false); }
        finally
        {
            bool cancel;
            lock (gate) { tools--; cancel = interrupted && tools == 0; }
            if (cancel) Cancel();
        }
    }

    private void Cancel()
    {
        lock (gate) { if (disposed) return; cancelers++; }
        try { lifetime.Cancel(); }
        finally
        {
            bool release;
            lock (gate) { cancelers--; release = closed && cancelers == 0 && !disposed; if (release) disposed = true; }
            if (release) lifetime.Dispose();
        }
    }
    /// <inheritdoc />
    public void Dispose()
    {
        bool release;
        lock (gate) { closed = true; inputActivity?.TrySetResult(false); release = cancelers == 0 && !disposed; if (release) disposed = true; }
        if (release) lifetime.Dispose();
    }
}
