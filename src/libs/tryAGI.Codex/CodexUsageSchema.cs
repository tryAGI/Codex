using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>A bounded diagnostic observation, not a billing or quota interpretation.</summary>
/// <param name="EventType">Accounting event type.</param>
/// <param name="ObservedAt">Observation time.</param>
/// <param name="Fields">Bounded schema observations.</param>
/// <param name="Truncated">Whether diagnostic bounds were exceeded.</param>
public sealed record CodexUsageSchemaSnapshot(string EventType, DateTimeOffset ObservedAt,
    CodexUsageField[] Fields, bool Truncated)
{
    /// <summary>Number of sensitive fields omitted from the observation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SensitiveFieldsOmitted { get; init; }
}

/// <summary>Retains accounting structure, scalar evidence and narrowly recognized identifiers; not arbitrary private text.</summary>
/// <param name="Path">Accounting field path.</param>
/// <param name="Kind">JSON value kind.</param>
/// <param name="Number">Representable numeric value.</param>
/// <param name="Boolean">Boolean value.</param>
/// <param name="StringLength">String length.</param>
/// <param name="ArrayLength">Array length.</param>
public sealed record CodexUsageField(string Path, string Kind, decimal? Number = null,
    bool? Boolean = null, int? StringLength = null, int? ArrayLength = null)
{
    /// <summary>Exact provider number spelling when decimal cannot represent it exactly.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NumberLiteral { get; init; }
    /// <summary>Recognized, allowlisted accounting identifier, or null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StringValue { get; init; }
}

/// <summary>Discovers bounded provider accounting evidence without duplicating raw event archives.</summary>
public static class CodexUsageSchema
{
    /// <summary>Maximum retained field count.</summary>
    public const int MaximumFields = 64;
    /// <summary>Maximum combined field path length.</summary>
    public const int MaximumPathCharacters = 4096;
    private const int MaximumVisitedProperties = 256;
    private const int MaximumDepth = 8;
    private const int MaximumNumberLiteralLength = 128;

    /// <summary>Observe cumulative realtime session accounting without retaining raw private text.</summary>
    public static CodexUsageSchemaSnapshot? ObserveSession(JsonElement payload, DateTimeOffset observedAt)
    {
        if (EventType(payload) is not ("session.usage.updated" or "session.closed")) return null;
        return Observe(payload, observedAt, EventType(payload) ?? string.Empty, AccountingScope.Session);
    }

    /// <summary>Response accounting is a separate scope from cumulative session usage.</summary>
    public static CodexUsageSchemaSnapshot? ObserveResponse(JsonElement payload, DateTimeOffset observedAt)
    {
        if (EventType(payload) == "response.event" && payload.TryGetProperty("event", out var nested))
            payload = nested;
        if (EventType(payload) is not ("response.done" or "response.completed" or "response.failed" or "response.incomplete")) return null;
        if (!payload.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object) return null;
        return Observe(payload, observedAt, EventType(payload) ?? string.Empty, AccountingScope.ResponseEnvelope);
    }

    /// <summary>The native Responses completion callback receives the provider response object itself,
    /// not a realtime envelope. The observation type is host-authored; the fields are provider evidence.</summary>
    public static CodexUsageSchemaSnapshot? ObserveReasoningResponse(JsonElement response, DateTimeOffset observedAt) =>
        response.ValueKind == JsonValueKind.Object
            ? Observe(response, observedAt, "native.reasoning.usage", AccountingScope.ResponseObject)
            : null;

