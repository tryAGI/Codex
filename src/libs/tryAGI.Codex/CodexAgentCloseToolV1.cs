using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Exact V1 close request for host authorization, including the graph revision
/// against which the target and its descendants must be checked.</summary>
public sealed record CodexAgentCloseRequest(string AccountId, Guid RootThreadId, Guid CallerThreadId,
    Guid TurnId, string CallId, Guid TargetThreadId, string GraphRevision);

/// <summary>Authorize interruption of exactly these local invocations in addition to subtree closure.</summary>
public delegate ValueTask<bool> CodexAgentCloseInterruptPolicy(CodexAgentCloseRequest request,
    IReadOnlyList<CodexNamedAgentExecutionSnapshot> invocations, CancellationToken cancellationToken);

/// <summary>V1 subtree closure. By default only settled agents can be closed.</summary>
public sealed class CodexAgentCloseToolV1
{
    /// <summary>Optional separate permission to stop local turns before closing the subtree.</summary>
    public CodexAgentCloseInterruptPolicy? InterruptPolicy { get; init; }

    private readonly CodexNamedAgentRuntime runtime;
    private readonly Guid caller;
    private readonly CodexAgentMessageToolsV2 admission;
    private readonly Func<CodexAgentCloseRequest, CancellationToken, ValueTask<bool>> authorize;

    /// <summary>Bind to an authenticated tree, caller and exact close policy.</summary>
    public CodexAgentCloseToolV1(CodexNamedAgentRuntime runtime, Guid callerThreadId,
        Func<CodexAgentCloseRequest, CancellationToken, ValueTask<bool>> authorize)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(authorize);
        this.runtime = runtime;
        caller = callerThreadId;
        this.authorize = authorize;
        admission = new(runtime.Store, runtime.Root, caller, CodexAgentWaitToolV1.Scope);
    }

    /// <summary>Namespaced definition for a host enabling V1 closure.</summary>
    public IReadOnlyList<JsonElement> Tools => CodexAgentMessageToolsV2.Wrap([new JsonObject
    {
        ["type"] = "function", ["name"] = "close_agent", ["strict"] = false,
        ["description"] = InterruptPolicy is not null
            ? "Request shutdown of a worker and its descendants and return its status."
            : "Close a settled agent and its descendants and return its previous status.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("target"),
            ["properties"] = new JsonObject { ["target"] = new JsonObject { ["type"] = "string" } },
        },
        ["output_schema"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("previous_status"),
            ["properties"] = new JsonObject { ["previous_status"] = CodexAgentToolsV2.StatusSchema() },
        },
    }], CodexAgentWaitToolV1.Scope);

    /// <summary>Accept only the exact V1 function.</summary>
    public bool Handles(CodexToolCall call) => call.Kind == CodexToolCallKind.Function &&
        call.Name == "close_agent" && call.Namespace == CodexAgentWaitToolV1.Scope;

    internal static bool TryTarget(string input, out Guid target)
    {
        target = default;
        using var doc = CodexAgentToolArguments.Read(input);
        if (doc is null) return false;
        var args = doc.RootElement;
        return args.ValueKind == JsonValueKind.Object && args.EnumerateObject().Count() == 1 &&
            args.TryGetProperty("target", out var value) && value.ValueKind == JsonValueKind.String &&
            Guid.TryParseExact(value.GetString(), "D", out target) && target != Guid.Empty;
    }

    private static CodexToolOutput Reject(string message) =>
        new(message) { Outcome = CodexToolOutcome.CompletedUnsuccessful };

    /// <summary>Claim one original dispatch and close only at its approved revision.
    /// A lost storage acknowledgement is propagated and must not be replayed.</summary>
    public async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!Handles(call)) throw new InvalidOperationException("Expected V1 close_agent.");
        var (context, turn) = await admission.ClaimAsync(call, cancellationToken).ConfigureAwait(false);
        if (!TryTarget(call.Input, out var target)) return Reject("invalid agent id");
        var directory = await runtime.Store.ReadAgentIdentitiesAsync(runtime.Root, cancellationToken).ConfigureAwait(false);
        if (target == runtime.Root || directory.RestoreChain(caller).Any(a => a.ThreadId == target) || target == caller)
            return Reject("agent not found");
        try { _ = directory.GetActive(target); }
        catch (KeyNotFoundException) { return Reject("agent not found"); }

        var request = new CodexAgentCloseRequest(directory.Graph.AccountId, runtime.Root, caller, turn.Id,
            call.Id, target, directory.Graph.Revision);
        if (!await authorize(request, cancellationToken).ConfigureAwait(false)) return Reject("agent not found");
        cancellationToken.ThrowIfCancellationRequested();
        var key = target.ToString("D");
        JsonElement Item(string status, JsonObject states) => CodexAgentMessageToolsV2.Element(new JsonObject
        {
            ["type"] = "collabAgentToolCall", ["id"] = call.Id, ["tool"] = "closeAgent", ["status"] = status,
            ["senderThreadId"] = caller.ToString("D"), ["receiverThreadIds"] = new JsonArray(key),
            ["prompt"] = null, ["model"] = null, ["reasoningEffort"] = null, ["agentsStates"] = states,
        });
        await context.ObserveAsync(CodexNativeArtifactStage.Started, Item("inProgress", new JsonObject()),
            cancellationToken).ConfigureAwait(false);
        try
        {
            if (InterruptPolicy is null)
                await runtime.CloseSettledSubtreeAsync(caller, target, request.GraphRevision, cancellationToken)
                    .ConfigureAwait(false);
            else if (!await runtime.CloseLocalBranchAsync(request, directory, InterruptPolicy, cancellationToken)
                .ConfigureAwait(false))
            {
                await context.ObserveAsync(CodexNativeArtifactStage.Completed, Item("failed", new JsonObject()),
                    cancellationToken).ConfigureAwait(false);
                return Reject("agent closure was not authorized");
            }
        }
        catch (CodexThreadConflictException)
        {
            await context.ObserveAsync(CodexNativeArtifactStage.Completed, Item("failed", new JsonObject()),
                cancellationToken).ConfigureAwait(false);
            return Reject("agent is busy or graph changed");
        }

        // Closed edges retain history and prevent further wake admissions.
        var last = (await runtime.Store.ReadAsync(target, cancellationToken).ConfigureAwait(false)).Turns.LastOrDefault();
        var state = last?.Status switch
        {
            "completed" => "completed",
            "failed" => "errored",
            "interrupted" when last.AgentStop?.Kind == CodexAgentStopKind.Shutdown => "shutdown",
            "interrupted" => "interrupted",
            _ => "not_found",
        };
        var message = state == "completed" && last is not null
            ? CodexAgentCompletedResult.FromCompletedTurn(target, last).Content
            : state == "errored" ? last?.AgentStop?.PublicDiagnostic ?? "Agent failed." : null;
        var states = new JsonObject { [key] = new JsonObject { ["status"] = state, ["message"] = message } };
        await context.ObserveAsync(CodexNativeArtifactStage.Completed,
            Item(state is "errored" or "not_found" ? "failed" : "completed", states), cancellationToken).ConfigureAwait(false);
        JsonNode? previous = state is "completed" or "errored" ? new JsonObject { [state] = message } : JsonValue.Create(state);
        return new(new JsonObject { ["previous_status"] = previous }.ToJsonString())
            { Outcome = CodexToolOutcome.CompletedSuccess };
    }
}
