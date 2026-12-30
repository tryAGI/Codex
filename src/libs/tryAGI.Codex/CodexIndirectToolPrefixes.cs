using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Host-supplied guidance for indirect tools. MCP bindings identify the
/// registered tool after namespace resolution. No namespace is inferred from its spelling.</summary>
public sealed record CodexIndirectToolPrefixes(
    IReadOnlyDictionary<string, string>? Namespaces = null,
    IReadOnlyDictionary<string, string>? McpServers = null,
    IReadOnlyDictionary<string, string>? BuiltinToolNamespaces = null,
    IReadOnlyDictionary<CodexToolIdentity, string>? McpBindings = null,
    IReadOnlyCollection<CodexToolIdentity>? BuiltinTools = null)
{
    /// <inheritdoc />
    public override string ToString() => "CodexIndirectToolPrefixes [redacted]";
}

// Rust tools/src/indirect_namespace_prefixes.rs resolves selectors before
// filtering empty values. An explicit empty selector can conflict with a nonempty one.
internal sealed class ResolvedToolPrefixes
{
    private readonly Dictionary<string, (string Text, string Source)> prefixes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> headers = new(StringComparer.Ordinal);

    internal ResolvedToolPrefixes(CodexIndirectToolPrefixes options,
        IReadOnlyDictionary<CodexToolIdentity, CodexRegisteredTool> tools)
    {
        if (options.Namespaces is { } direct)
            foreach (var (name, text) in direct) Add(name, text, $"namespaces.{name}");

        if (options.McpServers is { Count: > 0 } configured && options.McpBindings is { } bindings)
        {
            var servers = new Dictionary<string, string>(configured, StringComparer.Ordinal);
            foreach (var (identity, server) in bindings)
                if (tools.ContainsKey(identity) && servers.TryGetValue(server, out var text))
                    Add(identity.Namespace, text, $"mcp_servers.{server}");
        }

        if (options.BuiltinToolNamespaces is { } namespaces && options.BuiltinTools is { } builtins)
        {
            var registered = builtins.Where(tools.ContainsKey).Select(tool => tool.Namespace)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var (name, text) in namespaces)
            {
                if (!registered.Contains(name)) continue;
                if (prefixes.ContainsKey(name))
                    Add(name, text, $"builtin_tool_namespaces.{name}");
                else if (!string.IsNullOrWhiteSpace(text))
                    headers.Add(name, text.Trim());
            }
        }
    }

    private void Add(string name, string text, string source)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.Trim();
        if (prefixes.TryGetValue(name, out var old))
        {
            if (old.Text != text)
                throw new ArgumentException($"Conflicting indirect description prefixes for namespace `{name}`: `{old.Source}` and `{source}`.");
            return;
        }
        prefixes.Add(name, (text, source));
    }

    private static string Prepend(string prefix, string description) =>
        prefix.Length == 0 ? description : description.Length == 0 ? prefix : prefix + "\n\n" + description;

    internal string Header(string name, string description)
    {
        if (prefixes.TryGetValue(name, out var prefix)) return Prepend(prefix.Text, description);
        return headers.TryGetValue(name, out var text) ? Prepend(text, description) : description;
    }

    internal CodexRegisteredTool Flat(CodexRegisteredTool tool)
    {
        if (!prefixes.TryGetValue(tool.Identity.Namespace, out var prefix) || prefix.Text.Length == 0)
            return tool;
        var copy = JsonNode.Parse(tool.Definition.GetRawText()) as JsonObject ?? throw new JsonException();
        copy["description"] = Prepend(prefix.Text, copy["description"]?.GetValue<string>() ?? "");
        using var doc = JsonDocument.Parse(copy.ToJsonString());
        return tool with { Definition = doc.RootElement.Clone() };
    }
}
