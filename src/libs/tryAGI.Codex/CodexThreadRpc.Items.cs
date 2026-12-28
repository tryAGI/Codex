using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexThreadRpc
{
    private readonly record struct OutputDeferral(bool Commands, bool Mcp);

    private static OutputDeferral Deferral(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("deferOutput", out var value) || value.ValueKind == JsonValueKind.Null)
            return default;
        if (value.ValueKind != JsonValueKind.Object) throw Invalid("Expected deferOutput object.");
        ValidateFields(value, ["commandExecution", "mcpToolCall"]);
        foreach (var property in value.EnumerateObject())
            if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid("Expected boolean deferOutput flag.");
        return new(Flag(value, "commandExecution"), Flag(value, "mcpToolCall"));
    }

    // Only the fresh item projection is modified. Rehydration reads the same
    // committed observation, never re-executing a command or contacting MCP.
    private static bool DeferOutput(JsonObject item, OutputDeferral options)
    {
        if ((string?)item["status"] != "completed") return false;
        if (options.Commands && (string?)item["type"] == "commandExecution" &&
            item["exitCode"] is JsonValue code && code.TryGetValue<int>(out var exitCode) && exitCode == 0 &&
            item["aggregatedOutput"] is JsonValue output && output.TryGetValue<string>(out var text) && text.Length > 0)
        {
            item["aggregatedOutput"] = null;
            return true;
        }
        if (!options.Mcp || (string?)item["type"] != "mcpToolCall" || (string?)item["server"] == "codex_app" ||
            item["error"] is not null || item["mcpAppResourceUri"] is not null || item["mcpAppUi"] is not null ||
            item["appContext"] is { } app && (app is not JsonObject context || context["resourceUri"] is not null) ||
            item["result"] is not JsonObject result || result["structuredContent"] is not null ||
            result["_meta"] is not null || result["content"] is not JsonArray content) return false;
        var nonempty = false;
        foreach (var block in content)
        {
            if (block is not JsonObject { Count: 2 } fields ||
                fields["type"] is not JsonValue type || !type.TryGetValue<string>(out var kind) || kind != "text" ||
                fields["text"] is not JsonValue value || !value.TryGetValue<string>(out var part)) return false;
            var start = 0;
            while (start < part.Length && (char.IsWhiteSpace(part[start]) || part[start] == '\uFEFF')) start++;
            var trimmed = part.AsSpan(start);
            if (trimmed is ['{' or '[', ..] || trimmed.StartsWith("```", StringComparison.Ordinal) ||
                trimmed.StartsWith("~~~", StringComparison.Ordinal)) return false;
            nonempty |= part.Length > 0;
        }
        if (!nonempty) return false;
        content.Clear();
        return true;
    }

    private async Task<JsonElement> ReadItemsAsync(JsonElement p, CancellationToken ct)
    {
        ValidateFields(p, ["threadId", "turnId", "itemIds", "deferOutput"]);
        var deferral = Deferral(p);
        if (!p.TryGetProperty("turnId", out var turn) || turn.ValueKind != JsonValueKind.String)
            throw Invalid("turnId must be a string.");
        if (!p.TryGetProperty("itemIds", out var ids) || ids.ValueKind != JsonValueKind.Array
            || ids.GetArrayLength() is < 1 or > 100
            || ids.EnumerateArray().Any(id => id.ValueKind != JsonValueKind.String))
            throw Invalid("itemIds must contain 1 to 100 string IDs.");

        var thread = await store.ReadAsync(Id(p, "threadId"), ct).ConfigureAwait(false);
        if (Flag(thread.Settings, "ephemeral"))
            throw Invalid("Ephemeral threads do not support persisted item reads.");

        var selected = ids.EnumerateArray().Select(id => id.GetString()!).ToHashSet(StringComparer.Ordinal);
        var data = new JsonArray();
        // Missing IDs (including turns outside a fork's retained history) are not errors.
        // Filter in canonical stored order; duplicates in the request do not duplicate results.
        foreach (var storedTurn in thread.Turns.Where(t => t.Id.ToString() == turn.GetString()))
        {
            var previews = CodexThreadStore.ProjectRealtimeArtifactPreviews(thread, storedTurn.Id)
                .Where(item => selected.Contains(item["id"]!.GetValue<string>())).ToArray();
            foreach (var item in Items(storedTurn).Concat(previews))
            {
                ct.ThrowIfCancellationRequested();
                if (item["id"]?.GetValue<string>() is not { } id || !selected.Contains(id)) continue;
                data.Add((JsonNode)ItemEnvelope(storedTurn, item, deferral));
            }
        }

        return Element(new JsonObject { ["data"] = data });
    }
}
