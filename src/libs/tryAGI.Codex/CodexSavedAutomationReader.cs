using System.Text;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Portable automation definition fields, excluding local bindings and runtime state.</summary>
/// <param name="Id">Saved identifier.</param>
/// <param name="Name">Display name.</param>
/// <param name="Prompt">Automation prompt.</param>
/// <param name="Kind">Automation kind.</param>
/// <param name="Status">Saved status.</param>
/// <param name="Rrule">Recurrence rule.</param>
/// <param name="ExecutionEnvironment">Execution environment.</param>
/// <param name="Model">Model selection.</param>
/// <param name="ReasoningEffort">Reasoning effort.</param>
/// <param name="NotificationPolicy">Notification policy.</param>
public sealed record CodexSavedAutomationFields(string? Id, string? Name, string? Prompt,
    string? Kind, string? Status, string? Rrule, string? ExecutionEnvironment,
    string? Model, string? ReasoningEffort, string? NotificationPolicy);

/// <summary>Reads portable fields from a bounded saved Codex automation TOML definition.</summary>
public static class CodexSavedAutomationReader
{
    /// <summary>Reads only recognized top-level string fields without performing any automation or filesystem operation.</summary>
    public static CodexSavedAutomationFields Read(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (Encoding.UTF8.GetByteCount(source) > 1_048_576)
            throw new InvalidDataException("Saved automation source exceeds its bound.");
        var table = CodexToml.Parse(source.TrimStart('\uFEFF'));
        string? Field(string key)
        {
            if (!table.TryGetPropertyValue(key, out var value)) return null;
            return value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text
                : throw new InvalidDataException($"Automation field '{key}' must be a string.");
        }
        return new(Field("id"), Field("name"), Field("prompt"), Field("kind"), Field("status"),
            Field("rrule"), Field("execution_environment"), Field("model"),
            Field("reasoning_effort"), Field("notification_policy"));
    }
}
