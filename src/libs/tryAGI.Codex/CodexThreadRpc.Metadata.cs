using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexThreadRpc
{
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
        if (!p.TryGetProperty("roots", out var paths) || paths.ValueKind != JsonValueKind.Array)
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
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (p.TryGetProperty("metadata", out var map) && map.ValueKind != JsonValueKind.Null)
        {
            if (map.ValueKind != JsonValueKind.Object) throw Invalid("Invalid project metadata.");
            foreach (var field in map.EnumerateObject())
                if (field.Value.ValueKind != JsonValueKind.String || !metadata.TryAdd(field.Name, field.Value.GetString() ?? ""))
                    throw Invalid("Invalid project metadata field.");
        }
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
        var (project, created) = await store.ImportProjectAsync(key, name, [.. roots], metadata, [.. ids], ct).ConfigureAwait(false);
        if (created) await NotifyProjectAsync(project.Id, "created", ids).ConfigureAwait(false);
        var fields = new JsonObject();
        foreach (var pair in project.Metadata) fields[pair.Key] = pair.Value;
        return Element(new JsonObject { ["project"] = new JsonObject
        {
            ["id"] = project.Id, ["name"] = project.Name, ["metadata"] = fields,
            ["roots"] = new JsonArray(project.Roots.Select(path => (JsonNode)new JsonObject { ["path"] = path }).ToArray()),
            ["createdAt"] = project.CreatedAt, ["updatedAt"] = project.UpdatedAt, ["recencyAt"] = project.RecencyAt
        } });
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
