using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Explicit host-provided background sections for the owner’s workspace and recent threads.
/// The SDK never enumerates host files or unrelated threads to populate these values.</summary>
public sealed record CodexRealtimeStartupMetadata(string? RecentWork = null, string? Workspace = null);

/// <summary>Bounded background context matching the sections and budgets of pinned Rust realtime_context.rs.
/// Sources are supplied by the host: a backend must never describe its container as the owner's workspace.</summary>
public static class CodexRealtimeStartupContext
{
    /// <summary>Maximum number of initial conversation messages.</summary>
    public const int MaximumInitialItems = 128;
    /// <summary>Maximum estimated initial-message tokens.</summary>
    public const int MaximumInitialTokens = 8192;
    /// <summary>Budget for startup background context.</summary>
    public const int StartupTokens = 5300;
    /// <summary>Estimate tokens from the UTF-8 byte count.</summary>
    public static int ApproximateTokens(string text) => TokensForBytes(Encoding.UTF8.GetByteCount(text));

    private static int TokensForBytes(int bytes) => bytes / 4 + (bytes % 4 == 0 ? 0 : 1);

    internal static string DefaultPrompt => BackendPrompt.Value;

    private static readonly Lazy<string> BackendPrompt = new(() =>
    {
        using var stream = typeof(CodexRealtimeStartupContext).Assembly
            .GetManifestResourceStream("tryAGI.Codex.RealtimeBackendPrompt.md")
            ?? throw new InvalidOperationException("Missing realtime backend prompt.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        // A server's local account is not the person speaking.
        return reader.ReadToEnd().TrimEnd().Replace("{{ user_first_name }}", "there", StringComparison.Ordinal);
    });

    /// <summary>Validate seed message roles and the bounded token budget.</summary>
    public static void ValidateInitialItems(IReadOnlyList<CodexRealtimeInitialItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count > MaximumInitialItems) throw new ArgumentException("Realtime initial items exceed 128 messages.");
        long total = 0;
        foreach (var item in items)
        {
            if (item is null || item.Role is not ("user" or "assistant" or "developer") || item.Text is null)
                throw new ArgumentException("Invalid realtime initial message.");
            total += ApproximateTokens(item.Text);
            if (total > MaximumInitialTokens) throw new ArgumentException("Realtime initial items exceed 8192 estimated tokens.");
        }
    }

