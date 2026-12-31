using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

public sealed partial class CodexRemoteControlEnrollment
{
    /// <summary>Bind a single logical socket to the restored or registered identity.
    /// Authorization is checked per client on delivery and again for pending writes.</summary>
    public CodexRemoteControlSocket CreateSocket(string serverName,
        Func<string, string?, CancellationToken, ValueTask<bool>> authorizeClient)
    {
        revoked.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(authorizeClient);
        if (string.IsNullOrWhiteSpace(serverName) || serverName.Length > 1024 || serverName.Any(char.IsControl))
            throw new ArgumentException("Invalid remote server name.", nameof(serverName));
        var bound = Volatile.Read(ref identity) ?? throw new InvalidOperationException("Missing server identity.");
        return new(this, bound, serverName, network, proxy, revoked, authorizeClient);
    }
}

/// <summary>Protocol v3 connection. Call RunAsync again explicitly after transport loss to
/// resume the same enrollment. Discard this object on account or authorization change.</summary>
public sealed partial class CodexRemoteControlSocket
{
    private static readonly Uri Target = new("wss://chatgpt.com/backend-api/wham/remote/control/server");
    private readonly CodexRemoteControlEnrollment enrollment;
    private readonly CodexRemoteServerIdentity identity;
    private readonly string name;
    private readonly CodexProviderNetworkPolicy network;
    private readonly System.Net.IWebProxy? proxy;
    private readonly CancellationToken grant;
    private readonly Func<string, string?, CancellationToken, ValueTask<bool>> authorize;
    private readonly CodexRemoteControlFrames frames = new();
    private readonly CodexRemoteControlOutbox outbox = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private int running;
    private Connection? current;
    private sealed record Connection(ClientWebSocket Socket, CancellationToken Token);

    internal CodexRemoteControlSocket(CodexRemoteControlEnrollment enrollment, CodexRemoteServerIdentity identity,
        string name, CodexProviderNetworkPolicy network, System.Net.IWebProxy? proxy, CancellationToken grant,
        Func<string, string?, CancellationToken, ValueTask<bool>> authorize)
    {
        this.enrollment = enrollment;
        this.identity = identity;
        this.name = name;
        this.network = network;
        this.proxy = proxy;
        this.grant = grant;
        this.authorize = authorize;
    }

    private async ValueTask AuthorizeAsync(string client, string? stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        network.Validate(Target);
        if (!await authorize(client, stream, ct).ConfigureAwait(false))
        {
            outbox.Retire(client, stream);
            throw new UnauthorizedAccessException("Remote client grant unavailable.");
        }
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Queue and write one RPC. A write failure leaves the encoded frames pending.
    /// Do not issue the RPC again. Only a correlated backend acknowledgement retires it.</summary>
    public Task SendAsync(string client, string stream, JsonElement message, CancellationToken cancellationToken = default)
        => WriteAsync(client, stream, () => outbox.Enqueue(client, stream, message), cancellationToken);

    private async Task WriteAsync(string client, string stream,
        Func<IReadOnlyList<ReadOnlyMemory<byte>>?> prepare, CancellationToken cancellationToken)
    {
        var connection = Volatile.Read(ref current) ?? throw new InvalidOperationException("Remote socket is offline.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Token);
        var ct = linked.Token;
        await writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(connection, Volatile.Read(ref current)))
                throw new InvalidOperationException("Remote socket generation changed.");
            await AuthorizeAsync(client, stream, ct).ConfigureAwait(false);
            var batch = prepare() ?? throw new InvalidOperationException("Remote delivery window full.");
            try
            {
                foreach (var bytes in batch)
                {
                    await AuthorizeAsync(client, stream, ct).ConfigureAwait(false);
                    await connection.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                connection.Socket.Abort();
                throw;
            }
        }
        finally { writer.Release(); }
    }

    /// <summary>Connect once. The authorized receiver must accept or journal each inbound
    /// event before returning. A receiver failure fences further processing for reconciliation.
    /// The connected callback runs after pending responses have been retransmitted.</summary>
    public async Task RunAsync(Func<CodexRemoteClientFrame, CancellationToken, ValueTask> receive,
        Func<CancellationToken, ValueTask>? connected = null, bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receive);
        if (Interlocked.Exchange(ref running, 1) != 0) throw new InvalidOperationException("Socket already running.");
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(grant, cancellationToken);
            var ct = lifetime.Token;
            var auth = await enrollment.ResolveAsync(refresh, ct).ConfigureAwait(false);
            if (auth.ServerId != identity.ServerId || auth.EnvironmentId != identity.EnvironmentId)
                throw new UnauthorizedAccessException("Remote server identity changed.");
            var remaining = auth.ExpiresAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new UnauthorizedAccessException("Remote enrollment expired.");
            lifetime.CancelAfter(remaining > TimeSpan.FromDays(30) ? TimeSpan.FromDays(30) : remaining);
            network.Validate(Target);
            using var socket = new ClientWebSocket();
            using var transport = new HttpMessageInvoker(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = proxy is not null, Proxy = proxy,
            });
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(60);
            socket.Options.SetRequestHeader("x-codex-server-id", identity.ServerId);
            socket.Options.SetRequestHeader("x-codex-name", Convert.ToBase64String(Encoding.UTF8.GetBytes(name)));
            socket.Options.SetRequestHeader("x-codex-protocol-version", "3");
            socket.Options.SetRequestHeader("x-codex-installation-id", identity.InstallationId);
            socket.Options.SetRequestHeader("Authorization", "Bearer " + auth.RemoteControlToken);
            if (frames.Cursor is { } cursor) socket.Options.SetRequestHeader("x-codex-subscribe-cursor", cursor);
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(30));
                await socket.ConnectAsync(Target, transport, connect.Token).ConfigureAwait(false);
            }
            using var abort = ct.Register(static state => (state as ClientWebSocket)?.Abort(), socket);
            Volatile.Write(ref current, new Connection(socket, ct));
            try
            {
                foreach (var key in outbox.PendingStreams())
                    await WriteAsync(key.Client, key.Stream, () => outbox.Pending(key.Client, key.Stream), ct).ConfigureAwait(false);
                if (connected is not null) await connected(ct).ConfigureAwait(false);
                var buffer = new byte[150 * 1024 + 1];
                while (true)
                {
                    var used = 0;
                    ValueWebSocketReceiveResult part;
                    do
                    {
                        part = await socket.ReceiveAsync(buffer.AsMemory(used), ct).ConfigureAwait(false);
                        if (part.MessageType == WebSocketMessageType.Close) return;
                        if (part.MessageType != WebSocketMessageType.Text || part.Count >= buffer.Length - used)
                            throw new CodexProtocolException("Invalid remote WebSocket frame.");
                        used += part.Count;
                    } while (!part.EndOfMessage);
                    var item = frames.Receive(buffer.AsSpan(0, used));
                    if (item is null) continue;
                    if (item.Type == "ack") outbox.Acknowledge(item);
                    else
                    {
                        await AuthorizeAsync(item.ClientId, item.StreamId, ct).ConfigureAwait(false);
                        if (item.Type == "client_closed") outbox.Retire(item.ClientId, item.StreamId);
                        await receive(item, ct).ConfigureAwait(false);
                    }
                    frames.Delivered(item);
                }
            }
            finally
            {
                Volatile.Write(ref current, null);
                await lifetime.CancelAsync().ConfigureAwait(false);
                await writer.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                writer.Release();
            }
        }
        finally { Volatile.Write(ref running, 0); }
    }
}
