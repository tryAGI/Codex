using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Current host authorization for discovery. Disabled ignores both memory and disk.</summary>
public enum CodexModelDiscoveryMode
{
    /// <summary>Only the explicitly bundled catalog is visible.</summary>
    Disabled,
    /// <summary>Read a fresh scoped cache or use bundled metadata. No network.</summary>
    Offline,
    /// <summary>Revalidate only on a cache miss or expiry.</summary>
    OnlineIfUncached,
    /// <summary>Always contact the explicitly authorized provider.</summary>
    Online,
}

/// <summary>Host-selected scope. Advance SelectionEpoch on changes to selection or discovery authority.</summary>
public sealed record CodexModelDiscoverySelection(CodexModelCatalogCacheScope Scope, CodexModelDiscoveryMode Mode)
{
    /// <inheritdoc />
    public override string ToString() => $"CodexModelDiscoverySelection [{Mode}]";
}

/// <summary>Opt-in Codex models endpoint for API-key and custom bearer routes. The host owns
/// credential resolution, configuration and entitlement checks. No automatic API selection.</summary>
public sealed class CodexProviderModelDiscovery : IDisposable
{
    private const int MaximumBytes = 16_777_216;
    private readonly CodexProviderRoute route;
    private readonly CodexProviderNetworkPolicy policy;
    private readonly string version;
    private readonly Uri endpoint;
    private readonly CodexFileModelCatalogCache cache;
    private readonly CodexModelCatalogSource fallback;
    private readonly Func<CancellationToken, Task<CodexModelDiscoverySelection>> select;
    private readonly Func<CodexProviderRoute, CodexModelCatalogCacheScope, CancellationToken, Task<string>> authorize;
    private readonly HttpClient http;
    private volatile bool disposed;

    /// <summary>Registers an exact route and immutable bundled fallback. The host must authorize
    /// each selection including offline reads. A bearer token is requested only for an online fetch.</summary>
    public CodexProviderModelDiscovery(CodexProviderRoute route, CodexProviderNetworkPolicy policy,
        string clientVersion, CodexFileModelCatalogCache cache, JsonElement bundled,
        Func<CancellationToken, Task<CodexModelDiscoverySelection>> select,
        Func<CodexProviderRoute, CodexModelCatalogCacheScope, CancellationToken, Task<string>> authorize)
        : this(route, policy, clientVersion, cache, bundled, select, authorize, null) { }

    /// <summary>Use the same host-selected HTTPS proxy as the provider transport.
    /// The host owns proxy routing and credentials. Redirects and cookies remain disabled.</summary>
    public CodexProviderModelDiscovery(CodexProviderRoute route, CodexProviderNetworkPolicy policy,
        IWebProxy proxy, string clientVersion, CodexFileModelCatalogCache cache, JsonElement bundled,
        Func<CancellationToken, Task<CodexModelDiscoverySelection>> select,
        Func<CodexProviderRoute, CodexModelCatalogCacheScope, CancellationToken, Task<string>> authorize)
        : this(route, policy, clientVersion, cache, bundled, select, authorize, null,
            proxy ?? throw new ArgumentNullException(nameof(proxy))) { }

