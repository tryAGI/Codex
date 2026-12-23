using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexThreadRpc
{
    /// <summary>Authorize developer context for a specific thread, key and exact value.
    /// Absent by default. A caller-supplied kind alone never grants developer authority.</summary>
    public Func<Guid, string, string, bool>? AuthorizeApplicationContext { get; init; }

    private JsonElement[] WithAdditionalContext(JsonElement p, JsonElement[] input, out string[]? contextSet)
    {
        contextSet = null;
        if (!p.TryGetProperty("additionalContext", out var map) || map.ValueKind == JsonValueKind.Null)
            return input;
        var thread = Id(p, "threadId");
        var context = RenderContext(map, (key, value) => AuthorizeApplicationContext?.Invoke(thread, key, value) == true,
            out var members);
        contextSet = members;
        return [.. context, .. input];
    }

    internal static JsonElement[] RenderContext(JsonElement map, Func<string, string, bool>? authorize, out string[] contextSet)
    {
        if (map.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(map.GetRawText()) > 1_048_576)
            throw Invalid("Expected a bounded additional context map.");
        var items = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in map.EnumerateObject())
        {
            var key = property.Name;
            var entry = property.Value;
            if (items.Count >= 64 || key.Length is 0 or > 256 || items.ContainsKey(key) ||
                entry.ValueKind != JsonValueKind.Object || entry.EnumerateObject().GroupBy(x => x.Name).Any(g => g.Count() > 1))
                throw Invalid("Invalid or duplicate context entry.");
            ValidateFields(entry, ["kind", "name", "value"]);
            var value = Text(entry, "value") ?? throw Invalid("Missing context value.");
            var rendered = TruncateContext(value);
            var name = Text(entry, "name");
            switch (Text(entry, "kind"))
            {
                case "application":
                    if (!char.IsAsciiLetter(key[0]) || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
                        authorize?.Invoke(key, value) != true)
                        throw Invalid("Application context requires host authorization.");
                    items.Add(key, Element(new JsonObject
                    {
                        ["type"] = "message", ["role"] = "developer",
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "input_text", ["text"] = $"<{key}>{rendered}</{key}>",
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
                        ["type"] = "function_call_output", ["namespace"] = "agent", ["name"] = name, ["output"] = rendered,
                    }));
                    break;
                default:
                    throw Invalid("Unsupported context kind.");
            }
        }
        contextSet = items.Select(entry => "k:" +
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(entry.Key))) +
            CodexRetainedJournalMetadata.ItemHash(entry.Value)).ToArray();
        return items.Values.ToArray();
    }

    // Rust codex-utils-string uses four UTF-8 bytes per approximate token. Its
    // marker is outside the budget and counts the excess before boundary rounding.
    internal static string TruncateContext(string value, int maxTokens = 10_000)
    {
        var budget = checked(maxTokens * 4);
        if (Encoding.UTF8.GetByteCount(value) <= budget) return value;
        var bytes = Encoding.UTF8.GetBytes(value);
        var left = budget / 2;
        var right = bytes.Length - budget / 2;
        while (left > 0 && (bytes[left] & 0xc0) == 0x80) left--;
        while (right < bytes.Length && (bytes[right] & 0xc0) == 0x80) right++;
        var omitted = (bytes.LongLength - budget + 3) / 4;
        return Encoding.UTF8.GetString(bytes, 0, left) +
            FormattableString.Invariant($"…{omitted} tokens truncated…") + Encoding.UTF8.GetString(bytes.AsSpan(right));
    }
}

/// <summary>Renders ordered user turns for one explicit untrusted submission history.
/// Instantiate per history. The caller owns the resulting inputs and must keep
/// the full prefix when sending a subsequent request. No tools are executed.</summary>
public sealed class CodexUntrustedContext
{
    private HashSet<string> active = new(StringComparer.Ordinal);

