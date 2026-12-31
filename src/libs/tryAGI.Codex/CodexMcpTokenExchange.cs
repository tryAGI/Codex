using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Token endpoint authentication selected by trusted MCP registration metadata.</summary>
public enum CodexMcpClientAuthentication
{
    /// <summary>Public client without a secret.</summary>
    Public,
    /// <summary>Confidential client using client_secret_basic.</summary>
    Basic,
    /// <summary>Confidential client using client_secret_post.</summary>
    Post,
}

/// <summary>Host-provided secret for one registered client and issuer. Never persisted by the SDK.</summary>
public sealed record CodexMcpClientSecret(string ClientId, Uri Issuer, [property: JsonIgnore] string Secret)
{
    /// <inheritdoc/>
    public override string ToString() => "MCP client secret [redacted]";
}

/// <summary>Single-attempt OAuth refresh for a pinned MCP registration. Supply RefreshAsync
/// to CodexMcpOAuthStore. No server headers, cookies, ambient HTTP credentials, redirects,
/// browser authentication or ChatGPT credentials are used.</summary>
public sealed partial class CodexMcpTokenExchange : IDisposable
{
    private readonly CodexMcpOAuthBinding binding;
    private readonly CodexProviderNetworkPolicy policy;
    private readonly CodexMcpClientAuthentication mode;
    private readonly Func<CancellationToken, ValueTask<CodexMcpClientSecret>>? resolve;
    private readonly HttpMessageInvoker sender;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationToken revoked;
    private int disposed;

    /// <summary>Pin the provider, network authorization and explicit credential source.
    /// Changing client identity, authentication method or issuer requires a new registration.</summary>
    public CodexMcpTokenExchange(CodexMcpOAuthBinding binding, CodexProviderNetworkPolicy policy,
        CancellationToken grant, CodexMcpClientAuthentication mode,
        Func<CancellationToken, ValueTask<CodexMcpClientSecret>>? resolve = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(policy);
        if (!Enum.IsDefined(mode) || (mode == CodexMcpClientAuthentication.Public) != (resolve is null) ||
            !grant.CanBeCanceled || string.IsNullOrWhiteSpace(binding.ClientId) || binding.ClientId.Length > 1024 ||
            binding.ClientId.Any(char.IsControl))
            throw new ArgumentException("Invalid MCP client authentication configuration.");
        foreach (var uri in new[] { binding.Endpoint, binding.Issuer, binding.TokenEndpoint, binding.Resource })
            if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.AbsoluteUri.Length > 4096)
                throw new ArgumentException("Invalid MCP OAuth binding.");
        if (binding.Issuer.Query.Length != 0) throw new ArgumentException("Invalid MCP issuer.");
        this.binding = binding;
        this.policy = policy;
        this.mode = mode;
        this.resolve = resolve;
        this.clock = clock ?? TimeProvider.System;
        sender = new HttpMessageInvoker(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxResponseHeadersLength = 32,
        });
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(grant, policy.RevocationToken);
        revoked = lifetime.Token;
    }

    /// <summary>Exchange only a refresh token, against the exact authorized endpoint.
    /// No response content or secret is copied into a failure message.</summary>
    public async ValueTask<CodexMcpOAuthGrant> RefreshAsync(CodexMcpOAuthBinding requested,
        string refreshToken, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (requested != binding || !Valid(refreshToken)) throw new CodexMcpLoginRequiredException();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(revoked, cancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = stop.Token;
        ct.ThrowIfCancellationRequested();
        policy.Validate(binding.TokenEndpoint);
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["resource"] = binding.Resource.AbsoluteUri,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, binding.TokenEndpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (mode != CodexMcpClientAuthentication.Basic) form["client_id"] = binding.ClientId;
        if (resolve is not null)
        {
            var credential = await resolve(ct).ConfigureAwait(false);
            if (credential is null || credential.ClientId != binding.ClientId || credential.Issuer != binding.Issuer ||
                credential.Secret is not { Length: > 0 and <= 16384 } || credential.Secret.Any(char.IsControl))
                throw new CodexMcpLoginRequiredException();
            if (mode == CodexMcpClientAuthentication.Post) form["client_secret"] = credential.Secret;
            else
            {
                static string Encode(string part) => Uri.EscapeDataString(part).Replace("%20", "+", StringComparison.Ordinal);
                var bytes = Encoding.ASCII.GetBytes(Encode(binding.ClientId) + ":" + Encode(credential.Secret));
                try { request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(bytes)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
        }
        request.Content = new FormUrlEncodedContent(form);
        ct.ThrowIfCancellationRequested();
        policy.Validate(binding.TokenEndpoint);
        var started = clock.GetUtcNow();
        using var response = await sender.SendAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        policy.Validate(binding.TokenEndpoint);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
            throw new CodexMcpLoginRequiredException();
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != binding.TokenEndpoint)
            throw new IOException("MCP OAuth exchange failed.");
        try
        {
            var body = await CodexClient.ReadBoundedAsync(response.Content, 131072, ct).ConfigureAwait(false);
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in json.RootElement.EnumerateObject())
                if (!names.Add(field.Name) || field.Name == "error") throw new JsonException();
            var result = json.RootElement.Deserialize(CodexMcpTokenJson.Default.CodexMcpTokenResponse);
            if (result is null || !Valid(result.AccessToken) ||
                !string.Equals(result.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase) ||
                result.RefreshToken is not null && !Valid(result.RefreshToken) ||
                result.ExpiresIn is not > 0 || result.ExpiresIn > (DateTimeOffset.MaxValue - started).TotalSeconds)
                throw new JsonException();
            ct.ThrowIfCancellationRequested();
            policy.Validate(binding.TokenEndpoint);
            return new(binding, result.AccessToken, result.RefreshToken, started.AddSeconds(result.ExpiresIn));
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or ArgumentOutOfRangeException)
        {
            throw new IOException("Invalid MCP OAuth response.");
        }
    }

    private static bool Valid(string? token) => token is { Length: > 0 and <= 16384 } &&
        token.All(c => c is >= '!' and <= '~');

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { lifetime.Cancel(); }
        finally { sender.Dispose(); lifetime.Dispose(); }
    }
}

internal sealed record CodexMcpTokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("expires_in")] long ExpiresIn)
{
    public override string ToString() => "MCP OAuth response [redacted]";
}

[JsonSerializable(typeof(CodexMcpTokenResponse))]
internal sealed partial class CodexMcpTokenJson : JsonSerializerContext;
