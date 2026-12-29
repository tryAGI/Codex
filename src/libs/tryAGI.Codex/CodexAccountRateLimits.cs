using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Rust-compatible account rate limit window. Unknown duration and reset values remain null.</summary>
public sealed record CodexRpcRateLimitWindow(
    [property: JsonPropertyName("usedPercent")] int UsedPercent,
    [property: JsonPropertyName("windowDurationMins")] long? WindowDurationMins,
    [property: JsonPropertyName("resetsAt")] long? ResetsAt);

/// <summary>Provider-reported credit state and optional decimal balance.</summary>
public sealed record CodexRpcCreditsSnapshot(
    [property: JsonPropertyName("hasCredits")] bool HasCredits,
    [property: JsonPropertyName("unlimited")] bool Unlimited,
    [property: JsonPropertyName("balance")] string? Balance);

/// <summary>Account rate limit snapshot. Unobserved upstream fields are not inferred.</summary>
public sealed record CodexRpcRateLimitSnapshot(
    [property: JsonPropertyName("limitId")] string? LimitId,
    [property: JsonPropertyName("limitName")] string? LimitName,
    [property: JsonPropertyName("primary")] CodexRpcRateLimitWindow? Primary,
    [property: JsonPropertyName("secondary")] CodexRpcRateLimitWindow? Secondary,
    [property: JsonPropertyName("credits")] CodexRpcCreditsSnapshot? Credits,
    [property: JsonPropertyName("planType")] string? PlanType)
{
    /// <summary>The model whose metadata describes this metered alias, when observed.</summary>
    [JsonPropertyName("normalModelSlug")] public string? NormalModelSlug { get; init; }
    /// <summary>Backend spend-control limit, when observed.</summary>
    [JsonPropertyName("individualLimit")] public JsonElement? IndividualLimit { get; init; }
    /// <summary>Backend-reported spend-control status, when observed.</summary>
    [JsonPropertyName("spendControlReached")] public bool? SpendControlReached { get; init; }
    /// <summary>Backend-specific reason for a reached limit, when observed.</summary>
    [JsonPropertyName("rateLimitReachedType")] public string? RateLimitReachedType { get; init; }
}

/// <summary>Native projection for account/rateLimits/read. Does not expose an unverified account's usage.</summary>
public sealed record CodexRpcAccountRateLimits(
    [property: JsonPropertyName("ordinaryUsageAllowed")] bool? OrdinaryUsageAllowed,
    [property: JsonPropertyName("rateLimits")] CodexRpcRateLimitSnapshot RateLimits,
    [property: JsonPropertyName("rateLimitsByLimitId")] IReadOnlyDictionary<string, CodexRpcRateLimitSnapshot> RateLimitsByLimitId)
{
    /// <summary>Reset-credit information, when supplied.</summary>
    [JsonPropertyName("rateLimitResetCredits")] public JsonElement? RateLimitResetCredits { get; init; }
    /// <summary>Verified account identifier, when explicitly available.</summary>
    [JsonPropertyName("accountId")] public string? AccountId { get; init; }
    /// <summary>Backend-owned account banner, when supplied.</summary>
    [JsonPropertyName("rateLimitUpsell")] public JsonElement? RateLimitUpsell { get; init; }

    /// <summary>Projects an identity-validated usage observation without inventing missing fields.</summary>
    public static CodexRpcAccountRateLimits FromVerifiedUsage(CodexAccountUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        if (usage.IdentityValidation != "matched")
            throw new CodexProtocolException("Account rate limits require a verified active account.");
        CodexRpcCreditsSnapshot? credits = usage.CreditState is { HasCredits: bool hasCredits, Unlimited: bool unlimited }
            ? new(hasCredits, unlimited, usage.Credits?.ToString(CultureInfo.InvariantCulture)) : null;

        var limits = new Dictionary<string, CodexRpcRateLimitSnapshot>(StringComparer.Ordinal);
        foreach (var (id, limit) in usage.RateLimitsByLimitId)
        {
            if (id != limit.LimitId || string.IsNullOrWhiteSpace(id))
                throw new CodexProtocolException("Invalid account rate limit identity.");
            limits.Add(id, new(id, limit.LimitName, Window(limit.Windows, "primary_window"),
                Window(limit.Windows, "secondary_window"), id == "codex" ? credits : null, usage.Plan)
            { NormalModelSlug = limit.NormalModelSlug });
        }
        if (!limits.TryGetValue("codex", out var ordinary))
        {
            ordinary = new("codex", null, Window(usage.Windows, "primary_window"),
                Window(usage.Windows, "secondary_window"), credits, usage.Plan);
            limits.Add("codex", ordinary);
        }
        // Reset times and percentages do not authorize ordinary included usage.
        return new(usage.OrdinaryUsageAllowed, ordinary, new System.Collections.ObjectModel.ReadOnlyDictionary<string, CodexRpcRateLimitSnapshot>(limits));
    }

    private static CodexRpcRateLimitWindow? Window(IReadOnlyList<CodexAccountUsageWindow> windows, string name)
    {
        var value = windows.FirstOrDefault(window => window.Name == name);
        if (value is null || !double.IsFinite(value.UsedPercent) || value.UsedPercent is < 0 or > 100)
            return null;
        return new((int)Math.Round(value.UsedPercent, MidpointRounding.AwayFromZero),
            value.DurationSeconds > 0 && value.DurationSeconds % 60 == 0 ? value.DurationSeconds / 60 : null,
            value.ResetAt.ToUnixTimeSeconds());
    }
}