    internal CodexProviderModelDiscovery(CodexProviderRoute route, CodexProviderNetworkPolicy policy,
        string clientVersion, CodexFileModelCatalogCache cache, JsonElement bundled,
        Func<CancellationToken, Task<CodexModelDiscoverySelection>> select,
        Func<CodexProviderRoute, CodexModelCatalogCacheScope, CancellationToken, Task<string>> authorize,
        HttpMessageHandler? testHandler, IWebProxy? proxy = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientVersion);
        if (clientVersion.Length > 128 || clientVersion.Any(char.IsControl))
            throw new ArgumentException("Invalid client version.", nameof(clientVersion));
        if (route.AuthMode is not (CodexProviderAuthMode.OpenAiApiKey or CodexProviderAuthMode.CustomCredential))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.AuthenticationMismatch);
        this.route = route;
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        this.cache = cache ?? throw new ArgumentNullException(nameof(cache));
        this.select = select ?? throw new ArgumentNullException(nameof(select));
        this.authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        version = clientVersion;
        endpoint = new Uri(route.BaseUri, "models?client_version=" + Uri.EscapeDataString(version));
        CodexProviderRouting.ValidateDestination(route, endpoint);
        fallback = CodexModelCatalogSource.ForStatic(route.Id, route.AuthMode, version, bundled, CodexModelCatalogOrigin.Bundled);
        http = new HttpClient(testHandler is null ? policy.CreateHttpHandler(route, proxy)
            : new CodexProviderNetworkPolicy.PolicyHandler(policy, route, testHandler));
        Source = new CodexModelCatalogSource(route.Id, route.AuthMode, ReadAsync);
    }

    /// <summary>Register with the native model/list facade. Explicit modelProvider is required.</summary>
    public CodexModelCatalogSource Source { get; }

    private async Task<CodexModelCatalogSnapshot> ReadAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();
        var selection = await select(ct).ConfigureAwait(false);
        if (selection.Scope is null || !Enum.IsDefined(selection.Mode))
            throw new CodexProtocolException("Invalid model discovery selection.");
        var scope = selection.Scope.Digest(version, route.BaseUri, route.Id);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"codex-provider-catalog-v1:{route.AuthMode}:{scope}")));
        async Task CheckAsync()
        {
            if (selection != await select(ct).ConfigureAwait(false))
                throw new CodexProtocolException("Model discovery selection changed.");
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
        }

        async Task<CodexModelCatalogSnapshot> BundledAsync()
        {
            var bundled = await fallback.ReadAsync(ct).ConfigureAwait(false);
            await CheckAsync().ConfigureAwait(false);
            return bundled;
        }
        if (selection.Mode == CodexModelDiscoveryMode.Disabled)
            return await BundledAsync().ConfigureAwait(false);
        using var lease = cache.TryAcquire(digest);
        var cached = lease is null ? null : await lease.ReadAsync(version, MaximumBytes, ct, route.Id).ConfigureAwait(false);
        await CheckAsync().ConfigureAwait(false);
        if (selection.Mode != CodexModelDiscoveryMode.Online && cached is not null && cache.IsFresh(cached))
            return cached;
        if (selection.Mode == CodexModelDiscoveryMode.Offline)
            return await BundledAsync().ConfigureAwait(false);
        policy.Validate(endpoint);
        var caller = ct;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, policy.RevocationToken);
        ct = linked.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (lease is null || !lease.TryInvalidate())
                throw new CodexProtocolException("Cannot reserve model discovery cache.");
            var bearer = await authorize(route, selection.Scope, ct).ConfigureAwait(false);
            await CheckAsync().ConfigureAwait(false);
            policy.Validate(endpoint);
            if (string.IsNullOrWhiteSpace(bearer) || bearer.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
                throw new CodexProviderRouteException(CodexProviderRouteFailure.AuthenticationMismatch);
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (cached?.ETag is { } tag) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(tag));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            CodexModelCatalogSnapshot result;
            if (response.StatusCode == HttpStatusCode.NotModified && cached?.ETag is not null)
                result = cached with { ObservedAt = cache.Clock.GetUtcNow() };
            else
            {
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new CodexProtocolException("Provider catalog request failed.", (int)response.StatusCode);
                var body = await CodexClient.ReadBoundedAsync(response.Content, MaximumBytes, ct).ConfigureAwait(false);
                using var document = JsonDocument.Parse(body);
                result = new(route.Id, version, cache.Clock.GetUtcNow(), response.Headers.ETag?.ToString(),
                    CodexClient.ParseModelCatalog(document.RootElement));
            }
            await CheckAsync().ConfigureAwait(false);
            policy.Validate(endpoint);
            try
            {
                await lease.StoreAsync(result, MaximumBytes, ct).ConfigureAwait(false);
                await CheckAsync().ConfigureAwait(false);
                policy.Validate(endpoint);
                return result;
            }
            catch
            {
                // The exclusive cache lease still belongs to this refresh. An invalid
                // selection or interrupted publication must not leave a fresh entry.
                if (!lease.TryInvalidate())
                    throw new CodexProtocolException("Could not retire interrupted catalog publication.");
                throw;
            }
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && policy.RevocationToken.IsCancellationRequested)
        {
            throw new CodexProviderRouteException(CodexProviderRouteFailure.NetworkPolicyRevoked);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        disposed = true;
        http.Dispose();
    }
}
