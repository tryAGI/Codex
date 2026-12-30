using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>App Server <c>GetAccountParams</c> with provider-specific fields preserved.</summary>
public sealed record CodexAppServerGetAccountParams(
    bool? RefreshToken = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerGetAccountParams [redacted]";
}

/// <summary>App Server <c>GetAccountResponse</c> with provider-specific fields preserved.</summary>
public sealed record CodexAppServerGetAccountResponse(
    [property: JsonRequired] bool RequiresOpenaiAuth,
    JsonElement? Account = null,
    string? UserId = null,
    JsonElement? WorkspaceRouting = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerGetAccountResponse [redacted]";
}

/// <summary>App Server <c>GetAccountRateLimitsParams</c> with provider-specific fields preserved.</summary>
public sealed record CodexAppServerGetAccountRateLimitsParams(
    string? ThreadId = null,
    bool? ExcludeResetCreditDetails = null,
    bool? SupportsLunaReserve = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerGetAccountRateLimitsParams [redacted]";
}

/// <summary>App Server <c>GetAccountRateLimitsResponse</c> with provider-specific fields preserved.</summary>
public sealed record CodexAppServerGetAccountRateLimitsResponse(
    [property: JsonRequired] JsonElement RateLimits,
    string? AccountId = null,
    bool? OrdinaryUsageAllowed = null,
    JsonElement? RateLimitsByLimitId = null,
    JsonElement? RateLimitResetCredits = null,
    JsonElement? RateLimitUpsell = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerGetAccountRateLimitsResponse [redacted]";
}

/// <summary>App Server <c>GetAccountTokenUsageParams</c> with provider-specific fields preserved.</summary>
public sealed record CodexAppServerGetAccountTokenUsageParams(
    string? ThreadId = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerGetAccountTokenUsageParams [redacted]";
}

/// <summary>App Server <c>GetAccountTokenUsageResponse</c> with provider-specific fields preserved.</summary>
public sealed record CodexAppServerGetAccountTokenUsageResponse(
    [property: JsonRequired] JsonElement Summary,
    JsonElement? DailyUsageBuckets = null,
    JsonElement? ThreadUsage = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerGetAccountTokenUsageResponse [redacted]";
}

/// <summary>App Server <c>AccountUpdatedNotification</c> with provider-specific fields preserved.</summary>
public sealed record CodexAppServerAccountUpdatedNotification(
    string? AuthMode = null,
    string? PlanType = null,
    string? Reason = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerAccountUpdatedNotification [redacted]";
}

/// <summary>App Server <c>AccountRateLimitsUpdatedNotification</c> with provider-specific fields preserved.</summary>
public sealed record CodexAppServerAccountRateLimitsUpdatedNotification(
    [property: JsonRequired] JsonElement RateLimits) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerAccountRateLimitsUpdatedNotification [redacted]";
}

public static partial class CodexAppServerMethods
{
    /// <summary><c>account/read</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerGetAccountParams, CodexAppServerGetAccountResponse> GetAccount { get; } =
        new("account/read", CodexAppServerJson.Default.CodexAppServerGetAccountParams,
            CodexAppServerJson.Default.CodexAppServerGetAccountResponse);

    /// <summary><c>account/rateLimits/read</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerGetAccountRateLimitsParams, CodexAppServerGetAccountRateLimitsResponse> GetAccountRateLimits { get; } =
        new("account/rateLimits/read", CodexAppServerJson.Default.CodexAppServerGetAccountRateLimitsParams,
            CodexAppServerJson.Default.CodexAppServerGetAccountRateLimitsResponse);

    /// <summary><c>account/usage/read</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerGetAccountTokenUsageParams, CodexAppServerGetAccountTokenUsageResponse> GetAccountTokenUsage { get; } =
        new("account/usage/read", CodexAppServerJson.Default.CodexAppServerGetAccountTokenUsageParams,
            CodexAppServerJson.Default.CodexAppServerGetAccountTokenUsageResponse);
}

public static partial class CodexAppServerNotifications
{
    /// <summary><c>account/updated</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerAccountUpdatedNotification> AccountUpdated { get; } =
        new("account/updated", CodexAppServerJson.Default.CodexAppServerAccountUpdatedNotification);

    /// <summary><c>account/rateLimits/updated</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerAccountRateLimitsUpdatedNotification> AccountRateLimitsUpdated { get; } =
        new("account/rateLimits/updated", CodexAppServerJson.Default.CodexAppServerAccountRateLimitsUpdatedNotification);
}
