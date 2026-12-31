using System.Text.Json;

namespace tryAGI.Codex;

public sealed partial class CodexToolRegistry
{
    private sealed record SearchDocument(CodexRegisteredTool[] Members, Dictionary<string, int> Counts, int Length);

    /// <summary>Import a complete deferred namespace without flattening its BM25 document.
    /// Use a separate group identity for each original spec, even for equal namespace names.</summary>
    public static IReadOnlyList<CodexRegisteredTool> DeferredNamespace(JsonElement spec, string group,
        CodexToolExposure exposure = CodexToolExposure.Deferred, string? searchText = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        if (!IsDeferred(exposure)) throw new ArgumentException("Expected deferred exposure.", nameof(exposure));
        if (spec.ValueKind != JsonValueKind.Object || CodexRealtimeProtocol.Text(spec, "type") != "namespace" ||
            CodexRealtimeProtocol.Text(spec, "name") is not { } ns || string.IsNullOrWhiteSpace(ns) ||
            !spec.TryGetProperty("tools", out var members) || members.ValueKind != JsonValueKind.Array ||
            members.GetArrayLength() == 0)
            throw new ArgumentException("Expected a nonempty namespace.", nameof(spec));
        var description = CodexRealtimeProtocol.Text(spec, "description");
        var result = new List<CodexRegisteredTool>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in members.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object ||
                CodexRealtimeProtocol.Text(tool, "type") is not ("function" or "custom") ||
                CodexRealtimeProtocol.Text(tool, "name") is not { } name ||
                string.IsNullOrWhiteSpace(name) || !names.Add(name))
                throw new ArgumentException("Invalid namespace member.", nameof(spec));
            result.Add(new(new(ns, name), tool.Clone(), exposure, description, searchText) { SearchGroup = group });
        }
        return result.AsReadOnly();
    }

    private CodexRegisteredTool[][] GroupDocuments()
    {
        var groups = new Dictionary<string, List<CodexRegisteredTool>>(StringComparer.Ordinal);
        var documents = new List<List<CodexRegisteredTool>>();
        foreach (var item in tools.Values)
        {
            if (item.SearchGroup is not { } key)
            {
                if (IsDeferred(item.Exposure)) documents.Add([item]);
                continue;
            }
            if (string.IsNullOrWhiteSpace(key) || !IsDeferred(item.Exposure))
                throw new ArgumentException("Invalid deferred search group.");
            if (!groups.TryGetValue(key, out var members))
            {
                members = [];
                groups.Add(key, members);
                documents.Add(members);
            }
            else if (members[0].Identity.Namespace != item.Identity.Namespace ||
                members[0].NamespaceDescription != item.NamespaceDescription || members[0].SearchText != item.SearchText)
                throw new ArgumentException("Conflicting namespace search metadata.");
            members.Add(item);
        }
        return documents.Select(members => members.ToArray()).ToArray();
    }

    private static SearchDocument CreateDocument(CodexRegisteredTool[] members)
    {
        var first = members[0];
        var text = first.SearchText ?? (first.SearchGroup is null ? SearchText(first) :
            string.Join(" ", new[] { first.Identity.Namespace, first.NamespaceDescription?.Trim() }
                .Concat(members.Select(item => SearchText(item, false))).Where(s => !string.IsNullOrWhiteSpace(s))));
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var length = 0;
        foreach (var word in Tokenize(text))
        {
            counts[word] = counts.GetValueOrDefault(word) + 1;
            length++;
        }
        return new(members, counts, length);
    }

    /// <summary>Apply the current step's nested visibility before limiting individual tools.
    /// Visibility does not authorize dispatch.</summary>
    public IReadOnlyList<CodexRegisteredTool> SearchNested(string query, Func<CodexToolIdentity, bool> visible,
        int limit = DefaultSearchLimit)
    {
        ArgumentNullException.ThrowIfNull(visible);
        return SearchCore(query, limit, true, visible);
    }

    private IReadOnlyList<CodexRegisteredTool> SearchCore(string query, int limit, bool nested,
        Func<CodexToolIdentity, bool>? visible)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var terms = Tokenize(query).ToArray();
        var corpus = searchIndex.Value;
        if (terms.Length == 0 || corpus.Length == 0) return [];
        var average = (float)corpus.Average(document => document.Length);
        if (average <= 0) return [];
        var weights = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            if (weights.ContainsKey(term)) continue;
            var df = corpus.Count(document => document.Counts.ContainsKey(term));
            weights.Add(term, MathF.Log(1f + (corpus.Length - df + 0.5f) / (df + 0.5f)));
        }
        float Score(SearchDocument document)
        {
            var score = 0f;
            var norm = 1.2f * (0.25f + 0.75f * (document.Length / average));
            foreach (var term in terms)
                if (document.Counts.TryGetValue(term, out var count))
                    score += weights[term] * (count * 2.2f / (count + norm));
            return score;
        }
        var ranked = corpus.Select(document => (document.Members, Score: Score(document)))
            .Where(hit => hit.Score > 0)
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Members[0].Identity.Namespace, StringComparer.Ordinal)
            .ThenBy(hit => hit.Members[0].Identity.Name, StringComparer.Ordinal);
        if (!nested)
            return ranked.Where(hit => !modelOnly ||
                    hit.Members.All(tool => tool.Exposure == CodexToolExposure.DeferredModelOnly))
                .Take(limit).SelectMany(hit => hit.Members).ToArray();
        return ranked.SelectMany(hit => hit.Members)
            .Where(tool => tool.Exposure == CodexToolExposure.Deferred && (visible is null || visible(tool.Identity)))
            .Take(limit).Select(tool => prefixes?.Flat(tool) ?? tool).ToArray();
    }
}