public sealed partial class CodexClient
{
    /// <summary>Reads the Rust account/rateLimits/read projection through the existing OAuth usage endpoint.
    /// A custom endpoint cannot receive ChatGPT account credentials through this adapter.</summary>
    public async Task<CodexRpcAccountRateLimits> GetVerifiedAccountRateLimitsAsync(CancellationToken cancellationToken = default)
    {
        var expected = new Uri("https://chatgpt.com/backend-api/codex/");
        if (!string.Equals(options.BackendBaseUri.AbsoluteUri, expected.AbsoluteUri, StringComparison.Ordinal))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.DestinationDenied);
        return await ReadAccountUsageAsync(ProjectAccountLimits, cancellationToken).ConfigureAwait(false);
    }

    private static CodexRpcAccountRateLimits ProjectAccountLimits(CodexAccountUsage usage, JsonElement root)
    {
        var projection = CodexRpcAccountRateLimits.FromVerifiedUsage(usage);
        root.TryGetProperty("spend_control", out var spend);
        var reason = root.TryGetProperty("rate_limit_reached_type", out var details) && details.ValueKind == JsonValueKind.Object
            ? CodexRealtimeProtocol.Text(details, "type") : null;
        var ordinary = projection.RateLimits with
        {
            SpendControlReached = ReadUsageBoolean(spend, "reached"),
            IndividualLimit = ReadIndividualLimit(spend),
            RateLimitReachedType = reason is "rate_limit_reached" or "workspace_owner_credits_depleted" or
                "workspace_member_credits_depleted" or "workspace_owner_usage_limit_reached" or
                "workspace_member_usage_limit_reached" ? reason : null,
        };
        var buckets = new Dictionary<string, CodexRpcRateLimitSnapshot>(projection.RateLimitsByLimitId, StringComparer.Ordinal)
        { ["codex"] = ordinary };
        JsonElement? summary = null;
        if (root.TryGetProperty("rate_limit_reset_credits", out var reset) && reset.ValueKind == JsonValueKind.Object &&
            reset.TryGetProperty("available_count", out var count) && count.ValueKind == JsonValueKind.Number &&
            count.TryGetInt64(out var available) && available >= 0)
        {
            // The usage endpoint reports a count only. Null details and an empty list are distinct.
            summary = JsonSerializer.SerializeToElement(new UsageResetSummary(available, null), UsageJson.Default.UsageResetSummary);
        }
        return projection with
        {
            AccountId = CodexRealtimeProtocol.Text(root, "account_id"),
            RateLimits = ordinary,
            RateLimitsByLimitId = new System.Collections.ObjectModel.ReadOnlyDictionary<string, CodexRpcRateLimitSnapshot>(buckets),
            RateLimitResetCredits = summary,
            RateLimitUpsell = root.TryGetProperty("rate_limit_upsell", out var banner) && banner.ValueKind != JsonValueKind.Null
                ? banner.Clone() : null,
        };
    }

    private static JsonElement? ReadIndividualLimit(JsonElement spend)
    {
        if (spend.ValueKind != JsonValueKind.Object || !spend.TryGetProperty("individual_limit", out var value) ||
            value.ValueKind != JsonValueKind.Object) return null;
        var unit = "credit";
        if (value.TryGetProperty("unit", out var raw) && raw.ValueKind != JsonValueKind.Null)
        {
            if (raw.ValueKind != JsonValueKind.String || raw.GetString() is not ("credit" or "usd")) return null;
            if (raw.GetString() == "usd") unit = "usd";
        }
        if (CodexRealtimeProtocol.Text(value, "limit") is not string limit ||
            CodexRealtimeProtocol.Text(value, "used") is not string used ||
            !value.TryGetProperty("remaining_percent", out var remaining) || remaining.ValueKind != JsonValueKind.Number ||
            !remaining.TryGetInt32(out var percent) || !value.TryGetProperty("reset_at", out var reset) ||
            reset.ValueKind != JsonValueKind.Number || !reset.TryGetInt64(out var at)) return null;
        return JsonSerializer.SerializeToElement(new UsageSpendLimit(unit, limit, used, percent, at), UsageJson.Default.UsageSpendLimit);
    }
}

internal sealed record UsageSpendLimit(string Unit, string Limit, string Used, int RemainingPercent, long ResetsAt);
internal sealed record UsageResetSummary(long AvailableCount, JsonElement? Credits);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UsageSpendLimit))]
[JsonSerializable(typeof(UsageResetSummary))]
internal sealed partial class UsageJson : JsonSerializerContext;
