using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Bearer credential for one exact registration and endpoint. Supply an explicit
/// expiration or MaxValue for a non-expiring key. Rotate through the host-owned resolver.</summary>
public sealed record CodexProviderAccess(CodexProviderRoute Route, [property: JsonIgnore] string Token,
    DateTimeOffset ExpiresAt)
{
    /// <inheritdoc/>
    public override string ToString() => "Provider access [redacted]";
}

/// <summary>Host-approved Responses transport. No automatic credential lookup, model substitution,
/// ambient cloud identity, redirect or fallback. The host owns the lifetime of network policy.</summary>
public sealed partial class CodexResponsesProvider
{
    private readonly CodexProviderNetworkPolicy network;
    private readonly Func<CodexProviderRoute, CancellationToken, ValueTask<CodexProviderAccess>> resolve;
    private readonly IWebProxy? proxy;
    private readonly Uri endpoint;

    /// <summary>Bind a named registration to its own API key, gateway bearer token, Bedrock Mantle
    /// bearer token or Vertex OAuth access token. Subscription requests use the subscription client.</summary>
    public CodexResponsesProvider(CodexProviderRouting catalog, string providerId, CodexProviderAuthMode mode,
        CodexProviderNetworkPolicy network,
        Func<CodexProviderRoute, CancellationToken, ValueTask<CodexProviderAccess>> resolve, IWebProxy? proxy = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        this.network = network ?? throw new CodexProviderRouteException(CodexProviderRouteFailure.NetworkPolicyUnavailable);
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.proxy = proxy;
        Route = catalog.Resolve(providerId, mode);
        var uri = Route.BaseUri;
        if (mode is not (CodexProviderAuthMode.OpenAiApiKey or CodexProviderAuthMode.CustomCredential or
            CodexProviderAuthMode.AmazonBedrock or CodexProviderAuthMode.GoogleCloud))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.UnsupportedOperation);
        if (mode == CodexProviderAuthMode.AmazonBedrock && !IsMantle(uri) && !IsRuntime(uri) ||
            mode == CodexProviderAuthMode.GoogleCloud && !IsVertex(uri))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.DestinationDenied);
        endpoint = new Uri(uri, "responses");
        Validate();
    }

    /// <summary>The explicitly selected provider, including its exact credential mode.</summary>
    public CodexProviderRoute Route { get; }

    /// <summary>Construct an AWS regional Mantle bearer route. No default paid region is inferred.</summary>
    public static CodexProviderRoute Bedrock(string providerId, string region)
    {
        if (!CodexCloudAccountRpc.Supported(region)) throw new ArgumentException("Invalid Bedrock region.", nameof(region));
        return new(providerId, CodexProviderAuthMode.AmazonBedrock,
            new Uri($"https://bedrock-mantle.{region}.api.aws/openai/v1/"));
    }

    /// <summary>Construct a Google Cloud project-scoped Responses route.</summary>
    public static CodexProviderRoute Vertex(string providerId, string project, string location = "global")
    {
        if (!Component(project) || !Component(location)) throw new ArgumentException("Invalid Vertex project or location.");
        return new(providerId, CodexProviderAuthMode.GoogleCloud,
            new Uri($"https://aiplatform.googleapis.com/v1/projects/{project}/locations/{location}/publishers/openai/v1/"));
    }

    private static bool Component(string value) => !string.IsNullOrEmpty(value) && value.Length <= 128 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static bool IsMantle(Uri uri) => uri.IsDefaultPort && uri.AbsolutePath == "/openai/v1/" &&
        uri.IdnHost.Split('.') is ["bedrock-mantle", var region, "api", "aws"] && CodexCloudAccountRpc.Supported(region);

    private static bool IsVertex(Uri uri) => uri.IsDefaultPort && uri.IdnHost == "aiplatform.googleapis.com" &&
        uri.AbsolutePath.Split('/') is ["", "v1", "projects", var project, "locations", var location,
            "publishers", "openai", "v1", ""] && Component(project) && Component(location);

    private void Validate()
    {
        CodexProviderRouting.ValidateDestination(Route, endpoint);
        network.Validate(endpoint);
    }

    internal HttpMessageHandler CreateHandler() => network.CreateHttpHandler(Route, proxy);

    internal Task<HttpRequestMessage> PrepareAsync(JsonObject body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Validate();
        return Task.FromResult(new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        });
    }

    internal async ValueTask AuthorizeAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Validate();
        if (request.RequestUri?.AbsoluteUri != endpoint.AbsoluteUri || request.Method != HttpMethod.Post ||
            request.Headers.Host is not null || request.Headers.Authorization is not null ||
            request.Headers.Contains("ChatGPT-Account-Id"))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.DestinationDenied);
        if (awsCredentials is { } getCredentials)
        {
            var aws = await getCredentials(Route, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Validate();
            await SignBedrockAsync(request, aws, ct).ConfigureAwait(false);
            return;
        }
        var access = await resolve(Route, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Validate();
        if (access is null || access.Route != Route)
            throw new CodexProviderRouteException(CodexProviderRouteFailure.AuthenticationMismatch);
        if (access.ExpiresAt <= DateTimeOffset.UtcNow || string.IsNullOrWhiteSpace(access.Token) ||
            access.Token.Length > 32768 || access.Token.Any(c => c is < '!' or > '~'))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.CredentialUnavailable);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Token);
    }
}
