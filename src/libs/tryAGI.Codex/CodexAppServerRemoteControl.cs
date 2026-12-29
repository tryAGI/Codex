using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Experimental remote-control preference. Ephemeral changes are not persisted.</summary>
public sealed record CodexRemoteControlPreference(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Ephemeral = false) : CodexAppServerPayload;

/// <summary>Shared status result and status-changed payload. Status is a wire string for forward compatibility.</summary>
public sealed record CodexRemoteControlStatus(
    [property: JsonRequired] string Status,
    [property: JsonRequired] string ServerName,
    [property: JsonRequired] string InstallationId,
    string? EnvironmentId = null) : CodexAppServerPayload;

/// <summary>Request a pairing code, optionally including a manual code.</summary>
public sealed record CodexRemoteControlPairingStartParams(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ManualCode = false) : CodexAppServerPayload;

/// <summary>Short-lived pairing material. Keep both codes out of diagnostics.</summary>
public sealed record CodexRemoteControlPairingStartResponse(
    [property: JsonRequired] string PairingCode,
    [property: JsonRequired] string EnvironmentId,
    [property: JsonRequired] long ExpiresAt,
    string? ManualPairingCode = null) : CodexAppServerPayload
{
    /// <inheritdoc/>
    public override string ToString() => nameof(CodexRemoteControlPairingStartResponse);
}

/// <summary>Exactly one pairing code, as required by the Rust request processor.</summary>
public sealed record CodexRemoteControlPairingStatusParams(
    string? PairingCode = null, string? ManualPairingCode = null) : CodexAppServerPayload, IJsonOnSerializing, IJsonOnDeserialized
{
    void IJsonOnSerializing.OnSerializing() => Validate();
    void IJsonOnDeserialized.OnDeserialized() => Validate();

    private void Validate()
    {
        if ((PairingCode is null) == (ManualPairingCode is null) ||
            AdditionalProperties?.Keys.Any(key => key is "pairingCode" or "manualPairingCode") == true)
            throw new JsonException("Specify exactly one remote-control pairing code.");
    }

    /// <inheritdoc/>
    public override string ToString() => nameof(CodexRemoteControlPairingStatusParams);
}

/// <summary>Whether the pairing code was claimed.</summary>
public sealed record CodexRemoteControlPairingStatusResponse(
    [property: JsonRequired] bool Claimed) : CodexAppServerPayload;

/// <summary>Environment-scoped client page. Rust serializes absent pagination fields as null.</summary>
public sealed record CodexRemoteControlClientsListParams(
    [property: JsonRequired] string EnvironmentId,
    string? Cursor = null, uint? Limit = null, string? Order = null) : CodexAppServerPayload, IJsonOnSerializing, IJsonOnDeserialized
{
    void IJsonOnSerializing.OnSerializing() => Validate();
    void IJsonOnDeserialized.OnDeserialized() => Validate();

    private void Validate()
    {
        if (Order is not (null or "asc" or "desc")) throw new JsonException("Expected asc or desc.");
    }
}

/// <summary>A paired remote-control client.</summary>
public sealed record CodexRemoteControlClient(
    [property: JsonRequired] string ClientId,
    string? DisplayName = null, string? DeviceType = null, string? Platform = null,
    string? OsVersion = null, string? DeviceModel = null, string? AppVersion = null,
    long? LastSeenAt = null) : CodexAppServerPayload;

/// <summary>One page of clients visible to the authorized App Server session.</summary>
public sealed record CodexRemoteControlClientsListResponse(
    [property: JsonRequired] CodexRemoteControlClient[] Data,
    string? NextCursor = null) : CodexAppServerPayload;

/// <summary>Revoke one client in the specified environment.</summary>
public sealed record CodexRemoteControlClientsRevokeParams(
    [property: JsonRequired] string EnvironmentId,
    [property: JsonRequired] string ClientId) : CodexAppServerPayload;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true, NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(CodexRemoteControlPreference))]
