using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexMcpClient
{
    internal Task<JsonElement> AppServerCallAsync(string name, JsonElement? arguments, JsonObject meta, CancellationToken ct)
    {
        if (arguments is { } value) RequireUniqueObject(value, "MCP arguments");
        var parameters = Named(name, arguments);
        parameters["_meta"] = meta;
        return InvokeAsync("tools/call", "tools", parameters, ct);
    }

    internal Task<JsonElement> AppServerReadAsync(string uri, JsonObject meta, CancellationToken ct)
    {
        var parameters = new JsonObject { ["uri"] = uri };
        if (meta.Count != 0) parameters["_meta"] = meta;
        return InvokeAsync("resources/read", "resources", parameters, ct);
    }
}

/// <summary>Verified connector and link of an originating tool invocation. A null link selects no-auth access.</summary>
public sealed record CodexMcpResourceTarget(string ConnectorId, string? LinkId);

/// <summary>One authenticated App Server connection. Register Routes as additionalRoutes on
/// CodexNativeRpcDispatcher. Dispose this adapter on disconnect, leaving the host-owned pool intact.</summary>
public sealed partial class CodexMcpAppServer : IAsyncDisposable
{
    private readonly CodexMcpConnectionPool pool;
    private readonly string account;
    private readonly string connection;
    private readonly Func<string, JsonElement, CancellationToken, ValueTask<bool>> authorize;
    private readonly CancellationTokenSource lifetime = new();

    /// <summary>Bind host identity and a mandatory admission callback. Admission must confirm thread
    /// ownership and direct-input policy. It cannot replace the MCP client's exact request policy.</summary>
    public CodexMcpAppServer(CodexMcpConnectionPool pool, string accountId, string connectionId,
        Func<string, JsonElement, CancellationToken, ValueTask<bool>> authorize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        this.pool = pool ?? throw new ArgumentNullException(nameof(pool));
        this.authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        account = accountId;
        connection = connectionId;
    }

    /// <summary>Resolve a previously admitted app call against its original URI, registration and grants.</summary>
    public Func<CodexMcpRegistration, string, string, CancellationToken, ValueTask<CodexMcpResourceTarget?>>? ResolveOrigin { get; init; }
    /// <summary>Host-owned configuration refresh. Retire removed registrations using the connection pool.</summary>
    public Func<CancellationToken, Task>? Reload { get; init; }
    /// <summary>Authoritative full connection inventory. Mutually exclusive with Reload.
    /// Host discovery must enforce account and connection authority without opening new servers.</summary>
    public Func<CancellationToken, ValueTask<CodexMcpConfigurationSnapshot>>? LoadConfiguration { get; init; }

    /// <summary>Optional session-expiry recovery. Reauthorize the failed registration and return
    /// a complete new snapshot with an advanced generation for the expired server. A resource
    /// read can be retried once under identical authority. Tool calls are never repeated.</summary>
    public Func<CodexMcpRegistration, CancellationToken, ValueTask<CodexMcpConfigurationSnapshot?>>? RecoverSession { get; init; }
    /// <summary>Start an authorized OAuth flow using host custody of secrets and redirect state.</summary>
    public Func<CodexMcpRegistration, CodexAppServerMcpServerOauthLoginParams, CancellationToken,
        Task<CodexAppServerMcpServerOauthLoginResponse>>? Login { get; init; }

    /// <summary>Only advertise configured native capabilities.</summary>
    public IEnumerable<CodexNativeRpcRoute> Routes
    {
        get
        {
            yield return Route("mcpServerStatus/list");
            yield return Route("mcpServer/resource/read");
            yield return Route("mcpServer/tool/call");
            if (Reload is not null && LoadConfiguration is not null)
                throw new InvalidOperationException("Choose one MCP configuration authority.");
            if (Reload is not null || LoadConfiguration is not null) yield return Route("config/mcpServer/reload");
            if (Login is not null) yield return Route("mcpServer/oauth/login");
            if (OpenStream is not null && Notify is not null)
            {
                yield return Route("mcpServer/event/stream/start");
                yield return Route("mcpServer/event/stream/stop");
            }
        }
    }

