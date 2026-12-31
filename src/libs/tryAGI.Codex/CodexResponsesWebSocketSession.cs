using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Caller-owned native Responses WebSocket session. Dispose at the end of the reasoning turn.
/// A single connection is reused only within the same authenticated routing scope.</summary>
public sealed class CodexResponsesWebSocketSession : IAsyncDisposable
{
    /// <summary>Opt into independent, full-input requests on one caller-owned transport.
    /// Use one instance per trust boundary. Each request still authenticates and reserves
    /// separately. This mode never sends sticky state or previous_response_id.</summary>
    public bool IndependentRequests { get; init; }

    private long lastCompletion;

    // A turn belongs to response.create.client_metadata, not the next caller's
    // handshake. Preserve the original HTTP request, including fallback headers.
    private static HttpRequestMessage IndependentHandshake(HttpRequestMessage request)
    {
        var handshake = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var header in request.Headers)
        {
            if (header.Key.ToLowerInvariant() is "session-id" or "thread-id" or "x-client-request-id" or
                "x-codex-turn-metadata" or "x-codex-turn-state" or "x-codex-parent-thread-id") continue;
            handshake.Headers.Add(header.Key, header.Value);
        }
        return handshake;
    }

    private static string Compatibility(HttpRequestMessage handshake, string model)
    {
        if (handshake.RequestUri is not { } uri || string.IsNullOrWhiteSpace(handshake.Headers.Authorization?.Parameter) ||
            !handshake.Headers.TryGetValues("ChatGPT-Account-Id", out var accounts) || string.IsNullOrWhiteSpace(accounts.SingleOrDefault()))
            throw new CodexProtocolException("Independent WebSocket requires an authenticated account.");
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        void Add(string input)
        {
            var bytes = Encoding.UTF8.GetBytes(input);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        Add(uri.AbsoluteUri);
        Add(model);
        foreach (var header in handshake.Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
        {
            Add(header.Key);
            foreach (var value in header.Value) Add(value);
            Add(string.Empty);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Func<HttpRequestMessage, CancellationToken, Task<Connection?>> connect;
    private WebSocket? socket;
    private readonly CodexProviderNetworkPolicy.PolicyHandler? policy;
    private readonly HttpMessageInvoker? socketInvoker;
    private CancellationTokenRegistration revocation;

    internal CodexResponsesWebSocketSession(CodexProviderNetworkPolicy.PolicyHandler policy)
    {
        this.policy = policy;
        var transport = policy.SocketTransport ?? throw new PlatformNotSupportedException("No policy-bound socket transport.");
        socketInvoker = new HttpMessageInvoker(transport());
        clock = TimeProvider.System;
        connect = (request, ct) => ConnectNativeAsync(request, ct, socketInvoker);
    }

    internal void RequirePolicy(CodexProviderNetworkPolicy.PolicyHandler? expected)
    {
        if (!ReferenceEquals(expected, policy))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.DestinationDenied);
        CheckRevocation();
    }

    private void CheckRevocation()
    {
        if (policy?.Revocation.IsCancellationRequested == true)
            throw new CodexProviderRouteException(CodexProviderRouteFailure.NetworkPolicyRevoked);
    }
    private object? scope;
    private readonly TimeProvider clock;
    private string? fasterModel;
    private static readonly TimeSpan MinimumFallback = TimeSpan.FromMinutes(5);
    private (long Start, TimeSpan Duration)? fallback;
    private bool upgradeRejected;

    internal sealed class HandshakeFallback(bool permanent, TimeSpan? retryAfter = null) : Exception
    {
        internal bool Permanent { get; } = permanent;
        internal TimeSpan? RetryAfter { get; } = retryAfter;
    }
    private bool disposed;
    private JsonObject? previous;
    private JsonArray? previousOutput;
    private string? responseId;
    private const int MaximumCompletedResponses = 1024;
    private readonly HashSet<string> completedResponses = new(StringComparer.Ordinal);
    private readonly HashSet<string> pendingDrainAcknowledgements = new(StringComparer.Ordinal);

    /// <summary>Create an optional WebSocket transport, with SSE fallback before dispatch only.</summary>
    public CodexResponsesWebSocketSession() : this(ConnectNativeAsync) { }

    internal CodexResponsesWebSocketSession(Func<HttpRequestMessage, CancellationToken, Task<Connection?>> connect,
        TimeProvider? clock = null)
    {
        this.connect = connect;
        this.clock = clock ?? TimeProvider.System;
    }

    internal sealed record Connection(WebSocket Socket, IEnumerable<string>? TurnState = null,
        IReadOnlyList<CodexObservedQuota>? Quotas = null, string? FasterModel = null);

    internal async Task<Lease?> OpenAsync(HttpRequestMessage request, CodexResponsesRouting routing, object generation,
        int maximumBytes, CancellationToken ct, bool prewarm = false, string model = "")
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        var handedOff = false;
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            policy?.CheckResponses(request.RequestUri ?? throw new InvalidOperationException("Missing Responses endpoint."));
            using var handshake = IndependentRequests ? IndependentHandshake(request) : null;
            object nextScope = handshake is null ? generation : Compatibility(handshake, model);
            if (!Equals(scope, nextScope))
            {
                Reset();
                scope = nextScope;
                if (IndependentRequests) upgradeRejected = false;
                fallback = null;
            }
            if (upgradeRejected || fallback is { } active && clock.GetElapsedTime(active.Start) < active.Duration)
                return null;
            fallback = null;
            IReadOnlyList<CodexObservedQuota>? quotas = null;
            var reuse = socket?.State == WebSocketState.Open && completedResponses.Count < MaximumCompletedResponses &&
                (!IndependentRequests || clock.GetElapsedTime(lastCompletion) < TimeSpan.FromSeconds(45));
            if (!reuse)
            {
                Reset();
                // A prewarm handshake carries the prewarm kind, but an HTTP fallback still carries the turn kind.
                const string metadataHeader = "x-codex-turn-metadata";
                var metadata = prewarm && request.Headers.TryGetValues(metadataHeader, out var values)
                    ? values.SingleOrDefault() : null;
                if (metadata is not null)
                {
                    request.Headers.Remove(metadataHeader);
                    request.Headers.Add(metadataHeader, CodexResponsesIdentity.WithRequestKind(metadata, "prewarm"));
                }
                Connection? connection;
                using var opening = policy is null ? null :
                    CancellationTokenSource.CreateLinkedTokenSource(ct, policy.Revocation);
                try { connection = await connect(handshake ?? request, opening?.Token ?? ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (policy?.Revocation.IsCancellationRequested == true)
                {
                    throw new CodexProviderRouteException(CodexProviderRouteFailure.NetworkPolicyRevoked);
                }
                catch (HandshakeFallback failure)
                {
                    ct.ThrowIfCancellationRequested();
                    CheckRevocation();
                    upgradeRejected = failure.Permanent;
                    if (!upgradeRejected)
                        fallback = (clock.GetTimestamp(), failure.RetryAfter is { } delay && delay > MinimumFallback
                            ? delay : MinimumFallback);
                    return null;
                }
                finally
                {
                    if (metadata is not null)
                    {
                        request.Headers.Remove(metadataHeader);
                        request.Headers.Add(metadataHeader, metadata);
                    }
                }
                if (connection is null)
                {
                    fallback = (clock.GetTimestamp(), MinimumFallback);
                    return null;
                }
                socket = connection.Socket;
                if (policy is not null)
                {
                    revocation = policy.Revocation.Register(static state =>
                    {
                        if (state is WebSocket active) active.Abort();
                    }, connection.Socket);
                    CheckRevocation();
                }
                quotas = connection.Quotas;
                fasterModel = connection.FasterModel;
                if (!IndependentRequests && connection.TurnState is { } state) routing.Capture(state, generation);
            }
            CheckRevocation();
            var lease = new Lease(this, routing, generation, maximumBytes) { Reused = reuse, Quotas = quotas, FasterModel = fasterModel };
            handedOff = true;
            return lease;
        }
        finally
        {
            if (!handedOff) gate.Release();
        }
    }

    private static Task<Connection?> ConnectNativeAsync(HttpRequestMessage request, CancellationToken ct) =>
        ConnectNativeAsync(request, ct, null);

    private static async Task<Connection?> ConnectNativeAsync(HttpRequestMessage request, CancellationToken ct,
        HttpMessageInvoker? invoker)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        try
        {
            var uri = new UriBuilder(request.RequestUri ?? throw new InvalidOperationException("Missing Responses endpoint."));
            if (uri.Scheme != "https") throw new CodexProtocolException("Responses WebSocket requires an HTTPS endpoint.");
            uri.Scheme = "wss";
            foreach (var header in request.Headers)
                if (!header.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase))
                    socket.Options.SetRequestHeader(header.Key, string.Join(", ", header.Value));
            socket.Options.SetRequestHeader("OpenAI-Beta", "responses_websockets=2026-02-06");
            if (invoker is null) await socket.ConnectAsync(uri.Uri, ct).ConfigureAwait(false);
            else await socket.ConnectAsync(uri.Uri, invoker, ct).ConfigureAwait(false);
            var turnState = socket.HttpResponseHeaders?.FirstOrDefault(header =>
                header.Key.Equals("x-codex-turn-state", StringComparison.OrdinalIgnoreCase)).Value;
            return new(socket, turnState, socket.HttpResponseHeaders is { } headers ? CodexObservedUsage.ReadHeaders(headers) : null,
                socket.HttpResponseHeaders?.FirstOrDefault(header =>
                    header.Key.Equals(CodexSafetyBuffering.Header, StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault());
        }
        catch (WebSocketException)
        {
            var status = socket.HttpStatusCode;
            var advice = socket.HttpResponseHeaders?.FirstOrDefault(h =>
                h.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();
            socket.Dispose();
            ct.ThrowIfCancellationRequested();
            // No response.create was sent. Never route around authentication or quota errors.
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new CodexProtocolException("Responses WebSocket handshake rejected.", (int)status);
            if ((int)status is not (0 or 404 or 405 or 426 or 500 or 501 or 502 or 503 or 504))
                throw new CodexProtocolException("Responses WebSocket handshake failed.", (int)status);
            TimeSpan? delay = null;
            if (System.Net.Http.Headers.RetryConditionHeaderValue.TryParse(advice, out var retry))
                delay = retry.Delta ?? (retry.Date - DateTimeOffset.UtcNow);
            throw new HandshakeFallback(status == HttpStatusCode.UpgradeRequired, delay);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal JsonObject CreateFrame(JsonObject body, string? turnState, bool prewarm)
    {
        var frame = (JsonObject)body.DeepClone();
        frame["type"] = "response.create";
        if (!prewarm && previous is not null && previousOutput is not null && responseId is not null &&
            IncrementalSuffix(previous, previousOutput, body) is { } suffix)
        {
            frame["input"] = suffix;
            frame["previous_response_id"] = responseId;
        }
        if (prewarm)
        {
            frame["generate"] = false;
            if (frame["client_metadata"] is JsonObject prewarmMetadata &&
                prewarmMetadata["x-codex-turn-metadata"]?.GetValue<string>() is { } turnMetadata)
                prewarmMetadata["x-codex-turn-metadata"] = CodexResponsesIdentity.WithRequestKind(turnMetadata, "prewarm");
        }
        if (turnState is not null)
        {
            if (frame["client_metadata"] is not JsonObject metadata)
            {
                metadata = new JsonObject();
                frame["client_metadata"] = metadata;
            }
            metadata["x-codex-turn-state"] = turnState;
        }
        return frame;
    }

    internal static JsonArray? IncrementalSuffix(JsonObject previous, JsonArray output, JsonObject current)
    {
        if (previous["input"] is not JsonArray oldInput || current["input"] is not JsonArray input ||
            input.Count < oldInput.Count + output.Count) return null;
        // Exact equality is intentionally conservative for opaque and unknown provider fields.
        var oldProperties = (JsonObject)previous.DeepClone();
        var newProperties = (JsonObject)current.DeepClone();
        // Rust excludes per-response delivery options, client metadata and request country from context equality.
        // The connection's authenticated turn scope is fenced separately.
        foreach (var key in new[] { "input", "stream_options", "client_metadata", "request_country" })
        {
            oldProperties.Remove(key);
            newProperties.Remove(key);
        }
        if (!JsonNode.DeepEquals(oldProperties, newProperties)) return null;
        for (var i = 0; i < oldInput.Count; i++)
            if (!JsonNode.DeepEquals(oldInput[i], input[i])) return null;
        for (var i = 0; i < output.Count; i++)
            if (!JsonNode.DeepEquals(output[i], input[oldInput.Count + i])) return null;
        return new JsonArray(input.Skip(oldInput.Count + output.Count).Select(item => item?.DeepClone()).ToArray());
    }

    private void Remember(JsonObject body, string id, IReadOnlyList<JsonElement> output, int maximumBytes)
    {
        previous = null;
        previousOutput = null;
        responseId = null;
        if (string.IsNullOrWhiteSpace(id) ||
            (long)Encoding.UTF8.GetByteCount(body.ToJsonString()) +
            output.Sum(item => (long)Encoding.UTF8.GetByteCount(item.GetRawText())) > (long)maximumBytes * 4)
            return;
        previous = (JsonObject)body.DeepClone();
        previousOutput = new JsonArray(output.Select(item => JsonNode.Parse(item.GetRawText())).ToArray());
        responseId = id;
    }

    private void Reset()
    {
        revocation.Dispose();
        revocation = default;
        socket?.Dispose();
        socket = null;
        previous = null;
        previousOutput = null;
        responseId = null;
        completedResponses.Clear();
        pendingDrainAcknowledgements.Clear();
    }

    /// <summary>Release the native connection and all cached request/output continuation state.</summary>
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { disposed = true; Reset(); socketInvoker?.Dispose(); }
        finally { gate.Release(); }
    }

    internal sealed class Lease(CodexResponsesWebSocketSession owner, CodexResponsesRouting routing,
        object generation, int maximumBytes) : IDisposable
    {
        private bool completed;
        private bool released;

        internal bool Reused { get; init; }
        internal string? FasterModel { get; init; }
        internal IReadOnlyList<CodexObservedQuota>? Quotas { get; init; }
        internal bool NeedsPrewarm => owner.previous is null;
        internal CodexResponsesCorrelation NewCorrelation() => new(owner.completedResponses.Contains, requireTerminalId: true);

        internal async Task SendAsync(JsonObject body, bool prewarm, CancellationToken ct)
        {
            var frame = owner.CreateFrame(body, owner.IndependentRequests ? null : routing.GetState(generation), prewarm);
            await SendFrameAsync(frame, ct).ConfigureAwait(false);
        }

        internal async Task SendFrameAsync(JsonObject frame, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(frame.ToJsonString());
            owner.CheckRevocation();
            var active = owner.socket ?? throw new InvalidOperationException("No Responses connection.");
            try { await active.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
            catch (Exception) when (owner.policy?.Revocation.IsCancellationRequested == true)
            {
                throw new CodexProviderRouteException(CodexProviderRouteFailure.NetworkPolicyRevoked);
            }
            owner.CheckRevocation();
        }

        // Only a proven unused lease or a fully consumed terminal handshake is reusable.
        internal void KeepUnused() => completed = true;

        internal void CompleteInterrupted(string id, bool keepConnection)
        {
            if (!keepConnection || owner.IndependentRequests) return;
            owner.completedResponses.Add(id);
            owner.previous = null;
            owner.previousOutput = null;
            owner.responseId = null;
            completed = true;
        }

        internal async IAsyncEnumerable<string> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            var buffer = new byte[8192];
            using var message = new MemoryStream();
            while (true)
            {
                owner.CheckRevocation();
                var active = owner.socket ?? throw new InvalidOperationException("No Responses connection.");
                ValueWebSocketReceiveResult result;
                try { result = await active.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false); }
                catch (Exception) when (owner.policy?.Revocation.IsCancellationRequested == true)
                {
                    throw new CodexProviderRouteException(CodexProviderRouteFailure.NetworkPolicyRevoked);
                }
                owner.CheckRevocation();
                if (result.MessageType == WebSocketMessageType.Close) yield break;
                if (result.MessageType != WebSocketMessageType.Text)
                    throw new CodexProtocolException("Responses WebSocket received a non-text message.");
                if (message.Length + result.Count > maximumBytes)
                    throw new CodexProtocolException("Responses WebSocket message exceeded the configured bound.");
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                var data = new UTF8Encoding(false, true).GetString(message.GetBuffer(), 0, checked((int)message.Length));
                message.SetLength(0);
                yield return data;
            }
        }

        internal async Task PrewarmAsync(JsonObject body, CancellationToken ct)
        {
            await SendAsync(body, true, ct).ConfigureAwait(false);
            var correlation = NewCorrelation();
            await foreach (var data in ReadAsync(ct).ConfigureAwait(false))
            {
                using var document = JsonDocument.Parse(data);
                var payload = document.RootElement;
                var type = CodexRealtimeProtocol.Text(payload, "type") ?? throw new CodexProtocolException("Responses prewarm event omitted its type.");
                if (correlation.Observe(type, payload) is { } failure)
                    throw new CodexProtocolException("Responses prewarm rejected (" + failure + ").");
                routing.CaptureEvent(payload, type, generation);
                if (type is "error" or "response.failed" or "response.incomplete" or "response.output_item.added" or "response.output_item.done" ||
                    type.StartsWith("response.", StringComparison.Ordinal) && type.EndsWith(".delta", StringComparison.Ordinal))
                    throw new CodexProtocolException("Responses prewarm did not prove a non-generating completion.");
                if (type != "response.completed") continue;
                if (!payload.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object ||
                    response.TryGetProperty("output", out var output) && (output.ValueKind != JsonValueKind.Array ||
                    output.GetArrayLength() != 0) ||
                    response.TryGetProperty("status", out var status) && status.GetString() != "completed" ||
                    response.TryGetProperty("usage", out var usage) && usage.ValueKind != JsonValueKind.Null &&
                    (usage.ValueKind != JsonValueKind.Object || !HasOnlyZeroUsage(usage)))
                    throw new CodexProtocolException("Responses prewarm unexpectedly produced output or usage.");
                owner.completedResponses.Add(correlation.ResponseId!);
                owner.Remember(body, correlation.ResponseId!, [], maximumBytes);
                return;
            }
            throw new CodexProtocolException("Responses prewarm ended without completion.");
        }

        private static bool HasOnlyZeroUsage(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().All(property => HasOnlyZeroUsage(property.Value)),
            JsonValueKind.Number => value.TryGetInt64(out var count) && count == 0,
            JsonValueKind.Null => true,
            _ => false,
        };

        internal bool ConsumeLateDrainAcknowledgement(string id) => owner.pendingDrainAcknowledgements.Remove(id);

        internal void KeepConnected()
        {
            if (!owner.IndependentRequests) throw new InvalidOperationException();
            if (!Reused) owner.lastCompletion = owner.clock.GetTimestamp();
            completed = true;
        }

        internal void Complete(JsonObject body, string id, IReadOnlyList<JsonElement> output,
            bool pendingDrainAcknowledgement = false)
        {
            owner.completedResponses.Add(id);
            if (pendingDrainAcknowledgement) owner.pendingDrainAcknowledgements.Add(id);
            if (!owner.IndependentRequests) owner.Remember(body, id, output, maximumBytes);
            owner.lastCompletion = owner.clock.GetTimestamp();
            completed = true;
        }

        public void Dispose()
        {
            if (released) return;
            released = true;
            if (!completed) owner.Reset();
            owner.gate.Release();
        }
    }
}
