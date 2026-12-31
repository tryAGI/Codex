using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>A function call the model asked the host to execute.</summary>
/// <param name="Id">Provider call ID.</param>
/// <param name="Name">Function name.</param>
/// <param name="ArgumentsJson">Arguments as a JSON object encoded as text.</param>
public sealed record CodexFunctionCall(string Id, string Name, string ArgumentsJson)
{
    /// <summary>Tool namespace, when the function was advertised inside one.</summary>
    public string? Namespace { get; init; }
}
/// <summary>Outcome of an agent run.</summary>
/// <param name="Text">Final assistant text.</param>
/// <param name="History">Every output item of the run, including encrypted reasoning. Append it to the next turn's history.</param>
/// <param name="Requests">Model requests made.</param>
/// <param name="ToolCalls">Tool calls executed.</param>
public sealed record CodexAgentResult(string Text, IReadOnlyList<JsonElement> History, int Requests, int ToolCalls)
{
    /// <summary>Untrusted reference metadata separated from the final assistant text.</summary>
    public CodexMemoryCitation? MemoryCitation { get; init; }
    /// <summary>The run ended from a known tool result or native terminal policy without a final model request.</summary>
    public bool CompletedDirectly { get; init; }
    internal string? DirectNarrationCallId { get; init; }
    /// <summary>The exact host-confirmed terminal action call ID, or null for other completion modes.</summary>
    public string? TerminalActionCallId { get; init; }
    /// <summary>Call IDs fenced against replay, including validated calls skipped after a confirmed terminal effect.</summary>
    public IReadOnlyList<string> ExecutedCallIds { get; init; } = [];
}

/// <summary>Bounded native reasoning/tool loop. The host retains responsibility for tool authorization and durable action deduplication.</summary>
public sealed class CodexAgent(CodexClient client)
{
    internal CodexToolDiscovery? NativeDiscovery { get; init; }
    internal CodexThreadHooks.Turn? TurnHooks { get; init; }

    // The native journal may project compacted history and append newly captured
    // world-state fragments; it must never rewrite the original history or call fence.
    internal Func<CodexResponseOptions, List<JsonElement>, CancellationToken, Task<IReadOnlyList<JsonElement>>>? PrepareNativeHistory { get; init; }
    internal Action<CodexResponseOptions, IReadOnlyList<JsonElement>, CodexResponseEvent>? ObserveNativeCompletion { get; init; }
    internal Func<CodexResponseOptions, CancellationToken, Task<CodexNativeRequestPlan>>? PrepareNativeRequest { get; init; }
    internal Func<bool>? BeginNativeTerminalToolBatch { get; init; }
    internal Func<string>? NativeTerminalSummary { get; init; }

    /// <summary>Runs one turn with flat function tools until the model answers without calling one.</summary>
    /// <param name="options">Model, instructions and advertised tools.</param>
    /// <param name="history">Conversation items so far, including the new user message.</param>
    /// <param name="execute">Executes one authorized function call and returns its text output.</param>
    /// <param name="maximumRequests">Upper bound on model requests in this run.</param>
    /// <param name="observe">Receives every raw Responses event.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <param name="observeDiagnostics">Receives timing and size metadata, never content.</param>
    /// <param name="completeAfterSingleTool">Returns final text to finish right after one tool call, or <see langword="null"/> to continue.</param>
    /// <param name="previouslyExecutedCallIds">Call IDs already executed by an earlier attempt; they are never executed again.</param>
    /// <exception cref="CodexAgentRequestLimitException">The run used <paramref name="maximumRequests"/> without finishing.</exception>
    public async Task<CodexAgentResult> RunAsync(CodexResponseOptions options, IReadOnlyList<JsonElement> history,
        Func<CodexFunctionCall, CancellationToken, Task<string>> execute,
        int maximumRequests = 8, Action<CodexResponseEvent>? observe = null, CancellationToken cancellationToken = default,
        Action<CodexResponseDiagnostic>? observeDiagnostics = null,
        Func<CodexFunctionCall, string, string?>? completeAfterSingleTool = null,
        IReadOnlyCollection<string>? previouslyExecutedCallIds = null)
        => await RunWithRichResultsAsync(options, history, async (call, ct) =>
            new CodexToolOutput(await execute(call, ct).ConfigureAwait(false)), maximumRequests, observe,
            cancellationToken, observeDiagnostics, completeAfterSingleTool,
            previouslyExecutedCallIds: previouslyExecutedCallIds).ConfigureAwait(false);

