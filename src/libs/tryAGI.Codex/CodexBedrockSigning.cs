using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Host-supplied AWS credentials scoped to one registered Bedrock route.
/// SessionToken is required for temporary security credentials.</summary>
public sealed record CodexBedrockCredentials(CodexProviderRoute Route,
    [property: JsonIgnore] string AccessKeyId, [property: JsonIgnore] string SecretAccessKey,
    DateTimeOffset ExpiresAt, [property: JsonIgnore] string? SessionToken = null)
{
    /// <inheritdoc/>
    public override string ToString() => "Bedrock credentials [redacted]";
}

public sealed partial class CodexResponsesProvider
{
    private Func<CodexProviderRoute, CancellationToken, ValueTask<CodexBedrockCredentials>>? awsCredentials;

    /// <summary>Construct a regional Runtime route. The service used for signing differs from Mantle.</summary>
    public static CodexProviderRoute BedrockRuntime(string providerId, string region)
    {
        if (!Component(region) || region.Length > 63 || region[0] == '-' || region[^1] == '-' ||
            region.Any(char.IsAsciiLetterUpper)) throw new ArgumentException("Invalid AWS region.", nameof(region));
        return new(providerId, CodexProviderAuthMode.AmazonBedrock,
            new Uri($"https://bedrock-runtime.{region}.amazonaws.com/openai/v1/"));
    }

    private static bool IsRuntime(Uri uri) => uri.IsDefaultPort && uri.AbsolutePath == "/openai/v1/" &&
        uri.IdnHost.Split('.') is ["bedrock-runtime", var region, "amazonaws", "com"] &&
        Component(region) && region.Length <= 63 && region[0] != '-' && region[^1] != '-';

    /// <summary>Use only access-key signing. The host must authorize the selected profile or
    /// environment and refresh expired credentials. No ambient credential chain or bearer fallback.</summary>
    public static CodexResponsesProvider ForSignedBedrock(CodexProviderRouting catalog, string providerId,
        CodexProviderNetworkPolicy network,
        Func<CodexProviderRoute, CancellationToken, ValueTask<CodexBedrockCredentials>> resolve,
        IWebProxy? proxy = null)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        return new(catalog, providerId, CodexProviderAuthMode.AmazonBedrock, network,
            static (_, _) => throw new CodexProviderRouteException(CodexProviderRouteFailure.AuthenticationMismatch),
            proxy) { awsCredentials = resolve };
    }

    private static bool Visible(string? field, int maximum) => !string.IsNullOrEmpty(field) &&
        field.Length <= maximum && field.All(c => c is >= '!' and <= '~');

    // The request target is fixed before signing. No query, arbitrary path, redirect or
    // caller-supplied AWS header participates in this transport.
    private async ValueTask SignBedrockAsync(HttpRequestMessage request, CodexBedrockCredentials credentials,
        CancellationToken ct)
    {
        if (credentials is null || credentials.Route != Route || Route.AuthMode != CodexProviderAuthMode.AmazonBedrock)
            throw new CodexProviderRouteException(CodexProviderRouteFailure.AuthenticationMismatch);
        if (!Visible(credentials.AccessKeyId, 128) || !credentials.AccessKeyId.All(char.IsAsciiLetterOrDigit) ||
            !Visible(credentials.SecretAccessKey, 4096) ||
            credentials.SessionToken is not null && !Visible(credentials.SessionToken, 32768))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.CredentialUnavailable);
        if (request.Content is not { } content || content.Headers.ContentType is not { } media ||
            request.RequestUri != endpoint || endpoint.AbsolutePath != "/openai/v1/responses" ||
            endpoint.Query.Length != 0 || request.Headers.Any(h => h.Key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase)))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.DestinationDenied);

        var payload = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var now = DateTimeOffset.UtcNow;
        if (credentials.ExpiresAt <= now)
            throw new CodexProviderRouteException(CodexProviderRouteFailure.CredentialUnavailable);
        var timestamp = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var date = timestamp[..8];
        var service = IsRuntime(Route.BaseUri) ? "bedrock" : "bedrock-mantle";
        var region = endpoint.IdnHost.Split('.')[1];
        var scope = $"{date}/{region}/{service}/aws4_request";
        var names = "content-type;host;x-amz-date";
        var headers = $"content-type:{media}\nhost:{endpoint.IdnHost}\nx-amz-date:{timestamp}\n";
        request.Headers.Add("x-amz-date", timestamp);
        if (credentials.SessionToken is { } token)
        {
            request.Headers.Add("x-amz-security-token", token);
            names += ";x-amz-security-token";
            headers += $"x-amz-security-token:{token}\n";
        }
        var canonical = $"POST\n{endpoint.AbsolutePath}\n\n{headers}\n{names}\n{hash}";
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var toSign = $"AWS4-HMAC-SHA256\n{timestamp}\n{scope}\n{digest}";
        var key = new byte[4 + credentials.SecretAccessKey.Length];
        try
        {
            "AWS4"u8.CopyTo(key);
            Encoding.ASCII.GetBytes(credentials.SecretAccessKey.AsSpan(), key.AsSpan(4));
            foreach (var part in new[] { date, region, service, "aws4_request", toSign })
            {
                var next = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
                CryptographicOperations.ZeroMemory(key);
                key = next;
            }
            ct.ThrowIfCancellationRequested();
            Validate();
            var signature = Convert.ToHexStringLower(key);
            request.Headers.Add("Authorization",
                $"AWS4-HMAC-SHA256 Credential={credentials.AccessKeyId}/{scope}, SignedHeaders={names}, Signature={signature}");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
