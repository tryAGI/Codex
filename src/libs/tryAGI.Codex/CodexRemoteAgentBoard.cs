using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Host-supplied board credential. Keep administrative and member grants separate.</summary>
public sealed class CodexBoardCredential
{
    internal string Value { get; }

    /// <summary>Validate the Rust service's printable ASCII token format.</summary>
    public CodexBoardCredential(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length is < 32 or > 4096 || value.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("Invalid board credential.", nameof(value));
        Value = value;
    }

    /// <inheritdoc />
    public override string ToString() => "Board credential [redacted]";
}

/// <summary>Exact operation to authorize. Parameters and agent identity are private.</summary>
public sealed record CodexBoardAdmission(string AccountId, Guid Root, Guid Caller, string Path,
    string GraphRevision, string Operation, JsonElement Parameters)
{
    internal async ValueTask RequireCurrentAsync(CodexThreadStore store, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tree = await store.ReadAgentIdentitiesAsync(Root, ct).ConfigureAwait(false);
        if (tree.Graph.AccountId != AccountId || tree.Graph.Revision != GraphRevision ||
            tree.GetActive(Caller).Path != Path)
            throw new UnauthorizedAccessException("Board membership changed during the operation.");
        ct.ThrowIfCancellationRequested();
    }

    /// <inheritdoc />
    public override string ToString() => "Board admission [redacted]";
}

/// <summary>A best-effort preview. The host must atomically check the active turn before delivery.</summary>
public sealed record CodexBoardNotice(Guid Root, Guid Recipient, string TurnId, JsonElement Post)
{
    /// <inheritdoc />
    public override string ToString() => "Board notice [redacted]";
}

/// <summary>Rust remote message board for a single authenticated store, root and caller.
/// The host owns feature selection, policy, credentials, invocation IDs and turn lifecycle.
/// There is no mailbox fallback, retry of ambiguous writes, or automatic turn creation.</summary>
public sealed class CodexRemoteAgentBoard : IDisposable
{
    private const int MaxBody = 512 * 1024;
    private const int MaxResponse = 1024 * 1024;
    private readonly HttpClient client;
    private readonly Uri board;
    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly Guid caller;
    private readonly CodexBoardCredential credential;
    private readonly Func<CodexBoardAdmission, CancellationToken, ValueTask<bool>> authorize;
    private readonly CancellationTokenSource shutdown = new();
    private readonly CancellationToken lifetime;

