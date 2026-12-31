using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Native V2 list and interrupt tools, optionally including direct messages. Bind once
/// per authorized caller to the shared account/root runtime. Only install when the host permits
/// native delegation. The local execution registry does not claim ownership of remote work.</summary>
public sealed class CodexAgentToolsV2
{
    private readonly CodexNamedAgentRuntime runtime;
    private readonly Guid caller;
    private readonly bool directMessages;
    private readonly string? toolNamespace;
    private readonly CodexAgentMessageToolsV2 messages;

    internal bool Matches(CodexThreadStore store, Guid thread) =>
        ReferenceEquals(runtime.Store, store) && caller == thread;

    /// <summary>Use the same runtime for every participant. Set directMessages only when
    /// send_message and followup_task are enabled for this caller.</summary>
    public CodexAgentToolsV2(CodexNamedAgentRuntime runtime, Guid callerThreadId, bool directMessages,
        string? toolNamespace = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        this.runtime = runtime;
        caller = callerThreadId;
        this.directMessages = directMessages;
        this.toolNamespace = toolNamespace;
        messages = new(runtime.Store, runtime.Root, caller, toolNamespace);
    }

    private readonly CodexAgentSpawnToolV2? spawn;

    /// <summary>Enable spawn_agent only with an authorized host resolver.</summary>
    public CodexAgentSpawnPolicy? SpawnPolicy
    {
        get => spawn?.Policy;
        init => spawn = value is null ? null : new(runtime.Store, runtime.Root, caller, value, toolNamespace);
    }

    private readonly CodexAgentWaitToolV2? wait;

    /// <summary>Enable the optional wait_agent tool with the effective V2 timeout policy.
    /// Omitting the policy keeps wait_agent unavailable.</summary>
    public CodexAgentWaitTimeouts? WaitTimeouts
    {
        get => wait?.Timeouts;
        init => wait = value is null ? null : new(runtime.Store, runtime.Root, caller, value, toolNamespace);
    }

    /// <summary>Function definitions for CodexResponseOptions.Tools.</summary>
    public IReadOnlyList<JsonElement> Tools
    {
        get
        {
            var definitions = new List<JsonObject>();
            if (spawn is not null) definitions.Add(spawn.Definition());
            if (directMessages) definitions.AddRange(CodexAgentMessageToolsV2.MessageDefinitions());
            if (wait is not null) definitions.Add(wait.Definition());
            definitions.Add(Definition(false));
            definitions.Add(Definition(true));
            return CodexAgentMessageToolsV2.Wrap(definitions, toolNamespace);
        }
    }

