using System.Text.Json.Nodes;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

internal sealed record RemoteClientPage(RemoteClientItem[] Items, string? Cursor);
internal sealed record RemoteClientItem(string ClientId, string? DisplayName, string? DeviceType,
    string? Platform, string? OsVersion, string? DeviceModel, string? AppVersion, string? LastSeenAt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RemoteClientPage))]
internal partial class RemoteClientPageJson : JsonSerializerContext { }

/// <summary>Pair this transport with the host's authorized remote-control session. A change of
/// account, environment or connection lifetime invalidates the binding.</summary>
public sealed class CodexRemoteControlClients
{
    private readonly CodexClient client;
    private readonly string account;
    private readonly string environment;
    private readonly CancellationToken revoked;

    /// <summary>Bind to a host-issued grant. Cancel the token on revocation or disconnect.</summary>
    public CodexRemoteControlClients(CodexClient client, string accountId, string environmentId,
        CancellationToken revoked)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (!revoked.CanBeCanceled) throw new ArgumentException("Expected a revocable grant.", nameof(revoked));
        this.client = client;
        account = accountId;
        environment = Segment(environmentId);
        this.revoked = revoked;
    }

    private static string Segment(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.Any(c => char.IsControl(c) || c is '/' or '\\' or '%'))
            throw new UnauthorizedAccessException();
        return Uri.EscapeDataString(id);
    }

    private string PathFor(string id) => Segment(id) == environment
        ? "/backend-api/wham/remote/control/environments/" + environment + "/clients"
        : throw new UnauthorizedAccessException();

    internal async Task<CodexRemoteControlClientsListResponse> ListAsync(
        CodexRemoteControlClientsListParams page, CancellationToken ct)
    {
        var path = PathFor(page.EnvironmentId);
        var query = new List<string>();
        if (page.Cursor is { } cursor) query.Add("cursor=" + Uri.EscapeDataString(cursor));
        if (page.Limit is { } limit) query.Add("limit=" + limit.ToString(CultureInfo.InvariantCulture));
        if (page.Order is { } order) query.Add("order=" + Uri.EscapeDataString(order));
        if (query.Count != 0) path += "?" + string.Join("&", query);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(revoked, ct);
        var payload = await client.SendRemoteClientRequestAsync(account, path, false, lifetime.Token).ConfigureAwait(false);
        try
        {
            var body = JsonSerializer.Deserialize(payload, RemoteClientPageJson.Default.RemoteClientPage);
            if (body?.Items is null) throw new JsonException();
            var items = new List<CodexRemoteControlClient>();
            foreach (var item in body.Items)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (item is null || string.IsNullOrWhiteSpace(item.ClientId)) throw new JsonException();
                items.Add(new(item.ClientId, item.DisplayName, item.DeviceType, item.Platform, item.OsVersion,
                    item.DeviceModel, item.AppVersion, CodexClient.WorkspaceTimestamp(item.LastSeenAt)));
            }
            lifetime.Token.ThrowIfCancellationRequested();
            return new(items.ToArray(), body.Cursor);
        }
        catch (JsonException) { throw new IOException("Invalid remote client page."); }
    }

    internal async Task RevokeAsync(string id, string clientId, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(revoked, ct);
        await client.SendRemoteClientRequestAsync(account, PathFor(id) + "/" + Segment(clientId),
            true, lifetime.Token).ConfigureAwait(false);
    }
}

