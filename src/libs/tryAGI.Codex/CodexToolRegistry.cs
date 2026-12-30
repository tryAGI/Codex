using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Model-facing visibility of a registered tool; visibility is not execution authorization.</summary>
public enum CodexToolExposure
{
    /// <summary>Registered but not visible to any model surface.</summary>
    Hidden,
    /// <summary>Initially visible and eligible for Code Mode.</summary>
    Direct,
    /// <summary>Searchable and eligible for Code Mode.</summary>
    Deferred,
    /// <summary>Initially visible but not eligible for Code Mode.</summary>
    DirectModelOnly,
    /// <summary>Searchable but not eligible for Code Mode.</summary>
    DeferredModelOnly,
    /// <summary>Eligible only for nested Code Mode calls.</summary>
    CodeModeOnly,
}

/// <summary>Stable namespace and name of a local tool.</summary>
public sealed record CodexToolIdentity
{
    /// <summary>Creates an identity using the same default namespace as agent admission.</summary>
    public CodexToolIdentity(string? toolNamespace, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Tool name is required.", nameof(name));
        if (toolNamespace is not null && toolNamespace.Length > 0 && string.IsNullOrWhiteSpace(toolNamespace))
            throw new ArgumentException("Tool namespace must not be whitespace.", nameof(toolNamespace));
        Namespace = CodexToolCalls.NormalizeNamespace(toolNamespace);
        Name = name;
    }

    /// <summary>Canonical namespace, including functions for flat tools.</summary>
    public string Namespace { get; }
    /// <summary>Exact case-sensitive tool name.</summary>
    public string Name { get; }
}

/// <summary>One function/custom tool definition and its host-selected exposure.</summary>
public sealed record CodexRegisteredTool(
    CodexToolIdentity Identity, JsonElement Definition, CodexToolExposure Exposure,
    string? NamespaceDescription = null, string? SearchText = null);

/// <summary>Immutable catalog of host-registered tools. Searching it never executes a tool,
/// installs a plugin, or grants approval. Pass explicitly selected model specs to CodexAgent;
/// the execution callback remains responsible for authorization.</summary>
public sealed class CodexToolRegistry
{
    /// <summary>Default result limit from the pinned Rust tool_search contract.</summary>
    public const int DefaultSearchLimit = 8;

    private readonly Dictionary<CodexToolIdentity, CodexRegisteredTool> tools = [];

    private readonly Lazy<(CodexRegisteredTool Item, string[] Words)[]> searchIndex;

    private readonly ResolvedToolPrefixes? prefixes;

    /// <summary>Validates and snapshots definitions, rejecting ambiguous identities before exposure.</summary>
    public CodexToolRegistry(IEnumerable<CodexRegisteredTool> registrations)
        : this(registrations, null) { }

