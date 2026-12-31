using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>A verified, public metadata record in the order of the source rollout.</summary>
/// <param name="Ordinal">Original item or completion ordinal.</param>
/// <param name="SourceItemId">Visible source item, or null for completion facts.</param>
/// <param name="Record">Protocol record with its discriminator and extension fields.</param>
public sealed record CodexTurnMetadataFact(long Ordinal, string? SourceItemId, JsonElement Record);

/// <summary>Read a slice of the verified metadata index for this exact account, revision and turn.
/// Return null for missing, pending or stale data. Return at most count records, in stable source
/// order starting at offset, excluding the final agent message and all private context.</summary>
public delegate Task<IReadOnlyList<CodexTurnMetadataFact>?> CodexTurnMetadataReader(
    string accountId, Guid threadId, long revision, Guid turnId, int offset, int count, CancellationToken cancellationToken);

public sealed partial class CodexThreadRpc
{
    private CodexTurnMetadataReader? metadataReader;

    /// <summary>Attach the account's verified history index once before serving requests.</summary>
    public void EnableTurnMetadata(CodexTurnMetadataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (Interlocked.CompareExchange(ref metadataReader, reader, null) is not null)
            throw new InvalidOperationException("A turn metadata reader is already registered.");
    }

    private async Task<JsonElement> ListTurnMetadataAsync(JsonElement p, CancellationToken ct)
    {
        ValidateFields(p, ["threadId", "turnId", "cursor", "limit"]);
        var thread = await store.ReadAsync(Id(p, "threadId"), ct).ConfigureAwait(false);
        if (Flag(thread.Settings, "ephemeral")) throw Invalid("Ephemeral threads have no durable metadata.");
        var selected = OptionalId(p, "turnId");
        var limit = 128;
        if (p.TryGetProperty("limit", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt32(out var size)) throw Invalid("Invalid metadata limit.");
            limit = (int)Math.Clamp(size, 1u, 128u);
        }

        var scope = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"metadata:{thread.Id}:{thread.Revision}:{selected}:{thread.AccountId}"))));
        var turns = thread.Turns;
        var index = selected is null ? turns.Length - 1 : Array.FindIndex(turns, t => t.Id == selected);
        if (selected is not null && index < 0) throw new KeyNotFoundException();
        var offset = 0;
        if (Text(p, "cursor") is { } cursor)
        {
            var parts = cursor.Length <= 100 ? cursor.Split(':') : Array.Empty<string>();
            if (parts.Length != 3 || parts[0] != scope || !int.TryParse(parts[1], out var start) ||
                start < 0 || start > index || selected is not null && start != index ||
                !int.TryParse(parts[2], out offset) || offset < 0 || offset > int.MaxValue - 129)
                throw Invalid("Invalid metadata cursor for this listing.");
            index = start;
        }
        var data = new JsonArray();
        var unavailable = new JsonArray();
        var reader = Volatile.Read(ref metadataReader);
        for (var scanned = 0; scanned < 16 && index >= 0; scanned++)
        {
            ct.ThrowIfCancellationRequested();
            var turn = turns[index];
            var count = limit - data.Count + 1;
            var facts = reader is null ? null :
                await reader(thread.AccountId, thread.Id, thread.Revision, turn.Id, offset, count, ct).ConfigureAwait(false);
            if (facts is null) unavailable.Add((JsonNode?)JsonValue.Create(turn.Id.ToString()));
            else
            {
                if (facts.Count > count) throw Invalid("Oversized metadata slice.");
                long last = -1;
                foreach (var fact in facts)
                {
                    if (data.Count == limit) break;
                    if (fact.Ordinal < 0 || fact.Ordinal < last || fact.Record.ValueKind != JsonValueKind.Object ||
                        Text(fact.Record, "type") is not { Length: > 0 }) throw Invalid("Invalid metadata record.");
                    last = fact.Ordinal;
                    data.Add((JsonNode)new JsonObject
                    {
                        ["turnId"] = turn.Id.ToString(), ["sourceItemId"] = fact.SourceItemId,
                        ["firstSeenOrdinal"] = fact.Ordinal, ["record"] = Object(fact.Record)
                    });
                }
                if (facts.Count == count)
                {
                    offset += count - 1;
                    break;
                }
            }
            offset = 0;
            index = selected is null ? index - 1 : -1;
        }
        return Element(new JsonObject
        {
            ["data"] = data, ["unavailableTurnIds"] = unavailable,
            ["nextCursor"] = index < 0 ? null : FormattableString.Invariant($"{scope}:{index}:{offset}")
        });
    }

    private static string VisibleSearchText(JsonObject item)
    {
        var kind = item["type"]?.GetValue<string>();
        var text = kind switch
        {
            "agentMessage" => item["text"]?.GetValue<string>() ?? "",
            "userMessage" when item["content"] is JsonArray parts => string.Concat(parts.OfType<JsonObject>()
                .Where(part => part["type"]?.GetValue<string>() == "text")
                .Select(part => part["text"]?.GetValue<string>())),
            _ => ""
        };
        // Keep link labels. A destination can contain nested parentheses or escaped delimiters.
        if (text.Contains("](", StringComparison.Ordinal))
        {
            var result = new StringBuilder();
            var copy = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '[') continue;
                var label = text.IndexOf("](", i + 1, StringComparison.Ordinal);
                if (label < 0) break;
                var depth = 1;
                var end = label + 2;
                for (; end < text.Length && depth > 0; end++)
                {
                    if (text[end] == '\\' && end + 1 < text.Length) end++;
                    else if (text[end] == '(') depth++;
                    else if (text[end] == ')') depth--;
                }
                if (depth != 0) break;
                result.Append(text, copy, i - copy).Append(text, i + 1, label - i - 1);
                copy = end;
                i = end - 1;
            }
            text = result.Append(text, copy, text.Length - copy).ToString();
        }
        if (kind != "agentMessage") return text;
        foreach (var marker in new[] { "**", "__", "`" })
        {
            var result = new StringBuilder();
            var at = 0;
            while (text.IndexOf(marker, at, StringComparison.Ordinal) is var begin && begin >= 0)
            {
                var end = text.IndexOf(marker, begin + marker.Length, StringComparison.Ordinal);
                if (end < 0) break;
                result.Append(text, at, begin - at).Append(text, begin + marker.Length, end - begin - marker.Length);
                at = end + marker.Length;
            }
            if (at > 0) text = result.Append(text, at, text.Length - at).ToString();
        }
        return string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string FoldSearch(string text, List<int>? positions)
    {
        var result = new StringBuilder(text.Length);
        var offset = 0;
        foreach (var scalar in text.EnumerateRunes())
        {
            var start = result.Length;
            switch (scalar.Value)
            {
                case 0xDF or 0x1E9E: result.Append("ss"); break;
                case 0x130: result.Append("i\u0307"); break;
                case 0x3C2: result.Append('σ'); break;
                case 0xA7D2: result.Append('ꟓ'); break;
                default:
                    var lower = Rune.ToLowerInvariant(scalar);
                    if (lower.IsBmp) result.Append((char)lower.Value);
                    else result.Append(lower.ToString());
                    break;
            }
            if (positions is not null)
                for (var i = start; i < result.Length; i++) positions.Add(offset);
            offset += scalar.Utf16SequenceLength;
        }
        positions?.Add(offset);
        return result.ToString();
    }

    private static (string Text, int Start, int End) Snippet(string text, int start, int end)
    {
        var left = start;
        var right = end;
        for (var n = 0; n < 48 && left > 0; n++)
        {
            left--;
            if (left > 0 && char.IsSurrogatePair(text, left - 1)) left--;
        }
        for (var n = 0; n < 96 && right < text.Length; n++)
            right += char.IsSurrogatePair(text, right) ? 2 : 1;
        var prefix = left > 0 ? "... " : "";
        return (prefix + text[left..right] + (right < text.Length ? " ..." : ""),
            prefix.Length + start - left, prefix.Length + end - left);
    }

    private static IEnumerable<(Guid Turn, string Item, string Text, int Start, int End)> Matches(
        CodexThreadDocument thread, string term, CancellationToken ct)
    {
        var needle = FoldSearch(term, null);
        foreach (var turn in thread.Turns)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in Items(turn))
            {
                var text = VisibleSearchText(item);
                var positions = new List<int>(text.Length + 1);
                var folded = FoldSearch(text, positions);
                var offset = 0;
                while (offset < folded.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    var start = folded.IndexOf(needle, offset, StringComparison.Ordinal);
                    if (start < 0) break;
                    offset = start + needle.Length;
                    while (offset < positions.Count - 1 && positions[offset] == positions[offset - 1]) offset++;
                    var hit = Snippet(text, positions[start], positions[offset]);
                    yield return (turn.Id, item["id"]?.GetValue<string>() ?? throw Invalid("Missing source item."),
                        hit.Text, hit.Start, hit.End);
                }
            }
        }
    }

    private static int SearchLimit(JsonElement p, int fallback, uint maximum)
    {
        if (!p.TryGetProperty("limit", out var size) || size.ValueKind == JsonValueKind.Null) return fallback;
        return size.ValueKind == JsonValueKind.Number && size.TryGetUInt32(out var n)
            ? (int)Math.Clamp(n, 1u, maximum) : throw Invalid("Invalid search limit.");
    }

    private async Task<JsonElement> OccurrencesAsync(JsonElement p, CancellationToken ct)
    {
        ValidateFields(p, ["threadId", "searchTerm", "cursor", "limit"]);
        var thread = await store.ReadAsync(Id(p, "threadId"), ct).ConfigureAwait(false);
        CodexThreadStore.RequireDurableThread(thread);
        var term = Text(p, "searchTerm");
        if (string.IsNullOrWhiteSpace(term)) throw Invalid("Missing search term.");
        var limit = SearchLimit(p, 50, 250);
        var scope = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"occurrences:{thread.Id}:{thread.Revision}:{term}"))));
        var offset = 0;
        if (Text(p, "cursor") is { } cursor && (cursor.Length > 80 || !cursor.StartsWith(scope + ":", StringComparison.Ordinal) ||
            !int.TryParse(cursor.AsSpan(scope.Length + 1), out offset) || offset <= 0))
            throw Invalid("Invalid occurrence cursor.");
        var data = new JsonArray();
        var query = Element(new JsonObject { ["threadId"] = thread.Id.ToString(), ["sortDirection"] = "asc" });
        string? next = null;
        foreach (var match in Matches(thread, term, ct).Skip(offset))
        {
            if (data.Count == limit)
            {
                next = FormattableString.Invariant($"{scope}:{offset + limit}");
                break;
            }
            var turn = Page("turns:" + thread.Id, query, [(match.Turn.ToString(), null)]);
            data.Add((JsonNode)new JsonObject
            {
                ["turnId"] = match.Turn.ToString(), ["itemId"] = match.Item, ["snippet"] = match.Text,
                ["snippetMatchRange"] = new JsonObject { ["start"] = match.Start, ["end"] = match.End },
                ["turnCursor"] = turn.GetProperty("backwardsCursor").GetString()
            });
        }
        if (offset > 0 && data.Count == 0) throw Invalid("Stale occurrence cursor.");
        return Element(new JsonObject { ["data"] = data, ["nextCursor"] = next });
    }

    internal async Task<JsonElement> SearchAsync(JsonElement p, JsonElement? streamId, CancellationToken ct)
    {
        if (p.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(p.GetRawText()) > 1_048_576)
            throw Invalid("Invalid search request.");
        ValidateFields(p, ["includeAttachedThreads", "currentAccountOnly", "cursor", "limit", "sortKey",
            "sortDirection", "sourceKinds", "archived", "searchTerm"]);
        var term = Text(p, "searchTerm")?.Trim();
        if (string.IsNullOrEmpty(term)) throw Invalid("Missing search term.");
        if (streamId is not null && Encoding.UTF8.GetByteCount(term) > 65_536) throw Invalid("Search term too long.");
        var includeAttached = Flag(p, "includeAttachedThreads");
        _ = Flag(p, "currentAccountOnly");
        var archived = Flag(p, "archived");
        var allowed = true;
        if (p.TryGetProperty("sourceKinds", out var sources) && sources.ValueKind != JsonValueKind.Null)
        {
            if (sources.ValueKind != JsonValueKind.Array || sources.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                throw Invalid("Invalid search sources.");
            allowed = sources.GetArrayLength() == 0 || sources.EnumerateArray().Any(x => x.GetString() == "appServer");
        }
        var sort = Text(p, "sortKey") ?? "created_at";
        if (sort is not ("created_at" or "updated_at" or "recency_at")) throw Invalid("Invalid search order.");
        var descending = Direction(p) == "desc";
        var limit = SearchLimit(p, 25, 100);
        var docs = await list(ct).ConfigureAwait(false);
        if (docs.Count > 1000) throw new CodexThreadRpcException(-32010, "Search catalog exceeds native bounds.");
        var visible = docs.Where(t => allowed && store.OwnsThread(t) && (t.ArchivedAt is not null) == archived &&
            (includeAttached || t.Attachments is not { Length: > 0 }) && !Flag(t.Settings, "ephemeral")).DistinctBy(t => t.Id);
        long Position(CodexThreadDocument t) => (sort == "created_at" ? t.CreatedAt : t.UpdatedAt).UtcTicks;
        var ordered = descending ? visible.OrderByDescending(Position).ThenByDescending(t => t.Id)
            : visible.OrderBy(Position).ThenBy(t => t.Id);
        var rows = new List<(string Id, JsonNode? Body)>();
        var positions = new Dictionary<string, long>();
        foreach (var doc in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var snippet = Matches(doc, term, ct).FirstOrDefault().Text;
            if (snippet is null && doc.Name is { } name && name.IndexOf(term, StringComparison.OrdinalIgnoreCase) is var start && start >= 0)
                snippet = Snippet(name, start, start + term.Length).Text;
            if (snippet is null) continue;
            var body = new JsonObject { ["thread"] = Thread(doc, false), ["snippet"] = snippet };
            positions.Add(doc.Id.ToString(), Position(doc));
            rows.Add((doc.Id.ToString(), body));
            if (streamId is { } request && Text(p, "cursor") is null && rows.Count <= Math.Min(limit, 8))
                await EmitAsync("thread/search/partial", new JsonObject
                {
                    ["requestId"] = JsonNode.Parse(request.GetRawText()), ["data"] = new JsonArray(body.DeepClone())
                }).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        var query = Object(p);
        query["limit"] = limit;
        return Page("search", Element(query), rows.ToArray(), sortPositions: positions);
    }

    private async Task<JsonElement> ReadAsync(JsonElement p, CancellationToken ct)
    {
        ValidateFields(p, ["threadId", "includeTurns"]);
        var thread = await store.ReadAsync(Id(p, "threadId"), ct).ConfigureAwait(false);
        if (Flag(thread.Settings, "ephemeral") && Flag(p, "includeTurns")) throw Invalid("Ephemeral threads do not support includeTurns.");
        var result = new JsonObject { ["thread"] = Thread(thread, Flag(p, "includeTurns")) };
        AddReadState(result, thread);
        return Element(result);
    }

    private static HashSet<Guid>? ThreadIdFilter(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var ids) || ids.ValueKind == JsonValueKind.Null) return null;
        if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > 100)
            throw Invalid("Expected up to 100 thread IDs: " + name);
        var result = new HashSet<Guid>();
        foreach (var value in ids.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var id) || id == Guid.Empty)
                throw Invalid("Invalid thread ID in " + name);
            result.Add(id);
        }
        return result;
    }

    private async Task<JsonElement> ListAsync(JsonElement p, bool onlyLoaded, CancellationToken ct)
    {
        ValidateFields(p, onlyLoaded ? ["cursor", "limit"] : ["cursor", "limit", "sortKey", "sortDirection", "cwd", "searchTerm", "sectionId", "projectId", "modelProviders", "archived", "sourceKinds", "originators", "useStateDbOnly",
            "includedThreadIds", "excludedThreadIds", "currentAccountOnly"]);
        var included = ThreadIdFilter(p, "includedThreadIds");
        var excluded = ThreadIdFilter(p, "excludedThreadIds");
        // The native store always enforces account ownership, even when the client requests a broader view.
        if (p.TryGetProperty("currentAccountOnly", out var account) && account.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Invalid("currentAccountOnly must be a boolean.");
        IReadOnlyList<CodexThreadDocument> documents = await list(ct).ConfigureAwait(false);
        if (onlyLoaded) documents = documents.Concat(store.EphemeralThreads).DistinctBy(d => d.Id).ToArray();
        if (documents.Count > 1000) throw new CodexThreadRpcException(-32010, "Native discovery exceeds its bounded catalog; no incomplete success returned.");
        var archived = !onlyLoaded && Flag(p, "archived");
        IEnumerable<CodexThreadDocument> selected = documents.Where(d => store.OwnsThread(d) && (d.ArchivedAt is not null) == archived);
        if (onlyLoaded) selected = selected.Where(d => loaded.ContainsKey(d.Id));
        if (included is not null) selected = selected.Where(d => included.Contains(d.Id));
        if (excluded is not null) selected = selected.Where(d => !excluded.Contains(d.Id));
        if (p.TryGetProperty("projectId", out _))
        {
            var project = Text(p, "projectId");
            if (project is "") throw Invalid("Project filter must not be empty.");
            await store.RequireProjectAsync(project ?? "", ct).ConfigureAwait(false);
            selected = selected.Where(d => d.ProjectId == project);
        }
        if (p.TryGetProperty("sectionId", out _))
        {
            var section = Text(p, "sectionId");
            selected = selected.Where(d => (d.SectionMembership?.Section.Id ?? Text(d.Settings, "sectionId")) == section);
        }
        if (p.TryGetProperty("cwd", out var cwd) && cwd.ValueKind != JsonValueKind.Null)
        {
            var paths = cwd.ValueKind == JsonValueKind.String ? new[] { cwd.GetString() }
                : cwd.ValueKind == JsonValueKind.Array && cwd.GetArrayLength() <= 100 && cwd.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String)
                    ? cwd.EnumerateArray().Select(x => x.GetString()).ToArray() : throw Invalid("Bounded cwd path or path array required.");
            selected = selected.Where(d => paths.Contains(Text(d.Settings, "cwd"), StringComparer.Ordinal));
        }
        if (Text(p, "searchTerm") is { } term) selected = selected.Where(d => Preview(d).Contains(term, StringComparison.OrdinalIgnoreCase));
        foreach (var field in new[] { "modelProviders", "sourceKinds", "originators" })
        {
            if (!p.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) continue;
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 100 || value.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                throw Invalid("Bounded string filter required: " + field);
            var values = value.EnumerateArray().Select(x => x.GetString()).ToArray();
            if (values.Length > 0) selected = selected.Where(d => values.Contains(field switch
            { "modelProviders" => Text(d.Settings, "modelProvider"), "sourceKinds" => "appServer", _ => "tryagi-codex" }, StringComparer.Ordinal));
        }
        var sort = Text(p, "sortKey") ?? "created_at";
        if (sort is not ("created_at" or "updated_at" or "section_position")) throw Invalid("Unknown thread sort key.");
        var defaultDirection = sort == "section_position" ? "asc" : "desc";
        var descending = Direction(p, defaultDirection) == "desc";
        long Position(CodexThreadDocument d) => sort switch
        {
            "created_at" => d.CreatedAt.UtcTicks,
            "section_position" => d.SectionMembership?.Position ?? (descending ? long.MinValue : long.MaxValue),
            _ => d.UpdatedAt.UtcTicks
        };
        var rows = onlyLoaded ? selected.OrderBy(d => d.Id).Select(d => (d.Id.ToString(), (JsonNode?)JsonValue.Create(d.Id.ToString()))).ToArray()
            : (descending ? selected.OrderByDescending(Position).ThenByDescending(d => d.Id)
                : selected.OrderBy(Position).ThenBy(d => d.Id))
                .Select(d => (d.Id.ToString(), (JsonNode?)Thread(d, false))).ToArray();
        var sortPositions = onlyLoaded ? null : documents.ToDictionary(d => d.Id.ToString(), Position);
        var page = Page(onlyLoaded ? "loaded" : "threads", p, rows, defaultDirection, sortPositions: sortPositions);
        if (!onlyLoaded) return AddReadStates(page, documents);
        var result = Object(page); result.Remove("backwardsCursor"); return Element(result);
    }

    private async Task<JsonElement> HistoryAsync(JsonElement p, bool items, CancellationToken ct)
    {
        ValidateFields(p, items ? ["threadId", "turnId", "cursor", "limit", "sortDirection", "deferOutput"] : ["threadId", "cursor", "limit", "sortDirection", "itemsView"]);
        var thread = await store.ReadAsync(Id(p, "threadId"), ct).ConfigureAwait(false);
        if (Flag(thread.Settings, "ephemeral")) throw Invalid("Ephemeral threads do not support persisted history lists.");
        if (items)
        {
            var turnId = OptionalId(p, "turnId");
            var deferral = Deferral(p);
            if (turnId is { } requested && !thread.Turns.Any(t => t.Id == requested)) throw new KeyNotFoundException();
            var entries = thread.Turns.Where(t => turnId is null || t.Id == turnId).SelectMany(turn => Items(turn).Select(item =>
                (turn.Id + ":" + (item["id"] is JsonValue identity && identity.TryGetValue<string>(out var text)
                    ? text : throw Invalid("Missing item identity.")),
                (JsonNode?)ItemEnvelope(turn, item, turnId is null ? default : deferral)))).ToArray();
            if (Direction(p, "asc") == "desc") Array.Reverse(entries);
            string? anchor = null;
            if (p.TryGetProperty("cursor", out var cursor) && cursor.ValueKind == JsonValueKind.Object)
            {
                ValidateFields(cursor, ["type", "itemId"]);
                if (turnId is null || Text(cursor, "type") != "item" || Text(cursor, "itemId") is not { Length: > 0 } itemId)
                    throw Invalid("An item anchor requires an item identity and a non-empty turnId.");
                anchor = turnId + ":" + itemId;
            }
            return Page("items:" + thread.Id + ":" + turnId, p, entries, "asc", anchor);
        }
        var view = Text(p, "itemsView") ?? "summary";
        if (view is not ("full" or "summary" or "notLoaded")) throw Invalid("Invalid itemsView.");
        var turns = thread.Turns.Select(t => (t.Id.ToString(), (JsonNode?)Turn(t, view))).ToArray();
        if (Direction(p) == "desc") Array.Reverse(turns);
        return Page("turns:" + thread.Id, p, turns);
    }

    private static string Direction(JsonElement p, string defaultDirection = "desc")
    {
        var value = Text(p, "sortDirection") ?? defaultDirection;
        return value is "asc" or "desc" ? value : throw Invalid("Invalid sort direction.");
    }

    private static JsonElement Page(string method, JsonElement p, (string Id, JsonNode? Body)[] rows,
        string defaultDirection = "desc", string? itemAnchor = null, IReadOnlyDictionary<string, long>? sortPositions = null)
    {
        var limit = 50;
        if (p.TryGetProperty("limit", out var n) && n.ValueKind != JsonValueKind.Null)
        {
            if (n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out limit) || limit < 0) throw Invalid("Invalid page limit.");
            limit = Math.Clamp(limit, 1, 100);
        }
        var filter = new JsonObject { ["method"] = method };
        foreach (var prop in p.EnumerateObject().Where(x => x.Name is not ("cursor" or "limit" or "sortDirection")).OrderBy(x => x.Name, StringComparer.Ordinal))
            filter[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
        var scope = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(filter.ToJsonString())));
        var direction = Direction(p, defaultDirection); var offset = 0;
        if (itemAnchor is { } anchor)
        {
            var index = Array.FindIndex(rows, row => row.Id == anchor);
            if (index < 0) throw Invalid("Item anchor is not visible in the requested turn.");
            offset = index + 1;
        }
        else if (Text(p, "cursor") is { } cursor)
        {
            try
            {
                if (cursor.Length > 2048) throw Invalid("Oversized cursor.");
                using var c = JsonDocument.Parse(Convert.FromBase64String(cursor));
                var a = c.RootElement;
                if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != (sortPositions is null ? 4 : 5)
                    || a[0].GetString() != scope || a[1].GetString() != direction)
                    throw Invalid("Cursor belongs to another query/direction.");
                if (sortPositions is not null)
                {
                    var boundary = a[4].GetInt64(); var id = a[2].GetString(); var inclusive = a[3].GetBoolean();
                    offset = Array.FindIndex(rows, row =>
                    {
                        var comparison = sortPositions[row.Id].CompareTo(boundary);
                        if (comparison == 0) comparison = string.CompareOrdinal(row.Id, id);
                        return direction == "asc" ? comparison > 0 || inclusive && comparison == 0 : comparison < 0 || inclusive && comparison == 0;
                    });
                    if (offset < 0) offset = rows.Length;
                }
                else
                {
                    var index = Array.FindIndex(rows, row => row.Id == a[2].GetString());
                    if (index < 0) throw Invalid("Cursor anchor is no longer available.");
                    offset = index + (a[3].GetBoolean() ? 0 : 1);
                }
            }
            catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException)
            { throw Invalid("Invalid native cursor."); }
        }
        string Cursor(string id, string dir, bool include)
        {
            var parts = new JsonArray(scope, dir, id, include);
            if (sortPositions is not null) parts.Add((JsonNode?)JsonValue.Create(sortPositions[id]));
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(parts.ToJsonString()));
        }
        var page = rows.Skip(offset).Take(limit).ToArray();
        return Element(new JsonObject { ["data"] = new JsonArray(page.Select(x => x.Body).ToArray()),
            ["nextCursor"] = offset + page.Length < rows.Length && page.Length != 0 ? Cursor(page[^1].Id, direction, false) : null,
            ["backwardsCursor"] = page.Length == 0 ? null : Cursor(page[0].Id, direction == "asc" ? "desc" : "asc", true) });
    }

    private JsonObject Thread(CodexThreadDocument thread, bool includeTurns) => new()
    {
        ["id"] = thread.Id.ToString(), ["sessionId"] = Text(thread.Settings, "nativeSessionId") ?? thread.Id.ToString(), ["forkedFromId"] = thread.ForkedFromId?.ToString(),
        ["preview"] = Preview(thread), ["name"] = thread.Name, ["gitInfo"] = GitInfo(thread.GitInfo),
        ["section"] = thread.SectionMembership is { } member ? SectionNode(member.Section) : null,
        ["sectionEnteredAt"] = thread.SectionMembership?.EnteredAt,
        ["daybreakEnabled"] = thread.DaybreakEnabled, ["ephemeral"] = Flag(thread.Settings, "ephemeral"), ["projectId"] = thread.ProjectId,
        ["modelProvider"] = Text(thread.Settings, "modelProvider"), ["model"] = Text(thread.Settings, "model"),
        ["reasoningEffort"] = Text(thread.Settings, "effort"), ["createdAt"] = thread.CreatedAt.ToUnixTimeSeconds(),
        ["updatedAt"] = thread.UpdatedAt.ToUnixTimeSeconds(), ["cwd"] = Text(thread.Settings, "cwd"),
        ["cliVersion"] = "tryagi-codex", ["source"] = "appServer", ["originator"] = "tryagi-codex", ["threadSource"] = Text(thread.Settings, "threadSource"),
        ["path"] = null, ["historyMode"] = "paginated", ["status"] = thread.ArchivedAt is null && loaded.ContainsKey(thread.Id) && active.ContainsKey(thread.Id)
            ? new JsonObject { ["type"] = "active", ["activeFlags"] = new JsonArray() }
            : new JsonObject { ["type"] = thread.ArchivedAt is null && loaded.ContainsKey(thread.Id) ? "idle" : "notLoaded" },
        ["turns"] = new JsonArray(includeTurns ? thread.Turns.Select(t => (JsonNode)Turn(t, "full")).ToArray() : [])
    };

    private static string Preview(CodexThreadDocument thread)
    {
        var text = string.Concat(thread.Turns.Take(1).SelectMany(t => t.GoalContinuation is null ? t.Input : t.Input.Skip(1))
            .Select(x => x.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array
                ? string.Concat(c.EnumerateArray().Select(y => Text(y, "text") ?? "")) : "")).Trim();
        if (text.Length == 0 && thread.Goal is { } goal) text = goal.Objective;
        return text[..Math.Min(200, text.Length)];
    }

    private static JsonObject Turn(CodexStoredTurn turn, string view)
    {
        var items = view == "notLoaded" ? [] : Items(turn);
        if (view == "summary") items = items.Where(i => i["type"]?.GetValue<string>() == "agentMessage").TakeLast(1).ToArray();
        return new JsonObject { ["id"] = turn.Id.ToString(), ["rootTurnId"] = turn.RootTurnId.ToString(), ["status"] = turn.Status,
            ["items"] = new JsonArray(items.Cast<JsonNode>().ToArray()), ["itemsView"] = view, ["error"] = null,
            ["startedAt"] = turn.StartedAt.ToUnixTimeSeconds(), ["completedAt"] = turn.CompletedAt?.ToUnixTimeSeconds(),
            ["durationMs"] = turn.CompletedAt is { } end ? (long?)(end - turn.StartedAt).TotalMilliseconds : null };
    }

    private static JsonObject ItemEnvelope(CodexStoredTurn turn, JsonObject item, OutputDeferral deferral)
    {
        var observed = turn.NativeBackingArtifacts?.SingleOrDefault(a => a.ItemId == (string?)item["id"]);
        var entry = new JsonObject
        {
            ["turnId"] = turn.Id.ToString(), ["item"] = item,
            ["startedAtMs"] = observed?.StartedAtMs, ["completedAtMs"] = observed?.CompletedAtMs,
        };
        if (observed?.CompletedAtMs is not null && DeferOutput(item, deferral))
            entry["outputDeferred"] = true;
        return entry;
    }

    private async Task<JsonElement> TimelineAsync(JsonElement p, CancellationToken ct)
    {
        ValidateFields(p, ["threadId", "cursor", "limit"]);
        var thread = await store.ReadAsync(Id(p, "threadId"), ct).ConfigureAwait(false);
        CodexThreadStore.RequireDurableThread(thread);
        var limit = SearchLimit(p, 25, 100);
        var entries = new List<(long Revision, JsonObject Entry)>();
        var voice = CodexThreadStore.ProjectRealtimeTimeline(thread, store);
        foreach (var turn in thread.Turns)
        {
            ct.ThrowIfCancellationRequested();
            var order = turn.CommitOrder;
            if (order is null && voice.Count > 0 && thread.ForkedFromId is null)
                throw new CodexThreadRpcException(-32010, "Legacy mixed history lacks a verified commit order.");
            entries.Add((order?.Start ?? 0, new JsonObject
            {
                ["type"] = "turnStarted", ["turnId"] = turn.Id.ToString(), ["startedAt"] = turn.StartedAt.ToUnixTimeSeconds()
            }));
            var revisions = new List<long>();
            var items = Items(turn, revisions);
            for (var i = 0; i < items.Length; i++)
            {
                var item = items[i];
                var observed = turn.NativeBackingArtifacts?.SingleOrDefault(a => a.ItemId == (string?)item["id"]);
                item["startedAtMs"] = observed?.StartedAtMs;
                item["completedAtMs"] = observed?.CompletedAtMs;
                entries.Add((revisions[i], new JsonObject
                {
                    ["type"] = "item", ["turnId"] = turn.Id.ToString(), ["item"] = item
                }));
            }
            if (turn.CompletedAt is { } end)
                entries.Add((order?.End ?? 0, new JsonObject
                {
                    ["type"] = "turnCompleted", ["turnId"] = turn.Id.ToString(), ["status"] = turn.Status,
                    ["error"] = null, ["startedAt"] = turn.StartedAt.ToUnixTimeSeconds(),
                    ["completedAt"] = end.ToUnixTimeSeconds(), ["durationMs"] = (long)(end - turn.StartedAt).TotalMilliseconds
                }));
        }
        foreach (var row in voice.Rows)
            entries.Add((row.Revision, new JsonObject { ["type"] = "realtime", ["item"] = row.Materialize() }));
        var sorted = entries.OrderBy(e => e.Revision).ToArray();
        var scope = FormattableString.Invariant($"timeline:{thread.Id}:{thread.Revision}:");
        var until = sorted.Length;
        if (Text(p, "cursor") is { } cursor && (!cursor.StartsWith(scope, StringComparison.Ordinal) ||
            !int.TryParse(cursor.AsSpan(scope.Length), out until) || until <= 0 || until > sorted.Length))
            throw Invalid("Invalid or stale timeline cursor.");
        var start = Math.Max(0, until - limit);
        string? activeSession = null;
        for (var i = 0; i < start; i++)
        {
            var entry = sorted[i].Entry;
            if ((string?)entry["type"] != "realtime" || entry["item"] is not JsonObject frame) continue;
            if ((string?)frame["type"] == "realtimeSessionStarted") activeSession = (string?)frame["realtimeSessionId"];
            if ((string?)frame["type"] == "realtimeSessionClosed" && (string?)frame["realtimeSessionId"] == activeSession)
                activeSession = null;
        }
        var data = new JsonArray();
        for (var i = start; i < until; i++)
        {
            sorted[i].Entry["position"] = i;
            data.Add((JsonNode)sorted[i].Entry);
        }
        return Element(new JsonObject
        {
            ["data"] = data, ["activeRealtimeSessionAtPageStart"] = activeSession,
            ["nextCursor"] = start == 0 ? null : scope + start.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    private static JsonObject[] Items(CodexStoredTurn turn, List<long>? revisions = null)
    {
        var result = new List<JsonObject>(); var index = 0; var userIndex = 0;
        var review = turn.TurnTrigger?.StartsWith(CodexInlineReviewAdapter.Prefix, StringComparison.Ordinal) == true;
        var native = turn.NativeBackingArtifacts ?? [];
        var separate = native.Where(a => !CodexThreadStore.IsNativeMcpArtifact(a)).ToArray();
        var overrides = native.Where(CodexThreadStore.IsNativeMcpArtifact).ToDictionary(a => a.ItemId, StringComparer.Ordinal);
        var initialInputCount = turn.Input.Length - (turn.RealtimeSteeringInputIndices?.Length ?? 0);
        var nativeIndex = 0;
        var stamps = turn.CommitOrder;
        var inputStamps = revisions is null || stamps is null ? [] :
            stamps.Input.Where((_, i) => turn.RealtimeSteeringInputIndices?.Contains(i) != true).ToArray();
        void AddArtifact(CodexStoredNativeBackingArtifact artifact)
        {
            result.Add(CodexThreadStore.NativeArtifactItem(artifact));
            revisions?.Add(stamps?.Artifacts[Array.IndexOf(native, artifact)] ?? 0);
        }
        foreach (var item in CodexThreadStore.RealtimeTimeline(turn, true))
        {
            while (nativeIndex < separate.Length && initialInputCount + separate[nativeIndex].OutputBoundary <= index)
                AddArtifact(separate[nativeIndex++]);
            var id = Text(item, "id") ?? turn.Id + ":" + index; index++;
            // The first input of a durably bound goal turn is host context, not a user message.
            if (index == 1 && turn.GoalContinuation is not null) { userIndex++; continue; }
            if (overrides.TryGetValue(id, out var observed))
            {
                AddArtifact(observed);
                continue;
            }
            var type = Text(item, "type"); var role = Text(item, "role");
            // Native realtime mode context is not a visible backing-agent artifact.
            if (CodexRealtimeModeContext.IsModeFragment(item) || index > initialInputCount &&
                CodexGoalSteeringContext.IsRecorded(turn, index - initialInputCount - 1, item)) continue;
            // Host context has no user-facing message or tool invocation.
            if (role == "developer" && (index <= initialInputCount ||
                turn.RetainedContextMetadata?.Any(m => m.Output && m.Index == index - initialInputCount - 1 &&
                    m.Metadata.TryGetProperty("additional_context_set", out _)) == true)) continue;
            var previousCount = result.Count;
            if (role == "user")
            {
                var content = new JsonArray();
                if (item.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array)
                    foreach (var value in c.EnumerateArray())
                    {
                        var kind = Text(value, "type");
                        if (kind == "input_text") content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = Text(value, "text"), ["text_elements"] = new JsonArray() });
                        else if (kind == "input_image") content.Add((JsonNode)new JsonObject { ["type"] = "image", ["url"] = Text(value, "image_url") });
                        else if (kind == "input_audio" && Text(value, "audio_url") is { } audio)
                            content.Add((JsonNode)new JsonObject { ["type"] = "audio", ["url"] = audio });
                        else throw new CodexThreadRpcException(-32601, "Native history contains an unprojected user input variant.");
                    }
                else if (item.TryGetProperty("content", out c) && c.ValueKind == JsonValueKind.String)
                    content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = c.GetString(), ["text_elements"] = new JsonArray() });
                var clientId = turn.ClientUserMessageIds is { } clients && userIndex < clients.Length ? clients[userIndex] : null;
                userIndex++;
                if (review && userIndex == 1)
                    result.Add(new JsonObject { ["id"] = id, ["type"] = "enteredReviewMode",
                        ["review"] = CodexReviewPresentation.Hint((string?)content.FirstOrDefault()?["text"]) });
                else result.Add(new JsonObject { ["id"] = id, ["type"] = "userMessage", ["content"] = content, ["clientId"] = clientId });
            }
            else if (type is "message" or null && role == "assistant")
            {
                var text = item.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array
                    ? string.Concat(c.EnumerateArray().Where(v => Text(v, "type") == "output_text").Select(v => Text(v, "text") ?? ""))
                    : c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                var citation = CodexMemoryCitation.Extract(text, out var visible);
                var message = new JsonObject { ["id"] = id, ["type"] = "agentMessage", ["text"] = visible };
                if (citation is not null) message["memoryCitation"] = citation.ToAppServer();
                if (Text(item, "phase") is { } phase) message["phase"] = phase;
                result.Add(message);
            }
            else if (type == "reasoning")
                result.Add(new JsonObject { ["id"] = id, ["type"] = "reasoning", ["summary"] = item.TryGetProperty("summary", out var summary)
                    && summary.ValueKind == JsonValueKind.Array ? new JsonArray(summary.EnumerateArray().Select(s => (JsonNode?)JsonValue.Create(Text(s, "text") ?? "")).ToArray()) : new JsonArray() });
            else if (type is "function_call_output" or "custom_tool_call_output")
            {
                if (Text(item, "call_id") is null && Text(item, "name") is { } name)
                    result.Add(new JsonObject { ["id"] = id, ["type"] = "functionCallOutput", ["name"] = name,
                        ["namespace"] = Text(item, "namespace"), ["output"] = item.TryGetProperty("output", out var output) ? JsonNode.Parse(output.GetRawText()) : null });
            }
            else if (type is "function_call" or "custom_tool_call")
            {
                var receipt = turn.Dispatches.SingleOrDefault(d => d.Kind == "tool" && d.CallId == Text(item, "call_id"));
                result.Add(new JsonObject { ["id"] = id, ["type"] = "dynamicToolCall", ["tool"] = Text(item, "name"),
                    ["arguments"] = type == "function_call" ? JsonNode.Parse(Text(item, "arguments") ?? "{}") : JsonValue.Create(Text(item, "input")),
                    ["status"] = receipt?.State == "succeeded" ? "completed" : receipt?.State == "failed" ? "failed" : "inProgress",
                    ["success"] = receipt?.State == "succeeded" ? true : receipt?.State == "failed" ? false : null,
                    ["namespace"] = Text(item, "namespace"), ["contentItems"] = ToolContents(receipt) });
            }
            else throw new CodexThreadRpcException(-32601, "Native history variant is not projected; refusing incomplete success.");
            if (revisions is not null && result.Count > previousCount)
            {
                var outputIndex = index - initialInputCount - 1;
                revisions.Add(stamps is null ? 0 : outputIndex < 0 ? inputStamps[index - 1] :
                    outputIndex < stamps.Output.Length ? stamps.Output[outputIndex] :
                    stamps.Input[turn.RealtimeSteeringInputIndices?[outputIndex - stamps.Output.Length] ?? 0]);
            }
        }
        while (nativeIndex < separate.Length) AddArtifact(separate[nativeIndex++]);
        if (review && turn.Status != "inProgress")
        {
            var answer = result.LastOrDefault(item => (string?)item["type"] == "agentMessage");
            result.Add(new JsonObject { ["id"] = turn.Id + ":review-end", ["type"] = "exitedReviewMode",
                ["review"] = turn.Status == "completed" ? CodexReviewPresentation.Render((string?)answer?["text"]) : turn.Status });
            revisions?.Add(stamps?.End ?? 0);
        }
        return result.ToArray();
    }

    private static JsonArray? ToolContents(CodexStoredDispatch? receipt)
    {
        if (receipt?.Result is not { } result || !result.TryGetProperty("output", out var output)) return null;
        if (output.ValueKind == JsonValueKind.String)
            return new JsonArray((JsonNode)new JsonObject { ["type"] = "inputText", ["text"] = output.GetString() });
        if (output.ValueKind != JsonValueKind.Array) throw Invalid("Unprojected tool result variant.");
        var contents = new JsonArray();
        foreach (var part in output.EnumerateArray())
        {
            var type = Text(part, "type");
            if (type == "input_text") contents.Add((JsonNode)new JsonObject { ["type"] = "inputText", ["text"] = Text(part, "text") });
            else if (type == "input_image") contents.Add((JsonNode)new JsonObject { ["type"] = "inputImage", ["imageUrl"] = Text(part, "image_url") });
            else if (type == "input_audio" && Text(part, "audio_url") is { } audio)
                contents.Add((JsonNode)new JsonObject { ["type"] = "inputAudio", ["audioUrl"] = audio });
            else throw Invalid("Unprojected tool content variant.");
        }
        return contents;
    }
}
