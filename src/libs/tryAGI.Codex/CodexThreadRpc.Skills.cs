using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Host-authorized skill discovery for the exact thread, account and connection.
/// The reader must recheck access to the canonical identity before returning journal-safe text.</summary>
public sealed record CodexSkillTurnContext(CodexSkillCatalog Catalog, CodexSkillSnapshot Snapshot,
    Func<CodexSkillReadRequest, CancellationToken, Task<string>> Read,
    IReadOnlyDictionary<string, int>? ConnectorSlugCounts = null,
    Func<string, CodexSkillPath?>? ResolvePath = null)
{
    /// <inheritdoc/>
    public override string ToString() => "Thread skill context [redacted]";
}

public sealed partial class CodexThreadRpc
{
    /// <summary>Optional authorized capture at admission. Resolve from this connection only.
    /// Callbacks must not reenter turn admission or trigger installation or authentication.</summary>
    public Func<Guid, CodexSkillTurnContext?>? SkillContext { get; init; }

    private static JsonElement[] PrependContextParts(JsonElement[] input, JsonArray parts)
    {
        // Additional Context uses the last item as its single user-message anchor.
        // Adding sibling messages would drop the extra items on a context delta.
        if (input.Length == 0 || Text(input[^1], "role") != "user" ||
            !input[^1].TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            throw Invalid("Expected a user message for extension context.");
        foreach (var part in content.EnumerateArray()) parts.Add(JsonNode.Parse(part.GetRawText()));
        var message = Object(input[^1]);
        message["content"] = parts;
        var result = input.ToArray();
        result[^1] = Element(message);
        if (Encoding.UTF8.GetByteCount(result[^1].GetRawText()) > 1048576)
            throw Invalid("Expanded user message exceeds the turn budget.");
        return result;
    }

    private async Task<JsonElement[]> AttachExtensionsAsync(Guid id, JsonElement request, JsonElement[] input,
        string[] disabled, CancellationToken ct)
    {
        var result = input;
        if (SkillContext is { } capture && request.TryGetProperty("input", out var items) &&
            items.ValueKind == JsonValueKind.Array && (!request.TryGetProperty("toolOutput", out var tool) ||
                tool.ValueKind == JsonValueKind.Null))
        {
            var inputs = new List<CodexUserInput>();
            foreach (var item in items.EnumerateArray())
            {
                if (Text(item, "type") == "skill")
                    inputs.Add(new CodexSkillInput(Text(item, "name") ?? throw Invalid("Missing skill name."),
                        Text(item, "path") ?? throw Invalid("Missing skill path.")));
                else if (Text(item, "type") == "text" && Text(item, "text") is { } text && text.Contains('$'))
                    inputs.Add(new CodexTextInput(text));
            }
            if (inputs.Count != 0)
            {
                var context = capture(id);
                if (context is null && inputs.Any(x => x is CodexSkillInput))
                    throw Invalid("Skill context is unavailable.");
                if (context is not null)
                {
                    var snapshot = context.Snapshot;
                    if (!Guid.TryParse(snapshot.Context.ThreadId, out var bound) || bound != id ||
                        !context.Catalog.IsCurrent(snapshot))
                        throw Invalid("Skill context is stale or belongs to another thread.");
                    var selected = snapshot.Select(inputs, context.ConnectorSlugCounts, context.ResolvePath)
                        .Where(entry => entry.Root.Enabled &&
                            !(entry.Root.PluginId is { } plugin && disabled.Contains(plugin, StringComparer.Ordinal)) &&
                            !(entry.Root.RemotePluginId is { } remote && disabled.Contains(remote, StringComparer.Ordinal)))
                        .ToArray();
                    if (selected.Length > 32) throw Invalid("Too many selected skills.");
                    foreach (var skill in inputs.OfType<CodexSkillInput>())
                    {
                        var exact = snapshot.Select([skill], context.ConnectorSlugCounts, context.ResolvePath);
                        if (exact.Count != 1 || !selected.Contains(exact[0]) || exact[0].Document.Name != skill.Name)
                            throw Invalid("Skill unavailable or ambiguous.");
                    }
                    var remaining = 65536;
                    async Task<string> Read(CodexSkillReadRequest access, CancellationToken token)
                    {
                        var body = await context.Read(access, token).ConfigureAwait(false);
                        remaining -= Encoding.UTF8.GetByteCount(body);
                        if (remaining < 0) throw Invalid("Skill context exceeds the turn budget.");
                        return body;
                    }
                    var instructions = await context.Catalog.ReadInstructionsAsync(snapshot.Context,
                        snapshot, selected, Read, ct).ConfigureAwait(false);
                    if (instructions.Errors.Count != 0 || instructions.Items.Count != selected.Length ||
                        !context.Catalog.IsCurrent(snapshot)) throw Invalid("Selected skill instructions unavailable.");
                    var parts = new JsonArray();
                    foreach (var instruction in instructions.Items)
                    {
                        var doc = instruction.Skill.Document;
                        var text = $"<skill>\n<name>{doc.Name}</name>\n<path>{doc.CanonicalPath}</path>\n{instruction.Contents}\n</skill>";
                        parts.Add((JsonNode)new JsonObject { ["type"] = "input_text", ["text"] = text });
                    }
                    if (parts.Count != 0) result = PrependContextParts(input, parts);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        result = AttachPluginHints(id, request, result, disabled);
        if (!ReferenceEquals(result, input)) validateInput?.Invoke(result);
        return result;
    }
}