public sealed partial class CodexClient
{
    internal async Task<string> SendRemoteClientRequestAsync(string account, string path, bool remove,
        CancellationToken ct)
    {
        ValidateChatGptCallDestination(options.BackendBaseUri);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var maximum = TimeSpan.FromSeconds(30);
        deadline.CancelAfter(options.RequestTimeout < maximum ? options.RequestTimeout : maximum);
        var token = deadline.Token;
        var auth = await credentials.GetCredentialsAsync(token).ConfigureAwait(false);
        if (auth.AccountId != account) throw new UnauthorizedAccessException();
        using var request = new HttpRequestMessage(remove ? HttpMethod.Delete : HttpMethod.Get,
            new Uri(options.BackendBaseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        request.Headers.Add("ChatGPT-Account-Id", account);
        request.Headers.Add("originator", options.Originator);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        token.ThrowIfCancellationRequested();
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException();
        if (!response.IsSuccessStatusCode) throw new IOException("Remote client request failed.");
        if (remove) return string.Empty;
        return await ReadBoundedAsync(response.Content, options.MaximumMessageBytes, token).ConfigureAwait(false);
    }
}


/// <summary>A dedicated, host-authorized App Server session for one remote stream.
/// The optional callback is for client notifications and replies to server requests only.</summary>
public sealed record CodexRemoteClientBinding(CodexNativeAppServerSession Session,
    CodexAppServerInitializeResponse Initialization,
    Func<JsonElement, CancellationToken, ValueTask>? ClientEvent = null)
{
    /// <inheritdoc/>
    public override string ToString() => "Remote client binding [redacted]";
}

public sealed partial class CodexRemoteControlSocket
{
    /// <summary>Create a per-enrollment client tracker. Keep it across socket reconnects,
    /// and dispose after stopping the receiver. The factory must enforce remote-specific grants.</summary>
    public CodexRemoteControlStreams CreateClients(
        Func<string, string, CodexAppServerInitializeParams, CancellationToken, ValueTask<CodexRemoteClientBinding>> open)
        => new(this, open);

    internal Task PongAsync(string client, string stream, bool active, CancellationToken ct) =>
        WriteAsync(client, stream, () => outbox.Pong(client, stream, active), ct);
}

/// <summary>Ordered native client lifecycle for one socket, including legacy stream negotiation.</summary>
public sealed class CodexRemoteControlStreams : IAsyncDisposable
{
    private sealed class Client(CodexRemoteClientBinding binding)
    {
        internal readonly CodexRemoteClientBinding Binding = binding;
        internal ulong? Sequence;
        internal bool Initialized;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly List<Task> Requests = [];

        internal async Task StopAsync()
        {
            try
            {
                try { await Lifetime.CancelAsync().ConfigureAwait(false); }
                finally { await Binding.Session.DisposeAsync().ConfigureAwait(false); }
            }
            finally
            {
                try { await Task.WhenAll(Requests).ConfigureAwait(false); }
                finally { Lifetime.Dispose(); }
            }
        }
    }

    private readonly Dictionary<(string Client, string Stream), Client> clients = [];
    private readonly Dictionary<string, string> legacy = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim admission = new(1, 1);
    private readonly CodexRemoteControlSocket socket;
    private readonly Func<string, string, CodexAppServerInitializeParams, CancellationToken, ValueTask<CodexRemoteClientBinding>> open;
    private bool closed;

    internal CodexRemoteControlStreams(CodexRemoteControlSocket socket,
        Func<string, string, CodexAppServerInitializeParams, CancellationToken, ValueTask<CodexRemoteClientBinding>> open)
    {
        this.socket = socket;
        this.open = open ?? throw new ArgumentNullException(nameof(open));
    }

    /// <summary>Receive one transport generation. A disconnect preserves admitted client streams.
    /// No program or tool request is resubmitted by this receiver.</summary>
    public async Task RunAsync(Func<CancellationToken, ValueTask>? connected = null, bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        using var generation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task DispatchAsync(Client client, JsonElement request, Func<JsonElement, CancellationToken, ValueTask> send,
            CancellationToken connection)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(connection, client.Lifetime.Token);
            try
            {
                await client.Binding.Session.DispatchAsync(request, send, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failure.TrySetResult(error);
                await generation.CancelAsync().ConfigureAwait(false);
            }
        }

        // The socket itself rejects concurrent receivers. Only drain requests belonging
        // to this generation, including when the first frame fails before a connection callback.
        var tasks = new List<Task>();
        void Admit(Client state, JsonElement request, Func<JsonElement, CancellationToken, ValueTask> send,
            CancellationToken connection)
        {
            connection.ThrowIfCancellationRequested();
            tasks.RemoveAll(task => task.IsCompletedSuccessfully);
            state.Requests.RemoveAll(task => task.IsCompletedSuccessfully);
            if (state.Requests.Count >= 64 || tasks.Count >= 256)
                throw new InvalidOperationException("Remote request window exhausted.");
            var task = DispatchAsync(state, request, send, connection);
            state.Requests.Add(task);
            tasks.Add(task);
        }

        try
        {
            await socket.RunAsync((item, ct) => ReceiveAsync(item, Admit, ct),
                connected, refresh, generation.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException && failure.Task.IsCompletedSuccessfully)
        {
            throw new IOException("Remote dispatch failed. Reconcile the admitted request before reconnecting.",
                await failure.Task.ConfigureAwait(false));
        }
        finally { await Task.WhenAll(tasks).ConfigureAwait(false); }
        if (failure.Task.IsCompletedSuccessfully)
            throw new IOException("Remote dispatch failed.", await failure.Task.ConfigureAwait(false));
    }

    private delegate void AdmitRequest(Client state, JsonElement request,
        Func<JsonElement, CancellationToken, ValueTask> send, CancellationToken connection);

    private async ValueTask ReceiveAsync(CodexRemoteClientFrame item, AdmitRequest admit, CancellationToken ct)
    {
        await admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var client = item.ClientId;
            var msg = item.Message.GetValueOrDefault();
            var method = item.Message.HasValue ? CodexRealtimeProtocol.Text(msg, "method") : null;
            var init = method == "initialize";
            var stream = item.StreamId ?? legacy.GetValueOrDefault(client);
            if (stream is null)
            {
                if (!init && item.Type != "ping") return;
                stream = Guid.CreateVersion7().ToString();
            }
            var key = (client, stream);
            clients.TryGetValue(key, out var state);
            if (item.Type == "ping")
            {
                await socket.PongAsync(client, stream, state is not null, ct).ConfigureAwait(false);
                return;
            }
            if (item.Type == "client_closed")
            {
                if (legacy.GetValueOrDefault(client) == stream) legacy.Remove(client);
                if (clients.Remove(key, out var removed)) await removed.StopAsync().ConfigureAwait(false);
                return;
            }
            if (item.Type != "client_message" || !item.Message.HasValue) return;
            if (state?.Sequence is { } prior && item.SeqId is { } requested && requested <= prior &&
                (!init || item.StreamId is not null)) return;
            ValueTask Send(JsonElement response, CancellationToken token) =>
                new(socket.SendAsync(client, stream, response, token));
            if (init)
            {
                if (!msg.TryGetProperty("id", out var id) || !ValidId(id) ||
                    !msg.TryGetProperty("params", out var args) ||
                    args.Deserialize(CodexAppServerContractsJson.Default.CodexAppServerInitializeParams) is not { } input ||
                    input.ClientInfo.ValueKind != JsonValueKind.Object ||
                    string.IsNullOrWhiteSpace(CodexRealtimeProtocol.Text(input.ClientInfo, "name")) ||
                    string.IsNullOrWhiteSpace(CodexRealtimeProtocol.Text(input.ClientInfo, "version")))
                    throw new CodexProtocolException("Invalid remote initialization.");
                if (msg.TryGetProperty("jsonrpc", out var version) && !version.ValueEquals("2.0"))
                    throw new CodexProtocolException("Invalid remote RPC version.");
                if (clients.Remove(key, out var previous)) await previous.StopAsync().ConfigureAwait(false);
                if (clients.Count >= 128) throw new InvalidOperationException("Remote client limit reached.");
                var binding = await open(client, stream, input, ct).ConfigureAwait(false);
                if (clients.Values.Any(other => ReferenceEquals(other.Binding.Session, binding.Session)))
                    throw new UnauthorizedAccessException("Remote streams require independent sessions.");
                state = new Client(binding);
                clients.Add(key, state);
                if (item.StreamId is null) legacy[client] = stream;
                var reply = new JsonObject
                {
                    ["id"] = JsonNode.Parse(id.GetRawText()),
                    ["result"] = JsonSerializer.SerializeToNode(binding.Initialization,
                        CodexAppServerContractsJson.Default.CodexAppServerInitializeResponse),
                };
                if (version.ValueKind != JsonValueKind.Undefined) reply["jsonrpc"] = "2.0";
                using var document = JsonDocument.Parse(reply.ToJsonString());
                await Send(document.RootElement, ct).ConfigureAwait(false);
            }
            else
            {
                if (state is null) return;
                if (method == "initialized" && !msg.TryGetProperty("id", out _))
                {
                    if (!state.Initialized && state.Binding.ClientEvent is { } ready) await ready(msg, ct).ConfigureAwait(false);
                    state.Initialized = true;
                }
                else if (method is not null && msg.TryGetProperty("id", out _))
                    admit(state, msg, Send, ct);
                else if (state.Binding.ClientEvent is { } forward)
                    await forward(msg, ct).ConfigureAwait(false);
            }
            if (item.SeqId.HasValue) state.Sequence = item.SeqId;
        }
        finally { admission.Release(); }
    }

    private static bool ValidId(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String => id.GetString() is { Length: > 0 and <= 512 } value && !value.Any(char.IsControl),
        JsonValueKind.Number => id.TryGetInt64(out _),
        _ => false,
    };

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await admission.WaitAsync().ConfigureAwait(false);
        try
        {
            if (closed) return;
            closed = true;
            var active = clients.Values.ToArray();
            clients.Clear();
            legacy.Clear();
            await Task.WhenAll(active.Select(async state =>
                await state.StopAsync().ConfigureAwait(false))).ConfigureAwait(false);
        }
        finally { admission.Release(); }
    }
}
