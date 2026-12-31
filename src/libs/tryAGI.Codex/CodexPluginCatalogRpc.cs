using System.Globalization;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Authorized snapshot for one connection. The revision changes with visibility, data or ordering.</summary>
public sealed record CodexPluginCatalogSnapshot(IReadOnlyList<CodexCatalogPlugin> Plugins,
    IReadOnlyList<JsonElement> MarketplaceLoadErrors, IReadOnlyList<string> FeaturedPluginIds, long Revision);

/// <summary>Read-only plugin methods. Supply Routes to the native dispatcher. No installation,
/// credential access or connector initialization is performed by this adapter.</summary>
public sealed class CodexPluginCatalogRpc
{
    private readonly Func<IReadOnlyList<string>, bool, CancellationToken, ValueTask<CodexPluginCatalogSnapshot>> discover;
    private readonly Func<CodexPluginCatalogSnapshot, bool> current;
    private static readonly CodexAppServerContractsJson Wire = CodexAppServerContractsJson.Default;
    private static readonly CodexCatalogJson Catalog = CodexCatalogJson.Default;

    /// <summary>Bind to an authorized catalog provider. It must resolve all requested paths against
    /// connection grants. An empty directory list selects the session defaults.</summary>
    public CodexPluginCatalogRpc(
        Func<IReadOnlyList<string>, bool, CancellationToken, ValueTask<CodexPluginCatalogSnapshot>> discover,
        Func<CodexPluginCatalogSnapshot, bool> current)
    {
        this.discover = discover ?? throw new ArgumentNullException(nameof(discover));
        this.current = current ?? throw new ArgumentNullException(nameof(current));
        Routes = new CodexNativeRpcRoute[]
        {
            new("plugin/list", (p, ct) => ListAsync(p, false, ct)),
            new("plugin/installed", (p, ct) => ListAsync(p, true, ct)),
            new("plugin/read", ReadAsync),
            new("plugin/search", SearchAsync),
        };
    }

    /// <summary>Connection routes.</summary>
    public IReadOnlyList<CodexNativeRpcRoute> Routes { get; }

    private ValueTask<CodexPluginCatalogSnapshot> LoadAsync(IReadOnlyList<string>? cwds, bool refresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (cwds?.Any(string.IsNullOrWhiteSpace) == true) throw CodexInventoryParams.Invalid();
        return discover(cwds ?? Array.Empty<string>(), refresh, ct);
    }

