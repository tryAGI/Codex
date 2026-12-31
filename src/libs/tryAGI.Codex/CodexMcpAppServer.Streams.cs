using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexMcpConnectionPool
{
    internal CancellationTokenSource BindStream(CodexMcpRegistration registration, CancellationToken lifetime)
    {
        lock (gate)
        {
            EnsureUsable();
            if (!entries.TryGetValue(registration.Scope, out var entry) || entry.Registration != registration ||
                !registration.Enabled || entry.Token.IsCancellationRequested)
                throw new InvalidOperationException("MCP stream registration has expired.");
            return CancellationTokenSource.CreateLinkedTokenSource(lifetime, entry.Token);
        }
    }
}

/// <summary>A single authorized events/stream invocation. Parameters exclude App Server subscription routing.</summary>
public sealed record CodexMcpStreamRequest(CodexMcpRegistration Registration, JsonElement Parameters)
{
    /// <inheritdoc/>
    public override string ToString() => "MCP event stream [redacted]";
}

/// <summary>An original MCP lifecycle notification. No subscription identity is accepted from the server.</summary>
public sealed record CodexMcpStreamEvent(string Method, JsonElement? Parameters)
{
    /// <inheritdoc/>
    public override string ToString() => "MCP event notification [redacted]";
}

public sealed partial class CodexMcpAppServer
{
    private readonly object streamsGate = new();
    private readonly Dictionary<string, Subscription> streams = new(StringComparer.Ordinal);
    private Task? shutdown;

    private sealed class Subscription(CodexMcpRegistration registration, CancellationTokenSource stop)
    {
        internal CodexMcpRegistration Registration { get; } = registration;
        internal CancellationTokenSource Stop { get; } = stop;
        internal TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Open an admitted events/stream request on the exact registration. The host must
    /// honor cancellation and dispose the remote request when enumeration ends.</summary>
    public Func<CodexMcpStreamRequest, CancellationToken, Task<IAsyncEnumerable<CodexMcpStreamEvent>>>? OpenStream { get; init; }
    /// <summary>Deliver one ordered notification to this connection, awaiting consumer backpressure.</summary>
    public Func<string, JsonElement, CancellationToken, Task>? Notify { get; init; }
    /// <summary>Optional local observation of a stream failure after admission, without raw event data.</summary>
    public Action<string, string>? StreamFailed { get; init; }

    private async Task StartStreamAsync(CodexAppServerMcpServerEventStreamStartParams args, CancellationToken ct)
    {
        var registration = Resolve(args.Server, Required(args.ThreadId), null);
        var id = Required(args.SubscriptionId);
        if (id.Length > 256 || args.Arguments.ValueKind == JsonValueKind.Undefined) throw Invalid();
        var metadata = Metadata(args.Meta, true, args.Server == "codex_apps");
        var parameters = new JsonObject
        {
            ["name"] = Required(args.Name),
            ["arguments"] = JsonNode.Parse(args.Arguments.GetRawText()),
        };
        if (metadata.Count > 0) parameters["_meta"] = metadata;
        var request = new CodexMcpStreamRequest(registration, Element(parameters));
        var stop = pool.BindStream(registration, lifetime.Token);
        var subscription = new Subscription(registration, stop);
        lock (streamsGate)
        {
            if (shutdown is not null || streams.Count >= 128 || !streams.TryAdd(id, subscription))
            {
                stop.Dispose();
                throw Denied();
            }
        }
        _ = PumpAsync(id, subscription, request);
        try { await subscription.Opened.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch
        {
            await RetireAsync(subscription).ConfigureAwait(false);
            throw;
        }
    }

    private async Task PumpAsync(string id, Subscription subscription, CodexMcpStreamRequest request)
    {
        var ct = subscription.Stop.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            var open = OpenStream ?? throw Denied();
            var send = Notify ?? throw Denied();
            var source = await open(request, ct).ConfigureAwait(false);
            await using var reader = source.GetAsyncEnumerator(ct);
            ct.ThrowIfCancellationRequested();
            CheckCurrent(request.Registration);
            subscription.Opened.TrySetResult();
            while (await reader.MoveNextAsync().ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                CheckCurrent(request.Registration);
                var item = reader.Current;
                if (item.Parameters is { } body)
                {
                    if (body.ValueKind == JsonValueKind.Undefined ||
                        System.Text.Encoding.UTF8.GetByteCount(body.GetRawText()) > 1_048_576)
                        throw new CodexProtocolException("Invalid MCP event size.");
                    Unique(body);
                }
                var notification = new JsonObject
                {
                    ["subscriptionId"] = id,
                    ["notification"] = new JsonObject
                    {
                        ["method"] = Required(item.Method),
                        ["params"] = item.Parameters is { } value ? JsonNode.Parse(value.GetRawText()) : null,
                    },
                };
                await send("mcpServer/event/stream/notification", Element(notification), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            subscription.Opened.TrySetCanceled(ct);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!subscription.Opened.TrySetException(error))
            {
                try { StreamFailed?.Invoke(id, error.GetType().Name); }
                catch (Exception observerError) when (observerError is not OutOfMemoryException)
                {
                    subscription.Finished.TrySetException(observerError);
                }
            }
        }
        finally
        {
            lock (streamsGate) streams.Remove(id);
            subscription.Stop.Dispose();
            subscription.Finished.TrySetResult();
        }
    }

    private async Task StopStreamAsync(string id)
    {
        Subscription? subscription;
        lock (streamsGate) streams.TryGetValue(id, out subscription);
        if (subscription is not null) await RetireAsync(subscription).ConfigureAwait(false);
    }

    private static async Task RetireAsync(Subscription subscription)
    {
        try { await subscription.Stop.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { /* Natural completion already closed the stream. */ }
        finally { await subscription.Finished.Task.ConfigureAwait(false); }
    }

    private async Task RetireChangedStreamsAsync()
    {
        Subscription[] current;
        lock (streamsGate) current = streams.Values.ToArray();
        await Task.WhenAll(current.Where(s => pool.GetStatus(s.Registration.Scope)?.Registration != s.Registration)
            .Select(RetireAsync)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource done;
        Subscription[] pending;
        lock (streamsGate)
        {
            if (shutdown is not null) return new(shutdown);
            done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            shutdown = done.Task;
            pending = streams.Values.ToArray();
        }
        _ = ShutdownAsync(pending, done);
        return new(done.Task);
    }

    private async Task ShutdownAsync(Subscription[] pending, TaskCompletionSource done)
    {
        try
        {
            try { await lifetime.CancelAsync().ConfigureAwait(false); }
            finally { await Task.WhenAll(pending.Select(s => s.Finished.Task)).ConfigureAwait(false); }
            done.TrySetResult();
        }
        catch (Exception error) { done.TrySetException(error); }
        finally { lifetime.Dispose(); }
    }
}
