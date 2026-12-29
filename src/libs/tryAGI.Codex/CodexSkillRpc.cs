using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Host-resolved discovery authority. Supply a separate catalog per resolved working
/// directory and invalidate it when access changes. No caller-provided path grants access.</summary>
public sealed record CodexSkillListingScope(CodexSkillCatalog Catalog, CodexSkillDiscoveryContext Context,
    IReadOnlyList<CodexSkillRoot> Roots, IReadOnlyCollection<CodexSkillPath> DisabledPaths,
    bool ConfigToolsEnabled = false);

/// <summary>Ordered host-authorized candidates. Layers run from highest priority to lowest.
/// Repository ancestry runs from the verified project marker down to the working directory.
/// Without a marker only the final (cwd) candidate is eligible. Paths are opaque to this SDK.</summary>
public sealed record CodexSkillRootPlan(IReadOnlyList<CodexSkillRoot> Layers,
    IReadOnlyList<CodexSkillRoot> Plugins, IReadOnlyList<CodexSkillPath> Extra,
    IReadOnlyList<CodexSkillPath> RepositoryAncestry, bool HasProjectMarker, bool RepositoryEnabled)
{
    /// <summary>Select roots in Rust discovery order, retaining the first grant per filesystem path.</summary>
    public IReadOnlyList<CodexSkillRoot> SelectRoots()
    {
        var roots = new List<CodexSkillRoot>();
        var seen = new HashSet<CodexSkillPath>();
        void Add(CodexSkillRoot root)
        {
            if (root.Enabled && seen.Add(root.Identity)) roots.Add(root);
        }
        foreach (var layer in Layers)
            if (RepositoryEnabled || layer.Scope != CodexSkillScope.Repo) Add(layer);
        foreach (var plugin in Plugins) Add(plugin);
        foreach (var path in Extra) Add(new(path, CodexSkillScope.User));
        if (RepositoryEnabled && RepositoryAncestry.Count != 0)
        {
            var start = HasProjectMarker ? 0 : RepositoryAncestry.Count - 1;
            for (var i = start; i < RepositoryAncestry.Count; i++)
                Add(new(RepositoryAncestry[i], CodexSkillScope.Repo));
        }
        return roots.AsReadOnly();
    }
}

/// <summary>Bounded pool for a host session. Pass a fresh authorized plan on every lookup.
/// Eviction invalidates outstanding snapshots. Call Invalidate on revocation or filesystem changes.</summary>
public sealed class CodexSkillCatalogPool
{
    private readonly int capacity;
    private readonly Lock gate = new();
    private readonly LinkedList<(CodexSkillDiscoveryContext Context, CodexSkillCatalog Catalog)> entries = new();

    /// <summary>Set the maximum number of simultaneously cached directory authorities.</summary>
    public CodexSkillCatalogPool(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.capacity = capacity;
    }

    /// <summary>Reuse an exact directory authority or invalidate its previous grant before replacement.</summary>
    public CodexSkillListingScope Bind(CodexSkillDiscoveryContext context, CodexSkillRootPlan plan,
        IReadOnlyCollection<CodexSkillPath> disabledPaths, bool configToolsEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(disabledPaths);
        var roots = plan.SelectRoots();
        var disabled = disabledPaths.ToArray();
        lock (gate)
        {
            CodexSkillCatalog? catalog = null;
            for (var node = entries.First; node is not null; node = node.Next)
            {
                var previous = node.Value.Context;
                if (previous.WorkingDirectory != context.WorkingDirectory) continue;
                entries.Remove(node);
                if (previous == context) catalog = node.Value.Catalog;
                else node.Value.Catalog.Invalidate();
                break;
            }
            if (entries.Count == capacity && entries.Last is { } oldest)
            {
                entries.RemoveLast();
                oldest.Value.Catalog.Invalidate();
            }
            catalog ??= new();
            entries.AddFirst((context, catalog));
            return new(catalog, context, roots, disabled, configToolsEnabled);
        }
    }

    /// <summary>Fence all cached snapshots, including outstanding discovery and instruction reads.</summary>
    public void Invalidate()
    {
        lock (gate)
        {
            foreach (var item in entries) item.Catalog.Invalidate();
            entries.Clear();
        }
    }
}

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
                .OrderBy(entry => entry.Root.Scope switch
                {
                    CodexSkillScope.Repo => 0, CodexSkillScope.User => 1,
                    CodexSkillScope.System => 2, CodexSkillScope.Admin => 3,
                    _ => throw new InvalidOperationException("Unknown skill scope."),
                })
                .ThenBy(entry => entry.Document.Name, StringComparer.Ordinal)
                .ThenBy(entry => entry.Document.CanonicalPath, StringComparer.Ordinal)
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