    private JsonElement Return(CodexPluginCatalogSnapshot snapshot, JsonElement result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!current(snapshot)) throw new CodexThreadRpcException(-32600, "Plugin catalog changed.");
        return result;
    }

    private async Task<JsonElement> ListAsync(JsonElement? value, bool installed, CancellationToken ct)
    {
        var list = installed ? null : CodexInventoryParams.Read(value, Wire.CodexAppServerPluginListParams);
        var local = installed ? CodexInventoryParams.Read(value, Wire.CodexAppServerPluginInstalledParams) : null;
        var kinds = list?.MarketplaceKinds;
        if (kinds?.Any(k => k is not ("local" or "vertical" or "workspace-directory" or "shared-with-me" or "created-by-me-remote")) == true)
            throw CodexInventoryParams.Invalid();
        var snapshot = await LoadAsync(list?.Cwds ?? local?.Cwds, list?.ForceRefetch == true, ct).ConfigureAwait(false);
        var visible = snapshot.Plugins.Where(x => (kinds is null || kinds.Contains(x.MarketplaceKind))
            && (!installed || x.Detail.Summary.Installed || x.MarketplaceKind == "local"
                && local?.InstallSuggestionPluginNames?.Contains(x.Detail.Summary.Name) == true)).ToArray();
        var markets = visible.GroupBy(x => (x.Detail.MarketplaceName, x.Detail.MarketplacePath))
            .Select(g => JsonSerializer.SerializeToElement(new CatalogMarket(g.Key.MarketplaceName, g.Key.MarketplacePath,
                null, g.Select(x => x.Detail.Summary).ToArray()), Catalog.CatalogMarket)).ToArray();
        if (installed)
            return Return(snapshot, JsonSerializer.SerializeToElement(new CodexAppServerPluginInstalledResponse
            {
                Marketplaces = markets, MarketplaceLoadErrors = snapshot.MarketplaceLoadErrors,
            }, Wire.CodexAppServerPluginInstalledResponse), ct);
        var ids = visible.Select(x => x.Detail.Summary.Id).ToHashSet(StringComparer.Ordinal);
        return Return(snapshot, JsonSerializer.SerializeToElement(new CodexAppServerPluginListResponse
        {
            Marketplaces = markets, MarketplaceLoadErrors = snapshot.MarketplaceLoadErrors,
            FeaturedPluginIds = snapshot.FeaturedPluginIds.Where(ids.Contains).ToArray(),
        }, Wire.CodexAppServerPluginListResponse), ct);
    }

    private async Task<JsonElement> ReadAsync(JsonElement? value, CancellationToken ct)
    {
        var args = CodexInventoryParams.Read(value, Wire.CodexAppServerPluginReadParams);
        if (string.IsNullOrWhiteSpace(args.PluginName) || (args.MarketplacePath is null) == (args.RemoteMarketplaceName is null)
            || string.IsNullOrWhiteSpace(args.MarketplacePath ?? args.RemoteMarketplaceName))
            throw CodexInventoryParams.Invalid();
        var snapshot = await LoadAsync(null, false, ct).ConfigureAwait(false);
        var matches = snapshot.Plugins.Where(x => x.Detail.Summary.Name == args.PluginName &&
            (args.MarketplacePath is { } path ? x.Detail.MarketplacePath == path :
                x.Detail.MarketplacePath is null && x.Detail.MarketplaceName == args.RemoteMarketplaceName)).Take(2).ToArray();
        if (matches.Length != 1) throw CodexInventoryParams.Invalid();
        var detail = matches[0].Detail;
        if (!matches[0].Active) detail = detail with { OnboardingSkill = null };
        return Return(snapshot, JsonSerializer.SerializeToElement(new CodexAppServerPluginReadResponse
        {
            Plugin = JsonSerializer.SerializeToElement(detail, Catalog.CodexCatalogPluginDetail),
        }, Wire.CodexAppServerPluginReadResponse), ct);
    }

    private async Task<JsonElement> SearchAsync(JsonElement? value, CancellationToken ct)
    {
        var args = CodexInventoryParams.Read(value, Wire.CodexAppServerPluginSearchParams);
        if (args.SearchTerm is null || args.Scope is not (null or "global" or "workspace" or "personal")
            || args.Limit == 0) throw CodexInventoryParams.Invalid();
        var snapshot = await LoadAsync(args.Cwds, false, ct).ConfigureAwait(false);
        var start = 0;
        var prefix = snapshot.Revision.ToString(CultureInfo.InvariantCulture) + ":";
        if (args.Cursor is { } cursor && (!cursor.StartsWith(prefix, StringComparison.Ordinal)
            || !int.TryParse(cursor.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out start)))
            throw CodexInventoryParams.Invalid();
        var term = args.SearchTerm.Trim();
        bool Contains(string? field) => field?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
        var hits = snapshot.Plugins.Where(x => args.Scope is null or "global" || x.Scope == args.Scope)
            .Select(x => x.Detail)
            .Where(d => Contains(d.Summary.Name) || Contains(d.Description) || d.Summary.Keywords.Any(Contains))
            .OrderByDescending(d => string.Equals(d.Summary.Name, term, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(d => d.Summary.Name.StartsWith(term, StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.Summary.Id, StringComparer.Ordinal).ToArray();
        if (start > hits.Length) throw CodexInventoryParams.Invalid();
        var data = hits.Skip(start).Take((int)Math.Min(args.Limit ?? 50u, 100u))
            .Select(d => JsonSerializer.SerializeToElement(new CatalogSearchHit(d.Summary, d.MarketplaceName,
                d.MarketplacePath), Catalog.CatalogSearchHit)).ToArray();
        var next = start + data.Length;
        return Return(snapshot, JsonSerializer.SerializeToElement(new CodexAppServerPluginSearchResponse
        {
            Data = data, NextCursor = next < hits.Length ? prefix + next.ToString(CultureInfo.InvariantCulture) : null,
        }, Wire.CodexAppServerPluginSearchResponse), ct);
    }
}
