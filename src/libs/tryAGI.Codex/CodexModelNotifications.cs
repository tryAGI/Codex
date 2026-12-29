using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Turn-scoped provider evidence from <c>model/rerouted</c>.</summary>
public sealed record CodexAppServerModelReroutedNotification(
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string TurnId,
    [property: JsonRequired] string FromModel,
    [property: JsonRequired] string ToModel,
    [property: JsonRequired] string Reason) : CodexAppServerPayload;

/// <summary>Turn-scoped provider evidence from <c>model/verification</c>.</summary>
public sealed record CodexAppServerModelVerificationNotification(
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string TurnId,
    [property: JsonRequired] string[] Verifications) : CodexAppServerPayload;

/// <summary>Turn-scoped provider evidence from <c>model/safetyBuffering/updated</c>.</summary>
public sealed record CodexAppServerModelSafetyBufferingUpdatedNotification(
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string TurnId,
    [property: JsonRequired] string Model,
    [property: JsonRequired] string[] UseCases,
    [property: JsonRequired] string[] Reasons,
    [property: JsonRequired] bool ShowBufferingUi,
    string? FasterModel = null) : CodexAppServerPayload;

public static partial class CodexAppServerNotifications
{
    /// <summary><c>model/rerouted</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerModelReroutedNotification> ModelRerouted { get; } =
        new("model/rerouted", CodexAppServerJson.Default.CodexAppServerModelReroutedNotification);

    /// <summary><c>model/verification</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerModelVerificationNotification> ModelVerification { get; } =
        new("model/verification", CodexAppServerJson.Default.CodexAppServerModelVerificationNotification);

    /// <summary><c>model/safetyBuffering/updated</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerModelSafetyBufferingUpdatedNotification> ModelSafetyBufferingUpdated { get; } =
        new("model/safetyBuffering/updated", CodexAppServerJson.Default.CodexAppServerModelSafetyBufferingUpdatedNotification);
}

/// <summary>Projects ordered native Responses events for a single turn across its inference steps.
/// The reroute reason is the Rust protocol classification of a mismatch, not an account entitlement.</summary>
public sealed class CodexModelTurnEvents(string threadId, string turnId)
{
    private bool rerouted;
    private bool verified;

    /// <summary>Feed each event once, with the requested model for this step and optional transport treatment.</summary>
    public IReadOnlyList<CodexAppServerPayload> Observe(CodexResponseEvent item, string requestedModel,
        string? fasterModel = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedModel);
        var result = new List<CodexAppServerPayload>(3);
        var root = item.Payload;
        var response = Field(root, "response");
        if (!rerouted)
        {
            CheckModel(Header(response) ?? Header(root));
        }

        var metadata = item.Type == "response.metadata" ? Field(root, "metadata") : default;
        var recommendations = Field(metadata, "openai_verification_recommendation");
        if (!verified && recommendations.ValueKind == JsonValueKind.Array &&
            recommendations.EnumerateArray().Any(x => Text(x) == "trusted_access_for_cyber"))
        {
            verified = true;
            result.Add(new CodexAppServerModelVerificationNotification(threadId, turnId, ["trustedAccessForCyber"]));
        }

        var state = Field(root, "safety_buffering");
        if (state.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            switch (Text(Field(metadata, "type")))
            {
                case "safety_buffering_released":
                    result.Add(new CodexAppServerModelSafetyBufferingUpdatedNotification(
                        threadId, turnId, requestedModel, [], [], false));
                    return result;
                case "safety_buffering":
                    state = metadata;
                    break;
                default:
                    return result;
            }
        }
        var retry = Field(state, "retry_model");
        if (retry.ValueKind is (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String) &&
            Strings(Field(state, "use_cases")) is { } uses && Strings(Field(state, "reasons")) is { } reasons)
            result.Add(new CodexAppServerModelSafetyBufferingUpdatedNotification(threadId, turnId,
                requestedModel, uses, reasons, true, retry.ValueKind == JsonValueKind.Undefined ? fasterModel : Text(retry)));
        return result;

        void CheckModel(string? actual)
        {
            if (rerouted || string.IsNullOrWhiteSpace(actual) ||
                string.Equals(requestedModel, actual, StringComparison.OrdinalIgnoreCase)) return;
            rerouted = true;
            result.Add(new CodexAppServerModelReroutedNotification(threadId, turnId,
                requestedModel, actual, "highRiskCyberActivity"));
        }
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string[]? Strings(JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Array) return null;
        var result = new string[values.GetArrayLength()];
        var i = 0;
        foreach (var value in values.EnumerateArray())
        {
            if (Text(value) is not { } text) return null;
            result[i++] = text;
        }
        return result;
    }

    private static string? Header(JsonElement obj)
    {
        var headers = Field(obj, "headers");
        if (headers.ValueKind != JsonValueKind.Object) return null;
        foreach (var pair in headers.EnumerateObject())
        {
            if (!pair.Name.Equals("openai-model", StringComparison.OrdinalIgnoreCase) &&
                !pair.Name.Equals("x-openai-model", StringComparison.OrdinalIgnoreCase)) continue;
            var value = pair.Value;
            while (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0) value = value[0];
            if (Text(value) is { } model) return model;
        }
        return null;
    }
}
