using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Untrusted V2 request and the authenticated source that asked to spawn it.
/// EnvironmentIds null requests inheritance. An empty list requests no environments.</summary>
public sealed record CodexAgentSpawnIntent(string AccountId, Guid RootThreadId, Guid ParentThreadId,
    Guid ParentTurnId, string CallId, string TaskName, string Message, bool FullHistory,
    string? AgentType, string? Model, string? ReasoningEffort, string? ServiceTier, IReadOnlyList<string>? EnvironmentIds)
{
    /// <inheritdoc/>
    public override string ToString() => "CodexAgentSpawnIntent [redacted]";
}

/// <summary>Trusted host decision for one exact intent. The host must restrict roles, models,
/// execution environments and permissions to the parent's grants. The settings are used as
/// provided, with no model-proposed values merged after authorization.</summary>
public sealed record CodexAgentSpawnGrant(Guid ChildThreadId, JsonElement EffectiveSettings, int MaximumDepth,
    string? Role = null, string? Nickname = null)
{
    /// <inheritdoc/>
    public override string ToString() => "CodexAgentSpawnGrant [redacted]";
}

/// <summary>Bound host resolver for the V2 spawn_agent tool. Return null to deny a request.
/// Resolve the complete child configuration and retain the child ID for recovery before returning.</summary>
public sealed record CodexAgentSpawnPolicy(
    Func<CodexAgentSpawnIntent, CancellationToken, Task<CodexAgentSpawnGrant?>> AuthorizeAsync)
{
    /// <summary>Expose the agent_type role selector.</summary>
    public bool AgentTypes { get; init; }
    /// <summary>Expose model and reasoning_effort overrides.</summary>
    public bool ModelOverrides { get; init; }
    /// <summary>Expose service_tier with model overrides.</summary>
    public bool ServiceTier { get; init; }
    /// <summary>Allow the caller to narrow the inheritable execution environments.</summary>
    public bool EnvironmentIds { get; init; }
    /// <summary>Return only the canonical task path, without a nickname.</summary>
    public bool HideMetadata { get; init; }
}

/// <summary>Opt-in V2 spawn_agent adapter. Commits the named child and first wake atomically.
/// A successful response confirms creation, not execution. The host schedules the existing
/// durable wake using CodexNamedAgentRuntime.</summary>
public sealed class CodexAgentSpawnToolV2
{
    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly Guid parent;
    private readonly string? toolNamespace;
    private readonly CodexAgentMessageToolsV2 admission;
    internal CodexAgentSpawnPolicy Policy { get; }

    /// <summary>Bind to one trusted resolver and the actual parent runner's store and identity.</summary>
    public CodexAgentSpawnToolV2(CodexThreadStore store, Guid rootThreadId, Guid parentThreadId,
        CodexAgentSpawnPolicy policy, string? toolNamespace = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(policy.AuthorizeAsync);
        admission = new(store, rootThreadId, parentThreadId, toolNamespace);
        if (!store.SupportsNamedAgentSpawn) throw new InvalidOperationException("Atomic named-agent creation unavailable.");
        this.store = store;
        root = rootThreadId;
        parent = parentThreadId;
        Policy = policy;
        this.toolNamespace = toolNamespace;
    }

    /// <summary>Enabled schema for CodexResponseOptions.Tools.</summary>
    public IReadOnlyList<JsonElement> Tools => CodexAgentMessageToolsV2.Wrap([Definition()], toolNamespace);

