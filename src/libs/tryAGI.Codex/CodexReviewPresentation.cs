using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

internal static class CodexReviewPresentation
{
    // Both live publication and history reconstruction use the retained first
    // review input. Only the target description is displayed, never the diff.
    internal static string Hint(string? prompt)
    {
        const string fallback = "Code review";
        if (prompt is null || prompt.IndexOf('\n') < 0 ||
            !prompt.StartsWith("Review the supplied changes for actionable defects.", StringComparison.Ordinal))
            return fallback;
        try
        {
            var target = JsonSerializer.Deserialize(prompt.AsSpan(prompt.IndexOf('\n') + 1),
                CodexReviewDisplayJson.Default.CodexRetainedReviewTarget);
            return target switch
            {
                { Type: "uncommittedChanges" } => "current changes",
                { Type: "baseBranch", Branch: { } branch } => $"changes against '{branch}'",
                { Type: "commit", Commit: { } sha } => "commit " +
                    string.Concat(sha.EnumerateRunes().Take(7)) +
                    (target.Title is { } title ? ": " + title : ""),
                { Type: "custom", Instructions: { } instructions } => instructions.Trim(),
                _ => fallback,
            };
        }
        catch (JsonException) { return fallback; }
    }

    internal static string Render(string? text)
    {
        const string fallback = "Reviewer failed to output a response.";
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        if (!text.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) return text;
        CodexReviewBody? body;
        try { body = JsonSerializer.Deserialize(text, CodexReviewDisplayJson.Default.CodexReviewBody); }
        catch (JsonException) { return text; }
        if (body?.Findings is not { } findings) return text;
        var summary = body.OverallExplanation?.Trim() ?? "";
        if (findings.Length == 0) return summary.Length == 0 ? fallback : summary;
        var result = new StringBuilder();
        if (summary.Length != 0) result.Append(summary).Append("\n\n");
        result.Append(findings.Length == 1 ? "Review comment:" : "Full review comments:");
        foreach (var item in findings)
        {
            if (item is not { Title: { } title, Body: { } details, CodeLocation:
                { AbsoluteFilePath: { } path, LineRange: { Start: { } start, End: { } end } } })
                return text;
            result.Append("\n\n- ").Append(title).Append(" — ").Append(path)
                .Append(FormattableString.Invariant($":{start}-{end}"));
            var remaining = details.AsSpan();
            while (!remaining.IsEmpty)
            {
                var newline = remaining.IndexOf('\n');
                var line = newline < 0 ? remaining : remaining[..newline].TrimEnd('\r');
                result.Append("\n  ").Append(line);
                if (newline < 0) break;
                remaining = remaining[(newline + 1)..];
            }
        }
        return result.ToString().TrimEnd();
    }
}

internal sealed record CodexRetainedReviewTarget(string? Type, string? Branch, string? Commit,
    string? Title, string? Instructions)
{
    public override string ToString() => "Retained review target [redacted]";
}

internal sealed record CodexReviewBody(
    [property: JsonPropertyName("overall_explanation")] string? OverallExplanation,
    CodexReviewComment?[]? Findings);
internal sealed record CodexReviewComment(string? Title, string? Body,
    [property: JsonPropertyName("code_location")] CodexReviewLocation? CodeLocation);
internal sealed record CodexReviewLocation(
    [property: JsonPropertyName("absolute_file_path")] string? AbsoluteFilePath,
    [property: JsonPropertyName("line_range")] CodexReviewLineRange? LineRange);
internal sealed record CodexReviewLineRange(uint? Start, uint? End);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CodexRetainedReviewTarget))]
[JsonSerializable(typeof(CodexReviewBody))]
internal sealed partial class CodexReviewDisplayJson : JsonSerializerContext;
