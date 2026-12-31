using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Missing or unusable MCP authorization. No automatic login is attempted.</summary>
public sealed class CodexMcpLoginRequiredException : UnauthorizedAccessException
{
    /// <summary>Construct a redacted authorization failure.</summary>
    public CodexMcpLoginRequiredException() : base("MCP OAuth authorization unavailable.") { }
}

/// <summary>Immutable host-approved identity of one MCP OAuth grant. Registration
/// includes the account, server and grant generation. Resource is the discovered
/// audience. No client secret is part of this binding.</summary>
public sealed record CodexMcpOAuthBinding(string Registration, Uri Endpoint, string ClientId,
    Uri Issuer, Uri TokenEndpoint, Uri Resource)
{
    /// <inheritdoc/>
    public override string ToString() => "MCP OAuth binding [redacted]";
}

/// <summary>Result of a trusted OAuth exchange. An omitted refresh token during
/// rotation retains the previous token.</summary>
public sealed record CodexMcpOAuthGrant(CodexMcpOAuthBinding Binding,
    [property: JsonIgnore] string AccessToken, [property: JsonIgnore] string? RefreshToken,
    DateTimeOffset ExpiresAt)
{
    /// <inheritdoc/>
    public override string ToString() => "MCP OAuth grant [redacted]";
}

/// <summary>Non-secret version fence for explicit login, recovery and removal.</summary>
public sealed record CodexMcpOAuthState(string Version, DateTimeOffset ExpiresAt, bool Pending)
{
    /// <inheritdoc/>
    public override string ToString() => "MCP OAuth state [redacted]";
}

/// <summary>One encrypted, cross-process MCP registration. Use a dedicated key and
/// vault independent from ChatGPT. Discovery must revalidate the approved issuer,
/// client, token endpoint and audience. The refresh callback must enforce these
/// exact destinations, reject redirects and never retry an uncertain exchange.</summary>
public sealed class CodexMcpOAuthStore : IDisposable
{
    private readonly ICodexOAuthVault vault;
    private readonly CodexMcpOAuthBinding binding;
    private readonly Func<CancellationToken, ValueTask<CodexMcpOAuthBinding>> discover;
    private readonly Func<CodexMcpOAuthBinding, string, CancellationToken, ValueTask<CodexMcpOAuthGrant>> refresh;
    private readonly CodexProviderNetworkPolicy network;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationToken revoked;
    private readonly string key;
    private readonly AesGcm cipher;
    private readonly Lock gate = new();
    private readonly TimeProvider clock;
    private bool disposed;

