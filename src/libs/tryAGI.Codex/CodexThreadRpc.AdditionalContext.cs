using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexThreadRpc
{
    /// <summary>Authorize developer context for a specific thread, key and exact value.
    /// Absent by default. A caller-supplied kind alone never grants developer authority.</summary>
    public Func<Guid, string, string, bool>? AuthorizeApplicationContext { get; init; }

    private JsonElement[] WithAdditionalContext(JsonElement p, JsonElement[] input, out string? contextSet)
    {
        contextSet = null;
        if (!p.TryGetProperty("additionalContext", out var map) || map.ValueKind == JsonValueKind.Null)
            return input;
        if (map.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(map.GetRawText()) > 1_048_576)
            throw Invalid("Expected a bounded additional context map.");
        var items = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        var thread = Id(p, "threadId");
        foreach (var property in map.EnumerateObject())
        {
            var key = property.Name;
            var entry = property.Value;
            if (items.Count >= 64 || key.Length is 0 or > 256 || items.ContainsKey(key) ||
                entry.ValueKind != JsonValueKind.Object || entry.EnumerateObject().GroupBy(x => x.Name).Any(g => g.Count() > 1))
                throw Invalid("Invalid or duplicate context entry.");
            ValidateFields(entry, ["kind", "name", "value"]);
            var value = Text(entry, "value") ?? throw Invalid("Missing context value.");
            if (Encoding.UTF8.GetByteCount(value) > 40_000) throw Invalid("Context value exceeds the native byte limit.");
            var name = Text(entry, "name");
            switch (Text(entry, "kind"))
            {
                case "application":
                    if (!char.IsAsciiLetter(key[0]) || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
                        AuthorizeApplicationContext?.Invoke(thread, key, value) != true)
                        throw Invalid("Application context requires host authorization.");
                    items.Add(key, Element(new JsonObject
                    {
                        ["type"] = "message", ["role"] = "developer",
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "input_text", ["text"] = $"<{key}>{value}</{key}>",
                        }),
                    }));
                    break;
                case "untrusted":
                    if (name is null)
                    {
                        name = new string(key.Replace(' ', '_').Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Take(128).ToArray());
                        if (name.Length == 0) name = "untrusted_content";
                    }
                    if (name.Length is 0 or > 128 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                        throw Invalid("Invalid context tool name.");
                    items.Add(key, Element(new JsonObject
                    {
                        ["type"] = "function_call_output", ["namespace"] = "agent", ["name"] = name, ["output"] = value,
                    }));
                    break;
                default:
                    throw Invalid("Unsupported context kind.");
            }
        }
        // The empty marker belongs to the delivered input. It survives until the next selection.
        contextSet = items.Count == 0 ? string.Empty : Guid.NewGuid().ToString("N");
        return [.. items.Values, .. input];
    }
}