[JsonSerializable(typeof(CodexRemoteControlStatus))]
[JsonSerializable(typeof(CodexRemoteControlPairingStartParams))]
[JsonSerializable(typeof(CodexRemoteControlPairingStartResponse))]
[JsonSerializable(typeof(CodexRemoteControlPairingStatusParams))]
[JsonSerializable(typeof(CodexRemoteControlPairingStatusResponse))]
[JsonSerializable(typeof(CodexRemoteControlClientsListParams))]
[JsonSerializable(typeof(CodexRemoteControlClient))]
[JsonSerializable(typeof(CodexRemoteControlClientsListResponse))]
[JsonSerializable(typeof(CodexRemoteControlClientsRevokeParams))]
[JsonSerializable(typeof(CodexAppServerEmpty))]
internal partial class RemoteControlJson : JsonSerializerContext;

public static partial class CodexAppServerMethods
{
    /// <summary>Experimental <c>remoteControl/enable</c>. Authorization stays with the server.</summary>
    public static CodexAppServerMethod<CodexRemoteControlPreference, CodexRemoteControlStatus> RemoteControlEnable { get; } =
        new("remoteControl/enable", RemoteControlJson.Default.CodexRemoteControlPreference,
            RemoteControlJson.Default.CodexRemoteControlStatus);

    /// <summary>Experimental <c>remoteControl/disable</c>. Authorization stays with the server.</summary>
    public static CodexAppServerMethod<CodexRemoteControlPreference, CodexRemoteControlStatus> RemoteControlDisable { get; } =
        new("remoteControl/disable", RemoteControlJson.Default.CodexRemoteControlPreference,
            RemoteControlJson.Default.CodexRemoteControlStatus);

    /// <summary>Experimental <c>remoteControl/pairing/start</c>. Authorization stays with the server.</summary>
    public static CodexAppServerMethod<CodexRemoteControlPairingStartParams, CodexRemoteControlPairingStartResponse> RemoteControlPairingStart { get; } =
        new("remoteControl/pairing/start", RemoteControlJson.Default.CodexRemoteControlPairingStartParams,
            RemoteControlJson.Default.CodexRemoteControlPairingStartResponse);

    /// <summary>Experimental <c>remoteControl/pairing/status</c>. Authorization stays with the server.</summary>
    public static CodexAppServerMethod<CodexRemoteControlPairingStatusParams, CodexRemoteControlPairingStatusResponse> RemoteControlPairingStatus { get; } =
        new("remoteControl/pairing/status", RemoteControlJson.Default.CodexRemoteControlPairingStatusParams,
            RemoteControlJson.Default.CodexRemoteControlPairingStatusResponse);

    /// <summary>Experimental <c>remoteControl/client/list</c>. Authorization stays with the server.</summary>
    public static CodexAppServerMethod<CodexRemoteControlClientsListParams, CodexRemoteControlClientsListResponse> RemoteControlClientsList { get; } =
        new("remoteControl/client/list", RemoteControlJson.Default.CodexRemoteControlClientsListParams,
            RemoteControlJson.Default.CodexRemoteControlClientsListResponse);

    /// <summary>Experimental <c>remoteControl/client/revoke</c>. Authorization stays with the server.</summary>
    public static CodexAppServerMethod<CodexRemoteControlClientsRevokeParams, CodexAppServerEmpty> RemoteControlClientsRevoke { get; } =
        new("remoteControl/client/revoke", RemoteControlJson.Default.CodexRemoteControlClientsRevokeParams,
            RemoteControlJson.Default.CodexAppServerEmpty);
}

public static partial class CodexAppServerNotifications
{
    /// <summary>Experimental remote-control status change.</summary>
    public static CodexAppServerNotificationType<CodexRemoteControlStatus> RemoteControlStatusChanged { get; } =
        new("remoteControl/status/changed", RemoteControlJson.Default.CodexRemoteControlStatus);
}

/// <summary>Parameterless experimental remote-control requests.</summary>
public static class CodexRemoteControlExtensions
{
    /// <summary>Read status without sending a params member or changing the remote-control preference.</summary>
    public static async Task<CodexRemoteControlStatus> ReadRemoteControlStatusAsync(
        this CodexAppServerClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        const string method = "remoteControl/status/read";
        var result = await client.RequestAsync(method, cancellationToken: cancellationToken).ConfigureAwait(false);
        try
        {
            return result.Deserialize(RemoteControlJson.Default.CodexRemoteControlStatus)
                ?? throw new JsonException("Expected a remote-control status.");
        }
        catch (JsonException ex)
        {
            throw new CodexAppServerException($"{method} returned a result that does not match its model.", ex);
        }
    }
}
