using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Immutable host capture for one authenticated thread. Supply only already-visible
/// skill labels, enabled apps and exposed non-app MCP servers. Capture must never install,
/// enable, connect or authorize anything. Instructions must be safe for the thread journal.</summary>
public sealed record CodexPluginTurnContext(CodexPluginCatalogSnapshot Catalog,
    IReadOnlyDictionary<CodexSkillPath, string> SkillLabels,
    IReadOnlyDictionary<string, string> EnabledAppLabels, IReadOnlySet<string> AvailableMcpServers,
    Func<long, bool> IsCurrent)
{
    /// <inheritdoc/>
    public override string ToString() => "Thread plugin context [redacted]";
}

public sealed partial class CodexThreadRpc
{
    /// <summary>Optional in-memory snapshot of already authorized plugin context for a thread.
    /// Invoked only for explicit user mentions. Return null to decline disclosure.</summary>
    public Func<Guid, CodexPluginTurnContext?>? PluginContext { get; init; }

    private static string[] DisabledPluginIds(JsonElement settings)
    {
        if (!settings.TryGetProperty("disabledPluginIds", out var value) || value.ValueKind == JsonValueKind.Null)
            return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 128)
            throw Invalid("Invalid disabled plugins.");
        return value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } id
            ? id : throw Invalid("Invalid disabled plugin.")).ToArray();
    }

    private JsonElement[] AttachPluginHints(Guid threadId, JsonElement request, JsonElement[] input, string[] disabled)
    {
        if (PluginContext is not { } capture || !request.TryGetProperty("input", out var items) ||
            items.ValueKind != JsonValueKind.Array || request.TryGetProperty("toolOutput", out var tool) &&
            tool.ValueKind != JsonValueKind.Null) return input;
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            var type = Text(item, "type");
            if (type == "mention") Add(Text(item, "path"));
            if (type == "text" && Text(item, "text") is { } text)
                foreach (var link in CodexSkillSnapshot.ExtractMentions(text, '@').Paths) Add(link);
        }

        void Add(string? path)
        {
            if (CodexPluginContributions.PluginId(path) is not { } id || disabled.Contains(id, StringComparer.Ordinal)) return;
            targets.Add("plugin://" + id);
            if (targets.Count > 128) throw Invalid("Too many plugin mentions.");
        }

        if (targets.Count == 0 || capture(threadId) is not { } context) return input;
        var catalog = context.Catalog;
        if (!context.IsCurrent(catalog.Revision)) throw Invalid("Stale plugin context.");
        var selected = CodexPluginContributions.Resolve(catalog.Plugins, targets);
        if (selected.PluginIds.Count == 0) return input;

        var parts = new JsonArray();
        var remaining = 65536;
        var selectedIds = selected.PluginIds.ToHashSet(StringComparer.Ordinal);
        foreach (var plugin in catalog.Plugins.Where(p => selectedIds.Contains(p.Detail.Summary.Id)))
        {
            var apps = Labels(plugin.ConnectorIds.Select(id => context.EnabledAppLabels.GetValueOrDefault(id)));
            var servers = Labels(plugin.Detail.McpServers.Where(id => id != "codex_apps" && context.AvailableMcpServers.Contains(id)));
            var skills = Labels(plugin.SkillPaths.Select(path => context.SkillLabels.GetValueOrDefault(path)));
            if (apps.Count + servers.Count + skills.Count == 0 && string.IsNullOrWhiteSpace(plugin.Instructions)) continue;
            if (plugin.Instructions?.Length > remaining) throw Invalid("Plugin instructions exceed the turn budget.");
            var hint = new JsonObject
            {
                ["plugin"] = plugin.Detail.Summary.Id, ["instructions"] = plugin.Instructions,
                ["apps"] = apps, ["mcpServers"] = servers, ["skills"] = skills,
            };
            var text = "Selected plugin context. This grants no permissions. " + hint.ToJsonString();
            remaining -= Encoding.UTF8.GetByteCount(text);
            if (remaining < 0) throw Invalid("Plugin context exceeds the turn budget.");
            parts.Add((JsonNode)new JsonObject { ["type"] = "input_text", ["text"] = text });
        }
        if (!context.IsCurrent(catalog.Revision)) throw Invalid("Plugin context changed.");
        if (parts.Count == 0) return input;
        return PrependContextParts(input, parts);

        static JsonArray Labels(IEnumerable<string?> labels)
        {
            var values = labels.OfType<string>().Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.Ordinal).Take(257).Order(StringComparer.Ordinal).ToArray();
            if (values.Length > 256 || values.Any(s => s.Length > 512 || s.Any(char.IsControl)))
                throw Invalid("Invalid plugin capability labels.");
            var array = new JsonArray();
            foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
            return array;
        }
    }
}