    internal JsonObject Definition()
    {
        static JsonObject Text() => new() { ["type"] = "string" };
        var properties = new JsonObject
        {
            ["task_name"] = Text(), ["message"] = new JsonObject { ["type"] = "string", ["encrypted"] = true },
            ["fork_turns"] = new JsonObject { ["type"] = "string", ["description"] = "Inherit all parent history (all, default) or none." },
        };
        if (Policy.AgentTypes) properties["agent_type"] = Text();
        if (Policy.ModelOverrides)
        {
            properties["model"] = Text();
            properties["reasoning_effort"] = Text();
            if (Policy.ServiceTier) properties["service_tier"] = Text();
        }
        if (Policy.EnvironmentIds)
            properties["environment_ids"] = new JsonObject { ["type"] = "array", ["items"] = Text(),
                ["description"] = "Restrict inherited environments. An empty list disables all environments." };
        var output = new JsonObject { ["task_name"] = Text() };
        if (!Policy.HideMetadata) output["nickname"] = new JsonObject { ["type"] = new JsonArray("string", "null") };
        return new JsonObject
        {
            ["type"] = "function", ["name"] = "spawn_agent", ["strict"] = false,
            ["description"] = "Create a named worker for a task. Use lowercase letters, digits and underscores for its name.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = properties,
                ["required"] = new JsonArray("task_name", "message"), ["additionalProperties"] = false,
            },
            ["output_schema"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = output, ["additionalProperties"] = false,
                ["required"] = Policy.HideMetadata ? new JsonArray("task_name") : new JsonArray("task_name", "nickname"),
            },
        };
    }

    /// <summary>Match only the advertised function and namespace.</summary>
    public bool Handles(CodexToolCall call) => call.Kind == CodexToolCallKind.Function &&
        call.Name == "spawn_agent" && CodexToolCalls.NormalizeNamespace(call.Namespace) ==
        CodexToolCalls.NormalizeNamespace(toolNamespace);

    /// <summary>Resolve and authorize a single live admitted dispatch. A lost acknowledgement
    /// may be reconciled by readback only. An uncertain spawn is never sent again.</summary>
    public Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(call, false, cancellationToken);

    internal async Task<CodexToolOutput> ExecuteCoreAsync(CodexToolCall call, bool v1, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!Handles(call)) throw new InvalidOperationException("Expected V2 spawn_agent.");
        var (context, turn) = await admission.ClaimAsync(call, cancellationToken).ConfigureAwait(false);
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        var caller = directory.GetActive(parent);
        var input = call.Input;
        if (v1 && CodexAgentSpawnToolV1.Normalize(context, call.Input, out input) is { } failure)
            return Error(failure);
        var error = Parse(context, input, out var intent);
        if (intent is null) return Error(error);
        string path;
        try { path = CodexAgentPath.Join(caller.Path, intent.TaskName); }
        catch (ArgumentException) { return Error("Invalid agent task name."); }
        if (directory.RestorableDescendants.Any(item => item.Path == path))
            return Error("Agent task name already in use.");
        var source = await store.ReadAsync(parent, cancellationToken).ConfigureAwait(false);
        if (source.Turns.LastOrDefault() is not { Status: "inProgress" } current ||
            current.Id != turn.Id || current.OwnerId != turn.OwnerId) throw new CodexThreadConflictException();
        var grant = await Policy.AuthorizeAsync(intent, cancellationToken).ConfigureAwait(false);
        if (grant is null) return Error("Agent creation was not authorized.");
        if (path.Count(c => c == '/') - 1 > grant.MaximumDepth) return Error("Agent depth limit reached.");
        var request = new CodexNamedAgentSpawnRequest(root, parent, source.Revision, directory.Graph.Revision,
            turn.Id, turn.OwnerId, call.Id, grant.ChildThreadId, intent.TaskName, grant.EffectiveSettings.Clone(),
            new(CodexAgentMessageToolsV2.DeliveryId(parent, turn.Id, call.Id), parent,
                CodexAgentMailMode.Followup, intent.Message), grant.MaximumDepth, grant.Role, grant.Nickname)
            { FullHistory = intent.FullHistory };
        CodexNamedAgentIdentity child;
        try { child = await store.SpawnNamedAgentAsync(request, cancellationToken).ConfigureAwait(false); }
        catch (IOException) when (!cancellationToken.IsCancellationRequested)
        {
            var recorded = await store.InspectNamedAgentSpawnAsync(request, cancellationToken).ConfigureAwait(false);
            if (recorded is null) throw;
            child = recorded;
        }
        await context.ObserveAsync(CodexNativeArtifactStage.Completed,
            CodexThreadStore.NamedAgentActivityItem(child, "started", call.Id, child.SpawnOrigin?.InitialModel,
                child.SpawnOrigin?.InitialReasoningEffort), cancellationToken).ConfigureAwait(false);
        if (v1)
            return new(new JsonObject
            {
                ["agent_id"] = child.ThreadId.ToString("D"), ["nickname"] = Policy.HideMetadata ? null : child.Nickname,
            }.ToJsonString()) { Outcome = CodexToolOutcome.CompletedSuccess };
        var answer = new JsonObject { ["task_name"] = child.Path };
        if (!Policy.HideMetadata) answer["nickname"] = child.Nickname;
        return new(answer.ToJsonString()) { Outcome = CodexToolOutcome.CompletedSuccess };
    }

    private static CodexToolOutput Error(string text) => new(text) { Outcome = CodexToolOutcome.CompletedUnsuccessful };

    private string Parse(CodexNativeToolArtifactContext context, string input, out CodexAgentSpawnIntent? intent)
    {
        intent = null;
        using var args = CodexAgentToolArguments.Read(input);
        if (args is null) return "Invalid agent tool arguments.";
        if (args.RootElement.ValueKind != JsonValueKind.Object) return "Expected an argument object.";
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        IReadOnlyList<string>? environments = null;
        foreach (var field in args.RootElement.EnumerateObject())
        {
            if (!fields.TryAdd(field.Name, null)) return "Duplicate spawn field.";
            if (field.Name == "environment_ids")
            {
                if (!Policy.EnvironmentIds) return "environment_ids is disabled";
                if (field.Value.ValueKind != JsonValueKind.Array) return "Expected an array of environment IDs.";
                var ids = new List<string>();
                foreach (var item in field.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } id)
                        return "Expected string environment IDs.";
                    ids.Add(id);
                }
                environments = ids.AsReadOnly();
                continue;
            }
            if (field.Name == "fork_context" && field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return "fork_context is not supported in MultiAgentV2; use fork_turns instead";
            if (field.Name is not ("task_name" or "message" or "fork_turns" or "agent_type" or
                "model" or "reasoning_effort" or "service_tier" or "fork_context")) return "Unknown spawn field.";
            if (field.Value.ValueKind == JsonValueKind.Null) continue;
            if (field.Value.ValueKind != JsonValueKind.String || field.Name == "fork_context")
                return "Unexpected spawn argument type.";
            fields[field.Name] = field.Value.GetString();
        }
        if (fields.GetValueOrDefault("task_name") is not { } task ||
            fields.GetValueOrDefault("message") is not { } message) return "Required task_name or message missing.";
        if (string.IsNullOrWhiteSpace(message)) return "Empty message can't be sent to an agent";
        if (Encoding.UTF8.GetByteCount(message) > CodexThreadStore.MaximumAgentMailBytes) return "Agent message exceeds mailbox capacity.";
        var role = fields.GetValueOrDefault("agent_type");
        var model = fields.GetValueOrDefault("model");
        var effort = fields.GetValueOrDefault("reasoning_effort");
        var tier = fields.GetValueOrDefault("service_tier");
        if (role is not null && !Policy.AgentTypes || (model is not null || effort is not null) && !Policy.ModelOverrides ||
            tier is not null && !(Policy.ModelOverrides && Policy.ServiceTier)) return "Spawn override is disabled.";
        var fork = fields.GetValueOrDefault("fork_turns")?.Trim();
        var history = !string.Equals(fork, "none", StringComparison.OrdinalIgnoreCase);
        if (history && !string.IsNullOrEmpty(fork) && !string.Equals(fork, "all", StringComparison.OrdinalIgnoreCase) &&
            (!ulong.TryParse(fork, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var count) || count == 0))
            return "fork_turns must be `none` or `all`";
        intent = new(context.AccountId, root, parent, context.TurnId, context.CallId, task, message,
            history, role, model, effort, tier, environments);
        return string.Empty;
    }
}
