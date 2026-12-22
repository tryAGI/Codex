using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public static partial class CodexRetainedContext
{
    // Rust compact_audio::trim_request budgets decoded mono PCM16, independently of token charges.
    private const long MaximumAudioSamples = 64 * 1024 * 1024 / sizeof(short);

    internal static IReadOnlyList<CodexRetainedContextEntry> TrimCompactionAudio(
        IReadOnlyList<CodexRetainedContextEntry> history, CodexCompactionAudioAvailability snapshot)
    {
        var remaining = MaximumAudioSamples;
        var firstEdit = history.Count;
        var result = new List<CodexRetainedContextEntry>(history.Count);
        for (var index = history.Count - 1; index >= 0; index--)
        {
            var entry = history[index];
            var message = IsMessage(entry.Item);
            var field = message ? "content" : "output";
            if ((!message && Type(entry.Item) is not ("function_call_output" or "custom_tool_call_output")) ||
                Property(entry.Item, field) is not { ValueKind: JsonValueKind.Array } content)
            {
                result.Add(entry);
                continue;
            }

            var parts = content.EnumerateArray().ToArray();
            bool[]? keep = null;
            for (var i = parts.Length - 1; i >= 0; i--)
            {
                if (parts[i].ValueKind != JsonValueKind.Object || Type(parts[i]) != "input_audio") continue;
                var cost = snapshot.Samples(FileId(parts[i]), Text(parts[i], "audio_url"));
                // A single newest clip is always submitted for provider validation.
                if (remaining == MaximumAudioSamples || cost <= remaining)
                {
                    remaining = Math.Max(0, remaining - cost);
                    continue;
                }
                keep ??= Enumerable.Repeat(true, parts.Length).ToArray();
                keep[i] = false;
                if (!message) continue;
                if (i > 0 && Type(parts[i - 1]) == "input_text" && OpeningLabel(PartText(parts[i - 1]), "input_audio"))
                    keep[i - 1] = false;
                if (i + 1 < parts.Length && Type(parts[i + 1]) == "input_text" && ClosingLabel(PartText(parts[i + 1]), "input_audio"))
                    keep[i + 1] = false;
            }

            if (keep is null)
            {
                result.Add(entry);
                continue;
            }
            // Reasoning after an edited prefix is no longer valid. The reverse traversal
            // collects one result per input until the forward projection below.
            firstEdit = index;
            var node = JsonNode.Parse(entry.Item.GetRawText()) as JsonObject ?? throw new JsonException();
            var retained = new JsonArray(parts.Where((_, i) => keep[i]).Select(p => JsonNode.Parse(p.GetRawText())).ToArray());
            if (!message && retained.Count == 0)
                retained.Add((JsonNode)new JsonObject { ["type"] = "input_text", ["text"] = "[Audio omitted to fit the combined audio limit.]" });
            node[field] = retained;
            if (message)
            {
                node.Remove("encrypted_content");
                AlignAudioContent(node, keep);
            }
            result.Add(new(Element(node), AudioMetadata(entry.Metadata, parts, keep, trimmed: true)));
        }

        if (firstEdit == history.Count) return history;
        result.Reverse();
        return Array.AsReadOnly(result.Where((entry, i) =>
            i < firstEdit || (Type(entry.Item) != "reasoning" &&
            !(IsMessage(entry.Item) && Property(entry.Item, "content") is { ValueKind: JsonValueKind.Array } c &&
              c.GetArrayLength() == 0 && Parts(history[i].Item).Count > 0))).ToArray());
    }

    private static void AlignAudioContent(JsonObject node, bool[] keep)
    {
        if (node["internal_chat_message_metadata_passthrough"] is not JsonObject metadata) return;
        foreach (var field in new[] { "content_item_kinds", "content_item_metadata" })
        {
            if (metadata[field] is not JsonArray aligned) continue;
            metadata[field] = aligned.Count == keep.Length
                ? new JsonArray(aligned.Where((_, index) => keep[index]).Select(value => value?.DeepClone()).ToArray())
                : new JsonArray();
        }
    }

    private static JsonElement? AudioMetadata(JsonElement? source, JsonElement[] parts, bool[] keep, bool trimmed)
    {
        if (source is not { ValueKind: JsonValueKind.Object } original) return source?.Clone();
        var copy = JsonNode.Parse(original.GetRawText()) as JsonObject ?? throw new JsonException();
        var files = new HashSet<string>(StringComparer.Ordinal);
        var inline = new List<bool>();
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].ValueKind != JsonValueKind.Object || Type(parts[i]) != "input_audio") continue;
            if (FileId(parts[i]) is { } file)
            {
                if (keep[i]) files.Add(file);
            }
            else if (Text(parts[i], "audio_url") is not null) inline.Add(keep[i]);
        }
        if (copy["file_audio_transcripts"] is JsonObject transcripts)
            foreach (var key in transcripts.Select(pair => pair.Key).Where(key => !files.Contains(key)).ToArray())
                transcripts.Remove(key);
        if (copy["omitted_tool_audio_transcripts"] is JsonArray omitted)
            copy["omitted_tool_audio_transcripts"] = new JsonArray(omitted.Where(value => value is JsonValue id &&
                id.TryGetValue<string>(out var key) && files.Contains(key)).Select(value => value?.DeepClone()).ToArray());
        if (trimmed)
        {
            if (copy["inline_audio_transcripts"] is JsonArray clips)
                copy["inline_audio_transcripts"] = new JsonArray(clips.Where((_, i) => i < inline.Count && inline[i])
                    .Select(value => value?.DeepClone()).ToArray());
            copy.Remove("guardian_review_ids");
            copy.Remove("guardian_source_order_guidance");
            copy.Remove("guardian_retained_omissions");
            if (copy["retained_source"] is JsonObject retained) retained["complete"] = false;
            if (copy["guardian_sources"] is JsonArray guardians)
                foreach (var guardian in guardians.OfType<JsonObject>()) guardian["complete"] = false;
        }
        return Element(copy);
    }
}
