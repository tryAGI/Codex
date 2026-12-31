using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex;

/// <summary>Public handler metadata approved for disclosure to this connection.</summary>
public sealed record CodexHookDescription(ulong TimeoutSec, string? Command = null, string? Server = null,
    string? Tool = null, string? StatusMessage = null, ulong? AdditionalContextLimit = null, string? PluginId = null)
{
    /// <inheritdoc/>
    public override string ToString() => "Hook description [redacted]";
}

/// <summary>Host-resolved inventory including the selected environments for loaded threads.</summary>
public sealed record CodexHookInventory(string Cwd, CodexHookConfiguration Configuration,
    IReadOnlyDictionary<string, CodexHookDescription> Descriptions, IReadOnlyList<string> Warnings);

internal static class CodexInventoryParams
{
    internal static T Read<T>(JsonElement? value, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            if (value is null) return JsonSerializer.Deserialize("{}", type) ?? throw Invalid();
            if (value.Value.ValueKind != JsonValueKind.Object) throw Invalid();
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.Value.EnumerateObject())
                if (!fields.Add(property.Name)) throw Invalid();
            return value.Value.Deserialize(type) ?? throw Invalid();
        }
        catch (JsonException) { throw Invalid(); }
    }

    internal static CodexThreadRpcException Invalid() => new(-32602, "Invalid inventory request.");
}

/// <summary>Read-only connection routes. The host must authorize each directory or loaded thread
/// and check snapshot freshness before disclosure. Null directory requests select the session cwd.</summary>
public sealed class CodexHookInventoryRpc
{
    private readonly Func<string?, string?, CancellationToken, ValueTask<CodexHookInventory>> resolve;
    private readonly Func<CodexHookInventory, bool> current;

    /// <summary>Native dispatcher routes.</summary>
    public IReadOnlyList<CodexNativeRpcRoute> Routes { get; }

    /// <summary>Bind host resolution (cwd, threadId, cancellation) and optional skill discovery.</summary>
    public CodexHookInventoryRpc(Func<string?, string?, CancellationToken, ValueTask<CodexHookInventory>> resolve,
        Func<CodexHookInventory, bool> current, CodexSkillRpc? skills = null)
    {
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.current = current ?? throw new ArgumentNullException(nameof(current));
        var routes = new List<CodexNativeRpcRoute> { new("hooks/list", ListAsync) };
        if (skills is not null)
            routes.Add(new("skills/list", (value, token) => skills.InvokeAsync("skills/list", value, token)));
        Routes = routes.AsReadOnly();
    }

    private async Task<JsonElement> ListAsync(JsonElement? value, CancellationToken ct)
    {
        var json = CodexAppServerContractsJson.Default;
        var request = CodexInventoryParams.Read(value, json.CodexAppServerHooksListParams);
        if (request.ThreadId is { } thread && (string.IsNullOrWhiteSpace(thread) || request.Cwds is not null)
            || request.Cwds?.Any(string.IsNullOrWhiteSpace) == true)
            throw CodexInventoryParams.Invalid();

        var snapshots = new List<CodexHookInventory>();
        if (request.Cwds is { Count: > 0 } directories)
        {
            foreach (var cwd in directories)
            {
                ct.ThrowIfCancellationRequested();
                snapshots.Add(await resolve(cwd, null, ct).ConfigureAwait(false));
            }
        }
        else snapshots.Add(await resolve(null, request.ThreadId, ct).ConfigureAwait(false));

        var data = snapshots.Select(Render).ToArray();
        ct.ThrowIfCancellationRequested();
        if (!snapshots.All(current)) throw new CodexThreadRpcException(-32600, "Hook inventory changed.");
        return JsonSerializer.SerializeToElement(new CodexAppServerHooksListResponse { Data = data },
            json.CodexAppServerHooksListResponse);
    }

    private static JsonElement Render(CodexHookInventory snapshot)
    {
        var hooks = new JsonArray();
        var errors = new JsonArray();
        var warnings = new JsonArray();
        foreach (var warning in snapshot.Warnings) warnings.Add((JsonNode?)JsonValue.Create(warning));
        foreach (var entry in snapshot.Configuration.Entries)
        {
            var d = entry.Definition;
            if (d.Builtin) continue;
            if (entry.Error is not null || !snapshot.Descriptions.TryGetValue(entry.Key, out var metadata)
                || string.IsNullOrEmpty(d.EventName) || d.HandlerType is not ("command" or "mcpTool" or "prompt" or "agent")
                || d.HandlerType == "command" && string.IsNullOrWhiteSpace(metadata.Command)
                || d.HandlerType == "mcpTool" && (string.IsNullOrWhiteSpace(metadata.Server) || string.IsNullOrWhiteSpace(metadata.Tool)))
            {
                errors.Add((JsonNode)new JsonObject { ["path"] = d.SourcePath, ["message"] = entry.Error ?? "Incomplete hook metadata." });
                continue;
            }
            var item = new JsonObject
            {
                ["key"] = entry.Key, ["eventName"] = char.ToLowerInvariant(d.EventName[0]) + d.EventName[1..],
                ["handlerType"] = d.HandlerType, ["matcher"] = entry.Matcher, ["timeoutSec"] = metadata.TimeoutSec,
                ["statusMessage"] = metadata.StatusMessage, ["additionalContextLimit"] = metadata.AdditionalContextLimit,
                ["sourcePath"] = d.SourcePath, ["source"] = d.Source, ["pluginId"] = metadata.PluginId,
                ["environmentId"] = d.EnvironmentId, ["displayOrder"] = d.DisplayOrder, ["enabled"] = entry.Enabled,
                ["isManaged"] = d.TrustStatus == "managed", ["currentHash"] = entry.CurrentHash, ["trustStatus"] = d.TrustStatus,
            };
            if (d.HandlerType == "command")
            {
                item["command"] = metadata.Command;
                item["async"] = d.ExecutionMode == "async";
            }
            else if (d.HandlerType == "mcpTool")
            {
                item["server"] = metadata.Server;
                item["tool"] = metadata.Tool;
            }
            hooks.Add((JsonNode)item);
        }
        using var document = JsonDocument.Parse(new JsonObject { ["cwd"] = snapshot.Cwd, ["hooks"] = hooks, ["warnings"] = warnings,
            ["errors"] = errors }.ToJsonString()); return document.RootElement.Clone();
    }
}