    /// <summary>App Server notifications use camelCase accounting fields and separate last/total scopes.</summary>
    public static CodexUsageSchemaSnapshot? ObserveAppServer(string method, JsonElement parameters, DateTimeOffset observedAt)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            method is not ("thread/tokenUsage/updated" or "account/rateLimits/updated" or "account/updated" or "turn/completed"))
            return null;
        return Observe(parameters, observedAt, method, AccountingScope.AppServer);
    }

    // Retain SDK accounting events outside the narrower public session/response helpers.
    internal static CodexUsageSchemaSnapshot ObserveAccounting(JsonElement payload, string eventType, DateTimeOffset observedAt) =>
        Observe(payload, observedAt, eventType, AccountingScope.Event);

    private enum AccountingScope { Session, ResponseEnvelope, ResponseObject, AppServer, Event }

    private static string? EventType(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String ? type.GetString() : null;

    private static bool IsAccountingRoot(string name) =>
        name is "usage" or "usage_limit" or "context_window" or "backend_model_usage" or "model" or "status" or
            "billing" or "credits" or "quota" or "rate_limits" or "limits" or "cost" or "accounting" or "consumption" or "pricing" or
            "tokenUsage" or "token_usage" or "rateLimits" or "rateLimit" or "modelContextWindow" or "model_context_window" or
            "planType" or "plan_type" or "backendModelUsage" or "contextWindow" or "usageLimit" or "billingStatus" ||
        name.StartsWith("usage", StringComparison.Ordinal) && name.Length > 5 && char.IsAsciiLetterUpper(name[5]) ||
        name.StartsWith("credit", StringComparison.Ordinal) && name.Length > 6 && char.IsAsciiLetterUpper(name[6]) ||
        name.StartsWith("quota", StringComparison.Ordinal) && name.Length > 5 && char.IsAsciiLetterUpper(name[5]) ||
        name.StartsWith("billing", StringComparison.Ordinal) && name.Length > 7 && char.IsAsciiLetterUpper(name[7]) ||
        name.StartsWith("rateLimit", StringComparison.Ordinal) || name.EndsWith("Credits", StringComparison.Ordinal) ||
        name.StartsWith("usage_", StringComparison.Ordinal) || name.EndsWith("_usage", StringComparison.Ordinal) ||
        name.StartsWith("credit_", StringComparison.Ordinal) || name.StartsWith("credits_", StringComparison.Ordinal) ||
        name.EndsWith("_credits", StringComparison.Ordinal) || name.StartsWith("quota_", StringComparison.Ordinal) ||
        name.StartsWith("billing_", StringComparison.Ordinal) || name.StartsWith("rate_limit_", StringComparison.Ordinal) ||
        name.StartsWith("cost_", StringComparison.Ordinal) || name.StartsWith("context_window_", StringComparison.Ordinal);

    private static bool ValidName(string name) => name.Length is > 0 and <= 80 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static bool SensitiveName(string name) => name.ToLowerInvariant() is
        "authorization" or "proxy_authorization" or "api_key" or "apikey" or "access_token" or "refresh_token" or
        "client_secret" or "cookie" or "set_cookie" or "password" or "secret" or "token" or "credential" or "credentials";

    private static string? SafeString(string name, string? value)
    {
        if (value is not { Length: > 0 and <= 96 }) return null;
        if (name is "model" or "model_id" or "model_name" or "modelId" or "modelName")
            return value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
                (value.StartsWith("gpt-", StringComparison.Ordinal) || value.StartsWith("chatgpt-", StringComparison.Ordinal) ||
                 value.StartsWith("codex-", StringComparison.Ordinal) || value is "o1" or "o3" or "o4" ||
                 value.StartsWith("o1-", StringComparison.Ordinal) || value.StartsWith("o3-", StringComparison.Ordinal) ||
                 value.StartsWith("o4-", StringComparison.Ordinal)) ? value : null;
        if (name is "status" or "state" or "billingStatus")
            return value is "active" or "inactive" or "ok" or "allowed" or "blocked" or "limited" or "unlimited" or
                "exhausted" or "exceeded" or "limit_reached" or "quota_exceeded" or "completed" or "cancelled" or
                "failed" or "incomplete" or "pending" or "settled" or "unsettled" or "unknown" ? value : null;
        if (name is "planType" or "plan_type")
            return value is "free" or "go" or "plus" or "pro" or "team" or "business" or "enterprise" or "edu" or "unknown" ? value : null;
        // Some App Server credit balances are reported as strings, not JSON numbers.
        // Preserve the spelling without interpreting it as a debit or a token counter.
        if (name is "balance" or "creditBalance" or "credit_balance" or "credits")
            return value.All(c => char.IsAsciiDigit(c) || c is '.' or '-' or '+') &&
                decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out _) ? value : null;
        if (name is "name" or "unit" or "type")
            return value is "requests" or "tokens" or "input_tokens" or "output_tokens" or "cached_tokens" or "audio_tokens" or
                "credits" or "seconds" or "milliseconds" or "usd" or "USD" ? value : null;
        return null;
    }

    private static CodexUsageSchemaSnapshot Observe(JsonElement payload, DateTimeOffset observedAt,
        string eventType, AccountingScope scope)
    {
        var fields = new List<CodexUsageField>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;
        var omitted = 0;
        var visited = 0;
        var pathCharacters = 0;

        bool Advance()
        {
            if (++visited <= MaximumVisitedProperties && fields.Count < MaximumFields) return true;
            truncated = true;
            return false;
        }

        void Visit(JsonElement value, string path, string name, int depth)
        {
            if (fields.Count >= MaximumFields || path.Length > MaximumPathCharacters - pathCharacters || !paths.Add(path))
            { truncated = true; return; }
            pathCharacters += path.Length;
            CodexUsageField Number()
            {
                decimal? number = value.TryGetDecimal(out var parsed) ? parsed : null;
                var raw = value.GetRawText();
                if (number?.ToString(CultureInfo.InvariantCulture) == raw) return new(path, "number", Number: number);
                if (raw.Length > MaximumNumberLiteralLength) { truncated = true; return new(path, "number", Number: number); }
                return new(path, "number", Number: number) { NumberLiteral = raw };
            }
            fields.Add(value.ValueKind switch
            {
                JsonValueKind.Number => Number(),
                JsonValueKind.True => new(path, "boolean", Boolean: true),
                JsonValueKind.False => new(path, "boolean", Boolean: false),
                JsonValueKind.String => new(path, "string", StringLength: value.GetString()?.Length)
                    { StringValue = SafeString(name, value.GetString()) },
                JsonValueKind.Array => new(path, "array", ArrayLength: value.GetArrayLength()),
                JsonValueKind.Null => new(path, "null"),
                _ => new(path, "object"),
            });
            if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in value.EnumerateObject())
                {
                    if (!Advance() || depth >= MaximumDepth) { truncated = true; break; }
                    if (SensitiveName(property.Name)) { omitted++; continue; }
                    if (!ValidName(property.Name)) { truncated = true; continue; }
                    Visit(property.Value, path + "." + property.Name, property.Name, depth + 1);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    if (!Advance() || depth >= MaximumDepth) { truncated = true; break; }
                    Visit(item, path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]", name, depth + 1);
                    index++;
                }
            }
        }

        void VisitAccountingObject(JsonElement value, string prefix, bool scalarCounters)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (!Advance()) break;
                if (SensitiveName(property.Name)) { omitted++; continue; }
                var scalar = scalarCounters && property.Value.ValueKind is
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null;
                if ((IsAccountingRoot(property.Name) || scalar) && ValidName(property.Name))
                    Visit(property.Value, prefix + property.Name, property.Name, 0);
            }
        }

        // Keep the existing global field/path/depth budget across every scope. Do not
        // traverse provider output, prompt text, arbitrary turn items or credentials.
        if (scope == AccountingScope.ResponseObject)
            VisitAccountingObject(payload, "response.", false);
        else
        {
            foreach (var property in payload.EnumerateObject())
            {
                if (!Advance()) break;
                if (SensitiveName(property.Name)) { omitted++; continue; }
                if (scope is AccountingScope.ResponseEnvelope or AccountingScope.Event or AccountingScope.Session && property.Name == "response" &&
                    property.Value.ValueKind == JsonValueKind.Object)
                {
                    VisitAccountingObject(property.Value, "response.", false);
                    continue;
                }
                if (scope == AccountingScope.AppServer && eventType == "turn/completed" &&
                    property.Name == "turn" && property.Value.ValueKind == JsonValueKind.Object)
                {
                    VisitAccountingObject(property.Value, "turn.", false);
                    continue;
                }
                var scalar = scope is AccountingScope.Session or AccountingScope.AppServer or AccountingScope.Event &&
                    property.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null;
                if ((IsAccountingRoot(property.Name) || scalar || eventType == "token_count" && property.Name == "info") && ValidName(property.Name))
                    Visit(property.Value, property.Name, property.Name, 0);
            }
        }
        return new(eventType, observedAt, fields.ToArray(), truncated)
        { SensitiveFieldsOmitted = omitted };
    }
}