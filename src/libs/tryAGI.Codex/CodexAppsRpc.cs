using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Public, display-only connector tool metadata. No input schema or credentials.</summary>
public sealed record CodexConnectorToolSummary(string Name, string Description, bool IsEnabled,
    bool IsReadOnly, string? Title = null, string? DisabledReason = null);

/// <summary>Discovery metadata visible to the authorized thread. No connection or installation effect.</summary>
public sealed record CodexConnectorInfo(string Id, string Name, bool IsAccessible, bool IsEnabled,
    IReadOnlyList<string> PluginDisplayNames, string? Description = null, string? LogoUrl = null,
    string? LogoUrlDark = null, string? DistributionChannel = null, string? InstallUrl = null,
    IReadOnlyDictionary<string, string>? IconAssets = null, IReadOnlyDictionary<string, string>? IconDarkAssets = null,
    JsonElement? Branding = null, JsonElement? AppMetadata = null, IReadOnlyDictionary<string, string>? Labels = null);

/// <summary>Effective connection state is separate from the public catalog.</summary>
public sealed record CodexConnectorEntry(CodexConnectorInfo Info, bool Installed, bool Callable,
    string? RuntimeName = null, IReadOnlyList<CodexConnectorToolSummary>? Tools = null);

/// <summary>Immutable connection snapshot. Revision changes with permissions, configuration or catalog order.</summary>
public sealed record CodexConnectorSnapshot(string? ThreadId, long Revision, IReadOnlyList<CodexConnectorEntry> Entries);

internal sealed record InstalledConnector(string Id, string? RuntimeName, bool Enabled, bool Callable);
internal sealed record ConnectorDescription(string Id, string Name, string? Description, string? IconUrl,
    string? IconUrlDark, string? DistributionChannel, string? InstallUrl, IReadOnlyList<string> PluginDisplayNames,
    IReadOnlyList<CodexConnectorToolSummary>? ToolSummaries);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InstalledConnector))]
[JsonSerializable(typeof(ConnectorDescription))]
[JsonSerializable(typeof(CodexConnectorInfo))]
internal partial class CodexConnectorJson : JsonSerializerContext { }

/// <summary>Read-only App Server connector routes. The resolver authorizes the optional loaded
/// thread, applies account policy and filters metadata before returning the requested snapshot.</summary>
public sealed class CodexAppsRpc
{
    private readonly Func<string?, bool, bool, CancellationToken, ValueTask<CodexConnectorSnapshot>> resolve;
    private readonly Func<CodexConnectorSnapshot, bool> current;
    private static readonly CodexAppServerContractsJson Wire = CodexAppServerContractsJson.Default;
    private static readonly CodexConnectorJson Json = CodexConnectorJson.Default;

    /// <summary>Bind a resolver receiving thread ID, installed-only, refresh and cancellation.</summary>
    public CodexAppsRpc(Func<string?, bool, bool, CancellationToken, ValueTask<CodexConnectorSnapshot>> resolve,
        Func<CodexConnectorSnapshot, bool> current)
    {
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.current = current ?? throw new ArgumentNullException(nameof(current));
        Routes = new CodexNativeRpcRoute[] { new("app/list", ListAsync), new("app/installed", InstalledAsync), new("app/read", ReadAsync) };
    }

    /// <summary>Register with the connection dispatcher.</summary>
    public IReadOnlyList<CodexNativeRpcRoute> Routes { get; }

