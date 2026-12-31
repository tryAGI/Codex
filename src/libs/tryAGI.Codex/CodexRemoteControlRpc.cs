using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex;

/// <summary>
/// A host-owned remote control session for one authenticated connection. The host binds the
/// identity independently of the request, checks current permissions on every operation,
/// and enforces the same environment and revocation checks at the transport boundary.
/// </summary>
public interface ICodexRemoteControlSession
{
    /// <summary>Check this exact operation. Return the authorized environment, or null to deny.</summary>
    ValueTask<string?> AuthorizeAsync(string method, CancellationToken cancellationToken);

    /// <summary>Read the current status without enabling the service.</summary>
    ValueTask<CodexRemoteControlStatus> ReadStatusAsync(CancellationToken cancellationToken);

    /// <summary>Change the running state. A temporary change must not write preferences.</summary>
    ValueTask<CodexRemoteControlStatus> SetEnabledAsync(bool enabled, bool ephemeral, CancellationToken cancellationToken);

    /// <summary>Issue a short-lived pairing code in the session environment.</summary>
    ValueTask<CodexRemoteControlPairingStartResponse> StartPairingAsync(bool manualCode, CancellationToken cancellationToken);

    /// <summary>Check one pairing code in the session environment.</summary>
    ValueTask<bool> IsClaimedAsync(string code, bool manual, CancellationToken cancellationToken);

    /// <summary>Read one authorized page of paired clients.</summary>
    ValueTask<CodexRemoteControlClientsListResponse> ListClientsAsync(CodexRemoteControlClientsListParams page, CancellationToken cancellationToken);

    /// <summary>Revoke one client within the authorized environment.</summary>
    ValueTask RevokeAsync(string environmentId, string clientId, CancellationToken cancellationToken);
}

/// <summary>Native remote control request processor. The host owns transport and preference storage.</summary>
public sealed class CodexRemoteControlRpc(ICodexRemoteControlSession? session)
{
    /// <summary>Optional account-bound ChatGPT transport for paired clients. Session authorization
    /// still supplies the exact environment. No fallback to host dispatch on transport failure.</summary>
    public CodexRemoteControlClients? Clients { get; init; }

    /// <summary>Optional host-owned, server-token-scoped pairing transport.</summary>
    public CodexRemoteControlPairing? Pairing { get; init; }

    /// <summary>Whether the processor recognizes this method, independently of authorization.</summary>
    public static bool Handles(string method) => method is "remoteControl/enable" or "remoteControl/disable"
        or "remoteControl/status/read" or "remoteControl/pairing/start" or "remoteControl/pairing/status"
        or "remoteControl/client/list" or "remoteControl/client/revoke";

    /// <summary>Dispatch a request on the authenticated session. No operation is retried.</summary>
    public async Task<JsonElement> InvokeAsync(string method, JsonElement? parameters = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Handles(method))
            throw new CodexAppServerException(CodexAppServerException.MethodNotFoundCode, "Unknown remote control method.");
        var json = RemoteControlJson.Default;
        try
        {
            var pairing = method == "remoteControl/pairing/status" ? Read(json.CodexRemoteControlPairingStatusParams) : null;
            if (session is null)
                throw new CodexAppServerException(-32603, "Remote control is unavailable for this server.");
            var environment = await session.AuthorizeAsync(method, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(environment)) throw Denied();
            cancellationToken.ThrowIfCancellationRequested();

            switch (method)
            {
                case "remoteControl/enable":
                case "remoteControl/disable":
                    var ephemeral = parameters is null or { ValueKind: JsonValueKind.Null } ? false :
                        Read(json.CodexRemoteControlPreference).Ephemeral;
                    return Status(await session.SetEnabledAsync(method == "remoteControl/enable", ephemeral,
                        cancellationToken).ConfigureAwait(false));
                case "remoteControl/status/read":
                    return Status(await session.ReadStatusAsync(cancellationToken).ConfigureAwait(false));
                case "remoteControl/pairing/start":
                    var manual = Read(json.CodexRemoteControlPairingStartParams).ManualCode;
                    var started = Pairing is { } issuer
                        ? await issuer.StartAsync(environment, manual, cancellationToken).ConfigureAwait(false)
                        : await session.StartPairingAsync(manual, cancellationToken).ConfigureAwait(false);
                    CheckEnvironment(started.EnvironmentId);
                    return JsonSerializer.SerializeToElement(started, json.CodexRemoteControlPairingStartResponse);
                case "remoteControl/pairing/status" when pairing is not null:
                    var code = pairing.PairingCode ?? pairing.ManualPairingCode ?? throw Invalid();
                    var claimed = Pairing is { } check
                        ? await check.ClaimedAsync(environment, code, pairing.ManualPairingCode is not null, cancellationToken).ConfigureAwait(false)
                        : await session.IsClaimedAsync(code, pairing.ManualPairingCode is not null, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(new CodexRemoteControlPairingStatusResponse(claimed),
                        json.CodexRemoteControlPairingStatusResponse);
                case "remoteControl/client/list":
                    var page = Read(json.CodexRemoteControlClientsListParams);
                    CheckEnvironment(page.EnvironmentId);
                    if (page.Limit is < 1 or > 100) throw Invalid();
                    page = page with { AdditionalProperties = null };
                    var clients = Clients is { } reader
                        ? await reader.ListAsync(page, cancellationToken).ConfigureAwait(false)
                        : await session.ListClientsAsync(page, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(clients, json.CodexRemoteControlClientsListResponse);
                case "remoteControl/client/revoke":
                    var revoke = Read(json.CodexRemoteControlClientsRevokeParams);
                    CheckEnvironment(revoke.EnvironmentId);
                    if (string.IsNullOrWhiteSpace(revoke.ClientId)) throw Invalid();
                    if (Clients is { } writer)
                        await writer.RevokeAsync(environment, revoke.ClientId, cancellationToken).ConfigureAwait(false);
                    else
                        await session.RevokeAsync(environment, revoke.ClientId, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(new CodexAppServerEmpty(), json.CodexAppServerEmpty);
                default:
                    throw Invalid();
            }

            JsonElement Status(CodexRemoteControlStatus status)
            {
                if (status.EnvironmentId is not null) CheckEnvironment(status.EnvironmentId);
                return JsonSerializer.SerializeToElement(status, json.CodexRemoteControlStatus);
            }

            void CheckEnvironment(string id)
            {
                if (!string.Equals(environment, id, StringComparison.Ordinal)) throw Denied();
            }
        }
        catch (UnauthorizedAccessException) { throw Denied(); }
        catch (IOException) { throw new CodexAppServerException(-32603, "Remote control operation failed."); }

        T Read<T>(JsonTypeInfo<T> type) where T : class
        {
            if (parameters is not { ValueKind: JsonValueKind.Object } data) throw Invalid();
            try { return data.Deserialize(type) ?? throw Invalid(); }
            catch (JsonException) { throw Invalid(); }
        }
    }

    private static CodexAppServerException Denied() => new(-32600, "Remote control operation denied.");
    private static CodexAppServerException Invalid() => new(-32600, "Invalid remote control parameters.");
}
