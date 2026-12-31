using System.Collections.Concurrent;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Exact code and catalog sent for one authorized execution.</summary>
public sealed record CodexCodeModeProgram(CodexCodeModeAdmission Admission, string Source,
    IReadOnlyList<CodexCodeModeWireTool> Tools, ulong? YieldTimeMs, ulong? MaxOutputTokens)
{
    /// <inheritdoc/>
    public override string ToString() => "Code Mode program [redacted]";
}

/// <summary>One already-opened, authenticated Code Mode host generation. Host owns stream reads,
/// session shutdown and sandboxing. Forward nested calls to InvokeAsync and deliver notifications
/// through NotifyAsync. Call Disconnect on stream failure and construct a new binding explicitly.</summary>
public sealed partial class CodexCodeModeRuntime : IDisposable
{
    private readonly CodexCodeModeSession session;
    private readonly CodexCodeModeHostClient host;
    private readonly CodexCodeModeHostOpened opened;
    private readonly long generation;
    private readonly ConcurrentDictionary<string, CodexCodeModeAdmission> active = new(StringComparer.Ordinal);
    private readonly Func<CodexCodeModeProgram, CancellationToken, ValueTask<bool>> admit;
    private readonly Func<CodexRegisteredTool, string> callable;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource disconnected = new();
    private readonly object callbackGate = new();
    private readonly Dictionary<(bool Tool, Guid Id), CancellationTokenSource?> pending = [];
    private readonly HashSet<(bool Tool, Guid Id)> completed = [];

    // Only this signal can settle a callback locally. A cancelled transport write
    // has unknown delivery and must still invalidate the connection.
    internal sealed class CallbackCancelledException() :
        OperationCanceledException("The host cancelled this callback.", new CancellationToken(true))
    {
    }

    private sealed class CallbackLease(CodexCodeModeRuntime owner, (bool Tool, Guid Id) key,
        CancellationTokenSource source) : IDisposable
    {
        internal CancellationToken Token => source.Token;
        public void Dispose()
        {
            lock (owner.callbackGate)
            {
                owner.pending.Remove(key);
                owner.completed.Add(key);
            }
            source.Dispose();
        }
    }

