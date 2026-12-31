using System.Globalization;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>One exact plugin operation, derived from a trusted scoped inventory.</summary>
public sealed record CodexPluginChange(string Method, long Revision, string PluginId, string? RemotePluginId,
    string? Version, string Marketplace, string? MarketplacePath, string? InstallAttemptId)
{
    /// <inheritdoc/>
    public override string ToString() => $"Plugin operation {Method} [redacted]";
}

/// <summary>Approval for one resolved operation. Content digest must cover the verified bundle,
/// configuration effects, marketplace identity and all install-time dependencies.</summary>
public sealed record CodexPluginPermit(CodexEffectAttempt Attempt, Guid ApprovalId, string ContentSha256);

/// <summary>Host-owned marketplace operations. Neither preparation nor metadata reads may
/// modify configuration, launch a hook, sign in, or connect to a plugin. At dispatch recheck
/// the revision, content digest, effective policy and deadline before any mutation.</summary>
public interface ICodexPluginManager
{
    /// <summary>Get a fresh authoritative session inventory, including installed plugins.</summary>
    ValueTask<CodexPluginCatalogSnapshot> SnapshotAsync(CancellationToken cancellationToken);
    /// <summary>Obtain explicit approval. Recover attempts by trusted operation identity, never model data.</summary>
    ValueTask<CodexPluginPermit> PrepareAsync(CodexPluginChange change, CancellationToken cancellationToken);
    /// <summary>Apply the reviewed change once. Return the public summaries still needing authentication.</summary>
    Task<IReadOnlyList<JsonElement>> ApplyAsync(CodexPluginChange change, CodexPluginPermit permit,
        CodexApprovalRecord consumed, CancellationToken cancellationToken);
}

/// <summary>Opt-in plugin effects for a native connection. Register separately from discovery.</summary>
public sealed class CodexPluginManagementRpc
{
    private readonly ICodexPluginManager manager;
    private readonly CodexApprovalDispatcher approvals;
    private static readonly CodexAppServerContractsJson Wire = CodexAppServerContractsJson.Default;

    /// <summary>Construct the connection's installation and removal routes.</summary>
    public CodexPluginManagementRpc(ICodexPluginManager manager, CodexApprovalDispatcher approvals)
    {
        this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
        this.approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        Routes = new CodexNativeRpcRoute[] { new("plugin/install", InstallAsync), new("plugin/uninstall", UninstallAsync) };
    }

    /// <summary>Register only when native plugin management is enabled.</summary>
    public IReadOnlyList<CodexNativeRpcRoute> Routes { get; }

