using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

public sealed partial class CodexMcpTokenExchange
{
    /// <summary>Create an encrypted store with discovery and refresh pinned to this
    /// exchange. The host must explicitly approve the exact metadata URLs. The optional
    /// OIDC document is only consulted when the primary endpoint is unavailable.
    /// Dispose the returned store and its connections before disposing this exchange.</summary>
    public CodexMcpOAuthStore CreateStore(ICodexOAuthVault vault, ReadOnlySpan<byte> key,
        Uri authorizationMetadata, Uri? resourceMetadata = null, Uri? openIdMetadata = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(authorizationMetadata);
        static void RequireOrigin(Uri url, Uri origin)
        {
            if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 ||
                url.Fragment.Length != 0 || url.AbsoluteUri.Length > 4096 ||
                url.Port != origin.Port || !string.Equals(url.IdnHost, origin.IdnHost, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Invalid MCP discovery origin.");
        }
        RequireOrigin(authorizationMetadata, binding.Issuer);
        if (openIdMetadata is not null) RequireOrigin(openIdMetadata, binding.Issuer);
        if (resourceMetadata is not null) RequireOrigin(resourceMetadata, binding.Endpoint);
        revoked.ThrowIfCancellationRequested();
        return new(vault, key, binding, policy, revoked,
            ct => DiscoverAsync(authorizationMetadata, resourceMetadata, openIdMetadata, ct), RefreshAsync, clock);
    }

    private async ValueTask<CodexMcpOAuthBinding> DiscoverAsync(Uri authorizationMetadata, Uri? resourceMetadata,
        Uri? openIdMetadata, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, revoked);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        if (resourceMetadata is not null)
        {
            var resource = await MetadataAsync(resourceMetadata, false, ct).ConfigureAwait(false);
            if (resource?.Resource is not { } audience || !Matches(audience, binding.Resource) ||
                resource.AuthorizationServers is not { Length: > 0 and <= 32 } issuers ||
                !issuers.Any(issuer => Matches(issuer, binding.Issuer)))
                throw new CodexMcpLoginRequiredException();
        }
        var provider = await MetadataAsync(authorizationMetadata, openIdMetadata is not null, ct).ConfigureAwait(false);
        if (provider is null && openIdMetadata is not null)
            provider = await MetadataAsync(openIdMetadata, false, ct).ConfigureAwait(false);
        if (provider is null || !Matches(provider.Issuer, binding.Issuer) ||
            !Matches(provider.TokenEndpoint, binding.TokenEndpoint))
            throw new CodexMcpLoginRequiredException();
        var expected = mode switch
        {
            CodexMcpClientAuthentication.Public => "none",
            CodexMcpClientAuthentication.Basic => "client_secret_basic",
            CodexMcpClientAuthentication.Post => "client_secret_post",
            _ => throw new CodexMcpLoginRequiredException(),
        };
        if (provider.Methods is { } supported && !supported.Contains(expected, StringComparer.Ordinal))
            throw new CodexMcpLoginRequiredException();
        ct.ThrowIfCancellationRequested();
        return binding;

        static bool Matches(string? value, Uri pinned) => value is { Length: > 0 and <= 4096 } &&
            !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) &&
            Uri.TryCreate(value, UriKind.Absolute, out var parsed) && parsed.AbsoluteUri == pinned.AbsoluteUri;
    }

    private async Task<CodexMcpDiscoveryDocument?> MetadataAsync(Uri url, bool allowFallback, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        policy.Validate(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await sender.SendAsync(request, ct).ConfigureAwait(false);
        policy.Validate(url);
        ct.ThrowIfCancellationRequested();
        if (response.RequestMessage?.RequestUri != url) throw new CodexMcpLoginRequiredException();
        if (allowFallback && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable &&
            !response.Headers.Contains("WWW-Authenticate") && !response.Headers.Contains("Proxy-Authenticate"))
            return null;
        if (response.StatusCode != HttpStatusCode.OK)
            throw new IOException("MCP authorization metadata unavailable.");
        try
        {
            var text = await CodexClient.ReadBoundedAsync(response.Content, 131072, ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in document.RootElement.EnumerateObject())
                if (!names.Add(item.Name) || item.Name == "error") throw new JsonException();
            ct.ThrowIfCancellationRequested();
            return document.RootElement.Deserialize(CodexMcpDiscoveryJson.Default.CodexMcpDiscoveryDocument)
                ?? throw new JsonException();
        }
        catch (Exception error) when (error is JsonException or System.Text.DecoderFallbackException)
        {
            throw new IOException("Malformed MCP authorization metadata.");
        }
    }
}

internal sealed record CodexMcpDiscoveryDocument(
    [property: JsonPropertyName("resource")] string? Resource,
    [property: JsonPropertyName("authorization_servers")] string[]? AuthorizationServers,
    [property: JsonPropertyName("issuer")] string? Issuer,
    [property: JsonPropertyName("token_endpoint")] string? TokenEndpoint,
    [property: JsonPropertyName("token_endpoint_auth_methods_supported")] string[]? Methods)
{
    public override string ToString() => "MCP discovery [redacted]";
}

[JsonSerializable(typeof(CodexMcpDiscoveryDocument))]
internal sealed partial class CodexMcpDiscoveryJson : JsonSerializerContext;
