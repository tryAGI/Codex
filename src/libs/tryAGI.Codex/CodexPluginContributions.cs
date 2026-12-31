using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Public plugin metadata. Source is the public tagged source descriptor, never a raw manifest.</summary>
public sealed record CodexCatalogPluginSummary(string Id, string Name, JsonElement Source, bool Installed,
    bool Enabled, string InstallPolicy, string AuthPolicy, string Availability, IReadOnlyList<string> Keywords,
    string? RemotePluginId = null, string? Version = null, string? LocalVersion = null, long? InstalledAt = null,
    JsonElement? Interface = null, JsonElement? ShareContext = null, string? InstallPolicySource = null,
    bool? MustShowInstallationInterstitial = null, string? DisabledReason = null, IReadOnlyList<string>? EligiblePlanTypes = null);

/// <summary>Public detail. Host supplies only summaries visible to this account and workspace.</summary>
public sealed record CodexCatalogPluginDetail(string MarketplaceName, string? MarketplacePath,
    CodexCatalogPluginSummary Summary, string? Description, IReadOnlyList<JsonElement> Skills,
    IReadOnlyList<JsonElement> Hooks, IReadOnlyList<JsonElement> Apps, IReadOnlyList<JsonElement> AppTemplates,
    IReadOnlyList<string> McpServers, JsonElement? OnboardingSkill = null, string? ShareUrl = null,
    IReadOnlyList<JsonElement>? ScheduledTasks = null);

/// <summary>One host catalog entry. Loading and configuration are independent of installation.</summary>
public sealed record CodexCatalogPlugin(CodexCatalogPluginDetail Detail, string MarketplaceKind,
    string Scope, bool Configured, bool Loaded, IReadOnlyList<string> ConnectorIds,
    IReadOnlyList<CodexSkillPath> SkillPaths, string? Instructions = null)
{
    /// <summary>Eligibility for model context. This supplies no execution authority.</summary>
    public bool Active => Configured && Loaded && Detail.Summary is
        { Installed: true, Enabled: true, Availability: "AVAILABLE", DisabledReason: null };

    /// <inheritdoc/>
    public override string ToString() => "Catalog plugin [redacted]";
}

/// <summary>Explicit mention context and available resources. Host admission still applies to each use.</summary>
public sealed record CodexPluginContributions(IReadOnlyList<string> PluginIds, IReadOnlyList<string> Instructions,
    IReadOnlyList<CodexSkillPath> Skills, IReadOnlyList<string> McpServers, IReadOnlyList<string> ConnectorIds)
{
    /// <summary>Resolve structured mention targets, never arbitrary text in a model reply.
    /// Match exact configuration IDs in catalog order. Display names never select a plugin.</summary>
    public static CodexPluginContributions Resolve(IEnumerable<CodexCatalogPlugin> catalog,
        IEnumerable<string> mentionTargets)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(mentionTargets);
        var entries = catalog.ToArray();
        var targets = mentionTargets.Select(PluginId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var duplicates = entries.GroupBy(p => p.Detail.Summary.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var selected = entries.Where(p => p.Active && targets.Contains(p.Detail.Summary.Id) &&
            !duplicates.Contains(p.Detail.Summary.Id)).ToArray();
        return new(selected.Select(x => x.Detail.Summary.Id).ToArray(),
            selected.Select(x => x.Instructions).OfType<string>().Where(x => !string.IsNullOrWhiteSpace(x)).ToArray(),
            selected.SelectMany(x => x.SkillPaths).Distinct().ToArray(),
            Unique(selected.SelectMany(x => x.Detail.McpServers)), Unique(selected.SelectMany(x => x.ConnectorIds)));
    }

    internal static string? PluginId(string? path)
    {
        const string prefix = "plugin://";
        if (path is null || !path.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var end = path.IndexOf('?');
        var id = path[prefix.Length..(end < 0 ? path.Length : end)];
        return string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl) ? null : id;
    }

    private static string[] Unique(IEnumerable<string> values) =>
        values.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray();

    /// <inheritdoc/>
    public override string ToString() => "Plugin contributions [redacted]";
}

internal sealed record CatalogSearchHit(CodexCatalogPluginSummary Plugin, string MarketplaceName, string? MarketplacePath);
internal sealed record CatalogMarket(string Name, string? Path, JsonElement? Interface, CodexCatalogPluginSummary[] Plugins);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CatalogMarket))]
[JsonSerializable(typeof(CatalogSearchHit))]
[JsonSerializable(typeof(CodexCatalogPluginDetail))]
internal partial class CodexCatalogJson : JsonSerializerContext { }
