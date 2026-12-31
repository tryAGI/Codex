using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

internal sealed class CodexPromptDeniedException() : CodexProtocolException("Native UserPromptSubmit hook stopped execution.");
internal sealed class CodexRealtimePromptRefusedException() : CodexProtocolException("Realtime prompt was not admitted.");


public sealed partial class CodexHookRuntime
{
    internal CodexAsyncHookQueue? PendingHooks => asyncQueue;
}

/// <summary>Host-owned binding for one native thread and one authority revision. Replace the
/// binding and queue together when execution authority changes. Never populated from RPC input.</summary>
public sealed class CodexThreadHooks : IAsyncDisposable
{
    private readonly CodexHookRuntime runtime;
    private readonly CodexHookConfiguration configuration;
    private readonly CodexAsyncHookScope scope;
    private readonly string cwd;
    private int started;

    /// <summary>Bind trusted declarations and the authorized execution environment.</summary>
    public CodexThreadHooks(CodexHookRuntime runtime, CodexHookConfiguration configuration,
        CodexAsyncHookScope scope, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.AuthorityRevision);
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        if (runtime.PendingHooks is { } queue && queue.Scope != scope)
            throw new UnauthorizedAccessException("Hook queue authority does not match the thread.");
        this.scope = scope;
        cwd = workingDirectory;
    }

    /// <summary>Trusted host environment used for declaration selection.</summary>
    public string? EnvironmentId { get; init; }
    /// <summary>Suppress external lifecycle hooks for host-internal subagents.</summary>
    public bool IsInternalSubagent { get; init; }
    /// <summary>Trusted spawned thread identity. Resume does not repeat SubagentStart.</summary>
    public CodexNamedAgentIdentity? SpawnedAgent { get; init; }
    /// <summary>Host-authorized transcript of the immediate spawning parent.</summary>
    public string? ParentTranscriptPath { get; init; }
    /// <summary>Independent schema and permission check for a proposed function input.</summary>
    public Func<CodexToolCall, CancellationToken, ValueTask<bool>>? Readmit { get; init; }
    /// <summary>Run the normal approval flow when a hook explicitly requests it.</summary>
    public Func<CodexToolCall, CancellationToken, ValueTask<bool>>? RequestPermission { get; init; }
    /// <summary>Explicitly identify MCP calls whose textual outputs the host permits hooks to change.</summary>
    public Func<CodexToolCall, bool>? AllowMcpOutputChange { get; init; }
    /// <summary>Receive settled asynchronous summaries without granting them execution authority.</summary>
    public Action<CodexAsyncHookCompletion>? ObserveCompletion { get; init; }

    // The exclusive binding owns the drained prefix until the thread journal admits it.
    private IReadOnlyList<CodexAsyncHookCompletion>? pendingPrompt;
    private readonly Lock lifecycle = new();
    private readonly TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int bindings;
    private string? lastTurn;
    private Task? shutdown;

    /// <summary>Host-authorized transcript path for SessionEnd, or null when unavailable.</summary>
    public string? TranscriptPath { get; init; }

    /// <summary>SessionEnd execution deadline. Defaults to one second with a three-second ceiling.</summary>
    public TimeSpan SessionEndTimeout { get; init; } = TimeSpan.FromSeconds(1);

    internal Turn Bind(CodexThreadDocument thread, Guid turnId)
    {
        if (thread.AccountId != scope.AccountId || thread.Id.ToString() != scope.ThreadId)
            throw new UnauthorizedAccessException("Hook binding belongs to another thread.");
        if (SpawnedAgent is { } agent && (IsInternalSubagent || agent.ThreadId != thread.Id ||
            agent.ParentThreadId is null || agent.ParentThreadId == thread.Id || agent.RootThreadId == Guid.Empty))
            throw new UnauthorizedAccessException("Invalid spawned hook identity.");
        if (SessionEndTimeout <= TimeSpan.Zero || SessionEndTimeout > TimeSpan.FromSeconds(3))
            throw new ArgumentOutOfRangeException(nameof(SessionEndTimeout));
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(shutdown is not null, this);
            if (bindings != 0)
                throw new InvalidOperationException("A hook session can bind only one active turn.");
            bindings++;
            return new(this, turnId.ToString(), thread.Turns.Length != 0, thread.ForkedFromId.HasValue);
        }
    }

    private void Release()
    {
        lock (lifecycle)
        {
            bindings--;
            if (bindings == 0 && shutdown is not null) idle.TrySetResult();
        }
    }

    /// <summary>Fence new turns, wait for admitted turns and run SessionEnd once. The caller
    /// must interrupt running turns before awaiting shutdown. Disposal owns the pending queue.</summary>
    public ValueTask DisposeAsync()
    {
        lock (lifecycle)
        {
            if (shutdown is not null) return new(shutdown);
            shutdown = CloseAsync();
            if (bindings == 0) idle.TrySetResult();
            return new(shutdown);
        }
    }

    private async Task CloseAsync()
    {
        await idle.Task.ConfigureAwait(false);
        var queue = runtime.PendingHooks;
        try
        {
            if (IsInternalSubagent || SpawnedAgent is not null || Volatile.Read(ref started) != 2 || lastTurn is null) return;
            using var limit = new CancellationTokenSource(SessionEndTimeout);
            var context = new CodexHookContext(scope.AccountId, scope.ConnectionId, scope.ThreadId, lastTurn,
                Guid.CreateVersion7().ToString(), "SessionEnd", cwd, EnvironmentId, null, null, IsInternalSubagent);
            var selected = configuration.Select(context, ["other"]);
            var payload = new JsonObject
            {
                ["session_id"] = scope.ThreadId, ["transcript_path"] = TranscriptPath,
                ["cwd"] = cwd, ["hook_event_name"] = "SessionEnd", ["reason"] = "other",
            };
            using var document = JsonDocument.Parse(payload.ToJsonString());
            await runtime.RunAsync(context, selected, document.RootElement,
                cancellationToken: limit.Token).ConfigureAwait(false);
            if (queue is not null) await queue.WaitForPendingAsync(limit.Token).ConfigureAwait(false);
        }
        finally
        {
            if (queue is not null)
            {
                try
                {
                    var pending = pendingPrompt;
                    pendingPrompt = null;
                    if (pending is not null)
                        foreach (var completion in pending) ObserveCompletion?.Invoke(completion);
                    foreach (var completion in queue.Drain(scope)) ObserveCompletion?.Invoke(completion);
                }
                finally { await queue.DisposeAsync().ConfigureAwait(false); }
            }
        }
    }

    internal sealed class Turn(CodexThreadHooks owner, string turnId, bool resume, bool forked) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0) owner.Release();
        }

        private readonly Lock contextGate = new();
        private readonly List<string> contexts = [];
        private int characters;
        private bool continuing;

        private void Add(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            lock (contextGate)
            {
                if (contexts.Count >= 128 || text.Length > 65536 - characters)
                    throw new CodexProtocolException("Hook context limit exceeded.");
                contexts.Add(text);
                characters += text.Length;
            }
        }

        private IReadOnlyList<CodexAsyncHookCompletion>? admittedPrompt;

        internal JsonElement[] CapturePromptContext()
        {
            if (owner.runtime.PendingHooks is not { } queue || owner.IsInternalSubagent) return [];
            var batch = owner.pendingPrompt ??= queue.DrainContext(owner.scope, 128, 65536);
            var messages = new List<JsonElement>();
            var size = 0;
            foreach (var completion in batch)
            {
                foreach (var text in completion.AdditionalContexts)
                {
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    if (messages.Count >= 128 || text.Length > 65536 - size)
                        throw new CodexProtocolException("Hook prompt context limit exceeded.");
                    size += text.Length;
                    var part = new JsonObject { ["type"] = "input_text", ["text"] = text };
                    var provenance = new JsonObject { ["type"] = "harness", ["hook"] = true };
                    var metadata = new JsonObject { ["provenance"] = provenance };
                    var message = new JsonObject
                    {
                        ["type"] = "message", ["role"] = "developer", ["content"] = new JsonArray(part),
                        ["internal_chat_message_metadata_passthrough"] = new JsonObject
                        {
                            ["content_item_kinds"] = new JsonArray(JsonValue.Create("hooks.additional_context")),
                            ["content_item_metadata"] = new JsonArray(metadata),
                        },
                    };
                    using var doc = JsonDocument.Parse(message.ToJsonString());
                    messages.Add(doc.RootElement.Clone());
                }
            }
            return messages.ToArray();
        }

        internal void AdmitPromptContext()
        {
            admittedPrompt = owner.pendingPrompt;
            owner.pendingPrompt = null;
        }

        private void Drain()
        {
            if (owner.runtime.PendingHooks is not { } queue) return;
            foreach (var completion in queue.DrainContext(owner.scope, 128 - contexts.Count, 65536 - characters))
            {
                owner.ObserveCompletion?.Invoke(completion);
                // The queue already enforces account, connection, thread and authority.
                // A late completion may contribute text to the next step, never control effects.
                foreach (var text in completion.AdditionalContexts) Add(text);
            }
        }

        private async Task<CodexHookOutcome> InvokeAsync(string name, JsonObject payload,
            CancellationToken ct, CodexToolCall? call = null, string? source = null, bool realtime = false)
        {
            ct.ThrowIfCancellationRequested();
            var scope = owner.scope;
            var context = new CodexHookContext(scope.AccountId, scope.ConnectionId, scope.ThreadId,
                name == "SessionStart" ? null : turnId, Guid.CreateVersion7().ToString(), name,
                owner.cwd, owner.EnvironmentId, call?.Name, call?.Id, owner.IsInternalSubagent);
            var selected = owner.configuration.Select(context, source is null ? null : [source]);
            payload["hook_event_name"] = name;
            payload["session_id"] = owner.SpawnedAgent?.RootThreadId.ToString() ?? scope.ThreadId;
            payload["transcript_path"] = owner.TranscriptPath;
            if (owner.SpawnedAgent is { } agent)
            {
                payload["agent_id"] = scope.ThreadId;
                payload["agent_type"] = agent.Role ?? "default";
                if (name == "SubagentStop")
                {
                    payload["transcript_path"] = owner.ParentTranscriptPath;
                    payload["agent_transcript_path"] = owner.TranscriptPath;
                }
            }
            payload["cwd"] = owner.cwd;
            if (context.TurnId is not null) payload["turn_id"] = turnId;
            if (call is not null)
            {
                payload["tool_name"] = call.Name;
                payload["tool_use_id"] = call.Id;
                payload["tool_input"] = call.Kind == CodexToolCallKind.Function
                    ? JsonNode.Parse(call.Input) : JsonValue.Create(call.Input);
            }
            using var document = JsonDocument.Parse(payload.ToJsonString());
            ValueTask<bool> Check(CodexHookContext _, JsonElement input, CancellationToken token) =>
                call is { Kind: CodexToolCallKind.Function } && owner.Readmit is { } readmit
                    ? readmit(call with { Input = input.GetRawText() }, token) : ValueTask.FromResult(false);
            var result = await owner.runtime.RunAsync(context, selected, document.RootElement, Check, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!result.CanProceed && realtime && name == "UserPromptSubmit") throw new CodexPromptDeniedException();
            if (!result.CanProceed) throw new CodexProtocolException($"Native {name} hook stopped execution.");
            foreach (var text in result.AdditionalContexts) Add(text);
            return result;
        }

        internal bool HasPromptHooks => owner.configuration.Entries.Any(entry =>
            entry.Enabled && entry.Error is null && entry.Definition.EventName == "UserPromptSubmit" &&
            (entry.Definition.EnvironmentId is null || entry.Definition.EnvironmentId == owner.EnvironmentId));

        internal bool HasCompactionHooks => !owner.IsInternalSubagent &&
            owner.configuration.Entries.Any(entry => entry.Enabled && entry.Error is null &&
                entry.Definition.EventName is "PreCompact" or "PostCompact" &&
                (entry.Definition.EnvironmentId is null || entry.Definition.EnvironmentId == owner.EnvironmentId));

        internal async Task CompactAsync(string model, bool before, CancellationToken ct)
        {
            await InvokeAsync(before ? "PreCompact" : "PostCompact", new()
            {
                ["model"] = model, ["trigger"] = "auto", ["transcript_path"] = owner.TranscriptPath,
            }, ct, source: "auto").ConfigureAwait(false);
            Drain();
        }

        internal async Task StartAsync(CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref owner.started, 1, 0) == 0)
            {
                var source = resume ? "resume" : forked ? "fork" : "startup";
                try
                {
                    if (owner.SpawnedAgent is { } child)
                    {
                        if (!resume)
                            await InvokeAsync("SubagentStart", new(), ct, source: child.Role ?? "default").ConfigureAwait(false);
                    }
                    else if (!owner.IsInternalSubagent)
                        await InvokeAsync("SessionStart", new() { ["source"] = source }, ct, source: source).ConfigureAwait(false);
                    Volatile.Write(ref owner.started, 2);
                }
                catch
                {
                    Volatile.Write(ref owner.started, -1);
                    throw;
                }
            }
            if (Volatile.Read(ref owner.started) != 2)
                throw new CodexProtocolException("Hook session startup did not complete.");
            lock (owner.lifecycle) owner.lastTurn = turnId;
            Drain();
        }

        internal async Task BeginAsync(IReadOnlyList<JsonElement> input, CancellationToken ct, bool realtime = false)
        {
            if (admittedPrompt is { } settled)
            {
                admittedPrompt = null;
                foreach (var completion in settled) owner.ObserveCompletion?.Invoke(completion);
            }
            await StartAsync(ct).ConfigureAwait(false);
            // Startup history deliberately omits prior delegation envelopes. The current
            // handoff is one trusted, freshly prepared user item and must reach policy.
            string[] parts;
            if (realtime)
            {
                if (input.Count != 1 || input[0].ValueKind != JsonValueKind.Object ||
                    !input[0].TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String ||
                    role.GetString() != "user" || !input[0].TryGetProperty("content", out var content) ||
                    content.ValueKind != JsonValueKind.String || content.GetString() is not { Length: > 0 } prompt)
                    throw new CodexPromptDeniedException();
                parts = [prompt];
            }
            else
            {
                parts = CodexRealtimeStartupContext.ConversationMessages(input)
                    .Where(message => message.Role == "user").Select(message => message.Text).ToArray();
            }
            if (parts.Length > 0)
                await InvokeAsync("UserPromptSubmit", new() { ["prompt"] = string.Join("\n", parts) }, ct, realtime: realtime).ConfigureAwait(false);
        }

        internal async Task<CodexResponseOptions> BeforeAsync(CodexResponseOptions options, CancellationToken ct)
        {
            Drain();
            await InvokeAsync("PreModelRequest", new() { ["model"] = options.Model }, ct).ConfigureAwait(false);
            lock (contextGate)
            {
                return contexts.Count == 0 ? options : options with
                {
                    Instructions = options.Instructions + "\n\n" + string.Join("\n\n", contexts),
                };
            }
        }

        internal async Task AfterAsync(string model, CancellationToken ct)
        {
            await InvokeAsync("PostModelRequest", new() { ["model"] = model }, ct).ConfigureAwait(false);
            Drain();
        }

        internal async Task<bool> ContinueAsync(IEnumerable<JsonElement> items, CancellationToken ct)
        {
            if (owner.IsInternalSubagent) return false;
            var child = owner.SpawnedAgent;
            var last = CodexRealtimeStartupContext.ConversationMessages(items)
                .Where(item => item.Role == "assistant").Select(item => item.Text).LastOrDefault();
            var stop = await InvokeAsync(child is null ? "Stop" : "SubagentStop", new()
            {
                ["stop_hook_active"] = continuing, ["last_assistant_message"] = last,
            }, ct, source: child is null ? null : child.Role ?? "default").ConfigureAwait(false);
            Drain();
            if (!stop.RequireMoreWork) return false;
            if (stop.Reason is { } reason) Add(reason);
            continuing = true;
            return true;
        }

        internal async Task InterruptAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await InvokeAsync("Interrupt", new(), timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }

        internal async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call,
            Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute, CancellationToken ct)
        {
            var before = await InvokeAsync("PreToolUse", new(), ct, call).ConfigureAwait(false);
            if (before.UpdatedInput is { } input) call = call with { Input = input.GetRawText() };
            if (before.PermissionAdvice == "ask")
            {
                await InvokeAsync("PermissionRequest", new(), ct, call).ConfigureAwait(false);
                if (owner.RequestPermission is not { } approve || !await approve(call, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("Hook requested permission and the host did not grant it.");
            }
            ct.ThrowIfCancellationRequested();
            return await execute(call, ct).ConfigureAwait(false);
        }

        internal async Task<CodexToolOutput> AfterToolAsync(CodexToolCall call,
            CodexToolOutput result, bool allowReplacement, CancellationToken ct)
        {
            var after = await InvokeAsync("PostToolUse", new() { ["tool_response"] = result.Text }, ct, call).ConfigureAwait(false);
            if (after.UpdatedMcpToolOutput is not { } replacement) return result;
            if (!allowReplacement || owner.AllowMcpOutputChange?.Invoke(call) != true)
                throw new UnauthorizedAccessException("Host rejected the MCP output replacement.");
            return result with { Text = replacement.GetRawText() };
        }
    }
}
