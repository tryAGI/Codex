using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexThreadRpc
{
    private static JsonObject SectionNode(CodexThreadSection section) => new()
    {
        ["id"] = section.Id, ["name"] = section.Name,
        ["appearance"] = section.Appearance is { } appearance ? new JsonObject
        {
            ["icon"] = appearance.Icon, ["color"] = appearance.Color
        } : null
    };

    private async Task<JsonElement> SectionAsync(string method, JsonElement p, CancellationToken ct)
    {
        if (method == "threadSection/list")
        {
            ValidateFields(p, ["cursor", "limit"]);
            uint count = 25;
            if (p.TryGetProperty("limit", out var n) && n.ValueKind != JsonValueKind.Null &&
                (n.ValueKind != JsonValueKind.Number || !n.TryGetUInt32(out count))) throw Invalid("Invalid section limit.");
            var limit = (int)Math.Clamp(count, 1u, 100u);
            var cursor = Text(p, "cursor");
            var rows = await store.ListSectionsAsync(cursor, limit + 1, ct).ConfigureAwait(false);
            if (rows.Count > limit + 1) throw new InvalidOperationException("Section page exceeded its bound.");
            var data = new JsonArray();
            foreach (var row in rows)
            {
                if (string.CompareOrdinal(row.Id, cursor) <= 0) throw new InvalidOperationException("Section page did not advance.");
                if (data.Count == limit) break;
                data.Add((JsonNode)SectionNode(row));
                cursor = row.Id;
            }
            return Element(new JsonObject { ["data"] = data, ["nextCursor"] = rows.Count > limit ? cursor : null });
        }
        if (method == "thread/section/move")
        {
            ValidateFields(p, ["threadId", "sectionId", "beforeThreadId"]);
            var thread = Id(p, "threadId");
            var before = OptionalId(p, "beforeThreadId");
            var destination = Text(p, "sectionId");
            if (!p.TryGetProperty("sectionId", out _) || destination is not null && string.IsNullOrWhiteSpace(destination) ||
                before == thread || before is not null && destination is null) throw Invalid("Invalid section destination.");
            await store.MoveSectionMemberAsync(thread, destination, before, ct).ConfigureAwait(false);
            await EmitAsync("thread/section/changed", new JsonObject
            {
                ["threadId"] = thread.ToString(), ["sectionId"] = destination
            }).ConfigureAwait(false);
            return Json("{}");
        }
        var create = method == "threadSection/create";
        var delete = method == "threadSection/delete";
        ValidateFields(p, create ? ["name", "appearance"] : delete ? ["sectionId"] : ["sectionId", "name", "appearance"]);
        var id = create ? Guid.CreateVersion7().ToString() : Text(p, "sectionId");
        if (string.IsNullOrWhiteSpace(id) || id == CodexThreadSection.Pinned.Id) throw Invalid("Invalid or built-in section.");
        var name = Text(p, "name")?.Trim();
        if (!delete && string.IsNullOrWhiteSpace(name)) throw Invalid("Section name must not be empty.");
        var replace = p.TryGetProperty("appearance", out var value);
        CodexSectionAppearance? appearance = null;
        if (replace && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind != JsonValueKind.Object) throw Invalid("Invalid section appearance.");
            ValidateFields(value, ["icon", "color"]);
            appearance = new(Text(value, "icon"), Text(value, "color"));
            if (System.Text.Encoding.UTF8.GetByteCount(appearance.Icon ?? "") > 64 ||
                System.Text.Encoding.UTF8.GetByteCount(appearance.Color ?? "") > 64)
                throw Invalid("Section appearance fields cannot exceed 64 bytes.");
        }
        var changed = await store.EditSectionAsync(id, create, name, replace, appearance, ct).ConfigureAwait(false);
        if (delete) return Json("{}");
        return Element(new JsonObject { ["section"] = SectionNode(changed ?? throw Invalid("Unknown section.")) });
    }

    private async Task<JsonElement> ChangeProjectAsync(string method, JsonElement p, CancellationToken ct)
    {
        if (method == "project/delete")
        {
            ValidateFields(p, ["projectId"]);
            var id = Text(p, "projectId");
            if (string.IsNullOrWhiteSpace(id)) throw Invalid("Project ID is required.");
            IReadOnlyList<Guid> cleared;
            await admission.WaitAsync(ct).ConfigureAwait(false);
            try { cleared = await store.DeleteProjectAsync(id, ct).ConfigureAwait(false); }
            finally { admission.Release(); }
            await NotifyProjectAsync(id, "deleted", cleared).ConfigureAwait(false);
            return Json("{}");
        }
        ValidateFields(p, method == "project/import" ? ["idempotencyKey", "name", "metadata", "roots", "threads"]
            : ["idempotencyKey", "name", "metadata", "roots"]);
        var key = Text(p, "idempotencyKey");
        var name = Text(p, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(key) || System.Text.Encoding.UTF8.GetByteCount(key) > 512 ||
            string.IsNullOrEmpty(name)) throw Invalid("Invalid project name or idempotency key.");
        var roots = ProjectRoots(p) ?? throw Invalid("Project roots are required.");
        var metadata = ProjectMetadata(p) ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new List<Guid>();
        if (p.TryGetProperty("threads", out var members) && members.ValueKind != JsonValueKind.Null)
        {
            if (members.ValueKind != JsonValueKind.Array) throw Invalid("Invalid project members.");
            var distinct = new HashSet<Guid>();
            foreach (var member in members.EnumerateArray())
            {
                if (member.ValueKind != JsonValueKind.String || !member.TryGetGuid(out var id) ||
                    id == Guid.Empty || !distinct.Add(id)) throw Invalid("Invalid or duplicate project member.");
                ids.Add(id);
            }
        }
        var (project, created) = await store.ImportProjectAsync(key, name, roots, metadata, [.. ids], ct).ConfigureAwait(false);
        if (created) await NotifyProjectAsync(project.Id, "created", ids).ConfigureAwait(false);
        return ProjectResult(project);
    }

    private static string[]? ProjectRoots(JsonElement p)
    {
        if (!p.TryGetProperty("roots", out var paths) || paths.ValueKind == JsonValueKind.Null) return null;
        if (paths.ValueKind != JsonValueKind.Array)
            throw Invalid("Project roots are required.");
        var roots = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var root in paths.EnumerateArray())
        {
            if (root.ValueKind != JsonValueKind.Object) throw Invalid("Invalid project root.");
            ValidateFields(root, ["path"]);
            var path = Text(root, "path");
            if (path is null || !Path.IsPathFullyQualified(path) || !seen.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
                throw Invalid("Invalid or duplicate project root.");
            roots.Add(path);
        }
        return [.. roots];
    }

    private static Dictionary<string, string>? ProjectMetadata(JsonElement p)
    {
        if (!p.TryGetProperty("metadata", out var map) || map.ValueKind == JsonValueKind.Null) return null;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (map.ValueKind != JsonValueKind.Object) throw Invalid("Invalid project metadata.");
        foreach (var field in map.EnumerateObject())
            if (field.Value.ValueKind != JsonValueKind.String || !metadata.TryAdd(field.Name, field.Value.GetString() ?? ""))
                throw Invalid("Invalid project metadata field.");
        return metadata;
    }

    private async Task<JsonElement> ProjectDirectoryAsync(string method, JsonElement p, CancellationToken ct)
    {
        if (method == "project/list") return await ProjectListAsync(p, ct).ConfigureAwait(false);
        var id = Text(p, "projectId");
        if (string.IsNullOrWhiteSpace(id)) throw Invalid("Project ID is required.");
        if (method == "project/read")
        {
            ValidateFields(p, ["projectId"]);
            return ProjectResult(await store.ReadProjectAsync(id, ct).ConfigureAwait(false));
        }
        if (method == "project/move")
        {
            ValidateFields(p, ["projectId", "beforeProjectId"]);
            var before = Text(p, "beforeProjectId");
            if (before == id || before == "") throw Invalid("Invalid project move target.");
            if (await store.MoveProjectAsync(id, before, ct).ConfigureAwait(false))
                await NotifyProjectAsync(id, "updated", []).ConfigureAwait(false);
            return Json("{}");
        }
        ValidateFields(p, ["projectId", "name", "roots", "metadata"]);
        var name = Text(p, "name")?.Trim();
        if (name == "") throw Invalid("Project name must not be empty.");
        var (project, changed) = await store.UpdateProjectAsync(id, name, ProjectRoots(p), ProjectMetadata(p), ct)
            .ConfigureAwait(false);
        if (changed) await NotifyProjectAsync(id, "updated", []).ConfigureAwait(false);
        return ProjectResult(project);
    }

    private static CodexProjectQuery ProjectQuery(JsonElement p)
    {
        ValidateFields(p, ["cursor", "limit", "sortKey", "sortDirection"]);
        var key = Text(p, "sortKey");
        var direction = Text(p, "sortDirection");
        if (key is null && direction is not null) throw Invalid("sortDirection requires sortKey.");
        key ??= "position";
        direction ??= key == "position" ? "asc" : "desc";
        if (key is not ("position" or "recencyAt") || direction is not ("asc" or "desc"))
            throw Invalid("Invalid project ordering.");
        uint limit = 25;
        if (p.TryGetProperty("limit", out var count) && count.ValueKind != JsonValueKind.Null &&
            (count.ValueKind != JsonValueKind.Number || !count.TryGetUInt32(out limit))) throw Invalid("Invalid project limit.");
        var query = new CodexProjectQuery(key == "recencyAt", direction == "desc",
            (int)Math.Clamp(limit, 1u, 100u) + 1, null, null);
        if (Text(p, "cursor") is not { } cursor) return query;
        if (System.Text.Encoding.UTF8.GetByteCount(cursor) > 128) throw Invalid("Oversized project cursor.");
        var parts = cursor.Split('|');
        if (!(parts.Length == 2 && !query.ByRecency && !query.Descending) &&
            !(parts.Length == 5 && parts[0] == "v1" && parts[1] == key && parts[2] == direction))
            throw Invalid("Mismatched project cursor.");
        if (!Guid.TryParseExact(parts[^1], "D", out var id) || id.ToString() != parts[^1])
            throw Invalid("Invalid project cursor ID.");
        long? value = null;
        if (parts[^2] != "null" || !query.ByRecency)
        {
            if (!long.TryParse(parts[^2], System.Globalization.CultureInfo.InvariantCulture, out var parsed) ||
                parsed.ToString(System.Globalization.CultureInfo.InvariantCulture) != parts[^2] || !query.ByRecency && parsed < 0)
                throw Invalid("Invalid project cursor value.");
            value = parsed;
        }
        return query with { AnchorId = parts[^1], AnchorValue = value };
    }

    private async Task<JsonElement> ProjectListAsync(JsonElement p, CancellationToken ct)
    {
        var query = ProjectQuery(p);
        var rows = await store.ListProjectsAsync(query, ct).ConfigureAwait(false);
        if (rows.Count > query.Take) throw new InvalidOperationException("Project page exceeded its bound.");
        var data = new JsonArray();
        var lastId = query.AnchorId;
        var lastValue = query.AnchorValue;
        string? cursor = null;
        foreach (var row in rows)
        {
            if (lastId is not null && query.Compare(row, lastValue, lastId) <= 0)
                throw new InvalidOperationException("Project page did not advance.");
            if (data.Count == query.Take - 1)
            {
                var prefix = query.ByRecency ? (query.Descending ? "v1|recencyAt|desc|" : "v1|recencyAt|asc|")
                    : query.Descending ? "v1|position|desc|" : "";
                cursor = prefix + (lastValue?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null") + "|" + lastId;
                break;
            }
            data.Add((JsonNode)ProjectNode(row.Project with { RecencyAt = row.RecencyMilliseconds / 1000 }));
            lastId = row.Project.Id;
            lastValue = query.Value(row);
        }
        return Element(new JsonObject { ["data"] = data, ["nextCursor"] = cursor });
    }

    private static JsonElement ProjectResult(CodexStoredProject project)
        => Element(new JsonObject { ["project"] = ProjectNode(project) });

    private static JsonObject ProjectNode(CodexStoredProject project)
    {
        var fields = new JsonObject();
        foreach (var pair in project.Metadata) fields[pair.Key] = pair.Value;
        return new JsonObject
        {
            ["id"] = project.Id, ["name"] = project.Name, ["metadata"] = fields,
            ["roots"] = new JsonArray(project.Roots.Select(path => (JsonNode)new JsonObject { ["path"] = path }).ToArray()),
            ["createdAt"] = project.CreatedAt, ["updatedAt"] = project.UpdatedAt, ["recencyAt"] = project.RecencyAt
        };
    }

    private async Task NotifyProjectAsync(string projectId, string action, IEnumerable<Guid> threads)
    {
        await EmitAsync("project/changed", new JsonObject { ["projectId"] = projectId, ["changeType"] = action }).ConfigureAwait(false);
        foreach (var id in threads)
            await EmitAsync("thread/project/updated", new JsonObject
            {
                ["threadId"] = id.ToString(), ["projectId"] = action == "deleted" ? null : projectId
            }).ConfigureAwait(false);
    }

    private async Task<JsonElement> UpdateMetadataAsync(JsonElement p, CancellationToken ct)
    {
        ValidateFields(p, ["threadId", "gitInfo", "daybreakEnabled", "projectId"]);
        var id = Id(p, "threadId");
        var project = Text(p, "projectId");
        if (project is not null) await store.RequireProjectAsync(project, ct).ConfigureAwait(false);
        JsonElement? git = null;
        if (p.TryGetProperty("gitInfo", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.EnumerateObject().Any())
                throw Invalid("gitInfo must include at least one field.");
            ValidateFields(value, ["sha", "branch", "originUrl"]);
            git = value;
        }
        bool? daybreak = p.TryGetProperty("daybreakEnabled", out var preference) && preference.ValueKind != JsonValueKind.Null
            ? Flag(p, "daybreakEnabled") : null;
        if (git is null && daybreak is null && project is null) throw Invalid("Thread metadata update must include at least one field.");
        CodexThreadDocument updated;
        string? previous;
        await admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CheckAttachmentAdmission(id);
            var before = await store.ReadAsync(id, ct).ConfigureAwait(false);
            previous = before.ProjectId;
            updated = await store.UpdateMetadataAsync(id, before.Revision, git, daybreak, ct, project).ConfigureAwait(false);
        }
        finally { admission.Release(); }
        if (updated.ProjectId != previous)
            await EmitAsync("thread/project/updated", new JsonObject
            {
                ["threadId"] = id.ToString(), ["projectId"] = updated.ProjectId
            }).ConfigureAwait(false);
        return Element(new JsonObject { ["thread"] = Thread(updated, false) });
    }

    private static JsonObject? GitInfo(CodexStoredGitInfo? info) => info is null ? null : new JsonObject
    {
        ["sha"] = info.Sha, ["branch"] = info.Branch, ["originUrl"] = info.OriginUrl
    };

    private async Task<JsonElement> SetNameAsync(JsonElement p, CancellationToken ct)
    {
        ValidateFields(p, ["threadId", "name"]);
        var id = Id(p, "threadId");
        var name = Text(p, "name") ?? throw Invalid("Thread name is required.");
        CodexThreadDocument updated;
        await admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CheckAttachmentAdmission(id);
            var before = await store.ReadAsync(id, ct).ConfigureAwait(false);
            updated = await store.SetNameAsync(id, before.Revision, name, ct).ConfigureAwait(false);
        }
        finally { admission.Release(); }
        await EmitAsync("thread/name/updated", new JsonObject { ["threadId"] = id.ToString(), ["threadName"] = updated.Name }).ConfigureAwait(false);
        return Json("{}");
    }
}
