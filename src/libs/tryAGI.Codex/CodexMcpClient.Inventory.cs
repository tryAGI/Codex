using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Independent monotonic change counters on one MCP connection. Updates are hints
/// to re-read authorized state. They contain no resource URI, content or server credentials.</summary>
public readonly record struct CodexMcpInventoryRevision(long Tools, long Resources, long Prompts, long ResourceUpdates);

public sealed partial class CodexMcpClient
{
    private long resourceRevision, promptRevision, resourceUpdates;
    private TaskCompletionSource<CodexMcpInventoryRevision>? inventorySignal;

    /// <summary>Atomic inventory revision, scoped to this client only.</summary>
    public CodexMcpInventoryRevision InventoryRevision
    {
        get { lock (catalogGate) return CurrentInventory(); }
    }

    private CodexMcpInventoryRevision CurrentInventory() =>
        new(toolRevision, resourceRevision, promptRevision, resourceUpdates);

    /// <summary>Wait for a change after an observed revision. Concurrent observers share a
    /// signal, with independent cancellation. Re-read counters after any slow processing.</summary>
    public async Task<CodexMcpInventoryRevision> WaitForInventoryChangeAsync(
        CodexMcpInventoryRevision observed, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<CodexMcpInventoryRevision> waiting;
        lock (catalogGate)
        {
            if (State != CodexMcpState.Ready) throw new InvalidOperationException("MCP client is not ready.");
            var current = CurrentInventory();
            if (observed != current) return current;
            waiting = (inventorySignal ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, cancellationToken);
        return await waiting.WaitAsync(linked.Token).ConfigureAwait(false);
    }

    private void ObserveInventoryNotification(string? method, JsonElement envelope)
    {
        lock (catalogGate)
        {
            switch (method)
            {
                case "notifications/tools/list_changed": Interlocked.Increment(ref toolRevision); break;
                case "notifications/prompts/list_changed": promptRevision++; break;
                case "notifications/resources/list_changed": resourceRevision++; break;
                case "notifications/resources/updated":
                    if (!envelope.TryGetProperty("params", out var data) || data.ValueKind != JsonValueKind.Object ||
                        string.IsNullOrWhiteSpace(CodexRealtimeProtocol.Text(data, "uri")))
                        throw new CodexProtocolException("Invalid resource update notification.");
                    resourceUpdates++;
                    break;
                default: return;
            }
            inventorySignal?.TrySetResult(CurrentInventory());
            inventorySignal = null;
        }
    }

    /// <summary>Request notifications for one exact resource. This does not grant read access.
    /// The subscription is scoped to the current connection and is never replayed on another.</summary>
    public Task<JsonElement> SubscribeResourceAsync(string uri, CancellationToken cancellationToken = default) =>
        ChangeSubscriptionAsync("resources/subscribe", uri, cancellationToken);

    /// <summary>End a subscription using a separately authorized request.</summary>
    public Task<JsonElement> UnsubscribeResourceAsync(string uri, CancellationToken cancellationToken = default) =>
        ChangeSubscriptionAsync("resources/unsubscribe", uri, cancellationToken);

    private Task<JsonElement> ChangeSubscriptionAsync(string method, string uri, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        if (uri.Length > 8192 || uri.Any(char.IsControl))
            throw new ArgumentException("Invalid MCP resource identity.", nameof(uri));
        if (ServerInfo is not { } info || !info.Capabilities.TryGetProperty("resources", out var resources) ||
            resources.ValueKind != JsonValueKind.Object || !resources.TryGetProperty("subscribe", out var subscribe) ||
            subscribe.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("MCP resource subscriptions are unavailable.");
        return InvokeAsync(method, "resources", new JsonObject { ["uri"] = uri }, ct);
    }

    /// <summary>Read the full prompt catalog without combining revisions or accepting duplicate identities.</summary>
    public async Task<IReadOnlyList<JsonElement>> ListAllPromptsAsync(CancellationToken cancellationToken = default)
    {
        var revision = InventoryRevision.Prompts;
        var prompts = await CodexMcpConnectionPool.CollectAsync(ListPromptsAsync, "prompts", cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (State != CodexMcpState.Ready || revision != InventoryRevision.Prompts)
            throw new InvalidOperationException("MCP prompts changed during listing.");
        return prompts;
    }
}