    /// <summary>Bind one store for the entire registration lifetime. No auto-discovery,
    /// interactive login, token migration or network access occurs during construction.</summary>
    public CodexMcpOAuthStore(ICodexOAuthVault vault, ReadOnlySpan<byte> encryptionKey,
        CodexMcpOAuthBinding binding, CodexProviderNetworkPolicy network, CancellationToken grant,
        Func<CancellationToken, ValueTask<CodexMcpOAuthBinding>> discover,
        Func<CodexMcpOAuthBinding, string, CancellationToken, ValueTask<CodexMcpOAuthGrant>> refresh,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding.Registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding.ClientId);
        if (!grant.CanBeCanceled || encryptionKey.Length != 32 || binding.Registration.Length > 1024 ||
            binding.ClientId.Length > 1024 || binding.Registration.Any(char.IsControl) || binding.ClientId.Any(char.IsControl))
            throw new ArgumentException("Invalid MCP registration.");
        foreach (var uri in new[] { binding.Endpoint, binding.Issuer, binding.TokenEndpoint, binding.Resource })
            if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.AbsoluteUri.Length > 4096)
                throw new ArgumentException("Invalid MCP OAuth destination.");
        if (binding.Issuer.Query.Length != 0) throw new ArgumentException("Invalid issuer.");
        this.vault = vault ?? throw new ArgumentNullException(nameof(vault));
        this.binding = binding;
        this.network = network ?? throw new ArgumentNullException(nameof(network));
        this.discover = discover ?? throw new ArgumentNullException(nameof(discover));
        this.refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        this.clock = clock ?? TimeProvider.System;
        var identity = JsonSerializer.SerializeToUtf8Bytes(new[] { "codex.mcp.oauth.v1", binding.Registration,
            binding.Endpoint.AbsoluteUri, binding.ClientId, binding.Issuer.AbsoluteUri,
            binding.TokenEndpoint.AbsoluteUri, binding.Resource.AbsoluteUri }, CodexMcpVaultJson.Default.StringArray);
        key = "mcp-" + Convert.ToHexStringLower(SHA256.HashData(identity));
        cipher = new AesGcm(encryptionKey, 16);
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(grant, network.RevocationToken);
        revoked = lifetime.Token;
    }

    /// <summary>Read only the current generation. A pending refresh requires explicit reauthorization.</summary>
    public async ValueTask<CodexMcpOAuthState?> InspectAsync(CancellationToken ct = default)
    {
        await using var lease = await vault.AcquireAsync(key, ct).ConfigureAwait(false);
        var record = await lease.ReadAsync(ct).ConfigureAwait(false);
        if (record is null) return null;
        var value = Open(record);
        return new(record.Version, value.ExpiresAt, value.Pending);
    }

    /// <summary>Install an explicitly authorized login only for the captured generation.
    /// Null version means first login. A pending token must never be reused.</summary>
    public async ValueTask<bool> InstallAsync(string? expectedVersion, CodexMcpOAuthGrant login, CancellationToken ct = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, revoked);
        var token = stop.Token;
        Validate(login);
        await using var lease = await vault.AcquireAsync(key, token).ConfigureAwait(false);
        var record = await lease.ReadAsync(token).ConfigureAwait(false);
        if (record?.Version != expectedVersion) return false;
        if (record is not null && Open(record) is { Pending: true } old &&
            (login.AccessToken == old.Access || old.Refresh is not null && login.RefreshToken == old.Refresh))
            throw Denied();
        token.ThrowIfCancellationRequested();
        Validate(login);
        return await lease.CompareExchangeAsync(expectedVersion,
            Seal(new(login.AccessToken, login.RefreshToken, login.ExpiresAt, false, Guid.NewGuid())), token).ConfigureAwait(false);
    }

    /// <summary>Remove only the exact generation. Revoke the owner's connection grant
    /// separately to close already admitted streams. No remote revocation is implied.</summary>
    public async ValueTask<bool> RemoveAsync(string version, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        await using var lease = await vault.AcquireAsync(key, ct).ConfigureAwait(false);
        var record = await lease.ReadAsync(ct).ConfigureAwait(false);
        if (record is null || record.Version != version) return false;
        _ = Open(record);
        return await lease.CompareExchangeAsync(version, null, ct).ConfigureAwait(false);
    }

    /// <summary>Acquire credentials before sending. One bound lease serializes all
    /// refreshes. A lost exchange never permits resending the old refresh token.</summary>
    public ValueTask<CodexMcpCredential> AcquireAsync(CancellationToken ct) => ResolveAsync(null, ct);

    /// <summary>Create a connection pinned to this store and policy. Consent for
    /// one retry after an explicit bearer rejection must refer to the exact method
    /// and payload digest. It never authorizes a retry after a transport failure.</summary>
    public CodexMcpOAuthConnection Connect(
        Func<CodexMcpRejectedRequest, CancellationToken, ValueTask<bool>> authorizeRejectedRetry,
        bool allowLegacyDiscoveryFallback = false,
        Func<CodexMcpHttpRetry, CancellationToken, ValueTask<bool>>? authorizeRetry = null,
        Func<string, bool>? allowChallengeDisclosure = null)
    {
        ArgumentNullException.ThrowIfNull(authorizeRejectedRetry);
        revoked.ThrowIfCancellationRequested();
        var connection = new CodexMcpOAuthConnection(binding.Endpoint, binding.Registration, network,
            AcquireAsync, revoked, allowLegacyDiscoveryFallback, authorizeRetry, allowChallengeDisclosure);
        connection.Transport.RefreshRejected = async (request, rejected, token) =>
        {
            if (!await authorizeRejectedRetry(request, token).ConfigureAwait(false)) return null;
            try
            {
                var result = await ResolveAsync(rejected, token).ConfigureAwait(false);
                return result.Generation;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && !revoked.IsCancellationRequested &&
                ex is UnauthorizedAccessException or IOException or HttpRequestException or OperationCanceledException)
            {
                // Preserve the original challenge. Do not send the operation again.
                return null;
            }
        };
        return connection;
    }

    private async ValueTask<CodexMcpCredential> ResolveAsync(CodexMcpGeneration? rejected, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, revoked);
        var token = stop.Token;
        network.Validate(binding.Endpoint);
        await using var lease = await vault.AcquireAsync(key, token).ConfigureAwait(false);
        var record = await lease.ReadAsync(token).ConfigureAwait(false) ?? throw Denied();
        var state = Open(record);
        if (state.Pending || rejected is not null && rejected.Login != state.Login) throw Denied();
        var version = record.Version;
        if (state.ExpiresAt <= clock.GetUtcNow() || rejected?.Version == version)
        {
            if (state.Refresh is not { } secret) throw Denied();
            network.Validate(binding.Issuer);
            network.Validate(binding.TokenEndpoint);
            if (await discover(token).ConfigureAwait(false) != binding) throw Denied();
            token.ThrowIfCancellationRequested();
            var marker = Seal(state with { Pending = true });
            if (!await lease.CompareExchangeAsync(record.Version, marker, token).ConfigureAwait(false)) throw Denied();
            // Caller cancellation after admission does not discard rotated credentials.
            using var exchange = CancellationTokenSource.CreateLinkedTokenSource(revoked);
            exchange.CancelAfter(TimeSpan.FromSeconds(60));
            exchange.Token.ThrowIfCancellationRequested();
            var replacement = await refresh(binding, secret, exchange.Token).ConfigureAwait(false);
            Validate(replacement);
            if (rejected is not null && replacement.AccessToken == state.Access) throw Denied();
            state = new(replacement.AccessToken, replacement.RefreshToken ?? secret, replacement.ExpiresAt, false, state.Login);
            var next = Seal(state);
            version = next.Version;
            if (!await lease.CompareExchangeAsync(marker.Version, next, exchange.Token).ConfigureAwait(false))
                throw Denied();
        }
        token.ThrowIfCancellationRequested();
        network.Validate(binding.Endpoint);
        if (state.ExpiresAt <= clock.GetUtcNow()) throw Denied();
        return new(binding.Registration, binding.Endpoint, state.Access, state.ExpiresAt)
        {
            Generation = new(state.Login, version),
        };
    }

    private void Validate(CodexMcpOAuthGrant grant)
    {
        if (grant is null || grant.Binding != binding || grant.ExpiresAt <= clock.GetUtcNow() ||
            !ValidToken(grant.AccessToken) || grant.RefreshToken is not null && !ValidToken(grant.RefreshToken))
            throw Denied();
    }

    private static bool ValidToken(string? value) =>
        value is { Length: > 0 and <= 16384 } && value.All(c => c is >= '!' and <= '~');

    private static CodexMcpLoginRequiredException Denied() => new();

    private byte[] Associated(string version) => Encoding.ASCII.GetBytes(key + ":" + version);

    private CodexOAuthVaultRecord Seal(CodexMcpVaultValue value)
    {
        var version = Guid.NewGuid().ToString("N");
        var plain = JsonSerializer.SerializeToUtf8Bytes(value, CodexMcpVaultJson.Default.CodexMcpVaultValue);
        try
        {
            var bytes = new byte[plain.Length + 28];
            RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cipher.Encrypt(bytes.AsSpan(0, 12), plain, bytes.AsSpan(28), bytes.AsSpan(12, 16), Associated(version));
            }
            return new(version, bytes);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private CodexMcpVaultValue Open(CodexOAuthVaultRecord record)
    {
        if (!Guid.TryParseExact(record.Version, "N", out _) || record.Ciphertext.Length is <= 28 or > 262144)
            throw Denied();
        var bytes = record.Ciphertext.Span;
        var plain = new byte[bytes.Length - 28];
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cipher.Decrypt(bytes[..12], bytes[28..], bytes[12..28], plain, Associated(record.Version));
            }
            var value = JsonSerializer.Deserialize(plain, CodexMcpVaultJson.Default.CodexMcpVaultValue);
            if (value is null || value.Login == Guid.Empty || !ValidToken(value.Access) || value.Refresh is not null && !ValidToken(value.Refresh))
                throw Denied();
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            cipher.Dispose();
        }
        try { lifetime.Cancel(); }
        finally { lifetime.Dispose(); }
    }
}

internal sealed record CodexMcpVaultValue([property: JsonRequired] string Access,
    string? Refresh, [property: JsonRequired] DateTimeOffset ExpiresAt, [property: JsonRequired] bool Pending,
    [property: JsonRequired] Guid Login)
{
    public override string ToString() => "MCP OAuth record [redacted]";
}

[JsonSerializable(typeof(CodexMcpVaultValue))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class CodexMcpVaultJson : JsonSerializerContext;