    private async ValueTask<CodexConnectorSnapshot> LoadAsync(string? thread, bool installed, bool refresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (thread is not null && string.IsNullOrWhiteSpace(thread)) throw CodexInventoryParams.Invalid();
        var snapshot = await resolve(thread, installed, refresh, ct).ConfigureAwait(false);
        if (snapshot.ThreadId != thread || snapshot.Revision < 0 || !current(snapshot)) throw Changed();
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in snapshot.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Info.Id) || !identifiers.Add(entry.Info.Id))
                throw new CodexThreadRpcException(-32603, "Ambiguous connector inventory.");
        }
        return snapshot;
    }

    private static CodexThreadRpcException Changed() => new(-32000, "Connector snapshot unavailable.");
    private JsonElement Return(CodexConnectorSnapshot snapshot, JsonElement data, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!current(snapshot)) throw Changed();
        return data;
    }

    private async Task<JsonElement> InstalledAsync(JsonElement? value, CancellationToken ct)
    {
        var args = CodexInventoryParams.Read(value, Wire.CodexAppServerAppsInstalledParams);
        var snapshot = await LoadAsync(args.ThreadId, true, args.ForceRefresh == true, ct).ConfigureAwait(false);
        var apps = snapshot.Entries.Where(x => x.Installed).Select(x =>
            JsonSerializer.SerializeToElement(new InstalledConnector(x.Info.Id, x.RuntimeName, x.Info.IsEnabled,
                x.Callable && x.Info.IsEnabled && x.Info.IsAccessible), Json.InstalledConnector)).ToArray();
        return Return(snapshot, JsonSerializer.SerializeToElement(new CodexAppServerAppsInstalledResponse { Apps = apps },
            Wire.CodexAppServerAppsInstalledResponse), ct);
    }

    private async Task<JsonElement> ReadAsync(JsonElement? value, CancellationToken ct)
    {
        var args = CodexInventoryParams.Read(value, Wire.CodexAppServerAppsReadParams);
        if (args.AppIds is null || args.AppIds.Count > 100 || args.AppIds.Any(string.IsNullOrWhiteSpace))
            throw CodexInventoryParams.Invalid();
        var snapshot = await LoadAsync(args.ThreadId, false, false, ct).ConfigureAwait(false);
        var entries = snapshot.Entries.ToDictionary(x => x.Info.Id, StringComparer.Ordinal);
        var apps = new List<JsonElement>();
        var missing = new List<string>();
        foreach (var id in args.AppIds.Distinct(StringComparer.Ordinal))
        {
            if (!entries.TryGetValue(id, out var entry)) { missing.Add(id); continue; }
            var info = entry.Info;
            apps.Add(JsonSerializer.SerializeToElement(new ConnectorDescription(id, info.Name, info.Description,
                info.LogoUrl, info.LogoUrlDark, info.DistributionChannel, info.InstallUrl, info.PluginDisplayNames,
                args.IncludeTools == true ? entry.Tools : null), Json.ConnectorDescription));
        }
        return Return(snapshot, JsonSerializer.SerializeToElement(new CodexAppServerAppsReadResponse
        {
            Apps = apps, MissingAppIds = missing,
        }, Wire.CodexAppServerAppsReadResponse), ct);
    }

    private async Task<JsonElement> ListAsync(JsonElement? value, CancellationToken ct)
    {
        var args = CodexInventoryParams.Read(value, Wire.CodexAppServerAppsListParams);
        if (args.Limit == 0) throw CodexInventoryParams.Invalid();
        var snapshot = await LoadAsync(args.ThreadId, false, args.ForceRefetch == true, ct).ConfigureAwait(false);
        var prefix = snapshot.Revision.ToString(CultureInfo.InvariantCulture) + ":";
        var offset = 0;
        if (args.Cursor is { } cursor && (!cursor.StartsWith(prefix, StringComparison.Ordinal) ||
            !int.TryParse(cursor.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out offset) ||
            offset > snapshot.Entries.Count)) throw CodexInventoryParams.Invalid();
        var data = snapshot.Entries.Skip(offset).Take((int)Math.Min(args.Limit ?? 100u, 1000u))
            .Select(x => JsonSerializer.SerializeToElement(x.Info, Json.CodexConnectorInfo)).ToArray();
        var next = offset + data.Length;
        return Return(snapshot, JsonSerializer.SerializeToElement(new CodexAppServerAppsListResponse
        {
            Data = data,
            NextCursor = next < snapshot.Entries.Count ? prefix + next.ToString(CultureInfo.InvariantCulture) : null,
        }, Wire.CodexAppServerAppsListResponse), ct);
    }

    /// <summary>Publish a fresh authorized catalog on host invalidation. Never start an installation.</summary>
    public async Task PublishUpdateAsync(string? threadId, Func<string, JsonElement, CancellationToken, Task> publish,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publish);
        var snapshot = await LoadAsync(threadId, false, false, cancellationToken).ConfigureAwait(false);
        var payload = JsonSerializer.SerializeToElement(new CodexAppServerAppListUpdatedNotification
        {
            Data = snapshot.Entries.Select(x => JsonSerializer.SerializeToElement(x.Info, Json.CodexConnectorInfo)).ToArray(),
        }, Wire.CodexAppServerAppListUpdatedNotification);
        await publish("app/list/updated", Return(snapshot, payload, cancellationToken), cancellationToken).ConfigureAwait(false);
    }
}
