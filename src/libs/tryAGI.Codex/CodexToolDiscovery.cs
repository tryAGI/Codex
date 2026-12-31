using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>One resolved discovery pair. The exact wire items can contain private metadata.</summary>
public sealed record CodexToolDiscoveryReceipt(string CallId, JsonElement Call, JsonElement Output)
{
    /// <inheritdoc />
    public override string ToString() => "CodexToolDiscoveryReceipt [redacted]";
}

/// <summary>Host-owned durable discovery journal scoped to one account, thread and registry policy.
/// A search receipt describes visibility only. It is never approval to dispatch a tool.</summary>
public interface ICodexToolDiscoveryJournal
{
    /// <summary>Atomically persist the complete batch before any subsequent model request or action.
    /// Reject previously used call IDs, including after compaction or an uncertain write.</summary>
    ValueTask CommitAsync(IReadOnlyList<CodexToolDiscoveryReceipt> receipts, CancellationToken cancellationToken);

    /// <summary>Check exact input and output against the committed receipt in the current host scope.</summary>
    ValueTask<bool> MatchesAsync(CodexToolDiscoveryReceipt receipt, CancellationToken cancellationToken);
}

/// <summary>Host-owned discovery snapshot and durable receipt ledger bound to one thread.
/// Supply a fresh binding after any catalog or permission change. Search never authorizes a call.</summary>
public sealed record CodexThreadToolDiscovery(string AccountId, Guid ThreadId, CodexToolRegistry Registry,
    ICodexToolDiscoveryJournal Journal)
{
    internal CodexToolDiscovery Bind(string account, Guid thread, IReadOnlyList<JsonElement> direct)
    {
        if (thread != ThreadId || account != AccountId || thread == Guid.Empty || string.IsNullOrWhiteSpace(account))
            throw new UnauthorizedAccessException("Tool discovery scope mismatch.");
        ArgumentNullException.ThrowIfNull(Registry);
        ArgumentNullException.ThrowIfNull(Journal);
        var snapshot = direct.Select(item => item.Clone()).ToArray();
        if (snapshot.Any(item => CodexRealtimeProtocol.Text(item, "type") == "tool_search"))
            throw new ArgumentException("The discovery binding owns the search tool.", nameof(direct));
        var advertised = CodexToolCalls.Advertised(snapshot, allowCustom: true);
        if (Registry.Registrations.Any(item => advertised.ContainsKey((item.Identity.Namespace, item.Identity.Name))))
            throw new ArgumentException("Registry identity conflicts with a direct tool.", nameof(direct));
        return new(Registry, Journal, snapshot);
    }

    /// <inheritdoc/>
    public override string ToString() => "Thread discovery [redacted]";
}

