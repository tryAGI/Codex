using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Trusted transport identity. OperationId must be stable across retries of the exact action.</summary>
public sealed record CodexReviewIdentity(Guid OperationId, string ActorId);

/// <summary>Connection-owned native execution transport. Process events are released only after
/// the response writer acknowledges spawn. Dispose on disconnect after cancelling request tokens.
/// Command and process managers belong to this connection. The filesystem may be shared.</summary>
public sealed class CodexNativeExecutionRpc : IAsyncDisposable
{
    private readonly CodexNativeRpcDispatcher dispatcher;
    private readonly string connectionId;
    private readonly CodexProcessExecution? processes;
    private readonly CodexCommandExecution? commands;
    private readonly CodexFileSystem? files;
    private readonly CodexRemoteControlRpc? remote;
    private readonly CodexReviewRpc? reviews;
    private readonly Func<JsonElement, string, JsonElement, CancellationToken, ValueTask<CodexReviewIdentity>>? identity;
    private readonly Lazy<Task> cleanup;
    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool closing;
    private int active;

    /// <summary>Register only explicitly configured, authorized services. A review requires an
    /// authenticated operation resolver bound to the request ID, method and exact parameters.</summary>
    public CodexNativeExecutionRpc(CodexNativeRpcDispatcher dispatcher, string connectionId,
        CodexProcessExecution? processes = null, CodexCommandExecution? commands = null,
        CodexFileSystem? files = null, CodexRemoteControlRpc? remote = null, CodexReviewRpc? reviews = null,
        Func<JsonElement, string, JsonElement, CancellationToken, ValueTask<CodexReviewIdentity>>? identity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.connectionId = connectionId;
        this.processes = processes;
        this.commands = commands;
        this.files = files;
        this.remote = remote;
        this.reviews = reviews;
        this.identity = identity;
        if ((reviews is null) != (identity is null)) throw new ArgumentException("Incomplete review binding.");
        if (dispatcher.Methods.Any(Owns)) throw new ArgumentException("Duplicate execution route.", nameof(dispatcher));
        Methods = Array.AsReadOnly(dispatcher.Methods.Concat(CodexAppServerProtocol.ClientRequests.Where(Owns))
            .Order(StringComparer.Ordinal).ToArray());
        cleanup = new Lazy<Task>(DisconnectAsync);
    }

    /// <summary>Methods supported by this connection, subject to individual authorization.</summary>
    public IReadOnlyList<string> Methods { get; }

    /// <summary>Locally configured launch constraints. Does not exercise policy callbacks or start processes.</summary>
    public IReadOnlyList<CodexSandboxCapabilities> GetSandboxCapabilities()
    {
        var routes = new List<CodexSandboxCapabilities>(2);
        if (commands is not null) routes.Add(commands.SandboxCapabilities);
        if (processes is not null) routes.Add(processes.SandboxCapabilities);
        return routes.AsReadOnly();
    }

    internal bool Owns(string method) =>
        processes is not null && CodexProcessExecution.Handles(method) ||
        commands is not null && CodexCommandExecution.Handles(method) ||
        files is not null && CodexFileSystem.Handles(method) ||
        remote is not null && CodexRemoteControlRpc.Handles(method) ||
        reviews is not null && CodexReviewRpc.Handles(method);

    /// <summary>Write one complete response. The writer must await actual transport acceptance.
    /// If writing fails, close the connection without retrying the operation.</summary>
    public async Task DispatchAsync(JsonElement request, Func<JsonElement, CancellationToken, ValueTask> send,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(send);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            active++;
        }
        try
        {
            var response = await dispatcher.DispatchCoreAsync(request, this, send, cancellationToken).ConfigureAwait(false);
            if (response.ValueKind != JsonValueKind.Undefined)
                await send(response, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
                if (--active == 0 && closing) drained.TrySetResult();
        }
    }

    internal async Task InvokeAsync(JsonElement id, string method, JsonElement? parameters,
        Func<JsonElement, CancellationToken, ValueTask> respond, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (remote is not null && CodexRemoteControlRpc.Handles(method))
        {
            await respond(await remote.InvokeAsync(method, parameters, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            return;
        }
        if (parameters is not { ValueKind: JsonValueKind.Object } args)
            throw new CodexThreadRpcException(-32602, "Expected execution parameters.");
        if (processes is not null && CodexProcessExecution.Handles(method))
        {
            await processes.HandleAsync(method, args, respond, ct).ConfigureAwait(false);
            return;
        }
        JsonElement result;
        if (commands is not null && CodexCommandExecution.Handles(method))
            result = await commands.HandleAsync(method, args, ct).ConfigureAwait(false);
        else if (files is not null && CodexFileSystem.Handles(method))
            result = await files.HandleAsync(connectionId, method, args, ct).ConfigureAwait(false);
        else if (reviews is not null && identity is not null && CodexReviewRpc.Handles(method))
        {
            var binding = await identity(id, method, args, ct).ConfigureAwait(false);
            result = await reviews.HandleAsync(method, args, binding.OperationId, binding.ActorId, ct).ConfigureAwait(false);
        }
        else throw new CodexThreadRpcException(-32601, "Unregistered execution method.");
        await respond(result, ct).ConfigureAwait(false);
    }

    private async Task DisconnectAsync()
    {
        lock (gate)
        {
            closing = true;
            if (active == 0) drained.TrySetResult();
        }
        static async Task StopAsync(IAsyncDisposable service) => await service.DisposeAsync().ConfigureAwait(false);
        var stopProcesses = processes is null ? Task.CompletedTask : StopAsync(processes);
        var stopCommands = commands is null ? Task.CompletedTask : StopAsync(commands);
        try { await Task.WhenAll(stopProcesses, stopCommands, drained.Task).ConfigureAwait(false); }
        finally
        {
            if (files is not null) await files.ConnectionClosedAsync(connectionId).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => new(cleanup.Value);
}
