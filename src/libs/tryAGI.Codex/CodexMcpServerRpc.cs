using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Selection within a host-authorized thread. The host binds threadId separately.</summary>
public sealed record CodexMcpStatusQuery(string? Cursor = null, uint? Limit = null, string? Detail = null,
    string? ServerName = null, string? ConnectorId = null, string? EnvironmentId = null);

/// <summary>Native server inventory. The private configured URL is deliberately withheld.</summary>
public sealed record CodexMcpServerInventory(string Name, string? EnvironmentId, string RuntimeStatus,
    string? PluginId, string? HttpOrigin, string? HttpUrl, JsonElement? ServerInfo, JsonElement? ServerCapabilities,
    JsonElement? ToolListMeta, IReadOnlyDictionary<string, JsonElement> Tools, string? ToolsError,
    IReadOnlyList<JsonElement> Resources, IReadOnlyList<JsonElement> ResourceTemplates, string AuthStatus);

/// <summary>Result of a scoped mcpServerStatus/list request.</summary>
public sealed record CodexMcpStatusPage(IReadOnlyList<CodexMcpServerInventory> Data, string? NextCursor)
{
    /// <summary>Serializes the app-server result using the v2 field names.</summary>
    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, McpStatusJson.Default.CodexMcpStatusPage);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CodexMcpStatusPage))]
internal partial class McpStatusJson : JsonSerializerContext;

