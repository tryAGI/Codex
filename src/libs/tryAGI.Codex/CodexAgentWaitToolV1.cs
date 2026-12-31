using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Opt-in multi_agent_v1.wait_agent for an authenticated named tree. Bind to the
/// same store as the participating agents so committed changes wake the subscription.</summary>
public sealed class CodexAgentWaitToolV1
{
    internal const string Scope = "multi_agent_v1";
    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly Guid caller;
    private readonly CodexAgentMessageToolsV2 admission;

    /// <summary>Enable for a caller whose host permits V1 collaboration.</summary>
    public CodexAgentWaitToolV1(CodexThreadStore store, Guid rootThreadId, Guid callerThreadId)
    {
        admission = new(store, rootThreadId, callerThreadId, Scope);
        this.store = store;
        root = rootThreadId;
        caller = callerThreadId;
    }

    /// <summary>Namespaced function definition for CodexResponseOptions.Tools.</summary>
    public IReadOnlyList<JsonElement> Tools => CodexAgentMessageToolsV2.Wrap([new JsonObject
    {
        ["type"] = "function", ["name"] = "wait_agent", ["strict"] = false,
        ["description"] = "Wait until any target reaches a final status. A timeout returns empty status.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("targets"),
            ["properties"] = new JsonObject
            {
                ["targets"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                ["timeout_ms"] = new JsonObject { ["type"] = "number", ["description"] = "Milliseconds. Default 30000, min 10000, max 3600000." },
            },
        },
        ["output_schema"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("status", "timed_out"),
            ["properties"] = new JsonObject
            {
                ["status"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = CodexAgentToolsV2.StatusSchema() },
                ["timed_out"] = new JsonObject { ["type"] = "boolean" },
            },
        },
    }], Scope);

    /// <summary>Match only the V1 wait function.</summary>
    public bool Handles(CodexToolCall call) => call.Kind == CodexToolCallKind.Function &&
        call.Name == "wait_agent" && call.Namespace == Scope;

    internal static string? Parse(string input, out HashSet<Guid> targets, out int timeout)
    {
        targets = [];
        timeout = 30000;
        using var doc = CodexAgentToolArguments.Read(input);
        if (doc is null) return "Invalid agent tool arguments.";
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("targets", out var ids) ||
            ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0) return "agent ids must be non-empty";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in args.EnumerateObject())
            if (!seen.Add(field.Name)) return "Duplicate wait argument.";
        foreach (var value in ids.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var id))
                return "invalid agent id";
            targets.Add(id);
        }
        if (args.TryGetProperty("timeout_ms", out var ms) && ms.ValueKind != JsonValueKind.Null)
        {
            if (ms.ValueKind != JsonValueKind.Number || !ms.TryGetInt64(out var n)) return "Expected integer timeout_ms.";
            if (n <= 0) return "timeout_ms must be greater than zero";
            timeout = (int)Math.Clamp(n, 10000L, 3600000L);
        }
        return null;
    }

    private sealed record Final(string Status, string? Message = null)
    {
        internal JsonNode? Wire => Status is "completed" or "errored"
            ? new JsonObject { [Status] = Message } : JsonValue.Create(Status);
    }

    private async Task<Final?> ReadAsync(Guid id, CancellationToken ct)
    {
        var thread = await store.ReadAsync(id, ct).ConfigureAwait(false);
        var turn = thread.Turns.LastOrDefault();
        return turn?.Status switch
        {
            "completed" => new("completed", CodexAgentCompletedResult.FromCompletedTurn(id, turn).Content),
            "failed" => new("errored", turn.AgentStop?.PublicDiagnostic ?? "Agent failed."),
            "interrupted" when turn.AgentStop?.Kind == CodexAgentStopKind.Shutdown => new("shutdown"),
            "interrupted" => new("interrupted"),
            _ => null,
        };
    }

    /// <summary>Return the observed final statuses without consuming results or starting any worker.</summary>
    public async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!Handles(call)) throw new InvalidOperationException("Expected V1 wait_agent.");
        var (context, _) = await admission.ClaimAsync(call, cancellationToken).ConfigureAwait(false);
        if (Parse(call.Input, out var targets, out var timeout) is { } error)
            return new(error) { Outcome = CodexToolOutcome.CompletedUnsuccessful };

        using var subscription = store.SubscribeRuntimeObservations(capacity: 1);
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        _ = directory.GetActive(caller);
        var paths = new Dictionary<Guid, string>();
        var final = new Dictionary<Guid, Final>();
        foreach (var id in targets)
        {
            try { paths.Add(id, directory.GetActive(id).Path); }
            catch (KeyNotFoundException) { final.Add(id, new("not_found")); }
        }
        var states = new JsonObject();
        await context.ObserveAsync(CodexNativeArtifactStage.Started, Item(call.Id, "inProgress", paths.Keys, new JsonObject()),
            cancellationToken).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                directory = await store.ReadAgentIdentitiesAsync(root, deadline.Token).ConfigureAwait(false);
                _ = directory.GetActive(caller);
                foreach (var id in paths.Keys)
                {
                    try { _ = directory.GetActive(id); }
                    catch (KeyNotFoundException) { final[id] = new("not_found"); continue; }
                    if (await ReadAsync(id, deadline.Token).ConfigureAwait(false) is { } result) final[id] = result;
                }
                if (final.Count > 0) break;
                await subscription.Reader.ReadAsync(deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
        cancellationToken.ThrowIfCancellationRequested();
        var output = new JsonObject();
        foreach (var (id, result) in final)
        {
            output[paths.GetValueOrDefault(id) ?? id.ToString("D")] = result.Wire;
            if (result.Status != "not_found")
                states[id.ToString("D")] = new JsonObject { ["status"] = result.Status, ["message"] = result.Message };
        }
        var failed = final.Values.Any(v => v.Status is "not_found" or "errored");
        await context.ObserveAsync(CodexNativeArtifactStage.Completed,
            Item(call.Id, failed ? "failed" : "completed", final.Keys.Where(id => final[id].Status != "not_found"), states),
            cancellationToken).ConfigureAwait(false);
        return new(new JsonObject { ["status"] = output, ["timed_out"] = final.Count == 0 }.ToJsonString())
            { Outcome = CodexToolOutcome.CompletedSuccess };
    }

    private JsonElement Item(string id, string status, IEnumerable<Guid> ids, JsonObject states)
        => CodexAgentMessageToolsV2.Element(new JsonObject
        {
            ["type"] = "collabAgentToolCall", ["id"] = id, ["tool"] = "wait", ["status"] = status,
            ["senderThreadId"] = caller.ToString("D"),
            ["receiverThreadIds"] = new JsonArray(ids.Select(key => (JsonNode?)key.ToString("D")).ToArray()),
            ["prompt"] = null, ["model"] = null, ["reasoningEffort"] = null, ["agentsStates"] = states,
        });
}