    /// <summary>Bind exact immutable plugin, bundle, attempt, marketplace and policy before review.</summary>
    public static CodexApprovalAction Action(CodexPluginChange change, CodexEffectAttempt attempt, string contentSha256)
    {
        if (change.Method is not ("plugin/install" or "plugin/uninstall") ||
            contentSha256 is not { Length: 64 } || !contentSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Invalid plugin action.");
        return CodexApprovedEffects.Bind(attempt, CodexApprovalKind.Tool, change.Method,
            [change.Revision.ToString(CultureInfo.InvariantCulture), change.PluginId, change.RemotePluginId,
                change.Version, change.Marketplace, change.MarketplacePath, change.InstallAttemptId, contentSha256]);
    }

    private static CodexCatalogPlugin Unique(IEnumerable<CodexCatalogPlugin> candidates)
    {
        var entries = candidates.Take(2).ToArray();
        if (entries.Length != 1) throw new CodexThreadRpcException(-32602, "Unknown or ambiguous plugin.");
        return entries[0];
    }

    private async Task<JsonElement> InstallAsync(JsonElement? value, CancellationToken ct)
    {
        var args = CodexInventoryParams.Read(value, Wire.CodexAppServerPluginInstallParams);
        if (string.IsNullOrWhiteSpace(args.PluginName) || (args.MarketplacePath is null) == (args.RemoteMarketplaceName is null)
            || string.IsNullOrWhiteSpace(args.MarketplacePath ?? args.RemoteMarketplaceName)
            || args.InstallAttemptId is { } attempt && (string.IsNullOrWhiteSpace(attempt) || attempt.Length > 512 || attempt.Any(char.IsControl)))
            throw CodexInventoryParams.Invalid();
        var before = await manager.SnapshotAsync(ct).ConfigureAwait(false);
        var plugin = Unique(before.Plugins.Where(x => x.Detail.Summary.Name == args.PluginName &&
            (args.MarketplacePath is { } path ? x.Detail.MarketplacePath == path :
                x.Detail.MarketplacePath is null && x.Detail.MarketplaceName == args.RemoteMarketplaceName)));
        var summary = plugin.Detail.Summary;
        if (summary.Installed || summary.Availability != "AVAILABLE" || summary.DisabledReason is not null ||
            summary.InstallPolicy is not ("AVAILABLE" or "INSTALLED_BY_DEFAULT") ||
            summary.AuthPolicy is not ("ON_INSTALL" or "ON_USE")) throw Denied();
        var apps = await ApplyAsync(before, plugin, true, args.InstallAttemptId, ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(new CodexAppServerPluginInstallResponse
        {
            AuthPolicy = summary.AuthPolicy, AppsNeedingAuth = apps,
        }, Wire.CodexAppServerPluginInstallResponse);
    }

    private async Task<JsonElement> UninstallAsync(JsonElement? value, CancellationToken ct)
    {
        var args = CodexInventoryParams.Read(value, Wire.CodexAppServerPluginUninstallParams);
        if (string.IsNullOrWhiteSpace(args.PluginId)) throw CodexInventoryParams.Invalid();
        var before = await manager.SnapshotAsync(ct).ConfigureAwait(false);
        var plugin = Unique(before.Plugins.Where(x => x.Detail.Summary.Id == args.PluginId));
        if (!plugin.Detail.Summary.Installed) throw Denied();
        await ApplyAsync(before, plugin, false, null, ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(new CodexAppServerPluginUninstallResponse(), Wire.CodexAppServerPluginUninstallResponse);
    }

    private static CodexThreadRpcException Denied() => new(-32000, "Plugin operation unavailable.");

    private async Task<IReadOnlyList<JsonElement>> ApplyAsync(CodexPluginCatalogSnapshot before, CodexCatalogPlugin plugin,
        bool install, string? attemptId, CancellationToken ct)
    {
        var detail = plugin.Detail;
        var summary = detail.Summary;
        bool Matches(CodexCatalogPlugin entry) => entry.Detail.Summary.Id == summary.Id ||
            summary.RemotePluginId is not null && entry.Detail.Summary.RemotePluginId == summary.RemotePluginId;
        if (before.MarketplaceLoadErrors.Count != 0 || before.Plugins.Count(Matches) != 1) throw Denied();
        var change = new CodexPluginChange(install ? "plugin/install" : "plugin/uninstall", before.Revision,
            summary.Id, summary.RemotePluginId, install ? summary.Version : summary.LocalVersion ?? summary.Version,
            detail.MarketplaceName, detail.MarketplacePath, attemptId);
        var permit = await manager.PrepareAsync(change, ct).ConfigureAwait(false);
        if (permit is null || permit.ApprovalId == Guid.Empty) throw Denied();
        var action = Action(change, permit.Attempt, permit.ContentSha256);
        var result = await approvals.DispatchAsync(permit.ApprovalId, action,
            (record, token) => manager.ApplyAsync(change, permit, record, token), ct).ConfigureAwait(false);
        var after = await manager.SnapshotAsync(ct).ConfigureAwait(false);
        var matches = after.Plugins.Where(Matches).Take(2).ToArray();
        if (after.Revision <= before.Revision || after.MarketplaceLoadErrors.Count != 0 || matches.Length > 1 ||
            install && matches.Length == 0 || matches.Length == 1 &&
            (matches[0].Detail.Summary.Installed != install || matches[0].Detail.Summary.Id != summary.Id ||
             matches[0].Detail.Summary.RemotePluginId != summary.RemotePluginId ||
             install && change.Version is not null && (matches[0].Detail.Summary.LocalVersion ?? matches[0].Detail.Summary.Version) != change.Version))
            throw new CodexThreadRpcException(-32010, "Plugin outcome is uncertain. Reconcile without replay.");
        return result.Select(item => item.Clone()).ToArray();
    }
}