    /// <summary>Append changed untrusted entries followed by the supplied user message.
    /// Missing or null retains the previous snapshot. An empty map clears it.
    /// Application authority is never available through this entry point.</summary>
    public JsonElement[] RenderTurn(JsonElement user, JsonElement? additionalContext = null)
    {
        if (user.ValueKind != JsonValueKind.Object || CodexRealtimeProtocol.Text(user, "role") != "user" ||
            CodexRealtimeProtocol.Text(user, "type") is not (null or "message") || !user.TryGetProperty("content", out _))
            throw new ArgumentException("Expected a user message.", nameof(user));
        if (additionalContext is null or { ValueKind: JsonValueKind.Null }) return [user.Clone()];
        var items = CodexThreadRpc.RenderContext(additionalContext.Value, null, out var members);
        var result = CodexContextDelta.Filter([.. items, user.Clone()], active, members, out _);
        active = members.ToHashSet(StringComparer.Ordinal);
        return result;
    }
}

// A member references both the source key and the rendered item. A manifest
// records replacements even when a submission only removes keys. Neither travels
// on the Responses wire. A checkpoint can carry members without the manifest.
internal static class CodexContextDelta
{
    internal static string? Marker(JsonElement? metadata) =>
        metadata is { ValueKind: JsonValueKind.Object } data &&
        data.TryGetProperty("additional_context_set", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    internal static IEnumerable<(int Index, string Member)> Active(IEnumerable<(int Index, string? Marker)> newestFirst)
    {
        HashSet<string>? wanted = null;
        string? legacy = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (index, marker) in newestFirst)
        {
            if (marker is null) continue;
            if (marker.StartsWith("m:", StringComparison.Ordinal))
            {
                if (legacy is not null) yield break;
                if (wanted is null && seen.Count == 0)
                    wanted = marker[2..].Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                if (wanted?.Count == 0) yield break;
                continue;
            }
            if (marker.StartsWith("k:", StringComparison.Ordinal))
            {
                if (legacy is not null) yield break;
                if ((wanted is null || wanted.Remove(marker)) && seen.Add(marker))
                    yield return (index, marker);
                if (wanted?.Count == 0) yield break;
                continue;
            }
            // dev.322 snapshots grouped all entries under a single opaque id.
            if (marker.Length == 0 || wanted is not null || seen.Count != 0) yield break;
            legacy ??= marker;
            if (marker != legacy) yield break;
            yield return (index, marker);
        }
    }

    internal static HashSet<string> Restore(CodexThreadDocument thread)
    {
        IEnumerable<(int, string?)> History()
        {
            var checkpoint = thread.CompactionCheckpoint;
            for (var i = thread.Turns.Length - 1; i >= (checkpoint?.ThroughTurnCount ?? 0); i--)
            {
                var turn = thread.Turns[i];
                if (turn.Status != "completed" || turn.RetainedContextMetadata is not { } annotations) continue;
                foreach (var entry in annotations.OrderByDescending(e => e.Output).ThenByDescending(e => e.Index))
                    yield return (entry.Index, Marker(entry.Metadata));
            }
            if (checkpoint?.ProjectionMetadata is { } metadata)
                for (var i = metadata.Length - 1; i >= 0; i--) yield return (i, Marker(metadata[i]));
        }
        return Active(History()).Select(entry => entry.Member).ToHashSet(StringComparer.Ordinal);
    }

    internal static JsonElement[] Filter(IReadOnlyList<JsonElement> items, HashSet<string> active, string[] members,
        out string[] annotations)
    {
        var changed = new List<JsonElement>();
        var tags = new List<string>();
        for (var i = 0; i < members.Length; i++)
        {
            if (active.Contains(members[i])) continue;
            changed.Add(items[i]);
            tags.Add(members[i]);
        }
        changed.Add(items[^1]);
        tags.Add("m:" + string.Join(',', members));
        annotations = tags.ToArray();
        return changed.ToArray();
    }
}