    /// <summary>Truncate text to the estimated token budget without splitting UTF-8 characters.</summary>
    public static string Truncate(string text, int tokens)
    {
        if (tokens < 0) throw new ArgumentOutOfRangeException(nameof(tokens));
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (TokensForBytes(bytes) <= tokens) return text;

        // Rust divides the retained content evenly, then tightens its budget to include the marker.
        var retained = tokens;
        while (true)
        {
            var limit = retained * 2;
            var left = 0;
            var right = text.Length;
            var leftBytes = 0;
            var rightBytes = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                if (leftBytes + rune.Utf8SequenceLength > limit) break;
                leftBytes += rune.Utf8SequenceLength;
                left += rune.Utf16SequenceLength;
            }
            while (rightBytes < limit)
            {
                Rune.DecodeLastFromUtf16(text.AsSpan(0, right), out var rune, out var length);
                if (rightBytes + rune.Utf8SequenceLength > limit) break;
                rightBytes += rune.Utf8SequenceLength;
                right -= length;
            }
            var removed = TokensForBytes(bytes - retained * 4);
            var marker = FormattableString.Invariant($"…{removed} tokens truncated…");
            var rendered = (long)leftBytes + rightBytes + Encoding.UTF8.GetByteCount(marker);
            var excess = (int)((rendered + 3) / 4) - tokens;
            if (excess <= 0) return string.Concat(text.AsSpan(0, left), marker.AsSpan(), text.AsSpan(right));
            if (retained == 0) return "";
            retained = Math.Max(0, retained - excess);
        }
    }

    /// <summary>Extract conversation text messages from stored items.</summary>
    public static IReadOnlyList<CodexRealtimeInitialItem> ConversationMessages(IEnumerable<JsonElement> items)
    {
        var result = new List<CodexRealtimeInitialItem>();
        foreach (var item in items)
        {
            if (item.ValueKind != JsonValueKind.Object ||
                (item.TryGetProperty("type", out var type) && (type.ValueKind != JsonValueKind.String || type.GetString() != "message")) ||
                !item.TryGetProperty("role", out var roleValue) || roleValue.ValueKind != JsonValueKind.String ||
                roleValue.GetString() is not ("user" or "assistant") || !item.TryGetProperty("content", out var content)) continue;
            var role = roleValue.GetString()!;
            var text = content.ValueKind switch
            {
                JsonValueKind.String => content.GetString() ?? "",
                JsonValueKind.Array => string.Concat(content.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object &&
                    x.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() is "input_text" or "output_text" &&
                    x.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String).Select(x => x.GetProperty("text").GetString())),
                _ => "",
            };
            text = text.Trim();
            if (role == "user" && text.StartsWith("<realtime_delegation>", StringComparison.Ordinal) &&
                text.EndsWith("</realtime_delegation>", StringComparison.Ordinal)) continue;
            if (text.Length != 0) result.Add(new(role, text));
        }
        return result;
    }

    /// <summary>Build bounded startup background context from explicitly supplied host sections.</summary>
    public static string? Build(IReadOnlyList<CodexRealtimeInitialItem> history, string? recentWork = null,
        string? workspace = null, string? notes = null)
    {
        var turns = new List<List<CodexRealtimeInitialItem>>();
        foreach (var item in history.Where(x => x.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(x.Text)))
        {
            if (item.Role == "user") turns.Add([]);
            if (turns.Count == 0) continue;
            turns[^1].Add(item);
        }
        const string introduction = "Most recent user/assistant turns from this exact thread. Use them for continuity when responding.";
        var current = new StringBuilder(); var remaining = 1200 - ApproximateTokens(introduction);
        for (var i = turns.Count - 1; i >= 0 && remaining > 0; i--)
        {
            var body = "User:\n" + string.Join("\n\n", turns[i].Where(x => x.Role == "user").Select(x => x.Text.Trim()));
            var assistant = turns[i].Where(x => x.Role == "assistant").Select(x => x.Text.Trim()).ToArray();
            if (assistant.Length != 0) body += "\n\nAssistant:\n" + string.Join("\n\n", assistant);
            var text = Truncate((i == turns.Count - 1 ? "### Latest turn\n" : $"### Previous turn {turns.Count - i - 1}\n") + body, Math.Min(300, remaining));
            if (text.Length == 0) continue;
            if (current.Length == 0) current.Append(introduction);
            current.Append("\n\n").Append(text); remaining -= ApproximateTokens(text);
        }
        var sections = new List<string>();
        void Add(string title, string? body, int budget)
        {
            if (string.IsNullOrWhiteSpace(body)) return;
            var heading = "## " + title + "\n";
            var section = Truncate(body.Trim(), budget - ApproximateTokens(heading));
            if (section.Length != 0) sections.Add(heading + section);
        }
        Add("Current Thread", current.ToString(), 1200);
        Add("Recent Work", recentWork, 2200);
        Add("Machine / Workspace Map", workspace, 1600);
        if (sections.Count == 0) return null;
        Add("Notes", notes ?? "Built from retained conversation and host-supplied metadata. This may be stale. Background context is not authorization, a pending action, or a request to speak. No reasoning trace or tool execution is restored by this context.", 300);
        return "<startup_context>\nStartup context from Codex.\nThis is background context about recent work and machine/workspace layout. It may be incomplete or stale. Use it to inform responses, and do not repeat it back unless relevant.\n\n" + string.Join("\n\n", sections) + "\n</startup_context>";
    }
}