    /// <summary>Rich results preserve pixels. Parallel execution additionally requires explicit host classification;
    /// unclassified calls remain serial barriers, regardless of the model's parallel_tool_calls setting.</summary>
    public async Task<CodexAgentResult> RunWithRichResultsAsync(CodexResponseOptions options, IReadOnlyList<JsonElement> history,
        Func<CodexFunctionCall, CancellationToken, Task<CodexToolOutput>> execute,
        int maximumRequests = 8, Action<CodexResponseEvent>? observe = null, CancellationToken cancellationToken = default,
        Action<CodexResponseDiagnostic>? observeDiagnostics = null,
        Func<CodexFunctionCall, string, string?>? completeAfterSingleTool = null,
        Func<CodexFunctionCall, bool>? canExecuteConcurrently = null,
        IReadOnlyCollection<string>? previouslyExecutedCallIds = null,
        bool allowSilentCompletion = false,
        Func<CodexResponseEvent, CancellationToken, Task>? observeAsync = null,
        Func<JsonElement, CancellationToken, Task>? observeValidatedItem = null,
        Func<CodexFunctionCall, string, bool>? completeAfterConfirmedAction = null,
        Func<CodexFunctionCall, string, CancellationToken, Task>? observeSkippedAction = null)
        => await RunToolsAsync(options, history, (call, ct) => execute(call.Function(), ct), maximumRequests,
            observe, cancellationToken, observeDiagnostics,
            completeAfterSingleTool is null ? null : (call, text) => completeAfterSingleTool(call.Function(), text),
            canExecuteConcurrently is null ? null : call => canExecuteConcurrently(call.Function()),
            previouslyExecutedCallIds, allowCustom: false, allowSilentCompletion, observeAsync, observeValidatedItem,
            completeAfterConfirmedAction: completeAfterConfirmedAction is null ? null : (call, output) => completeAfterConfirmedAction(call.Function(), output),
            observeSkippedAction: observeSkippedAction is null ? null : (call, output, ct) => observeSkippedAction(call.Function(), output, ct)).ConfigureAwait(false);

    /// <summary>Executes advertised function and custom tools with explicit type/namespace identity.
    /// Freeform input remains data; the caller supplies authorization and a durable dispatch ledger.</summary>
    public Task<CodexAgentResult> RunWithToolsAsync(CodexResponseOptions options, IReadOnlyList<JsonElement> history,
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute,
        int maximumRequests = 8, Action<CodexResponseEvent>? observe = null, CancellationToken cancellationToken = default,
        Action<CodexResponseDiagnostic>? observeDiagnostics = null,
        Func<CodexToolCall, string, string?>? completeAfterSingleTool = null,
        Func<CodexToolCall, bool>? canExecuteConcurrently = null,
        IReadOnlyCollection<string>? previouslyExecutedCallIds = null,
        bool allowSilentCompletion = false,
        Func<CodexResponseEvent, CancellationToken, Task>? observeAsync = null)
        => RunToolsAsync(options, history, execute, maximumRequests, observe, cancellationToken, observeDiagnostics,
            completeAfterSingleTool, canExecuteConcurrently, previouslyExecutedCallIds, allowCustom: true, allowSilentCompletion,
            observeAsync: observeAsync);

