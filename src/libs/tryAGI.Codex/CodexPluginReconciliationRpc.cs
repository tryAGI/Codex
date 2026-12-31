using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Committed bundle state, excluding mutable description and catalog metadata.</summary>
public sealed record CodexInstalledPlugin(string Id, string BundleRevision, bool Enabled,
    bool HasMcps, bool HasApps, bool HasHooks, bool HasSkills);

/// <summary>Host observation of one authorized refresh. Previous and current are the installed
/// records immediately before and after this pass. Removed entries must survive cleanup failures.</summary>
public sealed record CodexPluginRefresh(IReadOnlyList<CodexInstalledPlugin> Previous,
    IReadOnlyList<CodexInstalledPlugin> Current, IReadOnlyList<string> FailedRemotePluginIds,
    IReadOnlyList<string> FailedMaterializationRemotePluginIds);

internal sealed record ChangedPlugin(string Id, bool HasMcps, bool HasApps, bool HasHooks, bool HasSkills);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ChangedPlugin))]
internal partial class CodexPluginRefreshJson : JsonSerializerContext { }

/// <summary>Scoped plugin reconciliation and remote skill preview. Only the explicit reconcile
/// route invokes the host refresh. A remote skill preview never executes or installs its contents.</summary>
public sealed class CodexPluginReconciliationRpc
{
    private readonly Func<string?, CancellationToken, Task<CodexPluginRefresh>>? refresh;
    private readonly Func<CodexAppServerPluginSkillReadParams, CancellationToken, Task<string?>>? preview;
    private readonly SemaphoreSlim gate = new(1, 1);
    private static readonly CodexAppServerContractsJson Wire = CodexAppServerContractsJson.Default;

    /// <summary>Bind callbacks that authorize the account, exact remote identity and workspace
    /// at use time. The refresh provider owns cross-connection serialization and publication.</summary>
    public CodexPluginReconciliationRpc(Func<string?, CancellationToken, Task<CodexPluginRefresh>>? refresh = null,
        Func<CodexAppServerPluginSkillReadParams, CancellationToken, Task<string?>>? preview = null)
    {
        this.refresh = refresh;
        this.preview = preview;
        var routes = new List<CodexNativeRpcRoute>();
        if (refresh is not null) routes.Add(new("plugin/reconcile", ReconcileAsync));
        if (preview is not null) routes.Add(new("plugin/skill/read", ReadAsync));
        Routes = routes.AsReadOnly();
    }

    /// <summary>Only configured methods are exposed.</summary>
    public IReadOnlyList<CodexNativeRpcRoute> Routes { get; }

    private static bool Name(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 512 && value is not ("." or "..") && !value.Any(char.IsControl) &&
        value.IndexOfAny(['/', '\\']) < 0;

    private async Task<JsonElement> ReadAsync(JsonElement? value, CancellationToken ct)
    {
        var args = CodexInventoryParams.Read(value, Wire.CodexAppServerPluginSkillReadParams);
        if (!Name(args.RemoteMarketplaceName) || !Name(args.RemotePluginId) || !Name(args.SkillName))
            throw CodexInventoryParams.Invalid();
        ct.ThrowIfCancellationRequested();
        var text = await (preview ?? throw new InvalidOperationException())(args, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (text is not null && Encoding.UTF8.GetByteCount(text) > 1048576)
            throw new CodexThreadRpcException(-32000, "Remote skill exceeds the preview limit.");
        return JsonSerializer.SerializeToElement(new CodexAppServerPluginSkillReadResponse { Contents = text },
            Wire.CodexAppServerPluginSkillReadResponse);
    }

    private async Task<JsonElement> ReconcileAsync(JsonElement? value, CancellationToken ct)
    {
        var args = CodexInventoryParams.Read(value, Wire.CodexAppServerPluginReconcileParams);
        if (args.Reason is { } reason && (reason.Length > 1024 || reason.Any(char.IsControl)))
            throw CodexInventoryParams.Invalid();
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pass = await (refresh ?? throw new InvalidOperationException())(args.Reason, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var before = pass.Previous.ToDictionary(x => x.Id, StringComparer.Ordinal);
            var after = pass.Current.ToDictionary(x => x.Id, StringComparer.Ordinal);
            var changes = new List<JsonElement>();
            foreach (var id in before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                before.TryGetValue(id, out var old);
                after.TryGetValue(id, out var next);
                if (old is not null && next is not null && old.BundleRevision == next.BundleRevision && old.Enabled == next.Enabled)
                    continue;
                var change = new ChangedPlugin(id, old?.HasMcps == true || next?.HasMcps == true,
                    old?.HasApps == true || next?.HasApps == true, old?.HasHooks == true || next?.HasHooks == true,
                    old?.HasSkills == true || next?.HasSkills == true);
                changes.Add(JsonSerializer.SerializeToElement(change, CodexPluginRefreshJson.Default.ChangedPlugin));
            }
            return JsonSerializer.SerializeToElement(new CodexAppServerPluginReconcileResponse
            {
                ChangedPlugins = changes,
                FailedRemotePluginIds = pass.FailedRemotePluginIds.Distinct(StringComparer.Ordinal).ToArray(),
                FailedMaterializationRemotePluginIds = pass.FailedMaterializationRemotePluginIds.Distinct(StringComparer.Ordinal).ToArray(),
            }, Wire.CodexAppServerPluginReconcileResponse);
        }
        finally { gate.Release(); }
    }
}