    /// <summary>Use a trusted service endpoint. Plain HTTP is confined to loopback.
    /// Any supplied handler is owned by this client and must not redirect or retry requests.</summary>
    public CodexRemoteAgentBoard(Uri endpoint, CodexThreadStore store, Guid root, Guid caller,
        CodexBoardCredential credential, Func<CodexBoardAdmission, CancellationToken, ValueTask<bool>> authorize,
        HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback) ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("Invalid board endpoint.", nameof(endpoint));
        if (root == Guid.Empty || caller == Guid.Empty) throw new ArgumentException("Missing agent identity.");
        this.root = root;
        this.caller = caller;
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.credential = credential ?? throw new ArgumentNullException(nameof(credential));
        this.authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        board = new Uri($"{endpoint.AbsoluteUri.TrimEnd('/')}/v1/boards/{root:D}/");
        client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
        lifetime = shutdown.Token;
    }

    private async Task<CodexBoardAdmission> AdmitAsync(string operation, JsonElement parameters, bool admin, CancellationToken ct,
        CodexAgentIdentityDirectory? snapshot = null)
    {
        ct.ThrowIfCancellationRequested();
        if (admin && caller != root) throw new UnauthorizedAccessException();
        var directory = snapshot ?? await store.ReadAgentIdentitiesAsync(root, ct).ConfigureAwait(false);
        var actor = directory.GetActive(caller);
        var admission = new CodexBoardAdmission(directory.Graph.AccountId, root, caller, actor.Path,
            directory.Graph.Revision, operation, parameters);
        if (!await authorize(admission, ct).ConfigureAwait(false)) throw new UnauthorizedAccessException();
        await admission.RequireCurrentAsync(store, ct).ConfigureAwait(false);
        return admission;
    }

    /// <summary>Send one typed service operation with host-prepared wire parameters.
    /// For post, supply the original dispatch ID separately. Null time permits only service-side replay.
    /// CreateChannel requires an authoritative timestamp.</summary>
    public async Task<JsonElement> CallAsync(CodexBoardOperation operation, JsonElement parameters,
        DateTimeOffset? timestamp = null, string? dispatchId = null, CancellationToken cancellationToken = default)
    {
        var method = operation switch
        {
            CodexBoardOperation.Append => throw new NotSupportedException("Remote boards do not support silent append."),
            CodexBoardOperation.CreateChannel => "create_channel",
            CodexBoardOperation.ListChannels => "list_channels",
            CodexBoardOperation.Post => "post",
            CodexBoardOperation.ListThreads => "list_threads",
            CodexBoardOperation.SearchPosts => "search_posts",
            CodexBoardOperation.ReadThread => "read_thread",
            CodexBoardOperation.ReadPost => "read_post",
            CodexBoardOperation.SetSubscription => "set_subscription",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        if (parameters.ValueKind != JsonValueKind.Object || parameters.TryGetProperty("request_id", out _) ||
            operation == CodexBoardOperation.CreateChannel && timestamp is null ||
            operation != CodexBoardOperation.Post && dispatchId is not null)
            throw new ArgumentException("Invalid board arguments.");
        var raw = parameters.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) > MaxBody) throw new CodexProtocolException("Board request too large.");
        var args = JsonNode.Parse(raw)?.AsObject() ?? throw new CodexProtocolException("Missing board arguments.");
        if (operation == CodexBoardOperation.Post)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(dispatchId);
            args.Add("request_id", dispatchId);
        }
        var body = new JsonObject
        {
            ["caller"] = caller, ["method"] = method, ["params"] = args,
            ["timestamp"] = operation is CodexBoardOperation.CreateChannel or CodexBoardOperation.Post
                ? timestamp?.UtcDateTime : null
        };
        using var deadline = Deadline(cancellationToken);
        using var request = Request(HttpMethod.Post, "call", body);
        using var snapshot = JsonDocument.Parse(args.ToJsonString());
        var admission = await AdmitAsync(method, snapshot.RootElement.Clone(), false, deadline.Token).ConfigureAwait(false);
        using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
        var result = await DecodeAsync(response, deadline.Token).ConfigureAwait(false);
        await admission.RequireCurrentAsync(store, deadline.Token).ConfigureAwait(false);
        return result;
    }

    /// <summary>Create the board for this root and reject a foreign service identity.</summary>
    public async Task CreateAsync(CancellationToken cancellationToken = default)
    {
        using var deadline = Deadline(cancellationToken);
        await AdmitAsync("create_board", default, true, deadline.Token).ConfigureAwait(false);
        using var request = Request(HttpMethod.Put, "", null);
        using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
        var result = await DecodeAsync(response, deadline.Token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.String || !result.TryGetGuid(out var id) || id != root)
            throw new CodexProtocolException("Unexpected board identity.");
    }

    /// <summary>Explicit remote deletion. This is never performed on disposal.</summary>
    public async Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        using var deadline = Deadline(cancellationToken);
        await AdmitAsync("delete_board", default, true, deadline.Token).ConfigureAwait(false);
        using var request = Request(HttpMethod.Delete, "", null);
        using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
    }

    /// <summary>Register a host-selected subset of active identities and return a separate member credential.</summary>
    public async Task<CodexBoardCredential> RegisterAsync(IReadOnlyCollection<Guid> members,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(members);
        if (caller != root) throw new UnauthorizedAccessException();
        using var deadline = Deadline(cancellationToken);
        var tree = await store.ReadAgentIdentitiesAsync(root, deadline.Token).ConfigureAwait(false);
        var paths = new JsonObject();
        foreach (var member in members)
        {
            deadline.Token.ThrowIfCancellationRequested();
            paths.Add(member.ToString("D"), tree.GetActive(member).Path);
        }
        var body = new JsonObject { ["members"] = paths };
        using var request = Request(HttpMethod.Post, "members", body);
        using var snapshot = JsonDocument.Parse(body.ToJsonString());
        var admission = await AdmitAsync("register_members", snapshot.RootElement.Clone(), true, deadline.Token, tree).ConfigureAwait(false);
        using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
        var token = await DecodeAsync(response, deadline.Token).ConfigureAwait(false);
        await admission.RequireCurrentAsync(store, deadline.Token).ConfigureAwait(false);
        return token.ValueKind == JsonValueKind.String && token.GetString() is { } value
            ? new CodexBoardCredential(value) : throw new CodexProtocolException("Missing board credential.");
    }

    /// <summary>Consume one turn's preview stream in wire order. Cancel on turn stop, error or abort.
    /// The receiver must atomically check the turn when admitting a preview and must never wake an agent.</summary>
    public async Task WatchAsync(string turnId, Func<CodexBoardNotice, CancellationToken, ValueTask> admitToActiveTurn,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
        ArgumentNullException.ThrowIfNull(admitToActiveTurn);
        using var active = CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken);
        using var deadline = Deadline(active.Token);
        var body = new JsonObject { ["caller"] = caller, ["turn_id"] = turnId };
        using var request = Request(HttpMethod.Post, "notifications", body);
        using var snapshot = JsonDocument.Parse(body.ToJsonString());
        var scope = snapshot.RootElement.Clone();
        await AdmitAsync("notifications", scope, false, deadline.Token).ConfigureAwait(false);
        using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        var reader = new Frames(stream);
        if ((await reader.NextAsync(deadline.Token).ConfigureAwait(false))?.Kind != "ready")
            throw new CodexProtocolException("Board stream did not acknowledge readiness.");
        while (await reader.NextAsync(active.Token).ConfigureAwait(false) is { } frame)
        {
            if (frame.Kind != "notification" || ParseNotice(frame.Data, turnId) is not { } notice) continue;
            await AdmitAsync("notifications", scope, false, active.Token).ConfigureAwait(false);
            await admitToActiveTurn(notice, active.Token).ConfigureAwait(false);
        }
    }

    private CodexBoardNotice? ParseNotice(string data, string turn)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            var item = doc.RootElement;
            if (item.ValueKind != JsonValueKind.Object ||
                !Guid.TryParseExact(CodexRealtimeProtocol.Text(item, "recipient"), "D", out var recipient) ||
                recipient != caller || CodexRealtimeProtocol.Text(item, "turn_id") != turn ||
                !item.TryGetProperty("post", out var post) || post.ValueKind != JsonValueKind.Object ||
                !Guid.TryParseExact(CodexRealtimeProtocol.Text(post, "message_id"), "D", out var message) || message == Guid.Empty ||
                !Guid.TryParseExact(CodexRealtimeProtocol.Text(post, "thread_id"), "D", out var thread) || thread == Guid.Empty ||
                CodexRealtimeProtocol.Text(post, "channel_name") is not { Length: > 0 } channel ||
                channel.Trim() != channel || channel.Any(char.IsControl) || Encoding.UTF8.GetByteCount(channel) > 512 ||
                CodexRealtimeProtocol.Text(post, "author") is not { } author ||
                !post.TryGetProperty("created_at", out var time) || time.ValueKind != JsonValueKind.String ||
                !time.TryGetDateTimeOffset(out _) ||
                !post.TryGetProperty("n_chars", out var length) || length.ValueKind != JsonValueKind.Number ||
                !length.TryGetUInt64(out _) || !post.TryGetProperty("truncated", out var truncated) ||
                truncated.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                CodexRealtimeProtocol.Text(post, "text_preview") is not { } preview ||
                preview.EnumerateRunes().Count() > 150) return null;
            _ = CodexAgentPath.Parse(author);
            return new(root, caller, turn, post.Clone());
        }
        catch (JsonException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private sealed class Frames(Stream stream)
    {
        private static readonly UTF8Encoding Strict = new(false, true);
        private readonly byte[] buffer = new byte[8192];
        private int index;
        private int count;
        private bool afterCr;

        internal async ValueTask<(string Kind, string Data)?> NextAsync(CancellationToken ct)
        {
            var line = new System.Buffers.ArrayBufferWriter<byte>();
            var data = new StringBuilder();
            var kind = "";
            var size = 0;
            while (true)
            {
                if (index == count)
                {
                    ct.ThrowIfCancellationRequested();
                    count = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (count == 0)
                    {
                        _ = Strict.GetCharCount(line.WrittenSpan);
                        return null;
                    }
                    index = 0;
                }
                var b = buffer[index++];
                var crlf = afterCr && b == 10;
                afterCr = b == 13;
                if (++size > MaxBody) throw new CodexProtocolException("Board event too large.");
                if (crlf) continue;
                if (b is not (10 or 13))
                {
                    line.GetSpan(1)[0] = b;
                    line.Advance(1);
                    continue;
                }
                if (line.WrittenCount == 0)
                {
                    if (data.Length > 0) return (kind, data.ToString(0, data.Length - 1));
                    size = 0;
                    kind = "";
                    continue;
                }
                var text = Strict.GetString(line.WrittenSpan);
                line.Clear();
                var split = text.IndexOf(':');
                var value = split < 0 ? "" : text[(split + 1)..];
                if (value.StartsWith(' ')) value = value[1..];
                switch (split < 0 ? text : text[..split])
                {
                    case "event": kind = value; break;
                    case "data": data.Append(value).Append('\n'); break;
                }
            }
        }
    }

    private CancellationTokenSource Deadline(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime, ct);
        source.CancelAfter(TimeSpan.FromSeconds(30));
        return source;
    }

    private HttpRequestMessage Request(HttpMethod method, string suffix, JsonObject? body)
    {
        var bytes = body is null ? null : Encoding.UTF8.GetBytes(body.ToJsonString());
        if (bytes?.Length > MaxBody) throw new CodexProtocolException("Board request too large.");
        var uri = suffix.Length == 0 ? new Uri(board.AbsoluteUri.TrimEnd('/')) : new Uri(board, suffix);
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Value);
        if (bytes is not null)
        {
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var failure = await DecodeAsync(response, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden && failure.ValueKind == JsonValueKind.Object &&
                CodexRealtimeProtocol.Text(failure, "code") == "permission_denied")
                throw new UnauthorizedAccessException("Board permission denied.");
            throw new HttpRequestException("Board service rejected request.", null, response.StatusCode);
        }
    }

    private static async Task<JsonElement> DecodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaxResponse)
            throw new CodexProtocolException("Board response too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + read > MaxResponse) throw new CodexProtocolException("Board response too large.");
            bytes.Write(buffer, 0, read);
        }
        using var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
        return document.RootElement.Clone();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (lifetime.IsCancellationRequested) return;
        shutdown.Cancel();
        client.Dispose();
        shutdown.Dispose();
    }
}

/// <summary>Supported remote service operations at Rust 0.180.</summary>
public enum CodexBoardOperation
{
    /// <summary>Create a channel.</summary>
    CreateChannel,
    /// <summary>Find channels.</summary>
    ListChannels,
    /// <summary>Post to a channel or thread.</summary>
    Post,
    /// <summary>List discussion threads.</summary>
    ListThreads,
    /// <summary>Find posts.</summary>
    SearchPosts,
    /// <summary>Read one thread.</summary>
    ReadThread,
    /// <summary>Read one post.</summary>
    ReadPost,
    /// <summary>Change a subscription.</summary>
    SetSubscription,
    /// <summary>Silent writes are supported only by local boards.</summary>
    Append,
}
