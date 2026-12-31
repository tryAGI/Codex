using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Model-provided reference metadata. Paths are untrusted display values and grant no file access.</summary>
public sealed record CodexMemoryCitationEntry(string Path, uint LineStart, uint LineEnd, string Note);

/// <summary>Memory references from a completed assistant message, in source order.</summary>
public sealed record CodexMemoryCitation(IReadOnlyList<CodexMemoryCitationEntry> Entries, IReadOnlyList<string> RolloutIds)
{
    private const string Open = "<oai-mem-citation>";
    private const string Close = "</oai-mem-citation>";

    /// <summary>Separates literal, non-nesting citation blocks from completed assistant text.
    /// As in the Rust stream parser, the end of the message closes an unfinished block.</summary>
    public static CodexMemoryCitation? Extract(string text, out string visibleText)
    {
        ArgumentNullException.ThrowIfNull(text);
        var start = text.IndexOf(Open, StringComparison.Ordinal);
        if (start < 0)
        {
            visibleText = text;
            return null;
        }

        var visible = new StringBuilder();
        var entries = new List<CodexMemoryCitationEntry>();
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;
        while (start >= 0)
        {
            visible.Append(text, offset, start - offset);
            var body = start + Open.Length;
            var end = text.IndexOf(Close, body, StringComparison.Ordinal);
            var payload = text[body..(end < 0 ? text.Length : end)];
            if (Block(payload, "<citation_entries>", "</citation_entries>") is { } locations)
                foreach (var line in locations.Split('\n'))
                    if (Entry(line.Trim()) is { } entry) entries.Add(entry);
            var references = Block(payload, "<rollout_ids>", "</rollout_ids>")
                ?? Block(payload, "<thread_ids>", "</thread_ids>");
            if (references is not null)
                foreach (var id in references.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    if (seen.Add(id)) ids.Add(id);
            offset = end < 0 ? text.Length : end + Close.Length;
            start = text.IndexOf(Open, offset, StringComparison.Ordinal);
        }
        visibleText = visible.Append(text, offset, text.Length - offset).ToString();
        return entries.Count == 0 && ids.Count == 0 ? null : new(entries.AsReadOnly(), ids.AsReadOnly());
    }

    private static string? Block(string payload, string open, string close)
    {
        var start = payload.IndexOf(open, StringComparison.Ordinal);
        if (start < 0) return null;
        start += open.Length;
        var end = payload.IndexOf(close, start, StringComparison.Ordinal);
        return end < 0 ? null : payload[start..end];
    }

    private static CodexMemoryCitationEntry? Entry(string line)
    {
        const string marker = "|note=[";
        var note = line.LastIndexOf(marker, StringComparison.Ordinal);
        if (note < 0 || !line.EndsWith(']')) return null;
        var location = line.AsSpan(0, note);
        var colon = location.LastIndexOf(':');
        if (colon < 0) return null;
        var range = location[(colon + 1)..];
        var dash = range.IndexOf('-');
        if (dash < 0 || !Number(range[..dash].Trim(), out var first) ||
            !Number(range[(dash + 1)..].Trim(), out var last)) return null;
        return new(location[..colon].Trim().ToString(), first, last, line[(note + marker.Length)..^1].Trim());

        static bool Number(ReadOnlySpan<char> value, out uint number)
        {
            if (value.StartsWith("+", StringComparison.Ordinal)) value = value[1..];
            return uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number)
                && value.IndexOfAnyExceptInRange('0', '9') < 0;
        }
    }

    internal JsonObject ToAppServer()
    {
        var entries = new JsonArray();
        foreach (var entry in Entries)
            entries.Add((JsonNode)new JsonObject
            {
                ["path"] = entry.Path, ["lineStart"] = entry.LineStart,
                ["lineEnd"] = entry.LineEnd, ["note"] = entry.Note,
            });
        var threadIds = new JsonArray();
        foreach (var id in RolloutIds) threadIds.Add((JsonNode?)JsonValue.Create(id));
        return new() { ["entries"] = entries, ["threadIds"] = threadIds };
    }

    // Only a possible delimiter prefix survives a delta boundary.
    internal sealed class StreamFilter
    {
        private bool hidden;
        private string pending = "";

        internal string Push(string delta)
        {
            if (pending.Length == 0 && !delta.Contains('<')) return hidden ? "" : delta;
            var input = pending + delta;
            pending = "";
            var output = new StringBuilder();
            var offset = 0;
            while (offset < input.Length)
            {
                var delimiter = hidden ? Close : Open;
                var index = input.IndexOf(delimiter, offset, StringComparison.Ordinal);
                if (index < 0)
                {
                    var last = input.LastIndexOf('<');
                    if (last >= offset && delimiter.AsSpan().StartsWith(input.AsSpan(last), StringComparison.Ordinal))
                        pending = input[last..];
                    if (!hidden) output.Append(input, offset, input.Length - pending.Length - offset);
                    break;
                }
                if (!hidden) output.Append(input, offset, index - offset);
                hidden = !hidden;
                offset = index + delimiter.Length;
            }
            return output.ToString();
        }

        internal string Finish() => hidden ? "" : pending;
    }
}