    private static JsonObject Definition(bool interrupt)
    {
        var parameter = interrupt ? "target" : "path_prefix";
        var parameters = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = new JsonObject { [parameter] = new JsonObject { ["type"] = "string" } },
        };
        if (interrupt) parameters["required"] = new JsonArray("target");
        var status = StatusSchema();
        var statusField = new JsonObject { ["allOf"] = new JsonArray(status) };
        var output = interrupt ? ObjectSchema("previous_status", statusField)
            : ObjectSchema("agents", new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false,
                    ["required"] = new JsonArray("agent_name", "agent_status"),
                    ["properties"] = new JsonObject
                    {
                        ["agent_name"] = new JsonObject { ["type"] = "string" }, ["agent_status"] = statusField,
                    },
                },
            });
        return new JsonObject
        {
            ["type"] = "function", ["name"] = interrupt ? "interrupt_agent" : "list_agents",
            ["description"] = interrupt ? "Interrupt a worker's current turn and return its previous status."
                : "List live agents in this tree. Optionally filter by task path prefix.",
            ["strict"] = false, ["parameters"] = parameters, ["output_schema"] = output,
        };
    }

    internal static JsonObject StatusSchema() => new()
    {
        ["oneOf"] = new JsonArray(
            new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("pending_init", "running", "interrupted", "shutdown", "not_found") },
            ObjectSchema("completed", new JsonObject { ["type"] = new JsonArray("string", "null") }),
            ObjectSchema("errored", new JsonObject { ["type"] = "string" })),
    };

    private static JsonObject ObjectSchema(string key, JsonObject property) => new()
    {
        ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray(key),
        ["properties"] = new JsonObject { [key] = property },
    };

    /// <summary>Whether this adapter advertises the exact tool identity.</summary>
    public bool Handles(CodexToolCall call)
        => spawn?.Handles(call) == true || wait?.Handles(call) == true || directMessages && messages.Handles(call) ||
           call.Kind == CodexToolCallKind.Function && call.Name is "list_agents" or "interrupt_agent" &&
           CodexToolCalls.NormalizeNamespace(toolNamespace) == CodexToolCalls.NormalizeNamespace(call.Namespace);

    /// <summary>Execute an already admitted call. Interrupt acknowledges a request, never
    /// completion. Inspect the exact turn separately before relying on settlement.</summary>
    public async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!Handles(call)) throw new InvalidOperationException("Agent tool is not enabled.");
        if (spawn is not null && spawn.Handles(call))
            return await spawn.ExecuteAsync(call, cancellationToken).ConfigureAwait(false);
        if (wait is not null && wait.Handles(call))
            return await wait.ExecuteAsync(call, cancellationToken).ConfigureAwait(false);
        if (messages.Handles(call)) return await messages.ExecuteAsync(call, cancellationToken).ConfigureAwait(false);
        var (context, _) = await messages.ClaimAsync(call, cancellationToken).ConfigureAwait(false);
        var interrupt = call.Name == "interrupt_agent";
        if (!TryArgument(call.Input, interrupt, out var reference))
            return Error(interrupt ? "Expected one string target." : "Expected an optional string path_prefix.");
        var directory = await runtime.Store.ReadAgentIdentitiesAsync(runtime.Root, cancellationToken).ConfigureAwait(false);
        var sender = directory.GetActive(caller);
        string path;
        try { path = reference is null ? CodexAgentPath.Root : CodexAgentPath.Resolve(sender.Path, reference); }
        catch (ArgumentException) { return Error("Invalid agent path."); }
        var live = runtime.LocalInvocations();
        if (!interrupt)
        {
            var agents = new JsonArray();
            foreach (var identity in directory.RestorableDescendants.Prepend(directory.GetActive(runtime.Root))
                .Where(item => item.ThreadId == caller || live.ContainsKey(item.ThreadId))
                .OrderBy(item => item.Path, StringComparer.Ordinal))
            {
                if (path != CodexAgentPath.Root && path != identity.Path &&
                    !identity.Path.StartsWith(path + "/", StringComparison.Ordinal)) continue;
                agents.Add((JsonNode?)new JsonObject
                {
                    ["agent_name"] = identity.Path,
                    ["agent_status"] = identity.ThreadId == caller ? "running" : Status(live[identity.ThreadId]),
                });
            }
            return Success(new JsonObject { ["agents"] = agents });
        }
        CodexNamedAgentIdentity target;
        try { target = directory.Resolve(caller, path); }
        catch (KeyNotFoundException) { return Error($"live agent path `{path}` not found"); }
        if (target.ThreadId == runtime.Root) return Error("root is not a spawned agent");
        if (target.ThreadId == caller)
            return Error("an agent cannot interrupt itself; return your result and let the parent interrupt you if needed");

        var previous = "not_found";
        if (live.TryGetValue(target.ThreadId, out var captured))
        {
            var observed = await runtime.InterruptAsync(caller, target.ThreadId, captured.TurnId, cancellationToken)
                .ConfigureAwait(false);
            if (!observed.Requested) throw new CodexThreadConflictException();
            previous = Status(observed.Before);
        }
        else
        {
            // Rust accepts an unloaded idle worker. A running journal elsewhere is not idle.
            var record = await runtime.Store.ReadAsync(target.ThreadId, cancellationToken).ConfigureAwait(false);
            if (record.Turns.LastOrDefault()?.Status == "inProgress")
                return Error("The active agent belongs to another execution owner.");
        }
        await context.ObserveAsync(CodexNativeArtifactStage.Completed,
            CodexThreadStore.NamedAgentActivityItem(target, "interrupted", call.Id, null, null),
            cancellationToken).ConfigureAwait(false);
        return Success(new JsonObject { ["previous_status"] = previous });
    }

    private static string Status(CodexNamedAgentExecutionSnapshot snapshot) => snapshot.Status switch
    {
        CodexNamedAgentExecutionStatus.PendingAdmission => "pending_init",
        CodexNamedAgentExecutionStatus.Running => "running",
        _ => throw new InvalidDataException("Unexpected resident agent status."),
    };

    private static bool TryArgument(string input, bool interrupt, out string? value)
    {
        value = null;
        using var args = CodexAgentToolArguments.Read(input);
        if (args is null) return false;
        if (args.RootElement.ValueKind != JsonValueKind.Object) return false;
        var seen = false;
        foreach (var field in args.RootElement.EnumerateObject())
        {
            if (seen || field.Name != (interrupt ? "target" : "path_prefix")) return false;
            seen = true;
            if (!interrupt && field.Value.ValueKind == JsonValueKind.Null) continue;
            if (field.Value.ValueKind != JsonValueKind.String) return false;
            value = field.Value.GetString();
        }
        return !interrupt || seen;
    }

    private static CodexToolOutput Error(string message) => new(message) { Outcome = CodexToolOutcome.CompletedUnsuccessful };
    private static CodexToolOutput Success(JsonObject value) => new(value.ToJsonString()) { Outcome = CodexToolOutcome.CompletedSuccess };
}
