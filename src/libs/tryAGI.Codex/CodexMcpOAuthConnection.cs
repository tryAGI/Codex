using System.Net.Http.Headers;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>One credential from an MCP-specific OAuth store. Never use ChatGPT credentials.</summary>
public sealed class CodexMcpCredential(string registration, Uri endpoint, string token, DateTimeOffset expiresAt)
{
    /// <summary>Account and server registration generation pinned by the host.</summary>
    public string Registration { get; } = registration;
    /// <summary>Exact authorized MCP resource.</summary>
    public Uri Endpoint { get; } = endpoint;
    internal CodexMcpGeneration? Generation { get; init; }
    /// <summary>Access token for the selected server only.</summary>
    [JsonIgnore] public string Token { get; } = token;
    /// <summary>Expiry provided by the credential owner.</summary>
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
    /// <inheritdoc/>
    public override string ToString() => "MCP credential [redacted]";
}

/// <summary>Owns one MCP HTTP connection. Bind a fresh revocation token to changes in
/// account, endpoint, grants or network policy. Dispose after the MCP client. Credential
/// rotation is the host store's responsibility and never retries an MCP request.</summary>
public sealed class CodexMcpOAuthConnection : IAsyncDisposable
{
    private readonly Uri endpoint;
    private readonly string registration;
    private readonly CodexProviderNetworkPolicy network;
    private readonly Func<CancellationToken, ValueTask<CodexMcpCredential>> acquire;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationToken revoked;
    private readonly CancellationTokenRegistration subscription;
    private readonly HttpMessageInvoker sender;
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CodexMcpGeneration? initialGeneration;
    private int closing;

    /// <summary>Prepare an isolated HTTPS transport without contacting the server.</summary>
    public CodexMcpOAuthConnection(Uri endpoint, string registration, CodexProviderNetworkPolicy network,
        Func<CancellationToken, ValueTask<CodexMcpCredential>> acquire, CancellationToken revoked,
        bool allowLegacyDiscoveryFallback = false,
        Func<CodexMcpHttpRetry, CancellationToken, ValueTask<bool>>? authorizeRetry = null,
        Func<string, bool>? allowChallengeDisclosure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(acquire);
        if (!revoked.CanBeCanceled) throw new ArgumentException("A revocation signal is required.", nameof(revoked));
        revoked.ThrowIfCancellationRequested();
        network.Validate(endpoint);
        if (endpoint.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("HTTPS required.", nameof(endpoint));
        this.endpoint = endpoint;
        this.registration = registration;
        this.network = network;
        this.acquire = acquire;

        sender = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
        Transport = new(endpoint, SendAsync)
        {
            AllowLegacyHttpDiscoveryFallback = allowLegacyDiscoveryFallback,
            AuthorizeRetry = authorizeRetry,
            AllowChallengeDisclosure = allowChallengeDisclosure,
        };
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(revoked, network.RevocationToken);
        this.revoked = lifetime.Token;
        subscription = this.revoked.Register(static state =>
        {
            if (state is CodexMcpOAuthConnection connection) connection.BeginClose();
        }, this);
    }

    /// <summary>Pass this exact transport to the native MCP client for protocol negotiation.</summary>
    public CodexMcpHttpTransport Transport { get; }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, revoked);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        if (request.RequestUri?.AbsoluteUri != endpoint.AbsoluteUri || request.Headers.Authorization is not null ||
            request.Headers.Host is not null)
            throw new UnauthorizedAccessException("MCP destination changed.");
        network.Validate(endpoint);
        var credential = await acquire(ct).ConfigureAwait(false);
        if (credential is null || credential.Registration != registration || credential.Endpoint?.AbsoluteUri != endpoint.AbsoluteUri ||
            credential.ExpiresAt <= DateTimeOffset.UtcNow || string.IsNullOrWhiteSpace(credential.Token) ||
            credential.Token.Length > 16384 || credential.Token.Any(c => c is < '!' or > '~'))
            throw new UnauthorizedAccessException("MCP authorization unavailable.");
        network.Validate(endpoint);
        ct.ThrowIfCancellationRequested();
        if (request.Options.TryGetValue(CodexMcpHttpTransport.GenerationKey, out var required) &&
            required != credential.Generation) throw new UnauthorizedAccessException("MCP login changed before retry.");
        if (credential.Generation is { } actual)
        {
            // Rotating access tokens is allowed within one login. A replacement
            // login must never inherit an existing server session or its grants.
            var first = Interlocked.CompareExchange(ref initialGeneration, actual, null);
            if (first is not null && first.Login != actual.Login)
                throw new CodexMcpLoginRequiredException();
            request.Options.Set(CodexMcpHttpTransport.GenerationKey, actual);
        }
        else if (Volatile.Read(ref initialGeneration) is not null)
            throw new CodexMcpLoginRequiredException();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Token);
        try
        {
            var response = await sender.SendAsync(request, ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                network.Validate(endpoint);
                response.Content = new CodexRevocableHttpContent(response.Content, revoked);
                ct.ThrowIfCancellationRequested();
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
        finally { request.Headers.Authorization = null; }
    }

    private void BeginClose()
    {
        if (Interlocked.Exchange(ref closing, 1) == 0) _ = CloseAsync();
    }

    private async Task CloseAsync()
    {
        try
        {
            try { await Transport.DisposeAsync().ConfigureAwait(false); }
            finally { sender.Dispose(); }
            closed.TrySetResult();
        }
        catch (Exception error) { closed.TrySetException(error); }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await subscription.DisposeAsync().ConfigureAwait(false);
        BeginClose();
        try { await closed.Task.ConfigureAwait(false); }
        finally { lifetime.Dispose(); }
    }
}