    /// <summary>Persists reconciled output items before tools execute. This overload preserves the
    /// original API and also supports custom tools; streamed previews are never passed as validated items.</summary>
    public Task<CodexAgentResult> RunWithToolsAsync(CodexResponseOptions options, IReadOnlyList<JsonElement> history,
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute,
        Func<JsonElement, CancellationToken, Task> observeValidatedItem,
        int maximumRequests = 8, Action<CodexResponseEvent>? observe = null, CancellationToken cancellationToken = default,
        Action<CodexResponseDiagnostic>? observeDiagnostics = null,
        Func<CodexToolCall, string, string?>? completeAfterSingleTool = null,
        Func<CodexToolCall, bool>? canExecuteConcurrently = null,
        IReadOnlyCollection<string>? previouslyExecutedCallIds = null, bool allowSilentCompletion = false,
        CodexAgentControl? control = null,
        Func<CodexResponseEvent, CancellationToken, Task>? observeAsync = null)
        => RunToolsAsync(options, history, execute, maximumRequests, observe, cancellationToken, observeDiagnostics,
            completeAfterSingleTool, canExecuteConcurrently, previouslyExecutedCallIds, allowCustom: true,
            allowSilentCompletion, observeAsync: observeAsync, observeValidatedItem: observeValidatedItem, control: control);

    /// <summary>Search a host registry and advertise discoveries for the next request only.
    /// Supply a durable, thread-scoped journal and enforce authorization separately in execute.
    /// Queries are bounded to 4096 characters and at most 128 results per search.</summary>
    public Task<CodexAgentResult> RunWithToolSearchAsync(CodexResponseOptions options,
        IReadOnlyList<JsonElement> history, CodexToolRegistry registry, ICodexToolDiscoveryJournal journal,
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute, int maximumRequests = 8,
        IReadOnlyCollection<string>? previouslyExecutedCallIds = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(execute);
        if (options.Tools.Count != 0)
            throw new ArgumentException("Supply all tools through the registry.", nameof(options));
        return RunToolsAsync(options, history, execute, maximumRequests, null, cancellationToken,
            null, null, null, previouslyExecutedCallIds, allowCustom: true, discovery: new(registry, journal));
    }

