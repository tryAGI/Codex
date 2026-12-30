using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Model-facing projections for already normalized external function schemas.
/// Keep the original for host-side validation. Compaction never authorizes a call.</summary>
public static class CodexToolSchemaCompaction
{
    /// <summary>Rust 0.180.0 default compact schema budget, in UTF-8 bytes.</summary>
    public const int DefaultBudget = 5000;

    /// <summary>Produce a separate registration for discovery. Strict definitions and custom
    /// tools are preserved verbatim. Unsupported or lossy protected schemas fail closed.</summary>
    public static CodexRegisteredTool CompactForDiscovery(this CodexRegisteredTool tool, int budget = DefaultBudget)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        var definition = tool.Definition;
        CodexCommandExecution.EnsureUniqueFields(definition);
        if (definition.GetProperty("type").GetString() != "function" ||
            definition.TryGetProperty("strict", out var strict) && strict.GetBoolean() ||
            !definition.TryGetProperty("parameters", out var input)) return tool;
        if (input.ValueKind != JsonValueKind.Object ||
            input.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "null")
            throw new ArgumentException("Expected normalized function parameters.", nameof(tool));
        if (Size(input) <= budget) return tool;
        var copy = JsonNode.Parse(definition.GetRawText()) as JsonObject ?? throw new JsonException();
        var schema = copy["parameters"] as JsonObject ?? throw new JsonException();
        var projected = definition;
        foreach (var pass in new[] { Pass.Descriptions, Pass.Definitions, Pass.Depth, Pass.Compositions })
        {
            Apply(schema, pass, 0);
            if (pass == Pass.Definitions)
            {
                schema.Remove("$defs");
                schema.Remove("definitions");
            }
            using var document = JsonDocument.Parse(copy.ToJsonString());
            projected = document.RootElement.Clone();
            if (Size(projected.GetProperty("parameters")) <= budget) break;
        }
        var output = projected.GetProperty("parameters");
        if (Protected(input) && (Size(output) > budget || !Preserved(input, output)))
            throw new InvalidOperationException("Compaction cannot preserve protected function parameters.");
        return tool with { Definition = projected };
    }

    private enum Pass { Descriptions, Definitions, Depth, Compositions }

    private static bool LocalReference(string? value)
    {
        if (value is null || !value.StartsWith('#')) return false;
        var pointer = Uri.UnescapeDataString(value[1..]);
        if (!pointer.StartsWith("/$defs/", StringComparison.Ordinal) &&
            !pointer.StartsWith("/definitions/", StringComparison.Ordinal)) return false;
        for (var i = 0; i < pointer.Length; i++)
            if (pointer[i] == '~' && (++i == pointer.Length || pointer[i] is not ('0' or '1'))) return false;
        return true;
    }

    private static void Apply(JsonNode? value, Pass pass, int depth)
    {
        if (value is JsonArray list)
        {
            foreach (var child in list) Apply(child, pass, depth);
            return;
        }
        if (value is not JsonObject map) return;
        var composition = map.ContainsKey("anyOf") || map.ContainsKey("oneOf") || map.ContainsKey("allOf");
        if (pass == Pass.Descriptions) map.Remove("description");
        if (pass == Pass.Definitions && LocalReference(map["$ref"]?.GetValue<string>()) ||
            pass == Pass.Depth && depth >= 3 && (composition || map.ContainsKey("properties") ||
                map.ContainsKey("items") || map.ContainsKey("additionalProperties") || map.ContainsKey("$ref")) ||
            pass == Pass.Compositions && composition)
        {
            map.Clear();
            return;
        }
        foreach (var pair in map)
        {
            if (pair.Key == "properties" || pass == Pass.Descriptions && pair.Key is "$defs" or "definitions")
            {
                if (pair.Value is JsonObject children)
                    foreach (var child in children) Apply(child.Value, pass, depth + 1);
            }
            else if (pair.Key is "items" or "anyOf" or "oneOf" or "allOf" or "additionalProperties")
                Apply(pair.Value, pass, depth + 1);
        }
    }

    private static bool Protected(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object &&
        (node.TryGetProperty("encrypted", out var marker) && marker.ValueKind == JsonValueKind.True ||
         node.TryGetProperty("items", out var items) && Protected(items) ||
         node.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object &&
            props.EnumerateObject().Any(p => Protected(p.Value)));

    private static bool Preserved(JsonElement before, JsonElement after)
    {
        if (before.ValueKind != JsonValueKind.Object) return true;
        if (after.ValueKind != JsonValueKind.Object) return !Protected(before);
        if (before.TryGetProperty("encrypted", out var marker) && marker.ValueKind == JsonValueKind.True &&
            (!after.TryGetProperty("encrypted", out var actual) || actual.ValueKind != JsonValueKind.True)) return false;
        if (before.TryGetProperty("items", out var items))
        {
            after.TryGetProperty("items", out var projectedItems);
            if (!Preserved(items, projectedItems)) return false;
        }
        if (!before.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return true;
        after.TryGetProperty("properties", out var child);
        foreach (var p in properties.EnumerateObject())
        {
            JsonElement other = default;
            if (child.ValueKind == JsonValueKind.Object) child.TryGetProperty(p.Name, out other);
            if (!Preserved(p.Value, other)) return false;
        }
        return true;
    }

    // Count compact UTF-8, independent of whitespace and System.Text.Json's ASCII escaping.
    private static long Quoted(string text)
    {
        long bytes = 2L + Encoding.UTF8.GetByteCount(text);
        foreach (var c in text)
            bytes += c switch
            {
                '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' => 1,
                < ' ' => 5,
                _ => 0
            };
        return bytes;
    }

    private static long Size(JsonElement value)
    {
        long bytes = 2;
        var separator = 0;
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    bytes += separator + Size(item);
                    separator = 1;
                }
                return bytes;
            case JsonValueKind.Object:
                foreach (var item in value.EnumerateObject())
                {
                    bytes += separator + Quoted(item.Name) + 1 + Size(item.Value);
                    separator = 1;
                }
                return bytes;
            case JsonValueKind.String: return Quoted(value.GetString() ?? "");
            default: return value.GetRawText().Length;
        }
    }
}
