using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Exact V1 resume request for host authorization, including the graph revision
/// against which the target and its active parent must be checked.</summary>
public sealed record CodexAgentResumeRequest(string AccountId, Guid RootThreadId, Guid CallerThreadId,
    Guid TurnId, string CallId, Guid TargetThreadId, string GraphRevision, int TargetDepth);

/// <summary>Opt-in multi_agent_v1.resume_agent for a stored agent. The host must check depth and
/// execution policy. Resuming restores availability without launching a worker.</summary>
public sealed class CodexAgentResumeToolV1
{
    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly Guid caller;
    private readonly CodexAgentMessageToolsV2 admission;
    private readonly Func<CodexAgentResumeRequest, CancellationToken, ValueTask<bool>> authorize;

    /// <summary>Bind to an authenticated tree, caller and exact resume policy.</summary>
    public CodexAgentResumeToolV1(CodexThreadStore store, Guid rootThreadId, Guid callerThreadId,
        Func<CodexAgentResumeRequest, CancellationToken, ValueTask<bool>> authorize)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(authorize);
        this.store = store;
        root = rootThreadId;
        caller = callerThreadId;
        this.authorize = authorize;
        admission = new(store, root, caller, CodexAgentWaitToolV1.Scope);
    }

    /// <summary>Namespaced definition for a host enabling V1 resumption.</summary>
    public IReadOnlyList<JsonElement> Tools => CodexAgentMessageToolsV2.Wrap([new JsonObject
    {
        ["type"] = "function", ["name"] = "resume_agent", ["strict"] = false,
        ["description"] = "Resume an existing agent by id and return its status.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("id"),
            ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string" } },
        },
        ["output_schema"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("status"),
            ["properties"] = new JsonObject { ["status"] = CodexAgentToolsV2.StatusSchema() },
        },
    }], CodexAgentWaitToolV1.Scope);

    /// <summary>Accept only the exact V1 function.</summary>
    public bool Handles(CodexToolCall call) => call.Kind == CodexToolCallKind.Function &&
        call.Name == "resume_agent" && call.Namespace == CodexAgentWaitToolV1.Scope;

    internal static bool TryTarget(string input, out Guid target)
    {
        target = default;
        using var doc = CodexAgentToolArguments.Read(input);
        if (doc is null) return false;
        var args = doc.RootElement;
        return args.ValueKind == JsonValueKind.Object && args.EnumerateObject().Count() == 1 &&
            args.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.String &&
            Guid.TryParseExact(value.GetString(), "D", out target) && target != Guid.Empty;
    }

    private static CodexToolOutput Reject(string message) =>
        new(message) { Outcome = CodexToolOutcome.CompletedUnsuccessful };

    /// <summary>Claim one original dispatch and resume only at its approved revision.
    /// A lost storage acknowledgement is propagated and must not be replayed.</summary>
    public async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!Handles(call)) throw new InvalidOperationException("Expected V1 resume_agent.");
        var (context, turn) = await admission.ClaimAsync(call, cancellationToken).ConfigureAwait(false);
        if (!TryTarget(call.Input, out var target)) return Reject("invalid agent id");
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        if (target == root || directory.RestoreChain(caller).Any(a => a.ThreadId == target) || target == caller)
            return Reject("agent not found");
        CodexNamedAgentIdentity identity;
        try
        {
            identity = directory.GetRecorded(target);
            if (identity.ParentThreadId is not { } parent || identity.SpawnOrigin is null)
                return Reject("agent not found");
            _ = directory.GetActive(parent);
        }
        catch (KeyNotFoundException) { return Reject("agent not found"); }

        var request = new CodexAgentResumeRequest(directory.Graph.AccountId, root, caller, turn.Id,
            call.Id, target, directory.Graph.Revision, identity.Path.Count(ch => ch == '/') - 1);
        if (!await authorize(request, cancellationToken).ConfigureAwait(false)) return Reject("agent not found");
        cancellationToken.ThrowIfCancellationRequested();
        var document = await store.ReadAsync(target, cancellationToken).ConfigureAwait(false);
        if (document.ArchivedAt is not null || document.AccountId != request.AccountId)
            return Reject("agent not found");
        var key = target.ToString("D");
        JsonElement Item(string status, JsonObject states) => CodexAgentMessageToolsV2.Element(new JsonObject
        {
            ["type"] = "collabAgentToolCall", ["id"] = call.Id, ["tool"] = "resumeAgent", ["status"] = status,
            ["senderThreadId"] = caller.ToString("D"), ["receiverThreadIds"] = new JsonArray(key),
            ["prompt"] = null, ["model"] = null, ["reasoningEffort"] = null, ["agentsStates"] = states,
        });
        await context.ObserveAsync(CodexNativeArtifactStage.Started, Item("inProgress", new JsonObject()),
            cancellationToken).ConfigureAwait(false);
        try
        {
            await store.SetSpawnEdgeStatusAsync(root, request.GraphRevision, target, CodexThreadSpawnEdgeStatus.Open, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (CodexThreadConflictException)
        {
            await context.ObserveAsync(CodexNativeArtifactStage.Completed, Item("failed", new JsonObject()),
                cancellationToken).ConfigureAwait(false);
            return Reject("agent is busy or graph changed");
        }

        // Read the actual stored state. Restoring an edge never executes a turn.
        var last = (await store.ReadAsync(target, cancellationToken).ConfigureAwait(false)).Turns.LastOrDefault();
        var state = last?.Status switch
        {
            "completed" => "completed",
            "failed" => "errored",
            "interrupted" when last.AgentStop?.Kind == CodexAgentStopKind.Shutdown => "shutdown",
            "interrupted" => "interrupted",
            "inProgress" => "running",
            _ => "pending_init",
        };
        var message = state == "completed" && last is not null
            ? CodexAgentCompletedResult.FromCompletedTurn(target, last).Content
            : state == "errored" ? last?.AgentStop?.PublicDiagnostic ?? "Agent failed." : null;
        var states = new JsonObject { [key] = new JsonObject { ["status"] = state, ["message"] = message } };
        await context.ObserveAsync(CodexNativeArtifactStage.Completed,
            Item(state == "errored" ? "failed" : "completed", states), cancellationToken).ConfigureAwait(false);
        JsonNode? wire = state is "completed" or "errored" ? new JsonObject { [state] = message } : JsonValue.Create(state);
        return new(new JsonObject { ["status"] = wire }.ToJsonString())
            { Outcome = CodexToolOutcome.CompletedSuccess };
    }
}