    /// <summary>Snapshot host-selected indirect guidance alongside the immutable catalog.
    /// Guidance affects only search headers and flat Code Mode descriptions.</summary>
    public CodexToolRegistry(IEnumerable<CodexRegisteredTool> registrations, CodexIndirectToolPrefixes? guidance)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        foreach (var item in registrations)
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(item.Identity);
            if (!Enum.IsDefined(item.Exposure)) throw new ArgumentException("Unknown tool exposure.", nameof(registrations));
            if (item.Definition.ValueKind != JsonValueKind.Object ||
                CodexRealtimeProtocol.Text(item.Definition, "type") is not ("function" or "custom") ||
                CodexRealtimeProtocol.Text(item.Definition, "name") != item.Identity.Name)
                throw new ArgumentException("Tool definition must match its function/custom identity.", nameof(registrations));
            if (!tools.TryAdd(item.Identity, item with { Definition = item.Definition.Clone() }))
                throw new ArgumentException("Ambiguous duplicate registered tool identity.", nameof(registrations));
        }
        prefixes = guidance is null ? null : new ResolvedToolPrefixes(guidance, tools);
        // Use one immutable corpus for model and nested searches. Visibility
        // affects selection, not term frequencies or average document length.
        searchIndex = new(() => tools.Values.Where(item => IsDeferred(item.Exposure))
            .Select(item => (item, Tokenize(item.SearchText ?? SearchText(item)).ToArray())).ToArray());
    }

    /// <summary>All registrations in host-supplied order, including hidden tools.</summary>
    public IReadOnlyList<CodexRegisteredTool> Registrations => tools.Values.ToArray();

    /// <summary>Builds initial model specs plus deferred tools explicitly selected by the host.
    /// Discovery alone does not add tools to this list.</summary>
    public IReadOnlyList<JsonElement> CreateModelTools(IEnumerable<CodexToolIdentity>? selectedDeferred = null)
    {
        var selected = new HashSet<CodexToolIdentity>();
        foreach (var identity in selectedDeferred ?? [])
        {
            if (!tools.TryGetValue(identity, out var item) || !IsDeferred(item.Exposure))
                throw new ArgumentException("Selected tool is not a registered deferred tool.", nameof(selectedDeferred));
            selected.Add(identity);
        }
        var result = BuildSpecs(tools.Values.Where(item =>
            item.Exposure is CodexToolExposure.Direct or CodexToolExposure.DirectModelOnly ||
            selected.Contains(item.Identity)), search: false);
        // Reuse the exact local-call identity checks enforced by CodexAgent.
        _ = CodexToolCalls.Advertised(result, allowCustom: true);
        return result;
    }

    /// <summary>Ranks deferred entries by deterministic term relevance, excluding model-only
    /// entries when searching for nested Code Mode. Search results are not execution receipts.</summary>
    public IReadOnlyList<CodexRegisteredTool> Search(string query, int limit = DefaultSearchLimit, bool codeMode = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        // bm25 2.3.2 traverses every query index, including repeated tokens.
        var terms = Tokenize(query).GroupBy(term => term, StringComparer.Ordinal)
            .Select(group => (Word: group.Key, Count: group.Count())).ToArray();
        var candidates = searchIndex.Value;
        if (terms.Length == 0 || candidates.Length == 0) return [];
        var averageLength = (float)candidates.Average(x => x.Words.Length);
        if (averageLength == 0) return [];
        var weights = terms.Select(term =>
        {
            var frequency = candidates.Count(x => x.Words.Contains(term.Word, StringComparer.Ordinal));
            return MathF.Log(1f + (candidates.Length - frequency + 0.5f) / (frequency + 0.5f));
        }).ToArray();
        var ranked = candidates.Select(candidate =>
        {
            var score = 0f;
            for (var i = 0; i < terms.Length; i++)
            {
                var frequency = candidate.Words.Count(word => word == terms[i].Word);
                if (frequency == 0) continue;
                var value = frequency * 2.2f /
                    (frequency + 1.2f * (0.25f + 0.75f * (candidate.Words.Length / averageLength)));
                score += weights[i] * value * terms[i].Count;
            }
            return (candidate.Item, Score: score);
        }).Where(x => x.Score > 0 && (!codeMode || x.Item.Exposure == CodexToolExposure.Deferred))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Item.Identity.Namespace, StringComparer.Ordinal)
            .ThenBy(x => x.Item.Identity.Name, StringComparer.Ordinal)
            .Take(limit).Select(x => x.Item);
        return codeMode && prefixes is not null ? ranked.Select(prefixes.Flat).ToArray() : ranked.ToArray();
    }

    /// <summary>Produces Rust-shaped loadable namespace specs with deferred loading and
    /// coalescing, without changing registry visibility or admission.</summary>
    public IReadOnlyList<JsonElement> SearchModelTools(string query, int limit = DefaultSearchLimit) =>
        BuildSpecs(Search(query, limit), search: true);

    /// <summary>Catalog entries eligible for a separately authorized Code Mode adapter.</summary>
    public IReadOnlyList<CodexRegisteredTool> CodeModeTools() => tools.Values.Where(item =>
        item.Exposure is CodexToolExposure.Direct or CodexToolExposure.Deferred or CodexToolExposure.CodeModeOnly)
        .Select(item => prefixes?.Flat(item) ?? item).ToArray();

    private static bool IsDeferred(CodexToolExposure exposure) =>
        exposure is CodexToolExposure.Deferred or CodexToolExposure.DeferredModelOnly;

    // Rust tools/src/tool_search.rs builds text before wrapping top-level tools
    // in "functions". Do not index serialized flags, outputs or grammar bodies.
    internal static string SearchText(CodexRegisteredTool item)
    {
        var parts = new List<string>();
        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) parts.Add(value.Trim());
        }

        void AppendSchema(JsonElement schema)
        {
            if (schema.ValueKind != JsonValueKind.Object) return;
            Add(CodexRealtimeProtocol.Text(schema, "description"));
            if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in properties.EnumerateObject())
                {
                    Add(property.Name);
                    AppendSchema(property.Value);
                }
            }
            if (schema.TryGetProperty("items", out var items)) AppendSchema(items);
            if (schema.TryGetProperty("anyOf", out var variants) && variants.ValueKind == JsonValueKind.Array)
            {
                foreach (var variant in variants.EnumerateArray()) AppendSchema(variant);
            }
        }

        if (item.Identity.Namespace != "functions")
        {
            Add(item.Identity.Namespace);
            Add(item.NamespaceDescription);
        }
        var spec = item.Definition;
        var function = CodexRealtimeProtocol.Text(spec, "type") == "function";
        Add(item.Identity.Name);
        if (function) Add(item.Identity.Name.Replace('_', ' '));
        Add(CodexRealtimeProtocol.Text(spec, "description"));
        if (function)
        {
            if (spec.TryGetProperty("parameters", out var parameters)) AppendSchema(parameters);
        }
        else if (spec.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object)
        {
            Add(CodexRealtimeProtocol.Text(format, "syntax"));
        }
        return string.Join(" ", parts);
    }

    private static IEnumerable<string> Tokenize(string value)
    {
        var start = -1;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i < value.Length && char.IsLetterOrDigit(value[i]))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                yield return value[start..i].ToLowerInvariant();
                start = -1;
            }
        }
    }

    private IReadOnlyList<JsonElement> BuildSpecs(IEnumerable<CodexRegisteredTool> entries, bool search)
    {
        var specs = new List<JsonNode>();
        var namespaces = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var definition = JsonNode.Parse(entry.Definition.GetRawText())!.AsObject();
            if (search)
            {
                definition["defer_loading"] = true;
                definition.Remove("output_schema");
            }
            else
            {
                // The caller explicitly selected this specification for the current turn.
                definition.Remove("defer_loading");
            }
            var name = entry.Identity.Namespace;
            if (!search && name == "functions")
            {
                specs.Add(definition);
                continue;
            }
            if (!namespaces.TryGetValue(name, out var children))
            {
                children = [];
                namespaces.Add(name, children);
                var description = string.IsNullOrWhiteSpace(entry.NamespaceDescription)
                    ? name == "functions" ? "" : $"Tools in the {name} namespace."
                    : entry.NamespaceDescription;
                if (search && prefixes is not null) description = prefixes.Header(name, description);
                specs.Add(new JsonObject
                {
                    ["type"] = "namespace", ["name"] = name, ["description"] = description, ["tools"] = children,
                });
            }
            children.Add((JsonNode)definition);
        }
        return specs.Select(spec =>
        {
            using var document = JsonDocument.Parse(spec.ToJsonString());
            return document.RootElement.Clone();
        }).ToArray();
    }
}
