using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Native network client. Does not launch processes, read Codex files, or invoke an MCP connector.</summary>
public sealed partial class CodexClient : IDisposable
{
    /// <summary>Source of the OpenTelemetry activities this library starts (name <c>tryAGI.Codex</c>).</summary>
    public static readonly ActivitySource ActivitySource = new("tryAGI.Codex");
    private readonly HttpClient http;
    private CodexResponsesProvider? responsesProvider;
    // Authorization only. Never use this identity to populate the provider's HTTP request.
    private ICodexCredentialProvider? threadAccountGuard;

    internal static CodexClient ForThreadProvider(CodexResponsesProvider provider,
        ICodexCredentialProvider accountGuard, ICodexUsageObserver observer, CodexEndpointOptions? options)
    {
        var client = ForResponsesProvider(provider, observer, options);
        client.threadAccountGuard = accountGuard;
        return client;
    }

    internal bool IsBoundToProvider(CodexResponsesProvider provider, ICodexCredentialProvider guard,
        ICodexUsageObserver observer) => ReferenceEquals(responsesProvider, provider) &&
        ReferenceEquals(threadAccountGuard, guard) && ReferenceEquals(usageObserver, observer);

    /// <summary>Create a Responses-only SSE client with an explicitly named provider, credential
    /// source and mandatory host usage admission. Never falls back to a different provider.</summary>
    public static CodexClient ForResponsesProvider(CodexResponsesProvider provider,
        ICodexUsageObserver usageObserver, CodexEndpointOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(usageObserver);
        var settings = (options ?? new CodexEndpointOptions()) with { BackendBaseUri = provider.Route.BaseUri };
        var handler = provider.CreateHandler();
        try
        {
            return new CodexClient(new UnavailableChatGptCredentials(), settings, handler, usageObserver)
            {
                responsesProvider = provider,
            };
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }
    private readonly CodexProviderNetworkPolicy.PolicyHandler? responsePolicy;

    /// <summary>Use the same route, network revocation and explicit proxy for HTTP, SSE and
    /// Responses WebSocket. Only a directly installed provider handler can create this session.</summary>
    public CodexResponsesWebSocketSession CreatePolicyBoundResponsesSession(bool independentRequests = false)
    {
        var policy = responsePolicy ?? throw new InvalidOperationException("A provider network handler is required.");
        policy.CheckResponses(new Uri(options.BackendBaseUri.AbsoluteUri.TrimEnd('/') + "/responses"));
        return new CodexResponsesWebSocketSession(policy) { IndependentRequests = independentRequests };
    }
    private readonly ICodexCredentialProvider credentials;
    private readonly ICodexRealtimeApiKeyProvider? realtimeApiKeyProvider;
    private readonly CodexEndpointOptions options;
    private readonly ICodexUsageObserver? usageObserver;
    internal bool IsBoundTo(ICodexCredentialProvider expectedCredentials, ICodexUsageObserver expectedObserver) =>
        ReferenceEquals(credentials, expectedCredentials) && ReferenceEquals(usageObserver, expectedObserver);

    /// <summary>Creates a client.</summary>
    /// <param name="credentials">Supplies ChatGPT OAuth credentials before every request.</param>
    /// <param name="options">Endpoints, timeouts and size bounds.</param>
    /// <param name="handler">Optional HTTP handler, for proxies or tests.</param>
    /// <param name="usageObserver">Optional admission and accounting hooks for every model request.</param>
    public CodexClient(ICodexCredentialProvider credentials, CodexEndpointOptions? options = null, HttpMessageHandler? handler = null,
        ICodexUsageObserver? usageObserver = null)
        : this(credentials, options, handler, usageObserver, null) { }

    private CodexClient(ICodexCredentialProvider credentials, CodexEndpointOptions? options, HttpMessageHandler? handler,
        ICodexUsageObserver? usageObserver, ICodexRealtimeApiKeyProvider? realtimeApiKeyProvider)
    {
        this.credentials = credentials;
        this.realtimeApiKeyProvider = realtimeApiKeyProvider;
        this.options = options ?? new();
        this.usageObserver = usageObserver;
        if (this.options.BackendBaseUri.Scheme != "https" || this.options.SidebandBaseUri.Scheme != "wss" ||
            this.options.MaximumMessageBytes is < 1024 or > 16_777_216 || this.options.RequestTimeout <= TimeSpan.Zero)
            throw new ArgumentException("Use HTTPS/WSS endpoints, a positive timeout, and a bounded message size.", nameof(options));
        responsePolicy = handler as CodexProviderNetworkPolicy.PolicyHandler;
        http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate }, disposeHandler: true)
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Creates an API-only realtime client. API keys are sent only to the official API origin;
    /// ChatGPT-only operations on this client require a separate explicitly authorized client.</summary>
    /// <param name="apiKeyProvider">Caller-owned OpenAI API key provider.</param>
    /// <param name="options">Timeout and message size configuration.</param>
    /// <param name="handler">Optional HTTP handler for tests or a trusted transport.</param>
    /// <param name="usageObserver">Optional model request accounting hooks.</param>
    public static CodexClient ForRealtimeApi(ICodexRealtimeApiKeyProvider apiKeyProvider, CodexEndpointOptions? options = null,
        HttpMessageHandler? handler = null, ICodexUsageObserver? usageObserver = null)
    {
        ArgumentNullException.ThrowIfNull(apiKeyProvider);
        return new(new UnavailableChatGptCredentials(), options, handler, usageObserver, apiKeyProvider);
    }