    private CodexNativeRpcRoute Route(string method) => new(method, (p, ct) => InvokeAsync(method, p, ct));
    private static CodexThreadRpcException Invalid() => new(-32602, "Invalid MCP request parameters.");
    private static CodexThreadRpcException Denied() => new(-32000, "MCP scope unavailable or denied.");
    private static JsonElement Element(JsonObject json)
    {
        using var document = JsonDocument.Parse(json.ToJsonString());
        return document.RootElement.Clone();
    }

    private static string Required(string? text) =>
        string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl) ? throw Invalid() : text;

    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) Unique(item);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (!seen.Add(field.Name)) throw Invalid();
                Unique(field.Value);
            }
        }
    }

    private static void Fields(JsonElement p, params string[] names)
    {
        if (p.ValueKind != JsonValueKind.Object || p.EnumerateObject().Any(f => !names.Contains(f.Name, StringComparer.Ordinal)))
            throw Invalid();
    }

    private static JsonObject Metadata(JsonElement? value, bool resource, bool apps)
    {
        if (value is null) return new();
        if (value.Value.ValueKind != JsonValueKind.Object) throw Invalid();
        foreach (var field in value.Value.EnumerateObject())
        {
            if (field.Name is "codex/connectionLease" or "x-codex-turn-metadata" ||
                resource && field.Name == "threadId" ||
                apps && field.Name is "connector_id" or "link_id" ||
                apps && field.Name == "_codex_apps" && field.Value.ValueKind == JsonValueKind.Object &&
                field.Value.TryGetProperty("resource_uri", out _)) throw Invalid();
        }
        return JsonNode.Parse(value.Value.GetRawText()) as JsonObject ?? throw Invalid();
    }

    private CodexMcpRegistration Resolve(string name, string? thread, string? environment)
    {
        if (thread is not null) Required(thread);
        if (environment is not null) Required(environment);
        var scope = new CodexMcpConnectionScope(account, connection, Required(name), thread, environment);
        var registration = pool.GetStatus(scope)?.Registration;
        return registration is { Enabled: true } ? registration : throw Denied();
    }

    private void CheckCurrent(CodexMcpRegistration registration)
    {
        if (pool.GetStatus(registration.Scope)?.Registration != registration) throw Denied();
    }

    private async Task<JsonElement> InvokeAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        var p = parameters is null or { ValueKind: JsonValueKind.Null } ? Element(new()) : parameters.Value.Clone();
        if (p.ValueKind != JsonValueKind.Object || System.Text.Encoding.UTF8.GetByteCount(p.GetRawText()) > 1_048_576)
            throw Invalid();
        Unique(p);
        if (!await authorize(method, p, ct).ConfigureAwait(false)) throw Denied();
        ct.ThrowIfCancellationRequested();
        var json = CodexAppServerContractsJson.Default;
        try
        {
            switch (method)
            {
                case "mcpServerStatus/list":
                {
                    Fields(p, "threadId", "serverName", "environmentId", "cursor", "limit", "detail", "connectorId");
                    var args = p.Deserialize(json.CodexAppServerListMcpServerStatusParams) ?? throw Invalid();
                    var query = new CodexMcpStatusQuery(args.Cursor, args.Limit, args.Detail,
                        args.ServerName, args.ConnectorId, args.EnvironmentId);
                    return (await pool.ListServerStatusAsync(account, connection, args.ThreadId, query, ct)
                        .ConfigureAwait(false)).ToJson();
                }
                case "mcpServer/tool/call":
                {
                    Fields(p, "threadId", "environmentId", "server", "tool", "arguments", "_meta");
                    var args = p.Deserialize(json.CodexAppServerMcpServerToolCallParams) ?? throw Invalid();
                    var registration = Resolve(args.Server, Required(args.ThreadId), args.EnvironmentId);
                    var meta = Metadata(args.Meta, false, args.Server == "codex_apps");
                    meta["threadId"] = args.ThreadId;
                    Required(args.Tool);
                    if (args.Arguments is { ValueKind: not JsonValueKind.Object }) throw Invalid();
                    var client = await pool.OpenAsync(registration.Scope, registration.Revision, ct).ConfigureAwait(false);
                    JsonElement result;
                    try { result = await client.AppServerCallAsync(args.Tool, args.Arguments, meta, ct).ConfigureAwait(false); }
                    catch (CodexMcpHttpException error) when (error.SessionExpired)
                    {
                        try { await RecoverAsync(registration, ct).ConfigureAwait(false); }
                        catch (Exception failure) when (failure is not OutOfMemoryException)
                        {
                            throw new CodexThreadRpcException(-32000,
                                "MCP session recovery failed. Tool outcome unknown. Do not replay.");
                        }
                        throw new CodexThreadRpcException(-32000,
                            "MCP session expired. Tool outcome unknown. Do not replay.");
                    }
                    CheckCurrent(registration);
                    if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                        throw new CodexProtocolException("MCP tool result lacks content.");
                    var response = new JsonObject { ["content"] = JsonNode.Parse(content.GetRawText()) };
                    foreach (var name in new[] { "_meta", "isError", "structuredContent" })
                        if (result.TryGetProperty(name, out var field)) response[name] = JsonNode.Parse(field.GetRawText());
                    return Element(response);
                }
                case "mcpServer/resource/read":
                    Fields(p, "threadId", "environmentId", "server", "uri", "_meta", "connectorId", "originCallId", "target");
                    return await ReadAsync(p.Deserialize(json.CodexAppServerMcpResourceReadParams) ?? throw Invalid(), p, ct)
                        .ConfigureAwait(false);
                case "config/mcpServer/reload":
                    Fields(p);
                    try
                    {
                        if (LoadConfiguration is { } load)
                        {
                            var snapshot = await load(ct).ConfigureAwait(false);
                            await pool.RefreshAsync(account, connection, snapshot, ct).ConfigureAwait(false);
                        }
                        else if (Reload is { } reload) await reload(ct).ConfigureAwait(false);
                        else throw Denied();
                    }
                    finally { await RetireChangedStreamsAsync().ConfigureAwait(false); }
                    return Element(new());
                case "mcpServer/oauth/login" when Login is { } login:
                {
                    Fields(p, "name", "threadId", "environmentId", "clientRegistration", "timeoutSecs", "scopes");
                    var args = p.Deserialize(json.CodexAppServerMcpServerOauthLoginParams) ?? throw Invalid();
                    var registration = Resolve(args.Name, args.ThreadId, args.EnvironmentId);
                    if (args.TimeoutSecs is <= 0 || registration.HttpOrigin is null) throw Invalid();
                    var response = await login(registration, args, ct).ConfigureAwait(false);
                    CheckCurrent(registration);
                    return JsonSerializer.SerializeToElement(response, json.CodexAppServerMcpServerOauthLoginResponse);
                }
                case "mcpServer/event/stream/start":
                    Fields(p, "subscriptionId", "name", "threadId", "server", "arguments", "_meta");
                    await StartStreamAsync(p.Deserialize(json.CodexAppServerMcpServerEventStreamStartParams)
                        ?? throw Invalid(), ct).ConfigureAwait(false);
                    return Element(new());
                case "mcpServer/event/stream/stop":
                    Fields(p, "subscriptionId");
                    var stop = p.Deserialize(json.CodexAppServerMcpServerEventStreamStopParams) ?? throw Invalid();
                    await StopStreamAsync(Required(stop.SubscriptionId)).ConfigureAwait(false);
                    return Element(new());
                default: throw Denied();
            }
        }
        catch (CodexMcpHttpException error) when (error.InsufficientScope)
        {
            throw new CodexThreadRpcException(-32000, "Insufficient scope for this MCP operation.");
        }
        catch (JsonException) { throw Invalid(); }
        catch (ArgumentException) { throw Invalid(); }
        catch (CodexMcpRpcException error) { throw new CodexThreadRpcException(error.Code, "MCP request failed."); }
    }

    private async Task<CodexMcpRegistration?> RecoverAsync(CodexMcpRegistration expired, CancellationToken ct)
    {
        if (RecoverSession is not { } recover || expired.HttpOrigin is null) return null;
        var current = pool.GetStatus(expired.Scope)?.Registration;
        if (current == expired)
        {
            var fresh = await recover(expired, ct).ConfigureAwait(false);
            if (fresh is null) return null;
            try { await pool.RefreshAsync(account, connection, fresh, ct).ConfigureAwait(false); }
            finally { await RetireChangedStreamsAsync().ConfigureAwait(false); }
            current = pool.GetStatus(expired.Scope)?.Registration;
        }
        if (current is null || current.Revision <= expired.Revision ||
            current != (expired with { Revision = current.Revision })) return null;
        return current;
    }

    private async Task<JsonElement> ReadAsync(CodexAppServerMcpResourceReadParams args, JsonElement original,
        CancellationToken ct, CodexMcpRegistration? retry = null)
    {
        var registration = Resolve(args.Server, args.ThreadId, args.EnvironmentId);
        if (retry is not null && retry != registration) throw Denied();
        var uri = Required(args.Uri);
        var apps = args.Server == "codex_apps";
        var meta = Metadata(args.Meta, true, apps);
        if (args.OriginCallId is not null && args.ThreadId is null) throw Invalid();
        var origin = apps ? args.OriginCallId : null;
        CodexMcpResourceTarget? target = null;
        if (origin is not null)
        {
            if (args.EnvironmentId is not null || ResolveOrigin is not { } resolve) throw Denied();
            target = await resolve(registration, Required(origin), uri, ct).ConfigureAwait(false) ?? throw Denied();
        }
        else
        {
            if (args.ConnectorId is { } connector)
                meta["x-codex-turn-metadata"] = new JsonObject
                {
                    ["mcp_request_meta"] = new JsonObject { ["selected_connector_ids"] = new JsonArray(Required(connector)) },
                };
            if (args.Target is { } route)
            {
                if (!apps || args.EnvironmentId is not null) throw Invalid();
                Fields(route, "connectorId", "linkId");
                if (!route.TryGetProperty("connectorId", out var id) || id.ValueKind != JsonValueKind.String ||
                    !route.TryGetProperty("linkId", out var link) || link.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    throw Invalid();
                target = new(Required(id.GetString()), link.GetString());
            }
        }
        if (target is not null)
        {
            meta["connector_id"] = Required(target.ConnectorId);
            meta["link_id"] = target.LinkId is null ? null : Required(target.LinkId);
        }
        var client = await pool.OpenAsync(registration.Scope, registration.Revision, ct).ConfigureAwait(false);
        JsonElement result;
        try { result = await client.AppServerReadAsync(uri, meta, ct).ConfigureAwait(false); }
        catch (CodexMcpHttpException error) when (error.SessionExpired && retry is null)
        {
            var replacement = await RecoverAsync(registration, ct).ConfigureAwait(false);
            if (replacement is null) throw;
            if (!await authorize("mcpServer/resource/read", original, ct).ConfigureAwait(false)) throw Denied();
            ct.ThrowIfCancellationRequested();
            return await ReadAsync(args, original, ct, replacement).ConfigureAwait(false);
        }
        CheckCurrent(registration);
        if (!result.TryGetProperty("contents", out var contents) || contents.ValueKind != JsonValueKind.Array)
            throw new CodexProtocolException("MCP resource result lacks contents.");
        return Element(new() { ["contents"] = JsonNode.Parse(contents.GetRawText()), ["originCallId"] = origin });
    }
}
