using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Short-lived server enrollment, independent of interactive account authorization.</summary>
public sealed record CodexRemoteEnrollment(string ServerId, string EnvironmentId,
    [property: JsonIgnore] string RemoteControlToken, DateTimeOffset ExpiresAt)
{
    /// <inheritdoc/>
    public override string ToString() => "Remote enrollment [redacted]";
}

internal sealed record StartRemotePair(bool ManualCode);
internal sealed record RemotePairStatus(string? PairingCode, string? ManualPairingCode)
{
    public override string ToString() => "Pairing status [redacted]";
}
internal sealed record RemotePairResult(string PairingCode, string? ManualPairingCode, string ServerId,
    string EnvironmentId, string ExpiresAt)
{
    public override string ToString() => "Pairing result [redacted]";
}
internal sealed record RemoteClaimResult([property: JsonRequired] bool Claimed);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StartRemotePair))]
[JsonSerializable(typeof(RemotePairStatus))]
[JsonSerializable(typeof(RemotePairResult))]
[JsonSerializable(typeof(RemoteClaimResult))]
internal partial class RemotePairJson : JsonSerializerContext { }

/// <summary>Authenticated pairing for a single host enrollment. The host must revoke the grant
/// when enrollment, account or session changes. The RPC session independently authorizes each call.</summary>
public sealed class CodexRemoteControlPairing : IDisposable
{
    private static readonly Uri Start = new("https://chatgpt.com/backend-api/wham/remote/control/server/pair");
    private static readonly Uri Status = new(Start.AbsoluteUri + "/status");
    private readonly string server;
    private readonly string environment;
    private readonly Func<bool, CancellationToken, ValueTask<CodexRemoteEnrollment>> credentials;
    private readonly CancellationToken grant;
    private readonly CodexProviderNetworkPolicy policy;
    private readonly HttpClient client;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset retryAt;

    /// <summary>Resolve the current enrollment or refresh it when requested. The host owns
    /// enrollment persistence and the revocable permission. Credentials never enter the RPC payload.</summary>
    public CodexRemoteControlPairing(string serverId, string environmentId, CancellationToken grant,
        CodexProviderNetworkPolicy policy,
        Func<bool, CancellationToken, ValueTask<CodexRemoteEnrollment>> credentials, IWebProxy? proxy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(credentials);
        if (!grant.CanBeCanceled) throw new ArgumentException("A revocable enrollment is required.", nameof(grant));
        server = serverId;
        environment = environmentId;
        this.grant = grant;
        this.credentials = credentials;
        this.policy = policy;
        client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = proxy is not null, Proxy = proxy,
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal async Task<CodexRemoteControlPairingStartResponse> StartAsync(string authorized, bool manual,
        CancellationToken ct)
    {
        var json = RemotePairJson.Default;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new StartRemotePair(manual), json.StartRemotePair);
        var body = await SendAsync(authorized, Start, bytes, ct).ConfigureAwait(false);
        try
        {
            var result = JsonSerializer.Deserialize(body, json.RemotePairResult);
            if (result is null || result.ServerId != server || result.EnvironmentId != environment ||
                string.IsNullOrWhiteSpace(result.PairingCode) ||
                CodexClient.WorkspaceTimestamp(result.ExpiresAt) is not { } expires ||
                expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw new JsonException();
            return new(result.PairingCode, result.EnvironmentId, expires, result.ManualPairingCode);
        }
        catch (JsonException) { throw new IOException("Invalid server pairing response."); }
    }

    internal async Task<bool> ClaimedAsync(string authorized, string code, bool manual, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 4096) throw new UnauthorizedAccessException();
        var json = RemotePairJson.Default;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new RemotePairStatus(manual ? null : code,
            manual ? code : null), json.RemotePairStatus);
        try
        {
            var body = await SendAsync(authorized, Status, bytes, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize(body, json.RemoteClaimResult)?.Claimed ?? throw new JsonException();
        }
        catch (JsonException) { throw new IOException("Invalid server pairing status."); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<string> SendAsync(string authorized, Uri uri, byte[] body, CancellationToken ct)
    {
        if (authorized != environment) throw new UnauthorizedAccessException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, grant, policy.RevocationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            policy.Validate(uri);
            if (retryAt > DateTimeOffset.UtcNow) throw new IOException("Pairing temporarily unavailable.");
            var enrollment = await credentials(false, token).ConfigureAwait(false);
            Check(enrollment);
            if (enrollment.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(5))
            {
                enrollment = await credentials(true, token).ConfigureAwait(false);
                Check(enrollment);
            }
            if (enrollment.ExpiresAt <= DateTimeOffset.UtcNow) throw new UnauthorizedAccessException();
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", enrollment.RemoteControlToken);
            policy.Validate(uri);
            token.ThrowIfCancellationRequested();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.Headers.RetryAfter is { } retry)
                    retryAt = retry.Date ?? DateTimeOffset.UtcNow.Add(retry.Delta ?? TimeSpan.Zero);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new UnauthorizedAccessException();
                throw new IOException("Remote pairing failed.");
            }
            var text = await CodexClient.ReadBoundedAsync(response.Content, 65536, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            policy.Validate(uri);
            return text;
        }
        catch (HttpRequestException) { throw new IOException("Remote pairing transport failed."); }
        finally { gate.Release(); }
    }

    private void Check(CodexRemoteEnrollment entry)
    {
        if (entry is null || entry.ServerId != server || entry.EnvironmentId != environment ||
            string.IsNullOrWhiteSpace(entry.RemoteControlToken) || entry.RemoteControlToken.Length > 32768 ||
            entry.RemoteControlToken.Any(c => c is < '!' or > '~')) throw new UnauthorizedAccessException();
    }

    /// <inheritdoc/>
    public void Dispose() => client.Dispose();
}