    private sealed class UnavailableChatGptCredentials : ICodexCredentialProvider
    {
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromException<CodexCredentials>(new CodexAuthorizationUnavailableException());
    }

    private static readonly Uri RealtimeApiBaseUri = new("https://api.openai.com/v1/");
    private const string RealtimeMultipartBoundary = "codex-realtime-call-boundary";

    private async ValueTask<(string Token, string? AccountId)> GetRealtimeAuthorizationAsync(CancellationToken ct)
    {
        if (realtimeApiKeyProvider is not null)
        {
            var key = await realtimeApiKeyProvider.GetApiKeyAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
                throw new CodexProtocolException("OpenAI realtime API credentials are unavailable or invalid.");
            return (key, null);
        }
        var auth = await credentials.GetCredentialsAsync(ct).ConfigureAwait(false);
        return (auth.AccessToken, auth.AccountId);
    }

    private static void ValidateChatGptCallDestination(Uri uri)
    {
        if (uri.Scheme != "https" || !uri.IdnHost.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath.TrimEnd('/') != "/backend-api/codex")
            throw new ArgumentException("ChatGPT realtime call creation requires the trusted ChatGPT Codex backend. Use ForRealtimeApi for API-key requests.");
    }

    private static HttpContent RealtimeMultipart(string offerSdp, JsonObject session)
    {
        // Rust uses a fixed multipart boundary and raw CRLF-delimited SDP/JSON parts.
        if (offerSdp.Contains("--" + RealtimeMultipartBoundary, StringComparison.Ordinal))
            throw new ArgumentException("SDP contains the reserved multipart boundary.", nameof(offerSdp));
        var body = $"--{RealtimeMultipartBoundary}\r\nContent-Disposition: form-data; name=\"sdp\"\r\nContent-Type: application/sdp\r\n\r\n{offerSdp}\r\n" +
            $"--{RealtimeMultipartBoundary}\r\nContent-Disposition: form-data; name=\"session\"\r\nContent-Type: application/json\r\n\r\n{session.ToJsonString()}\r\n" +
            $"--{RealtimeMultipartBoundary}--\r\n";
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + RealtimeMultipartBoundary);
        return content;
    }

    /// <summary>Creates a realtime call using the Rust SDP-only endpoint, without session configuration.
    /// The offer is sent as application/sdp to realtime/calls. Never retried after dispatch.</summary>
    /// <param name="offerSdp">SDP offer from the caller's peer connection.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<CodexRealtimeCall> CreateRealtimeCallFromSdpAsync(string offerSdp, CancellationToken cancellationToken = default) =>
        CreateRealtimeCallFromSdpWithHeadersAsync(offerSdp, cancellationToken: cancellationToken);

    /// <summary>Creates a raw SDP call with optional explicit correlation and adapter headers.
    /// No session payload, legacy query parameters, or credential overrides are introduced.</summary>
    /// <param name="offerSdp">SDP offer from the caller's peer connection.</param>
    /// <param name="sessionId">Optional client-generated session identity.</param>
    /// <param name="voiceSessionId">Optional caller voice-session identity.</param>
    /// <param name="protocol">Optional wire adapter: V1 selects quicksilver=v1, V3 selects quicksilver=v2,
    /// V2 and null do not add a Quicksilver header. This does not configure the provider session.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<CodexRealtimeCall> CreateRealtimeCallFromSdpWithHeadersAsync(string offerSdp,
        string? sessionId = null, string? voiceSessionId = null, string? protocol = null, CancellationToken cancellationToken = default)
    {
        using var activity = ActivitySource.StartActivity("codex.realtime.call.create");
        ArgumentException.ThrowIfNullOrWhiteSpace(offerSdp);
        CodexRealtimeProtocol.ValidateSessionIdentity(sessionId, nameof(sessionId));
        CodexRealtimeProtocol.ValidateSessionIdentity(voiceSessionId, nameof(voiceSessionId));
        if (protocol is not (null or "v1" or "v2" or "v3"))
            throw new ArgumentException("Unsupported realtime protocol.", nameof(protocol));
        var api = realtimeApiKeyProvider is not null;
        if (!api) ValidateChatGptCallDestination(options.BackendBaseUri);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.RequestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri((api ? RealtimeApiBaseUri : options.BackendBaseUri).AbsoluteUri.TrimEnd('/') + "/realtime/calls"))
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(offerSdp)),
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/sdp");
        if (sessionId is not null) request.Headers.Add("x-session-id", sessionId);
        if (voiceSessionId is not null) request.Headers.Add("voice-session-id", voiceSessionId);
        if (protocol is "v1" or "v3")
            request.Headers.Add("openai-alpha", protocol == "v1" ? "quicksilver=v1" : "quicksilver=v2");
        return await SendRealtimeCallAsync(request, deadline.Token).ConfigureAwait(false);
    }

    /// <summary>Creates a WebRTC realtime call from an SDP offer. Never retried: a lost response may still have created a call.</summary>
    /// <param name="offerSdp">SDP offer from the caller's peer connection.</param>
    /// <param name="session">Session settings.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<CodexRealtimeCall> CreateRealtimeCallAsync(string offerSdp, CodexRealtimeSessionOptions session, CancellationToken cancellationToken = default)
        => CreateRealtimeCallCoreAsync(offerSdp, session, null, cancellationToken);

    /// <summary>Creates one ChatGPT subscription call bound to the thread account.
    /// Checks the exact credential snapshot used by the signaling POST before sending SDP.
    /// An unconfirmed creation must be reconciled without retrying the offer.</summary>
    public Task<CodexRealtimeCall> CreateSubscriptionRealtimeCallAsync(string offerSdp,
        CodexRealtimeSessionOptions session, string expectedAccountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountId);
        if (realtimeApiKeyProvider is not null) throw new CodexRealtimeAccountMismatchException();
        return CreateRealtimeCallCoreAsync(offerSdp, session, expectedAccountId, cancellationToken);
    }

    private async Task<CodexRealtimeCall> CreateRealtimeCallCoreAsync(string offerSdp,
        CodexRealtimeSessionOptions session, string? expectedAccountId, CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("codex.realtime.call.create");
        ArgumentException.ThrowIfNullOrWhiteSpace(offerSdp);
        var api = realtimeApiKeyProvider is not null;
        if (!api) ValidateChatGptCallDestination(options.BackendBaseUri);
        var wireSession = CodexRealtimeProtocol.Session(session, chatGptCall: !api);
        wireSession.Remove("id");
        var path = api && session.Protocol == "v3" ? "live" : "realtime/calls?intent=quicksilver&architecture=avas";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.RequestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri((api ? RealtimeApiBaseUri : options.BackendBaseUri).AbsoluteUri.TrimEnd('/') + "/" + path))
        {
            Content = api ? RealtimeMultipart(offerSdp, wireSession) :
                new StringContent(new JsonObject { ["sdp"] = offerSdp, ["session"] = wireSession }.ToJsonString(), Encoding.UTF8, "application/json"),
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        if (session.SessionId is { } id) request.Headers.Add("x-session-id", id);
        if (session.VoiceSessionId is { } voiceId) request.Headers.Add("voice-session-id", voiceId);
        request.Headers.TryAddWithoutValidation("openai-alpha", session.Protocol == "v1" ? "quicksilver=v1" : "quicksilver=v2");
        return await SendRealtimeCallAsync(request, deadline.Token, expectedAccountId).ConfigureAwait(false);
    }

    private async Task<CodexRealtimeCall> SendRealtimeCallAsync(HttpRequestMessage request, CancellationToken ct, string? expectedAccountId = null)
    {
        var auth = await GetRealtimeAuthorizationAsync(ct).ConfigureAwait(false);
        if (expectedAccountId is not null && !string.Equals(auth.AccountId, expectedAccountId, StringComparison.Ordinal))
            throw new CodexRealtimeAccountMismatchException();
        ct.ThrowIfCancellationRequested();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        if (auth.AccountId is { } accountId) request.Headers.Add("ChatGPT-Account-Id", accountId);
        request.Headers.Add("originator", options.Originator);
        // Creation is deliberately not retried: a lost response may still have created a call.
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureCallSuccessAsync(response, ct).ConfigureAwait(false);
        var answer = await ReadBoundedAsync(response.Content, options.MaximumMessageBytes, ct).ConfigureAwait(false);
        if (!answer.StartsWith("v=0", StringComparison.Ordinal)) throw new CodexProtocolException("Call response is not SDP.");
        if (!response.Headers.TryGetValues("Location", out var values) || values.FirstOrDefault() is not { } location)
            throw new CodexProtocolException("Call response omitted Location.");
        return new(CodexRealtimeProtocol.CallId(location), answer);
    }

    /// <summary>Connects the V3 sideband WebSocket of a call.</summary>
    /// <param name="callId">ID from <see cref="CreateRealtimeCallAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the connection attempt.</param>
    public async Task<CodexRealtimeConnection> ConnectSidebandAsync(string callId, CancellationToken cancellationToken = default)
        => await ConnectSidebandAsync(callId, "v3", cancellationToken).ConfigureAwait(false);

    /// <summary>Connects the sideband WebSocket of a call for a specific protocol.</summary>
    /// <param name="callId">ID from <see cref="CreateRealtimeCallAsync"/>.</param>
    /// <param name="protocol"><c>v3</c>, <c>v2</c> or <c>v1</c>.</param>
    /// <param name="cancellationToken">Cancels the connection attempt.</param>
    public async Task<CodexRealtimeConnection> ConnectSidebandAsync(string callId, string protocol, CancellationToken cancellationToken = default)
    {
        if (CodexRealtimeProtocol.CallId(callId) != callId) throw new ArgumentException("Invalid call ID.", nameof(callId));
        return await ConnectSidebandCoreAsync(callId, protocol, null, false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Joins a call created by this client. Legacy V1/V2 sends a session update; V3 does not reset the session.</summary>
    public async Task<CodexRealtimeConnection> ConnectSidebandAsync(string callId, CodexRealtimeSessionOptions session, CancellationToken cancellationToken = default)
    {
        _ = session.Protocol == "v2" ? CodexRealtimeGaProtocol.SessionUpdate(session) : CodexRealtimeProtocol.SessionUpdate(session);
        return await ConnectSidebandCoreAsync(callId, session.Protocol, session, false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CodexRealtimeConnection> ConnectSidebandCoreAsync(string callId, string protocol, CodexRealtimeSessionOptions? session, bool activation, CancellationToken ct)
    {
        if (CodexRealtimeProtocol.CallId(callId) != callId) throw new ArgumentException("Invalid call ID.", nameof(callId));
        var destination = realtimeApiKeyProvider is null ? options.SidebandBaseUri : RealtimeApiBaseUri;
        if (!destination.IdnHost.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase) ||
            !destination.IsDefaultPort || destination.UserInfo.Length != 0 || destination.Fragment.Length != 0 ||
            destination.Scheme is not ("https" or "wss"))
            throw new ArgumentException("Realtime sideband requires the trusted OpenAI API origin.");
        var uri = CodexRealtimeProtocol.SidebandUri(destination, callId, protocol, options.RealtimeQueryParameters);
        responsePolicy?.CheckRealtime(uri, realtimeApiKeyProvider is null
            ? CodexProviderAuthMode.ChatGptSubscription : CodexProviderAuthMode.OpenAiApiKey);
        var auth = await GetRealtimeAuthorizationAsync(ct).ConfigureAwait(false);
        var connect = (CancellationToken token) => CodexRealtimeConnection.ConnectAsync(uri, auth.Token, auth.AccountId,
            options, token, protocol, chatGptCall: realtimeApiKeyProvider is null, session, responsePolicy);
        var connection = activation
            ? await CodexSidebandActivation.ConnectAsync(connect, options.RequestTimeout, ct).ConfigureAwait(false)
            : await CodexSidebandRetry.ConnectAsync(connect, options.RequestTimeout, ct).ConfigureAwait(false);
        try
        {
            if (session is not null && protocol != "v3") await connection.UpdateSessionAsync(session, ct).ConfigureAwait(false);
            return connection;
        }
        catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>Creates a new direct realtime WebSocket session. API-key clients support V1/V2/V3.
    /// The existing ChatGPT OAuth V3 and GA V2 routes retain their distinct authorization behavior.
    /// The host owns usage reservations, PCM input/output and reconnection.</summary>
    public Task<CodexRealtimeConnection> ConnectRealtimeWebSocketAsync(CodexRealtimeSessionOptions session, CancellationToken cancellationToken = default)
        => ConnectDirectRealtimeCoreAsync(session, null, cancellationToken);

    private async Task<CodexRealtimeConnection> ConnectDirectRealtimeCoreAsync(CodexRealtimeSessionOptions session,
        string? expectedAccountId, CancellationToken cancellationToken)
    {
        var api = realtimeApiKeyProvider is not null;
        var uri = DirectRealtimeDestination(session, api);
        responsePolicy?.CheckRealtime(uri, api ? CodexProviderAuthMode.OpenAiApiKey : CodexProviderAuthMode.ChatGptSubscription);
        _ = session.Protocol == "v2" ? CodexRealtimeGaProtocol.SessionUpdate(session) : CodexRealtimeProtocol.SessionUpdate(session, chatGptCall: false);
        var auth = await GetRealtimeAuthorizationAsync(cancellationToken).ConfigureAwait(false);
        if (!api && expectedAccountId is not null && auth.AccountId != expectedAccountId)
            throw new CodexRealtimeAccountMismatchException();
        var connection = await CodexRealtimeConnection.ConnectAsync(uri, auth.Token, auth.AccountId, options, cancellationToken,
            session.Protocol, chatGptCall: false, session, responsePolicy).ConfigureAwait(false);
        try
        {
            await connection.InitializeDirectSessionAsync(session, options.RequestTimeout, legacyOAuthGa: !api && session.Protocol == "v2", cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal Uri DirectRealtimeDestination(CodexRealtimeSessionOptions session, bool api)
    {
        CodexRealtimeProtocol.ValidateSessionOptions(session);
        if (!api && session.Protocol == "v1")
            throw new ArgumentException("Direct V1 requires explicit API credentials. Use ForRealtimeApi.", nameof(session));
        if (!api && session.Protocol == "v3") ValidateChatGptCallDestination(options.BackendBaseUri);
        // Preserve the previously explicit GA OAuth route without falling back across credential types.
        return DirectRealtimeUri(api || session.Protocol == "v2" ? RealtimeApiBaseUri : options.BackendBaseUri,
            session.Model, session.Protocol, options.RealtimeQueryParameters);
    }

    internal static Uri DirectRealtimeUri(Uri backend, string model, string protocol = "v3",
        IReadOnlyDictionary<string, string>? queryParameters = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (model.Length > 128 || model.Any(char.IsControl)) throw new ArgumentException("Invalid realtime model.");
        // The SDK's ChatGPT OAuth endpoint is a complete, canonical direct socket route,
        // not a generic provider API base. Preserve its existing slash-free wire path.
        if (protocol == "v3" && backend.IsAbsoluteUri &&
            backend.IdnHost.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase) &&
            backend.AbsolutePath.TrimEnd('/') == "/backend-api/codex")
            backend = new UriBuilder(backend) { Path = "/backend-api/codex" }.Uri;
        return CodexRealtimeProtocol.RealtimeSocketUri(backend, protocol, model, queryParameters: queryParameters);
    }

    private async Task<HttpRequestMessage> RequestAsync(string path, JsonObject body, CancellationToken ct, Action<string>? mark = null)
    {
        if (responsesProvider is { } provider)
        {
            if (path != "responses") throw new CodexProviderRouteException(CodexProviderRouteFailure.UnsupportedOperation);
            return await provider.PrepareAsync(body, ct).ConfigureAwait(false);
        }
        var auth = await credentials.GetCredentialsAsync(ct).ConfigureAwait(false);
        mark?.Invoke("request.credentials_ready");
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(options.BackendBaseUri.AbsoluteUri.TrimEnd('/') + "/" + path))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        request.Headers.Add("ChatGPT-Account-Id", auth.AccountId);
        request.Headers.Add("originator", options.Originator);
        return request;
    }

    internal static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new CodexProtocolException($"Codex endpoint returned HTTP {(int)response.StatusCode}; response bodies and credentials are omitted.", (int)response.StatusCode);
    }

    private async Task EnsureCallSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        CodexRealtimeError? error = null;
        CodexUsageLimitException? usageLimit = null;
        try
        {
            using var body = JsonDocument.Parse(await ReadBoundedAsync(response.Content, Math.Min(options.MaximumMessageBytes, 65536), ct).ConfigureAwait(false));
            if (body.RootElement.TryGetProperty("error", out var value) && value.ValueKind == JsonValueKind.Object)
            {
                var limitHeader = response.Headers.TryGetValues("x-codex-active-limit", out var limits) ? limits.FirstOrDefault() : null;
                usageLimit = CodexUsageLimitException.TryRead((int)response.StatusCode, value, limitHeader);
                var envelope = new JsonObject { ["type"] = "error", ["error"] = JsonNode.Parse(value.GetRawText()) };
                using var eventBody = JsonDocument.Parse(envelope.ToJsonString());
                error = CodexRealtimeProtocol.ReadError(eventBody.RootElement);
                if (error is not null && value.TryGetProperty("param", out var param) && param.ValueKind == JsonValueKind.String &&
                    param.GetString() is { } path && SafeResponseParameter(path)) error = error with { Parameter = path };
            }
        }
        catch (Exception e) when (e is JsonException or CodexProtocolException or DecoderFallbackException) { }
        if (usageLimit is not null) throw usageLimit;
        throw new CodexProtocolException($"Codex call returned HTTP {(int)response.StatusCode}; code={error?.Code ?? "unknown"}; type={error?.Kind ?? "unknown"}; parameter={error?.Parameter ?? "unknown"}; provider text is omitted.", (int)response.StatusCode)
        { RealtimeError = error };
    }

    private static bool SafeResponseParameter(string path)
    {
        var close = path.IndexOf(']');
        return path.Length <= 48 && path.StartsWith("input[", StringComparison.Ordinal) && close is > 6 and <= 12 &&
            path[6..close].All(char.IsAsciiDigit) && path[(close + 1)..] is ".call_id" or ".name" or ".type" or ".arguments" or ".output";
    }

    internal static async Task<string> ReadBoundedAsync(HttpContent content, int maximumBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream(); var buffer = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > maximumBytes) throw new CodexProtocolException("Codex response exceeded the configured bound.");
            output.Write(buffer, 0, count);
        }
        return new UTF8Encoding(false, true).GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }

    /// <inheritdoc />
    public void Dispose() => http.Dispose();
}
