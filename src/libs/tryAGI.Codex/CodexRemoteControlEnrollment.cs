using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Persist these identifiers only under the corresponding account and host installation.
/// The short-lived server token and the account OAuth grant are deliberately absent.</summary>
public sealed record CodexRemoteServerIdentity(string AccountId, string InstallationId,
    string ServerId, string EnvironmentId)
{
    /// <inheritdoc/>
    public override string ToString() => "Remote server [redacted]";
}

internal sealed record RemoteEnrollRequest(string Name, string Os, string Arch, string AppServerVersion,
    string InstallationId);
internal sealed record RemoteRefreshRequest(string ServerId, string InstallationId);
internal sealed record RemoteEnrollmentBody(string ServerId, string EnvironmentId, string RemoteControlToken,
    string ExpiresAt)
{
    public override string ToString() => "Enrollment response [redacted]";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RemoteEnrollRequest))]
[JsonSerializable(typeof(RemoteRefreshRequest))]
[JsonSerializable(typeof(RemoteEnrollmentBody))]
internal partial class RemoteEnrollmentJson : JsonSerializerContext { }

/// <summary>One authorized remote server installation. Persist the identity before enabling
/// pairing. Reopen saved identities through Restore without creating a second registration.
/// Use one instance per account, client and installation. Dispose after all pairing transports.</summary>
public sealed partial class CodexRemoteControlEnrollment : IDisposable
{
    private static readonly Uri Base = new("https://chatgpt.com/backend-api/wham/remote/control/server/");
    private readonly ICodexCredentialProvider credentials;
    private readonly CodexProviderNetworkPolicy network;
    private readonly IWebProxy? proxy;
    private readonly HttpClient client;
    private readonly string account;
    private readonly string installation;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationToken revoked;
    private readonly SemaphoreSlim serial = new(1, 1);
    private CodexRemoteServerIdentity? identity;
    private CodexRemoteEnrollment? current;
    private DateTimeOffset retryAt;
    private bool attempted;
    private int disposed;

