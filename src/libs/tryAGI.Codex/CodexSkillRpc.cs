using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Host-resolved discovery authority. Supply a separate catalog per resolved working
/// directory and invalidate it when access changes. No caller-provided path grants access.</summary>
public sealed record CodexSkillListingScope(CodexSkillCatalog Catalog, CodexSkillDiscoveryContext Context,
    IReadOnlyList<CodexSkillRoot> Roots, IReadOnlyCollection<CodexSkillPath> DisabledPaths,
    bool ConfigToolsEnabled = false);

/// <summary>Native skills/list for one account and connection. The resolver authorizes every
/// requested cwd, including relative paths, and refreshes plugin roots on forceReload.
/// The host must check grants at load time and fence final transport delivery against revocation.</summary>
public sealed class CodexSkillRpc
{
    private readonly CodexSkillDiscoveryContext session;
    private readonly Func<string, bool, CancellationToken, Task<CodexSkillListingScope>> resolve;
    private readonly Func<CodexSkillLoadRequest, CancellationToken, Task<CodexSkillRootInventory>> load;
    private readonly Func<CodexSkillDiscoveryContext, bool> isCurrent;

    /// <summary>Bind to a trusted host session. The current-authority check includes the resolved
    /// directory, filesystem grants, configuration revision and session identity.</summary>
    public CodexSkillRpc(CodexSkillDiscoveryContext session,
        Func<string, bool, CancellationToken, Task<CodexSkillListingScope>> resolve,
        Func<CodexSkillLoadRequest, CancellationToken, Task<CodexSkillRootInventory>> load,
        Func<CodexSkillDiscoveryContext, bool> isCurrent)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.load = load ?? throw new ArgumentNullException(nameof(load));
        this.isCurrent = isCurrent ?? throw new ArgumentNullException(nameof(isCurrent));
    }

    /// <summary>Whether this read-only facade handles the method.</summary>
    public static bool Handles(string method) => method == "skills/list";

    /// <summary>List metadata in requested directory order. Does not read or invoke skill instructions.</summary>
    public async Task<JsonElement> InvokeAsync(string method, JsonElement? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (!Handles(method)) throw new CodexThreadRpcException(-32601, "Unsupported skill RPC.");
        cancellationToken.ThrowIfCancellationRequested();
        var cwds = new List<string>();
        var reload = false;
        if (parameters is { ValueKind: not JsonValueKind.Null } input)
        {
            if (input.ValueKind != JsonValueKind.Object) throw Invalid();
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in input.EnumerateObject())
            {
                if (!fields.Add(field.Name)) throw Invalid();
                if (field.Name == "forceReload" && field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    reload = field.Value.GetBoolean();
                else if (field.Name == "cwds" && field.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in field.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } cwd ||
                            cwd.Contains('\0')) throw Invalid();
                        cwds.Add(cwd);
                    }
                }
                else throw Invalid();
            }
        }
        if (cwds.Count == 0) cwds.Add(session.WorkingDirectory);

        var entries = new List<SkillListEntry>();
        var used = new Dictionary<CodexSkillCatalog, CodexSkillSnapshot>();
        foreach (var cwd in cwds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CodexSkillListingScope scope;
            try
            {
                scope = await resolve(cwd, reload, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                entries.Add(new(cwd, [], [new(cwd, "Skill configuration unavailable for this directory.")]));
                continue;
            }
            Check(scope.Context);
            if (reload && !used.ContainsKey(scope.Catalog)) scope.Catalog.Invalidate();
            var snapshot = await scope.Catalog.DiscoverAsync(scope.Context, scope.Roots, scope.DisabledPaths,
                load, cancellationToken).ConfigureAwait(false);
            if (used.TryGetValue(scope.Catalog, out var previous) && !ReferenceEquals(previous, snapshot))
                throw new UnauthorizedAccessException("Skill snapshot changed during listing.");
            used[scope.Catalog] = snapshot;
            var skills = snapshot.Entries.Where(entry => scope.ConfigToolsEnabled ||
                entry.Root.Scope != CodexSkillScope.System || entry.Document.Name != "match-settings-to-the-task")
                .Select(entry => Project(entry, snapshot.IsEnabled(entry))).ToArray();
            entries.Add(new(cwd, skills, snapshot.Errors.Select(e => new SkillListError(e.Source.Path, e.Message)).ToArray()));
        }

        var result = JsonSerializer.SerializeToElement(new SkillListResult(entries.ToArray()), SkillListJson.Default.SkillListResult);
        foreach (var (catalog, snapshot) in used)
        {
            Check(snapshot.Context);
            if (!catalog.IsCurrent(snapshot)) throw new UnauthorizedAccessException("Skill listing expired.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private void Check(CodexSkillDiscoveryContext context)
    {
        if (context.AccountId != session.AccountId || context.ConnectionId != session.ConnectionId ||
            context.ThreadId != session.ThreadId || context.EnvironmentId != session.EnvironmentId || !isCurrent(context))
            throw new UnauthorizedAccessException("Skill discovery authority unavailable.");
    }

    private static CodexThreadRpcException Invalid() => new(-32602, "Invalid skills/list parameters.");

    private static SkillListItem Project(CodexSkillEntry entry, bool enabled)
    {
        var doc = entry.Document;
        var metadata = doc.Metadata is { ValueKind: JsonValueKind.Object } raw
            ? raw.Deserialize(SkillListJson.Default.SkillListMetadata) : null;
        return new(doc.Name, doc.Description, doc.CanonicalPath, entry.Root.Scope.ToString().ToLowerInvariant(),
            enabled, entry.Root.PluginId, doc.ShortDescription, metadata?.Interface, metadata?.Dependencies);
    }
}

internal sealed record SkillListResult(SkillListEntry[] Data);
internal sealed record SkillListEntry(string Cwd, SkillListItem[] Skills, SkillListError[] Errors);
internal sealed record SkillListError(string Path, string Message);
internal sealed record SkillListItem(string Name, string Description, string Path, string Scope, bool Enabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? PluginId,
    string? ShortDescription, SkillListInterface? Interface, SkillListDependencies? Dependencies);
internal sealed record SkillListMetadata(SkillListInterface? Interface, SkillListDependencies? Dependencies);
internal sealed record SkillListInterface(string? DisplayName, string? ShortDescription, string? IconSmall,
    string? IconLarge, string? BrandColor, string? DefaultPrompt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? IconSmallUrl => null;
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? IconLargeUrl => null;
}
internal sealed record SkillListDependencies([property: JsonRequired] SkillListDependency[] Tools);
internal sealed record SkillListDependency([property: JsonRequired] string Type, [property: JsonRequired] string Value,
    string? Description, string? Transport, string? Command, string? Url);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(SkillListResult))]
[JsonSerializable(typeof(SkillListMetadata))]
internal partial class SkillListJson : JsonSerializerContext;