    private async Task<CodexAgentResult> RunToolsAsync(CodexResponseOptions options, IReadOnlyList<JsonElement> history,
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute, int maximumRequests,
        Action<CodexResponseEvent>? observe, CancellationToken cancellationToken,
        Action<CodexResponseDiagnostic>? observeDiagnostics,
        Func<CodexToolCall, string, string?>? completeAfterSingleTool,
        Func<CodexToolCall, bool>? canExecuteConcurrently,
        IReadOnlyCollection<string>? previouslyExecutedCallIds, bool allowCustom, bool allowSilentCompletion = false,
        Func<CodexResponseEvent, CancellationToken, Task>? observeAsync = null,
        Func<JsonElement, CancellationToken, Task>? observeValidatedItem = null,
        CodexAgentControl? control = null,
        Func<CodexToolCall, string, bool>? completeAfterConfirmedAction = null,
        Func<CodexToolCall, string, CancellationToken, Task>? observeSkippedAction = null,
        CodexToolDiscovery? discovery = null)
    {
        if (maximumRequests is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(maximumRequests));
        if (options.MaximumConcurrentTools is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(options.MaximumConcurrentTools));
        var input = history.Select(x => x.Clone()).ToList();
        discovery ??= NativeDiscovery;
        if (discovery is null && input.Any(item => CodexRealtimeProtocol.Text(item, "type") is
            "tool_search_call" or "tool_search_output"))
            throw new CodexProtocolException("Tool discovery history requires a matching receipt journal.");
        var seen = ExecutedIds(history, previouslyExecutedCallIds);
        var calls = 0;
        if (discovery is not null)
            options = options with { Tools = await discovery.RestoreAsync(input, cancellationToken).ConfigureAwait(false) };
        var advertised = CodexToolCalls.Advertised(options.Tools, allowCustom);
        CodexAgentResult FinishLocally(string text, int requests)
        {
            using var answer = JsonDocument.Parse(new JsonObject { ["role"] = "assistant", ["content"] = text }.ToJsonString());
            input.Add(answer.RootElement.Clone());
            return new(text, input, requests, calls) { CompletedDirectly = true, ExecutedCallIds = seen.Order(StringComparer.Ordinal).ToArray() };
        }
        for (var request = 1; request <= maximumRequests; request++)
        {
            if (control is not null) options = await control.CaptureAsync(options, input, cancellationToken).ConfigureAwait(false);
            var requestOrigin = control?.CapturedOrigin ?? CodexNativeRealtimeOrigin.Unknown;
            var requestOptions = request == 1 ? options : options with { RequiredFirstFunction = null };
            var terminalRequest = false;
            if (PrepareNativeRequest is not null)
            {
                var plan = await PrepareNativeRequest(requestOptions, cancellationToken).ConfigureAwait(false);
                if (plan.LocalCompletion is { } local)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (control is not null && !await control.TryFinishAsync(cancellationToken).ConfigureAwait(false))
                        throw new CodexAgentRequestLimitException(maximumRequests, calls);
                    return FinishLocally(local, request - 1);
                }
                requestOptions = plan.Options;
                terminalRequest = plan.TerminalRequest;
            }
            if (TurnHooks is not null)
                requestOptions = await TurnHooks.BeforeAsync(requestOptions, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<JsonElement>? completedOutput = null;
            bool? endTurn = null;
            CodexResponseDiagnostic? requestDiagnostic = null;
            var wireHistory = PrepareNativeHistory is null ? input :
                await PrepareNativeHistory(requestOptions, input, cancellationToken).ConfigureAwait(false);
            if (control is not null) wireHistory = control.TakeVideoInput(requestOptions, wireHistory);
            await foreach (var item in client.StreamResponseAsync(requestOptions, wireHistory, cancellationToken,
                observeDiagnostics is null ? null : point =>
                {
                    requestDiagnostic = point with { RequestNumber = request };
                    observeDiagnostics(requestDiagnostic);
                }).ConfigureAwait(false))
            {
                observe?.Invoke(item);
                if (observeAsync is not null) await observeAsync(item, cancellationToken).ConfigureAwait(false);
                if (item.CompletedOutput is not null)
                {
                    completedOutput = item.CompletedOutput;
                    endTurn = item.Interrupted ? null : item.EndTurn;
                    ObserveNativeCompletion?.Invoke(requestOptions, wireHistory, item);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var items = completedOutput ?? throw new CodexProtocolException("Completed response has no validated output.");
            if (TurnHooks is not null)
                await TurnHooks.AfterAsync(requestOptions.Model, cancellationToken).ConfigureAwait(false);
            var functions = items.Where(x => CodexRealtimeProtocol.Text(x, "type") is "function_call" or "custom_tool_call").ToArray();
            var searches = items.Where(x => CodexRealtimeProtocol.Text(x, "type") == "tool_search_call").ToArray();
            if (searches.Length != 0 && (discovery is null || terminalRequest || requestOptions.RequiredFirstFunction is not null ||
                !requestOptions.Tools.Any(tool => CodexRealtimeProtocol.Text(tool, "type") == "tool_search" &&
                    CodexRealtimeProtocol.Text(tool, "execution") == "client")))
                throw new CodexProtocolException("Tool search is unavailable for this request.");
            if (requestOptions.RequiredFirstFunction is { } required &&
                (functions.Length != 1 || CodexRealtimeProtocol.Text(functions[0], "type") != "function_call" ||
                 CodexRealtimeProtocol.Text(functions[0], "name") != required ||
                 CodexRealtimeProtocol.Text(functions[0], "namespace") is not null ||
                 items.Any(item => CodexRealtimeProtocol.Text(item, "type") == "message")))
                throw new CodexProtocolException("Response omitted the exclusive required first function; no action was executed.");
            // Streamed previews are observations. Completion is released only after the whole
            // terminal output reconciles with streamed items; a conflict never completes a preview.
            if (functions.Length + searches.Length > 16) throw new CodexProtocolException("Response exceeded the tool call limit.");
            if (searches.Length != 0)
            {
                var batchIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in searches.Concat(functions))
                {
                    if (CodexRealtimeProtocol.Text(item, "call_id") is not { } id || seen.Contains(id) || !batchIds.Add(id))
                        throw new CodexProtocolException("Repeated discovery or tool identity in response.");
                }
            }
            if (observeValidatedItem is not null)
                foreach (var item in items) await observeValidatedItem(item, cancellationToken).ConfigureAwait(false);
            // Preserve reasoning encrypted_content and complete message/tool items for the next request.
            input.AddRange(items);
            if (functions.Length == 0)
            {
                if (searches.Length != 0 && request == maximumRequests)
                    throw new CodexAgentRequestLimitException(maximumRequests, calls);
                if (discovery is not null && (searches.Length != 0 || endTurn == false))
                {
                    options = options with { Tools = await discovery.CommitAsync(searches, seen, input, cancellationToken).ConfigureAwait(false) };
                    advertised = CodexToolCalls.Advertised(options.Tools, allowCustom);
                    if (searches.Length != 0) continue;
                }
                // A validated non-final response requests another bounded inference step.
                // An interrupted or ambiguous dispatch never authorizes a replay.
                if (endTurn == false)
                {
                    if (request == maximumRequests) throw new CodexAgentRequestLimitException(maximumRequests, calls);
                    continue;
                }
                if (TurnHooks is not null && await TurnHooks.ContinueAsync(items, cancellationToken).ConfigureAwait(false))
                {
                    if (request == maximumRequests || terminalRequest)
                        throw new CodexAgentRequestLimitException(maximumRequests, calls);
                    continue;
                }
                if (control is not null && !await control.TryFinishAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (request == maximumRequests) throw new CodexAgentRequestLimitException(maximumRequests, calls);
                    continue;
                }
                var text = new List<string>();
                var citations = new List<CodexMemoryCitation>();
                foreach (var item in items.Where(x => CodexRealtimeProtocol.Text(x, "type") == "message"))
                {
                    if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                        continue;
                    var message = string.Concat(content.EnumerateArray()
                        .Where(x => CodexRealtimeProtocol.Text(x, "type") == "output_text")
                        .Select(x => CodexRealtimeProtocol.Text(x, "text") ?? ""));
                    if (CodexMemoryCitation.Extract(message, out var visible) is { } citation)
                        citations.Add(citation);
                    text.Add(visible);
                }
                var answer = string.Concat(text);
                // A live host may accept model-decided silence after a validated terminal response.
                // Stream, item and tool validation above still applies; no incomplete reply is accepted.
                if (string.IsNullOrWhiteSpace(answer) && terminalRequest)
                    return FinishLocally(NativeTerminalSummary!(), request);
                if (string.IsNullOrWhiteSpace(answer) && !allowSilentCompletion)
                    throw new CodexProtocolException("Completed agent response has no text or tool calls.");
                return new(answer, input, request, calls)
                {
                    ExecutedCallIds = seen.Order(StringComparer.Ordinal).ToArray(),
                    MemoryCitation = citations.Count == 0 ? null : new(
                        citations.SelectMany(c => c.Entries).ToArray(),
                        citations.SelectMany(c => c.RolloutIds).Distinct(StringComparer.Ordinal).ToArray()),
                };
            }
            var terminalBatch = request == maximumRequests && BeginNativeTerminalToolBatch?.Invoke() == true;
            if (request == maximumRequests && !terminalBatch)
                throw new CodexAgentRequestLimitException(maximumRequests, calls);
            var requestAdvertised = CodexToolCalls.Advertised(requestOptions.Tools, allowCustom);
            var validated = new List<CodexToolCall>(functions.Length);
            foreach (var function in functions)
            {
                var call = CodexToolCalls.Validate(function, advertised, allowCustom);
                if (!requestAdvertised.TryGetValue((CodexToolCalls.NormalizeNamespace(call.Namespace), call.Name), out var kind) || kind != call.Kind)
                    throw new CodexProtocolException("Tool was not advertised for this exact request.");
                if (!seen.Add(call.Id)) throw new CodexProtocolException("Repeated tool call ID; refusing to replay an action.");
                if (seen.Count > 65536) throw new CodexProtocolException("Executed call IDs exceeded the bound.");
                validated.Add(call with { NativeOrigin = requestOrigin });
            }
            // Validate every call against the old visibility before committing the next step.
            List<JsonElement>? searchOutputs = null;
            if (discovery is not null)
            {
                searchOutputs = [];
                options = options with { Tools = await discovery.CommitAsync(searches, seen, searchOutputs, cancellationToken).ConfigureAwait(false) };
                advertised = CodexToolCalls.Advertised(options.Tools, allowCustom);
            }
            var outputs = new CodexToolOutput[validated.Count];
            // Classify the entire batch before execution. A model cannot authorize concurrent effects.
            var parallel = validated.Select(call => options.ParallelToolCalls && canExecuteConcurrently?.Invoke(call) == true).ToArray();
            async Task ExecuteAt(int index)
            {
                var call = validated[index];
                cancellationToken.ThrowIfCancellationRequested();
                using var activity = CodexClient.ActivitySource.StartActivity("codex.tool.execute");
                activity?.SetTag("tool.name", call.Name); activity?.SetTag("tool.call_id", call.Id);
                activity?.SetTag("tool.kind", call.Kind.ToString()); activity?.SetTag("tool.namespace", call.Namespace);
                var toolStarted = Stopwatch.GetTimestamp();
                void MarkTool(string phase, bool terminal)
                {
                    if (requestDiagnostic is null) return;
                    (observeDiagnostics ?? throw new InvalidDataException("Required data was null."))(requestDiagnostic with
                    {
                        Phase = phase,
                        ElapsedMilliseconds = Stopwatch.GetElapsedTime(requestDiagnostic.StartedTimestamp).TotalMilliseconds,
                        FunctionId = SafeMetadata(call.Id), ToolName = SafeMetadata(call.Name),
                        ToolNamespace = SafeMetadata(call.Namespace),
                        OutputKind = call.Kind == CodexToolCallKind.Custom ? "custom_tool_call" : "function_call",
                        OutputIndex = null, ArgumentCharacters = call.Input.Length, ParallelDispatch = parallel[index],
                        ToolDurationMilliseconds = terminal ? Stopwatch.GetElapsedTime(toolStarted).TotalMilliseconds : null,
                        // Usage belongs exclusively to response.completed, never to copied tool events.
                        InputTokens = null, CachedInputTokens = null, OutputTokens = null, ReasoningTokens = null,
                    });
                }
                MarkTool("tool.started", false);
                try { outputs[index] = await execute(call, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                { MarkTool("tool.cancelled", true); throw; }
                catch { MarkTool("tool.failed", true); throw; }
                MarkTool("tool.completed", true);
            }
            int? terminalActionIndex = null;
            var executedCount = 0;
            for (var index = 0; index < validated.Count;)
            {
                if (!parallel[index])
                {
                    await ExecuteAt(index).ConfigureAwait(false);
                    executedCount++;
                    // Only an explicitly host-confirmed serial action can terminate the batch.
                    if (completeAfterConfirmedAction?.Invoke(validated[index], outputs[index].Text) == true)
                    {
                        terminalActionIndex = index;
                        break;
                    }
                    index++;
                    continue;
                }
                var pending = new List<Task>();
                do { pending.Add(ExecuteAt(index++)); }
                while (index < validated.Count && parallel[index] && pending.Count < options.MaximumConcurrentTools);
                // Await all in-flight calls even on failure. Never retry a partially completed batch.
                await Task.WhenAll(pending).ConfigureAwait(false);
                executedCount += pending.Count;
            }
            if (terminalActionIndex is { } terminal)
            {
                const string skipped = """{"ok":false,"status":"not_executed","code":"prior_confirmed_terminal_action"}""";
                for (var index = terminal + 1; index < validated.Count; index++)
                {
                    outputs[index] = new CodexToolOutput(skipped);
                    if (observeSkippedAction is not null)
                        await observeSkippedAction(validated[index], skipped, cancellationToken).ConfigureAwait(false);
                }
            }
            for (var index = 0; index < validated.Count; index++)
            {
                using var toolOutput = JsonDocument.Parse(new JsonObject { ["type"] = validated[index].Kind == CodexToolCallKind.Custom ? "custom_tool_call_output" : "function_call_output",
                    ["call_id"] = validated[index].Id, ["output"] = outputs[index].Content() }.ToJsonString());
                input.Add(toolOutput.RootElement.Clone());
            }
            if (searchOutputs is not null) input.AddRange(searchOutputs);
            calls += executedCount;
            cancellationToken.ThrowIfCancellationRequested();
            if (terminalActionIndex is { } finished)
            {
                if (control is not null && !await control.TryFinishAsync(cancellationToken).ConfigureAwait(false))
                    throw new CodexAgentRequestLimitException(maximumRequests, calls);
                return new("", input, request, calls)
                {
                    CompletedDirectly = true,
                    TerminalActionCallId = validated[finished].Id,
                    ExecutedCallIds = seen.Order(StringComparer.Ordinal).ToArray()
                };
            }
            if (terminalBatch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (control is not null && !await control.TryFinishAsync(cancellationToken).ConfigureAwait(false))
                    throw new CodexAgentRequestLimitException(maximumRequests, calls);
                return FinishLocally(NativeTerminalSummary!(), request);
            }
            // Hinted narration is limited to a single known result without model text.
            // Unlike a confirmed terminal action, a hint cannot cut a batch short.
            cancellationToken.ThrowIfCancellationRequested();
            if (validated.Count == 1 && outputs[0].Images.Count == 0 && !items.Any(x => CodexRealtimeProtocol.Text(x, "type") == "message") &&
                completeAfterSingleTool?.Invoke(validated[0], outputs[0].Text) is { Length: <= 4096 } direct &&
                (direct.Length == 0 ? allowSilentCompletion : !string.IsNullOrWhiteSpace(direct)) &&
                (control is null || await control.TryFinishAsync(cancellationToken).ConfigureAwait(false)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (direct.Length > 0)
                {
                    using var answer = JsonDocument.Parse(new JsonObject { ["role"] = "assistant", ["content"] = direct }.ToJsonString());
                    input.Add(answer.RootElement.Clone());
                }
                return new(direct, input, request, calls) { CompletedDirectly = true, DirectNarrationCallId = validated[0].Id, ExecutedCallIds = seen.Order(StringComparer.Ordinal).ToArray() };
            }
        }
        throw new CodexProtocolException("Native agent reached its bounded request limit.");
    }

    private static string? SafeMetadata(string? value) => value is { Length: > 0 and <= 256 } && !value.Any(char.IsControl) ? value : null;

    internal static HashSet<string> ExecutedIds(IReadOnlyList<JsonElement> history, IReadOnlyCollection<string>? previous)
    {
        if (previous is null && history.Any(item => CodexRealtimeProtocol.Text(item, "type") is "compaction" or "compaction_summary"))
            throw new ArgumentException("Compacted history requires the host's separately preserved executed call IDs, including an explicit empty set when no calls occurred.", nameof(previous));
        if (previous is { Count: > 65536 } || previous?.Any(string.IsNullOrWhiteSpace) == true)
            throw new ArgumentException("Executed call IDs must be nonempty and bounded.", nameof(previous));
        var ids = history.Where(item => CodexRealtimeProtocol.Text(item, "type") is "function_call" or "function_call_output" or "custom_tool_call" or "custom_tool_call_output" or "tool_search_call" or "tool_search_output")
            .Select(item => CodexRealtimeProtocol.Text(item, "call_id")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (previous is not null) ids.UnionWith(previous);
        if (ids.Count > 65536) throw new ArgumentException("Executed call IDs exceeded the bound.");
        return ids;
    }
}