    /// <summary>Bind only an explicit remote-control grant. This constructor performs no I/O.</summary>
    public CodexRemoteControlEnrollment(ICodexCredentialProvider credentials, CodexProviderNetworkPolicy network,
        string accountId, string installationId, CancellationToken grant, IWebProxy? proxy = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(network);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (!grant.CanBeCanceled || !Valid(installationId)) throw new ArgumentException("Invalid remote installation.");
        this.credentials = credentials;
        this.network = network;
        this.proxy = proxy;
        account = accountId;
        installation = installationId;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(grant, network.RevocationToken);
        revoked = lifetime.Token;
        client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
            UseProxy = proxy is not null, Proxy = proxy }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static bool Valid(string value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 1024 && value.All(c => c is >= '!' and <= '~');

    /// <summary>Restore an authenticated identity. The first token lookup requires a server refresh.</summary>
    public void Restore(CodexRemoteServerIdentity saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        if (saved.AccountId != account || saved.InstallationId != installation ||
            !Valid(saved.ServerId) || !Valid(saved.EnvironmentId)) throw new UnauthorizedAccessException();
        if (!serial.Wait(0, revoked)) throw new InvalidOperationException("Registration in progress.");
        try
        {
            if (attempted) throw new InvalidOperationException("Enrollment is already bound or needs reconciliation.");
            attempted = true;
            Volatile.Write(ref identity, saved);
        }
        finally { serial.Release(); }
    }

    /// <summary>Register once after host approval. The host supplies its actual platform, architecture
    /// and serving version. An uncertain outcome requires reconciliation, never an automatic retry.</summary>
    public async Task<CodexRemoteServerIdentity> EnrollAsync(string name, string os, string arch,
        string appServerVersion, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 1024 || name.Any(char.IsControl) ||
            !Valid(os) || !Valid(arch) || !Valid(appServerVersion)) throw new ArgumentException("Invalid server metadata.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(revoked, cancellationToken);
        var ct = linked.Token;
        await serial.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (attempted) throw new InvalidOperationException("Enrollment is already bound or needs reconciliation.");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new RemoteEnrollRequest(name, os, arch,
                appServerVersion, installation), RemoteEnrollmentJson.Default.RemoteEnrollRequest);
            var result = await SendAsync(false, bytes, ct).ConfigureAwait(false);
            var saved = new CodexRemoteServerIdentity(account, installation, result.ServerId, result.EnvironmentId);
            Volatile.Write(ref current, result);
            Volatile.Write(ref identity, saved);
            return saved;
        }
        finally { serial.Release(); }
    }

    /// <summary>Bind an owned pairing transport to the exact registration without contacting the provider.</summary>
    public CodexRemoteControlPairing CreatePairing()
    {
        revoked.ThrowIfCancellationRequested();
        var bound = Volatile.Read(ref identity) ?? throw new InvalidOperationException("Missing enrollment.");
        return new(bound.ServerId, bound.EnvironmentId, revoked, network, ResolveAsync, proxy);
    }

    /// <summary>Return a valid enrollment for the host-owned sideband, or refresh the exact registration.</summary>
    public async ValueTask<CodexRemoteEnrollment> ResolveAsync(bool refresh, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(revoked, cancellationToken);
        var ct = linked.Token;
        await serial.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var bound = identity ?? throw new InvalidOperationException("Missing enrollment.");
            network.Validate(Base);
            var accountState = await credentials.GetCredentialsAsync(ct).ConfigureAwait(false);
            if (accountState.AccountId != account) throw new UnauthorizedAccessException();
            ct.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            var prior = current;
            if (prior is not null && prior.ExpiresAt > now && (!refresh || retryAt > now)) return prior;
            if (retryAt > now) throw new IOException("Server refresh temporarily unavailable.");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new RemoteRefreshRequest(bound.ServerId, installation),
                RemoteEnrollmentJson.Default.RemoteRefreshRequest);
            CodexRemoteEnrollment next;
            try { next = await SendAsync(true, bytes, ct, accountState).ConfigureAwait(false); }
            catch (HttpRequestException) when (prior is not null && prior.ExpiresAt > DateTimeOffset.UtcNow && !ct.IsCancellationRequested)
            {
                if (retryAt <= DateTimeOffset.UtcNow) retryAt = DateTimeOffset.UtcNow.AddSeconds(30);
                return prior;
            }
            if (next.ServerId != bound.ServerId || next.EnvironmentId != bound.EnvironmentId)
                throw new UnauthorizedAccessException("Server enrollment changed.");
            ct.ThrowIfCancellationRequested();
            Volatile.Write(ref current, next);
            return next;
        }
        catch (UnauthorizedAccessException)
        {
            Volatile.Write(ref current, null);
            throw;
        }
        finally { serial.Release(); }
    }

    private async Task<CodexRemoteEnrollment> SendAsync(bool refresh, byte[] body, CancellationToken ct,
        CodexCredentials? observed = null)
    {
        var uri = new Uri(Base, refresh ? "refresh" : "enroll");
        network.Validate(uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var auth = observed ?? await credentials.GetCredentialsAsync(token).ConfigureAwait(false);
        if (auth.AccountId != account) throw new UnauthorizedAccessException();
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        request.Headers.Add("ChatGPT-Account-Id", account);
        request.Headers.Add("x-codex-installation-id", installation);
        network.Validate(uri);
        token.ThrowIfCancellationRequested();
        attempted = true;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            {
                if (response.Headers.RetryAfter is { } retry)
                    retryAt = retry.Date ?? DateTimeOffset.UtcNow.Add(retry.Delta ?? TimeSpan.Zero);
                throw new HttpRequestException("Remote enrollment temporarily unavailable.");
            }
            throw new UnauthorizedAccessException("Remote enrollment rejected.");
        }
        var text = await CodexClient.ReadBoundedAsync(response.Content, 65536, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        network.Validate(uri);
        try
        {
            var result = JsonSerializer.Deserialize(text, RemoteEnrollmentJson.Default.RemoteEnrollmentBody);
            if (result is null || !Valid(result.ServerId) || !Valid(result.EnvironmentId) ||
                string.IsNullOrWhiteSpace(result.RemoteControlToken) || result.RemoteControlToken.Length > 32768 ||
                result.RemoteControlToken.Any(c => c is < '!' or > '~') ||
                CodexClient.WorkspaceTimestamp(result.ExpiresAt) is not { } expiry ||
                expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw new JsonException();
            return new(result.ServerId, result.EnvironmentId, result.RemoteControlToken, DateTimeOffset.FromUnixTimeSeconds(expiry));
        }
        catch (JsonException) { throw new IOException("Invalid enrollment response."); }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { lifetime.Cancel(); }
        finally
        {
            client.Dispose();
            Volatile.Write(ref current, null);
            lifetime.Dispose();
        }
    }
}
