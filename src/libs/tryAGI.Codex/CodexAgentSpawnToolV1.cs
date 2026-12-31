using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>V1 spawn_agent for an authenticated parent. The durable mailbox supports a
/// message or a single text item. Media is never silently converted to text.</summary>
public sealed class CodexAgentSpawnToolV1
{
    private readonly CodexAgentSpawnToolV2 spawn;

    /// <summary>Require explicit role, model, depth and child identity admission by the host.</summary>
    public CodexAgentSpawnToolV1(CodexThreadStore store, Guid rootThreadId, Guid parentThreadId,
        CodexAgentSpawnPolicy policy)
    {
        spawn = new(store, rootThreadId, parentThreadId, policy, CodexAgentWaitToolV1.Scope);
    }

    /// <summary>V1 input and output schemas. Unlike V2 the caller never assigns a task name.</summary>
    public IReadOnlyList<JsonElement> Tools
    {
        get
        {
            var tool = spawn.Definition();
            var args = tool["parameters"]?.AsObject() ?? throw new InvalidOperationException();
            var properties = args["properties"]?.AsObject() ?? throw new InvalidOperationException();
            properties.Remove("task_name");
            properties.Remove("fork_turns");
            properties.Remove("environment_ids");
            properties["message"] = new JsonObject { ["type"] = "string" };
            properties["fork_context"] = new JsonObject { ["type"] = "boolean" };
            properties["items"] = new JsonObject
            {
                ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 1,
                ["items"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("type", "text"),
                    ["properties"] = new JsonObject
                    {
                        ["type"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("text") },
                        ["text"] = new JsonObject { ["type"] = "string" },
                    },
                },
            };
            args.Remove("required");
            tool["description"] = "Start an agent with either a message or a single text item. Set fork_context to inherit history.";
            tool["output_schema"] = new JsonObject
            {
                ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("agent_id", "nickname"),
                ["properties"] = new JsonObject
                {
                    ["agent_id"] = new JsonObject { ["type"] = "string" },
                    ["nickname"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                },
            };
            return CodexAgentMessageToolsV2.Wrap([tool], CodexAgentWaitToolV1.Scope);
        }
    }

    /// <summary>Match only the namespaced V1 function.</summary>
    public bool Handles(CodexToolCall call) => call.Namespace == CodexAgentWaitToolV1.Scope && spawn.Handles(call);

    /// <summary>Create the child and initial wake together. The host retains scheduling authority.</summary>
    public Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!Handles(call)) throw new InvalidOperationException("Expected V1 spawn_agent.");
        return spawn.ExecuteCoreAsync(call, true, cancellationToken);
    }

    internal static string? Normalize(CodexNativeToolArtifactContext context, string input, out string normalized)
    {
        normalized = string.Empty;
        using var doc = CodexAgentToolArguments.Read(input);
        if (doc is null) return "Invalid agent tool arguments.";
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return "Expected an argument object.";
        var args = new JsonObject();
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? message = null;
        JsonElement items = default;
        var history = false;
        foreach (var field in doc.RootElement.EnumerateObject())
        {
            if (!names.Add(field.Name)) return "Duplicate spawn field.";
            switch (field.Name)
            {
                case "fork_context" when field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    history = field.Value.GetBoolean();
                    break;
                case "items" when field.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Array:
                    items = field.Value;
                    break;
                case "message" when field.Value.ValueKind is JsonValueKind.Null or JsonValueKind.String:
                    message = field.Value.GetString();
                    break;
                case "model" or "agent_type" or "reasoning_effort" or "service_tier"
                    when field.Value.ValueKind is JsonValueKind.Null or JsonValueKind.String:
                    var value = field.Value.GetString();
                    if (field.Name == "agent_type") value = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                    args[field.Name] = value;
                    break;
                default: return "Invalid V1 spawn argument.";
            }
        }
        if (items.ValueKind == JsonValueKind.Array)
        {
            if (message is not null) return "Provide either message or items, but not both";
            if (items.GetArrayLength() == 0) return "Items can't be empty";
            if (items.GetArrayLength() != 1 || items[0].ValueKind != JsonValueKind.Object ||
                items[0].EnumerateObject().Count() != 2 || CodexRealtimeProtocol.Text(items[0], "type") != "text" ||
                CodexRealtimeProtocol.Text(items[0], "text") is not { } text)
                return "This host requires a single text item.";
            message = text;
        }
        if (message is null) return "Provide one of: message or items";
        // Internal graph name only. Never replace the original model call or its fingerprint.
        args["task_name"] = "v1_" + CodexAgentMessageToolsV2.DeliveryId(context.ThreadId, context.TurnId, context.CallId).ToString("N");
        args["message"] = message;
        args["fork_turns"] = history ? "all" : "none";
        normalized = args.ToJsonString();
        return null;
    }
}