public sealed partial class CodexMcpConnectionPool
{
    /// <summary>Refreshes inventory on already opened clients only. The host must authorize
    /// the account, connection and thread before dispatch. Every RPC passes client policy.</summary>
    public async Task<CodexMcpStatusPage> ListServerStatusAsync(string accountId, string connectionId,
        string? threadId, CodexMcpStatusQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        if (query.EnvironmentId is not null && (threadId is null || query.ServerName is null))
            throw new ArgumentException("environmentId requires serverName and threadId.", nameof(query));
        if (query.Detail is not (null or "full" or "toolsAndAuthOnly"))
            throw new ArgumentException("Unknown status detail.", nameof(query));
        var matches = ListStatuses(accountId, connectionId).Select(s => s.Registration)
            .Where(r => r.Scope.ThreadId == threadId && (query.ServerName is null ||
                (r.Scope.ServerName == query.ServerName && r.Scope.EnvironmentId == query.EnvironmentId)))
            .ToArray();
        var start = 0;
        if (query.Cursor is { } cursor && (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture,
            out start) || start > matches.Length))
            throw new ArgumentException("Invalid MCP status cursor.", nameof(query));
        var end = (int)Math.Min(matches.Length, (long)start + Math.Max(query.Limit ?? uint.MaxValue, 1u));
        var data = new List<CodexMcpServerInventory>();
        var selected = new List<(Entry Entry, CodexMcpToolCatalog? Catalog, long? Resources)>();
        for (var i = start; i < end; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var registration = matches[i];
            Entry entry;
            CodexMcpClient? client;
            CodexMcpRuntimeStatus runtime;
            lock (gate)
            {
                EnsureUsable();
                if (!entries.TryGetValue(registration.Scope, out var observed) || observed.Registration != registration)
                    throw new InvalidOperationException("MCP registration changed during listing.");
                entry = observed;
                runtime = Snapshot(entry).RuntimeStatus;
                client = runtime == CodexMcpRuntimeStatus.Connected ? entry.Client : null;
            }
            var info = client?.ServerInfo;
            var tools = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            JsonElement? meta = null;
            string? error = null;
            IReadOnlyList<JsonElement> resources = [], templates = [];
            CodexMcpToolCatalog? listed = null;
            long? resourceRevision = null;
            if (client is not null && info is not null)
            {
                if (info.Capabilities.TryGetProperty("tools", out _))
                {
                    try
                    {
                        var catalog = await client.RefreshToolsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                        listed = catalog;
                        meta = catalog.ListMetadata;
                        foreach (var tool in catalog.Tools)
                            if (query.ConnectorId is null || MatchesConnector(tool, query.ConnectorId))
                                tools.Add(tool.GetProperty("name").GetString() ?? throw new CodexProtocolException("Missing tool name."), tool);
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException)
                    {
                        tools.Clear();
                        listed = null;
                        meta = null;
                        error = ex switch
                        {
                            CodexMcpHttpException { SessionExpired: true } => "MCP session expired.",
                            CodexMcpHttpException { InsufficientScope: true } => "Insufficient MCP scope.",
                            CodexMcpHttpException http => $"MCP tool discovery failed (HTTP {(int)http.StatusCode}).",
                            _ => "MCP tool discovery failed.",
                        };
                        lock (gate)
                        {
                            if (!IsCurrent(entry)) throw new InvalidOperationException("MCP registration changed during listing.");
                            runtime = Snapshot(entry).RuntimeStatus;
                        }
                    }
                }
                if (runtime == CodexMcpRuntimeStatus.Connected && query.Detail != "toolsAndAuthOnly" &&
                    info.Capabilities.TryGetProperty("resources", out _))
                {
                    resourceRevision = client.InventoryRevision.Resources;
                    resources = await CollectAsync(client.ListResourcesAsync, "resources", cancellationToken).ConfigureAwait(false);
                    templates = await CollectAsync(client.ListResourceTemplatesAsync, "resourceTemplates", cancellationToken).ConfigureAwait(false);
                }
            }
            selected.Add((entry, listed, resourceRevision));
            data.Add(new(registration.Scope.ServerName, registration.Scope.EnvironmentId,
                JsonNamingPolicy.CamelCase.ConvertName(runtime.ToString()), registration.PluginId, registration.HttpOrigin,
                null, info is not null && info.Raw.TryGetProperty("serverInfo", out var server) ? server : null,
                info?.Capabilities, meta, tools, error, resources, templates,
                registration.Authentication == CodexMcpAuthenticationStatus.OAuth ? "oAuth" :
                    JsonNamingPolicy.CamelCase.ConvertName(registration.Authentication.ToString())));
        }
        lock (gate)
        {
            EnsureUsable();
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (entry, listed, resourceRevision) in selected)
                if (!IsCurrent(entry) || (listed is not null &&
                    (!ReferenceEquals(listed, entry.Client?.ToolCatalog) || listed.Revision != entry.Client?.ToolListRevision)) ||
                    (resourceRevision.HasValue && resourceRevision != entry.Client?.InventoryRevision.Resources) ||
                    ((listed is not null || resourceRevision.HasValue) && entry.Client?.State != CodexMcpState.Ready))
                    throw new InvalidOperationException("MCP inventory changed during listing.");
            return new(data, end < matches.Length ? end.ToString(CultureInfo.InvariantCulture) : null);
        }
    }

    private static bool MatchesConnector(JsonElement tool, string id) =>
        tool.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
        (CodexRealtimeProtocol.Text(meta, "connector_id") == id || CodexRealtimeProtocol.Text(meta, "connectorId") == id);

    internal static async Task<IReadOnlyList<JsonElement>> CollectAsync(
        Func<string?, CancellationToken, Task<JsonElement>> read, string key, CancellationToken token)
    {
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var identity = key switch
        {
            "resources" => "uri",
            "resourceTemplates" => "uriTemplate",
            "prompts" => "name",
            _ => throw new ArgumentException("Unsupported MCP inventory.", nameof(key)),
        };
        var items = new List<JsonElement>();
        long bytes = 0;
        string? cursor = null;
        for (var page = 0; page < 100; page++)
        {
            var result = await read(cursor, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            bytes += System.Text.Encoding.UTF8.GetByteCount(result.GetRawText());
            if (bytes > 16 * 1024 * 1024) throw new CodexProtocolException("MCP inventory exceeds byte limit.");
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty(key, out var array) ||
                array.ValueKind != JsonValueKind.Array)
                throw new CodexProtocolException("Invalid MCP resource inventory.");
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || items.Count >= 10000 ||
                    CodexRealtimeProtocol.Text(item, identity) is not { } name ||
                    string.IsNullOrWhiteSpace(name) || !identities.Add(name))
                    throw new CodexProtocolException("Invalid or duplicate MCP inventory identity.");
                items.Add(item.Clone());
            }
            if (!result.TryGetProperty("nextCursor", out var next) || next.ValueKind == JsonValueKind.Null)
                return items.AsReadOnly();
            if (next.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(cursor = next.GetString()) || !cursors.Add(cursor))
                throw new CodexProtocolException("Invalid or repeated MCP resource cursor.");
        }
        throw new CodexProtocolException("MCP resource pagination limit exceeded.");
    }
}
