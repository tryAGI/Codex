using System.Text.Json;

namespace tryAGI.Codex;

internal static class CodexAgentToolArguments
{
    // Keep the error boundary inside argument decoding. Policy, storage and execution
    // failures must never be mistaken for a tool call the model can simply retry.
    internal static JsonDocument? Read(string input)
    {
        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(input);
            // System.Text.Json decodes escaped surrogates lazily. Reject malformed
            // strings before any policy callback sees a partially decoded request.
            if (input.Contains("\\u", StringComparison.Ordinal))
                DecodeStrings(document.RootElement);
            return document;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            document?.Dispose();
            return null;
        }
    }

    private static void DecodeStrings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    DecodeStrings(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    DecodeStrings(item);
                break;
            case JsonValueKind.String:
                _ = element.GetString();
                break;
        }
    }
}