    private CallbackLease BeginCallback(bool tool, Guid id, CancellationToken ct)
    {
        var key = (tool, id);
        lock (callbackGate)
        {
            RequireCurrent();
            if (id == Guid.Empty || completed.Contains(key))
                throw new CodexProtocolException("Invalid or repeated Code Mode callback.");
            if (pending.TryGetValue(key, out var existing))
            {
                if (existing is not null) throw new CodexProtocolException("Concurrent duplicate Code Mode callback.");
                pending.Remove(key);
                completed.Add(key);
                throw new CallbackCancelledException();
            }
            if (pending.Count + completed.Count >= 8192) throw new InvalidOperationException("Code Mode callback capacity exhausted.");
            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disconnected.Token);
            pending.Add(key, linked);
            return new(this, key, linked);
        }
    }

    /// <summary>Correlate cancellation on the control stream, including cancellation arriving
    /// before the matching invocation on a separate subscription.</summary>
    public async Task CancelCallbackAsync(CodexCodeModeHostEvent message)
    {
        RequireCurrent();
        var key = message switch
        {
            CodexCodeModeHostEvent.ToolCancelled tool => (true, tool.InvocationId),
            CodexCodeModeHostEvent.NotificationCancelled notice => (false, notice.NotificationId),
            _ => throw new ArgumentException("Expected a callback cancellation.", nameof(message)),
        };
        Task cancellation;
        lock (callbackGate)
        {
            if (key.Item2 == Guid.Empty) throw new CodexProtocolException("Missing callback identity.");
            if (completed.Contains(key)) return;
            if (!pending.TryGetValue(key, out var source))
            {
                if (pending.Count + completed.Count >= 8192) throw new InvalidOperationException("Code Mode callback capacity exhausted.");
                pending.Add(key, null);
                return;
            }
            if (source is null || source.IsCancellationRequested) return;
            cancellation = source.CancelAsync();
        }
        await cancellation.ConfigureAwait(false);
    }

    /// <summary>Use one runtime per host session. The callable resolver must be deterministic for
    /// the registered identity. The admission delegate checks the complete program before sending.</summary>
    public CodexCodeModeRuntime(CodexCodeModeSession session, CodexCodeModeHostClient host,
        CodexCodeModeHostOpened opened, Func<CodexRegisteredTool, string> callable,
        Func<CodexCodeModeProgram, CancellationToken, ValueTask<bool>> admit, TimeProvider? clock = null)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.opened = opened ?? throw new ArgumentNullException(nameof(opened));
        this.callable = callable ?? throw new ArgumentNullException(nameof(callable));
        this.admit = admit ?? throw new ArgumentNullException(nameof(admit));
        this.clock = clock ?? TimeProvider.System;
        generation = session.Generation;
    }

    private void RequireCurrent()
    {
        if (disconnected.IsCancellationRequested || generation != session.Generation)
            throw new InvalidOperationException("Disconnected Code Mode generation.");
    }

    private CancellationTokenSource Deadline(DateTimeOffset expiresAt)
    {
        var remaining = expiresAt - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) throw new TimeoutException("Code Mode admission expired.");
        if (remaining > TimeSpan.FromDays(30)) throw new ArgumentOutOfRangeException(nameof(expiresAt));
        return new CancellationTokenSource(remaining, clock);
    }

    private CodexCodeModeWireTool Wire(CodexRegisteredTool tool)
    {
        var definition = tool.Definition;
        var kind = CodexRealtimeProtocol.Text(definition, "type") == "custom"
            ? CodexToolCallKind.Custom : CodexToolCallKind.Function;
        return new(callable(tool), tool.Identity, kind, CodexRealtimeProtocol.Text(definition, "description") ?? "",
            definition.TryGetProperty("parameters", out var input) ? input.Clone() : null,
            definition.TryGetProperty("output_schema", out var output) || definition.TryGetProperty("outputSchema", out output)
                ? output.Clone() : null);
    }

    /// <summary>Execute once. A yielded cell remains available for WaitAsync or TerminateAsync.
    /// Cancellation or stream failure never causes a second Execute request.</summary>
    public async Task<CodexCodeModeHostOutcome> ExecuteAsync(string executionId, string turnId, string toolCallId,
        string source, CodexToolRegistry registry, DateTimeOffset expiresAt,
        Func<CodexCodeModeInvocation, CancellationToken, ValueTask<bool>> authorize,
        Func<CodexCodeModeInvocation, CancellationToken, Task<CodexToolOutput>> execute,
        Func<CodexCodeModeNotificationInvocation, CancellationToken, Task>? notify = null,
        ulong? yieldTimeMs = null, ulong? maxOutputTokens = null, CancellationToken cancellationToken = default)
    {
        RequireCurrent();
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = Deadline(expiresAt);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disconnected.Token, deadline.Token);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(execute);
        var all = Array.AsReadOnly(registry.CodeModeTools().Select(Wire).ToArray());
        if (all.Any(t => string.IsNullOrWhiteSpace(t.CallableName)) ||
            all.Select(t => t.CallableName).Distinct(StringComparer.Ordinal).Count() != all.Count)
            throw new InvalidOperationException("Ambiguous callable name.");
        var dispatch = BindNestedSearch(registry, all, execute);
        var admission = session.Prepare(executionId, turnId, toolCallId, registry, expiresAt, authorize, dispatch, notify);
        if (admission.Generation != generation)
        {
            session.CloseExecution(admission.Generation, executionId);
            throw new InvalidOperationException("Stale Code Mode generation.");
        }
        try
        {
            var program = new CodexCodeModeProgram(admission, source, all, yieldTimeMs, maxOutputTokens);
            if (!await admit(program, ct).AsTask().WaitAsync(ct).ConfigureAwait(false) || clock.GetUtcNow() >= expiresAt)
                throw new UnauthorizedAccessException("Code Mode execution not admitted.");
            RequireCurrent();
            ct.ThrowIfCancellationRequested();
            if (!active.TryAdd(executionId, admission)) throw new InvalidOperationException("Duplicate execution.");
            var revision = opened.SupportsCatalogRevision ? (ulong?)admission.CatalogRevision : null;
            IReadOnlyList<CodexCodeModeWireTool> send = admission.ReusesCatalog && revision.HasValue
                ? Array.Empty<CodexCodeModeWireTool>() : all;
            string? cell = null;
            await foreach (var item in host.ExecuteAsync(opened.SessionId, executionId, toolCallId, source,
                send, yieldTimeMs, maxOutputTokens, revision, ct).ConfigureAwait(false))
            {
                RequireCurrent();
                ct.ThrowIfCancellationRequested();
                if (clock.GetUtcNow() >= expiresAt) throw new TimeoutException("Code Mode execution expired.");
                if (item is CodexCodeModeHostExecuteEvent.Started start)
                {
                    cell = session.Acknowledge(generation, executionId, start.CellId, admission.CatalogRevision);
                    session.ClaimStartedCell(generation, executionId, start.CellId);
                }
                else if (item is CodexCodeModeHostExecuteEvent.Outcome outcome && cell is not null)
                    return Finish(executionId, cell, outcome.Result);
            }
            throw new CodexProtocolException("Missing Code Mode outcome.");
        }
        catch
        {
            active.TryRemove(executionId, out _);
            session.CloseExecution(generation, executionId);
            throw;
        }
    }

    private CodexCodeModeHostOutcome Finish(string execution, string cell, CodexCodeModeHostOutcome result)
    {
        RequireCurrent();
        if (cell != (generation == 1 ? result.CellId : $"g{generation}:{result.CellId}"))
            throw new CodexProtocolException("Code Mode outcome cell mismatch.");
        if (result.Kind != CodexCodeModeHostOutcomeKind.Yielded)
        {
            session.ReportCellClosed(generation, execution, result.CellId,
                result.Kind == CodexCodeModeHostOutcomeKind.Terminated);
            active.TryRemove(execution, out _);
        }
        if (result.Kind == CodexCodeModeHostOutcomeKind.Yielded)
        {
            lock (cellGate)
            {
                RequireCurrent();
                _ = session.ResolveRemoteCell(generation, cell);
                if (!active.ContainsKey(execution)) throw new CodexProtocolException("Yield after cell closure.");
                if (cells.GetOrAdd(cell, execution) != execution) throw new CodexProtocolException("Reassigned Code Mode cell.");
                yieldedCells[execution] = cell;
            }
        }
        else
        {
            cells.TryRemove(cell, out _);
            yieldedCells.TryRemove(execution, out _);
        }
        return result with { CellId = cell };
    }

    /// <summary>Route a nested call through the exact execution's authorized tool set.
    /// The host converter preserves the negotiated tool-output shape. Never retry a failed response write.</summary>
    public async Task InvokeAsync(CodexCodeModeHostToolCall call, Func<CodexToolOutput, JsonElement> convert,
        CancellationToken cancellationToken = default)
    {
        RequireCurrent();
        ArgumentNullException.ThrowIfNull(convert);
        if (call.SessionId != opened.SessionId) throw new CodexProtocolException("Foreign Code Mode callback.");
        if (call.Heartbeat) return;
        if (call.ExecutionId is not { } execution || call.CellId is not { } cell ||
            call.InvocationId is not { } id || call.Identity is not { } identity || call.Kind is not { } kind ||
            call.Input is not { } input || call.RuntimeToolCallId is not { } runtimeId ||
            !active.TryGetValue(execution, out var admission)) throw new CodexProtocolException("Unbound Code Mode tool callback.");
        using var linked = BeginCallback(true, id, cancellationToken);
        var ct = linked.Token;
        var arguments = kind == CodexToolCallKind.Custom && input.ValueKind == JsonValueKind.String
            ? input.GetString() ?? "" : input.GetRawText();
        var tool = new CodexToolCall(runtimeId, identity.Name, arguments, kind) { Namespace = identity.Namespace };
        JsonElement output;
        try
        {
            var result = await session.InvokeToolAsync(new(generation, execution, cell, admission.ToolCallId, id, tool), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            output = convert(result);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested && !disconnected.IsCancellationRequested)
        {
            throw new CallbackCancelledException();
        }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            RequireCurrent();
            await host.FailToolCallAsync(opened.SessionId, id, "Tool invocation unavailable.", ct).ConfigureAwait(false);
            return;
        }
        RequireCurrent();
        await host.CompleteToolCallAsync(opened.SessionId, id, output, ct).ConfigureAwait(false);
    }

    /// <summary>Acknowledge only notifications accepted by the execution's host delegate.</summary>
    public async Task NotifyAsync(CodexCodeModeHostEvent.Notification message, CancellationToken cancellationToken = default)
    {
        RequireCurrent();
        using var linked = BeginCallback(false, message.NotificationId, cancellationToken);
        try
        {
            await session.DeliverNotificationAsync(new(generation, message.ExecutionId, message.CellId,
                message.CallId, message.NotificationId, message.Text), linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (linked.Token.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested && !disconnected.IsCancellationRequested)
        {
            throw new CallbackCancelledException();
        }
        RequireCurrent();
        await host.AcknowledgeNotificationAsync(opened.SessionId, message.NotificationId, linked.Token).ConfigureAwait(false);
    }

    /// <summary>Apply an ordered close event only when the caller has drained the matching
    /// tool stream through the advertised final sequence. Return false to defer settlement.</summary>
    public bool ObserveClosure(CodexCodeModeHostEvent.CellClosed message, ulong drainedThrough)
    {
        RequireCurrent();
        if (drainedThrough < message.FinalToolCallSequence) return false;
        session.ReportCellClosed(generation, message.ExecutionId, message.CellId);
        lock (cellGate)
        {
            if (!yieldedCells.TryGetValue(message.ExecutionId, out var cell)) return true;
            cells.TryRemove(cell, out _);
            active.TryRemove(message.ExecutionId, out _);
            yieldedCells.TryRemove(message.ExecutionId, out _);
        }
        return true;
    }

    /// <summary>Invalidate this host binding, preserving prior public cell identities.</summary>
    public IReadOnlyList<string> Disconnect()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return [];
        IReadOnlyList<string> retired = [];
        try { disconnected.Cancel(); }
        finally
        {
            active.Clear();
            waits.Clear();
            lock (cellGate)
            {
                yieldedCells.Clear();
                cells.Clear();
            }
            if (generation == session.Generation) retired = session.Reconnect();
        }
        return retired;
    }

    private readonly object cellGate = new();
    private readonly ConcurrentDictionary<string, string> yieldedCells = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> cells = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> waits = new(StringComparer.Ordinal);
    private int closed;

    /// <summary>Observe a yielded cell without starting a new execution.</summary>
    public Task<CodexCodeModeHostWaitResult> WaitAsync(string cellId, string waitId, ulong yieldTimeMs,
        ulong? maxOutputTokens = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(waitId);
        return ObserveAsync(cellId, waitId, yieldTimeMs, maxOutputTokens, cancellationToken);
    }

    /// <summary>Request termination of a live cell in this host generation.</summary>
    public Task<CodexCodeModeHostWaitResult> TerminateAsync(string cellId, ulong? maxOutputTokens = null,
        CancellationToken cancellationToken = default) =>
        ObserveAsync(cellId, null, 0, maxOutputTokens, cancellationToken);

    private async Task<CodexCodeModeHostWaitResult> ObserveAsync(string cell, string? waitId, ulong yieldTime,
        ulong? tokens, CancellationToken cancellationToken)
    {
        RequireCurrent();
        var remote = session.ResolveRemoteCell(generation, cell);
        if (!cells.TryGetValue(cell, out var execution) || !active.TryGetValue(execution, out var admission))
            throw new InvalidOperationException("Unbound cell.");
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = Deadline(admission.ExpiresAt);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disconnected.Token, deadline.Token);
        if (waitId is not null && !waits.TryAdd(waitId, execution))
            throw new InvalidOperationException("Duplicate active wait.");
        try
        {
            var observation = waitId is null
                ? await host.TerminateAsync(opened.SessionId, remote, tokens, linked.Token).ConfigureAwait(false)
                : await host.WaitAsync(opened.SessionId, remote, waitId, yieldTime, tokens, linked.Token).ConfigureAwait(false);
            RequireCurrent();
            linked.Token.ThrowIfCancellationRequested();
            if (clock.GetUtcNow() >= admission.ExpiresAt) throw new TimeoutException("Code Mode observation expired.");
            if (observation.MissingCell)
            {
                cells.TryRemove(cell, out _);
                active.TryRemove(execution, out _);
                yieldedCells.TryRemove(execution, out _);
                session.CloseExecution(generation, execution, remote);
                return observation with { Outcome = observation.Outcome with { CellId = cell } };
            }
            return observation with { Outcome = Finish(execution, cell, observation.Outcome) };
        }
        finally
        {
            if (waitId is not null) waits.TryRemove(waitId, out _);
        }
    }

    /// <summary>Ask the current execution or wait to yield its observation without cancelling the cell.</summary>
    public async Task YieldAsync(string id, bool isWait, CancellationToken cancellationToken = default)
    {
        RequireCurrent();
        if (!(isWait ? waits.ContainsKey(id) : active.ContainsKey(id)))
            throw new InvalidOperationException("Unknown Code Mode observation.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disconnected.Token);
        await host.YieldObservationAsync(opened.SessionId, id, isWait, linked.Token).ConfigureAwait(false);
    }

    /// <summary>Cancel an outstanding wait, leaving its cell running.</summary>
    public async Task CancelWaitAsync(string waitId, CancellationToken cancellationToken = default)
    {
        RequireCurrent();
        if (!waits.ContainsKey(waitId)) throw new InvalidOperationException("Unknown Code Mode wait.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disconnected.Token);
        await host.CancelWaitAsync(opened.SessionId, waitId, linked.Token).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try { Disconnect(); }
        finally { disconnected.Dispose(); }
    }
}