internal sealed class CodexToolDiscovery(CodexToolRegistry registry, ICodexToolDiscoveryJournal journal,
    IReadOnlyList<JsonElement>? direct = null)
{
    private static readonly JsonElement Spec = Parse("""
        {"type":"tool_search","execution":"client","description":"Find deferred tools for the next model request.",
         "parameters":{"type":"object","properties":{"query":{"type":"string"},"limit":{"type":"integer"}},
         "required":["query"],"additionalProperties":false}}
        """);

    private static JsonElement Parse(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    internal static bool ValidCall(JsonElement call)
    {
        if (call.ValueKind != JsonValueKind.Object ||
            CodexRealtimeProtocol.Text(call, "type") != "tool_search_call" ||
            CodexRealtimeProtocol.Text(call, "execution") != "client" ||
            CodexRealtimeProtocol.Text(call, "call_id") is not { Length: > 0 and <= 512 } id ||
            string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl) ||
            call.TryGetProperty("status", out var status) && status.ValueKind != JsonValueKind.Null &&
            CodexRealtimeProtocol.Text(call, "status") != "completed" ||
            !call.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.Object ||
            CodexRealtimeProtocol.Text(args, "query") is not { Length: > 0 and <= 4096 } query ||
            string.IsNullOrWhiteSpace(query))
            return false;
        if (args.TryGetProperty("limit", out var limit) && limit.ValueKind != JsonValueKind.Null &&
            (limit.ValueKind != JsonValueKind.Number || !limit.TryGetInt32(out var count) || count is < 1 or > 128))
            return false;
        return !args.EnumerateObject().Any(p => p.Name is not ("query" or "limit")) &&
            Unique(call) && Unique(args);
    }

    private static bool Unique(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => names.Add(p.Name));
    }

    private static CodexProtocolException Invalid() => new("Invalid or stale tool discovery history.");

    private CodexToolDiscoveryReceipt Resolve(JsonElement call, HashSet<CodexToolIdentity> loaded)
    {
        if (!ValidCall(call)) throw Invalid();
        var id = call.GetProperty("call_id").GetString() ?? throw Invalid();
        var args = call.GetProperty("arguments");
        var query = args.GetProperty("query").GetString() ?? throw Invalid();
        var limit = args.TryGetProperty("limit", out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetInt32() : CodexToolRegistry.DefaultSearchLimit;
        var specs = registry.SearchModelTools(query.Trim(), limit);
        foreach (var spec in specs)
        {
            var ns = spec.GetProperty("name").GetString();
            foreach (var tool in spec.GetProperty("tools").EnumerateArray())
                loaded.Add(new(ns, tool.GetProperty("name").GetString() ?? throw Invalid()));
        }
        var output = new JsonObject
        {
            ["type"] = "tool_search_output", ["call_id"] = id, ["execution"] = "client", ["status"] = "completed",
            ["tools"] = new JsonArray(specs.Select(s => JsonNode.Parse(s.GetRawText())).ToArray()),
        };
        return new(id, call.Clone(), Parse(output.ToJsonString()));
    }

    private IReadOnlyList<JsonElement> Tools(HashSet<CodexToolIdentity> loaded)
        => [.. (direct ?? []), .. registry.CreateModelTools(loaded), Spec];

    internal async Task<IReadOnlyList<JsonElement>> RestoreAsync(IReadOnlyList<JsonElement> history, CancellationToken ct)
    {
        var pending = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var resolving = false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var loaded = new HashSet<CodexToolIdentity>();
        foreach (var item in history)
        {
            ct.ThrowIfCancellationRequested();
            var type = CodexRealtimeProtocol.Text(item, "type");
            if (type is "tool_search_call")
            {
                if (resolving && pending.Count != 0 || !ValidCall(item)) throw Invalid();
                var id = item.GetProperty("call_id").GetString() ?? throw Invalid();
                if (pending.Count >= 16 || !ids.Add(id)) throw Invalid();
                resolving = false;
                pending.Add(id, item);
                loaded.Clear();
            }
            else if (type is "tool_search_output")
            {
                var id = CodexRealtimeProtocol.Text(item, "call_id") ?? throw Invalid();
                resolving = true;
                if (!pending.Remove(id, out var call)) throw Invalid();
                var receipt = Resolve(call, loaded);
                if (!JsonElement.DeepEquals(receipt.Output, item) ||
                    !await journal.MatchesAsync(receipt, ct).ConfigureAwait(false)) throw Invalid();
            }
            else
            {
                if (pending.Count != 0 && (resolving || type is not ("function_call" or "custom_tool_call" or
                    "function_call_output" or "custom_tool_call_output" or "reasoning" or "message")))
                    throw Invalid();
                loaded.Clear();
            }
        }
        if (pending.Count != 0 || history.Any(item =>
            CodexRealtimeProtocol.Text(item, "type") is "function_call" or "custom_tool_call" or "function_call_output" or "custom_tool_call_output" &&
            CodexRealtimeProtocol.Text(item, "call_id") is { } id && ids.Contains(id))) throw Invalid();
        return Tools(loaded);
    }

    internal async Task<IReadOnlyList<JsonElement>> CommitAsync(JsonElement[] searches,
        HashSet<string> seen, List<JsonElement> input, CancellationToken ct)
    {
        var loaded = new HashSet<CodexToolIdentity>();
        var batch = new List<CodexToolDiscoveryReceipt>();
        foreach (var call in searches)
        {
            ct.ThrowIfCancellationRequested();
            var receipt = Resolve(call, loaded);
            if (!seen.Add(receipt.CallId) || seen.Count > 65536)
                throw new CodexProtocolException("Repeated or excessive tool search call ID.");
            batch.Add(receipt);
        }
        var next = Tools(loaded);
        if (batch.Count != 0)
        {
            await journal.CommitAsync(batch.AsReadOnly(), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            input.AddRange(batch.Select(r => r.Output));
        }
        return next;
    }
}
