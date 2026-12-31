using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Drives both gRPC streams for one authenticated, sandboxed host generation.
/// The caller owns the transport. Recovery requires a new explicit open, never a cell replay.</summary>
public static class CodexCodeModeConnection
{
    private sealed class Progress(string cell)
    {
        internal string Cell { get; } = cell;
        internal ulong Received;
        internal int Pending;
        internal CodexCodeModeHostEvent.CellClosed? Close;
    }

    /// <summary>Run a bounded user workload while servicing delegate calls, notifications and
    /// cancellations. The workload must respect cancellation and settle its cells before returning.
    /// Use a single owner for the session. Stream loss invalidates the entire generation.</summary>
    public static async Task RunAsync(CodexCodeModeSession session, CodexCodeModeHostClient host,
        Func<CodexRegisteredTool, string> callable,
        Func<CodexCodeModeProgram, CancellationToken, ValueTask<bool>> admit,
        Func<CodexToolOutput, JsonElement> convert,
        Func<CodexCodeModeRuntime, CancellationToken, Task> workload,
        int capacity = 64, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(callable);
        ArgumentNullException.ThrowIfNull(admit);
        ArgumentNullException.ThrowIfNull(convert);
        ArgumentNullException.ThrowIfNull(workload);
        if (capacity is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(capacity));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = lifetime.Token;
        await using var lease = host.OpenSessionAsync((uint)capacity, heartbeatIntervalSeconds: 10,
            cancellationToken: ct).GetAsyncEnumerator();
        if (!await lease.MoveNextAsync().ConfigureAwait(false) ||
            lease.Current is not CodexCodeModeHostEvent.Opened opened)
            throw new CodexProtocolException("Code Mode session did not open.");
        using var runtime = new CodexCodeModeRuntime(session, host, opened.Host, callable, admit);
        await using var calls = host.SubscribeToToolCallsAsync(opened.Host.SessionId,
            heartbeatIntervalSeconds: 10, cancellationToken: ct).GetAsyncEnumerator();
        var cells = new Dictionary<string, Progress>(StringComparer.Ordinal);
        var retired = new HashSet<string>(StringComparer.Ordinal);
        var callbacks = new List<(Task Work, Progress State)>();
        var tasks = new List<Task>(capacity + 3);
        Task<bool>? nextEvent = null;
        Task<bool>? nextTool = null;
        Task? work = null;

        Progress Get(string execution, string cell)
        {
            if (retired.Contains(execution)) throw new CodexProtocolException("Retired Code Mode execution.");
            if (!cells.TryGetValue(execution, out var state))
            {
                if (cells.Count + retired.Count >= 8192)
                    throw new CodexProtocolException("Code Mode generation capacity reached.");
                cells.Add(execution, state = new Progress(cell));
            }
            if (state.Cell != cell) throw new CodexProtocolException("Code Mode cell mismatch.");
            return state;
        }

        void Settle(Progress state)
        {
            if (state.Close is not { } close || state.Pending != 0 ||
                state.Received < close.FinalToolCallSequence) return;
            if (state.Received != close.FinalToolCallSequence || !runtime.ObserveClosure(close, state.Received))
                throw new CodexProtocolException("Inconsistent Code Mode closure.");
            cells.Remove(close.ExecutionId);
            retired.Add(close.ExecutionId);
        }

        void Schedule(Progress state, Func<Task> start)
        {
            if (callbacks.Count >= capacity) throw new CodexProtocolException("Code Mode callback limit exceeded.");
            state.Pending++;
            callbacks.Add((start(), state));
        }

        try
        {
            nextEvent = lease.MoveNextAsync().AsTask();
            nextTool = calls.MoveNextAsync().AsTask();
            work = workload(runtime, ct);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                for (var i = callbacks.Count - 1; i >= 0; --i)
                {
                    var callback = callbacks[i];
                    if (!callback.Work.IsCompleted) continue;
                    callbacks.RemoveAt(i);
                    try { await callback.Work.ConfigureAwait(false); }
                    catch (CodexCodeModeRuntime.CallbackCancelledException) when (!ct.IsCancellationRequested) { }
                    callback.State.Pending--;
                    Settle(callback.State);
                }
                var finished = work.IsCompleted;
                if (finished)
                {
                    await work.ConfigureAwait(false);
                    // A close frame and the last tool invocation travel on independent
                    // streams. Process already delivered frames even when work finishes first.
                    if (callbacks.Count == 0 && !cells.Values.Any(s => s.Close is not null) &&
                        !nextEvent.IsCompleted && !nextTool.IsCompleted) return;
                }
                tasks.Clear();
                tasks.Add(nextEvent);
                tasks.Add(nextTool);
                if (!finished) tasks.Add(work);
                foreach (var callback in callbacks) tasks.Add(callback.Work);
                await Task.WhenAny(tasks).ConfigureAwait(false);
                if (nextEvent.IsCompleted)
                {
                    if (!await nextEvent.ConfigureAwait(false)) throw new IOException("Code Mode lease ended.");
                    switch (lease.Current)
                    {
                        case CodexCodeModeHostEvent.Heartbeat: break;
                        case CodexCodeModeHostEvent.ToolCancelled or CodexCodeModeHostEvent.NotificationCancelled:
                            await runtime.CancelCallbackAsync(lease.Current).ConfigureAwait(false);
                            break;
                        case CodexCodeModeHostEvent.Notification notice:
                            var sender = Get(notice.ExecutionId, notice.CellId);
                            if (sender.Close is not null) throw new CodexProtocolException("Notification after closure.");
                            Schedule(sender, () => runtime.NotifyAsync(notice, ct));
                            break;
                        case CodexCodeModeHostEvent.CellClosed close:
                            var state = Get(close.ExecutionId, close.CellId);
                            if (state.Close is not null || state.Received > close.FinalToolCallSequence)
                                throw new CodexProtocolException("Invalid Code Mode closure.");
                            state.Close = close;
                            Settle(state);
                            break;
                        default: throw new CodexProtocolException("Unexpected Code Mode event.");
                    }
                    nextEvent = lease.MoveNextAsync().AsTask();
                }
                if (nextTool.IsCompleted)
                {
                    if (!await nextTool.ConfigureAwait(false)) throw new IOException("Code Mode subscription ended.");
                    var call = calls.Current;
                    if (!call.Heartbeat)
                    {
                        if (call.ExecutionId is not { } id || call.CellId is not { } cell)
                            throw new CodexProtocolException("Unbound Code Mode invocation.");
                        var state = Get(id, cell);
                        if (state.Received == ulong.MaxValue || call.Sequence != state.Received + 1 ||
                            state.Close is { } close && call.Sequence > close.FinalToolCallSequence)
                            throw new CodexProtocolException("Invalid Code Mode sequence.");
                        state.Received = call.Sequence;
                        Schedule(state, () => runtime.InvokeAsync(call, convert, ct));
                    }
                    nextTool = calls.MoveNextAsync().AsTask();
                }
            }
        }
        finally
        {
            // Never dispose an enumerator while its MoveNextAsync is outstanding.
            try { await lifetime.CancelAsync().ConfigureAwait(false); }
            finally
            {
                tasks.Clear();
                if (nextEvent is not null) tasks.Add(nextEvent);
                if (nextTool is not null) tasks.Add(nextTool);
                if (work is not null) tasks.Add(work);
                foreach (var callback in callbacks) tasks.Add(callback.Work);
                await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
