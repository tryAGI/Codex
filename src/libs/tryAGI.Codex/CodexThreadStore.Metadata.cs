using System.Text.Json;

namespace tryAGI.Codex;

public sealed partial class CodexThreadStore
{
    /// <summary>Persists an explicit display name using the same revision fence as the thread journal.</summary>
    public Task<CodexThreadDocument> SetNameAsync(Guid threadId, long expectedRevision, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var normalized = name.Trim();
        if (normalized.Length == 0) throw new ArgumentException("Thread name must not be empty.", nameof(name));
        return ChangeAsync(threadId, expectedRevision, thread => RequireUnarchived(thread) with { Name = normalized }, cancellationToken);
    }

    private ICodexThreadSectionStorage Sections => storage as ICodexThreadSectionStorage
        ?? throw new CodexThreadRpcException(-32601, "Thread section storage is not configured.");

    internal Task<IReadOnlyList<CodexThreadSection>> ListSectionsAsync(string? cursor, int take, CancellationToken ct)
        => Sections.ListSectionsAsync(accountId, cursor, take, ct);

    private JsonElement ProjectMembership(Guid id, JsonElement body, CodexThreadSectionMembership? membership)
    {
        var thread = Decode(body);
        RequireDurableThread(thread);
        if (thread.Id != id) throw new CodexThreadConflictException();
        var next = Encode(thread with { SectionMembership = membership, Revision = checked(thread.Revision + 1) },
            reserveRealtimeClosure: true);
        _ = Decode(next);
        return next;
    }

    internal Task<CodexThreadSection?> EditSectionAsync(string id, bool create, string? name,
        bool replaceAppearance, CodexSectionAppearance? appearance, CancellationToken ct)
        => Sections.EditSectionAsync(accountId, id, create, prior =>
        {
            if (create != (prior is null) || prior is not null && prior.Id != id)
                throw new ArgumentException("Invalid thread section identity.");
            return name is null ? null : new CodexThreadSection(id, name, replaceAppearance ? appearance : prior?.Appearance);
        }, ProjectMembership, ct);

    internal Task MoveSectionMemberAsync(Guid id, string? section, Guid? before, CancellationToken ct)
        => Sections.MoveSectionMemberAsync(accountId, id, section, before, ProjectMembership, ct);

    private ICodexProjectDirectoryStorage ProjectDirectory => storage as ICodexProjectDirectoryStorage
        ?? throw new CodexThreadRpcException(-32601, "Project directory storage is not configured.");

    internal Task<CodexStoredProject> ReadProjectAsync(string id, CancellationToken ct)
        => ProjectDirectory.ReadProjectAsync(accountId, id, ct);

    internal Task<IReadOnlyList<CodexProjectRow>> ListProjectsAsync(CodexProjectQuery query, CancellationToken ct)
        => ProjectDirectory.ListProjectsAsync(accountId, query, ct);

    internal Task<bool> MoveProjectAsync(string id, string? before, CancellationToken ct)
        => ProjectDirectory.MoveProjectAsync(accountId, id, before, ct);

    internal Task<(CodexStoredProject Project, bool Changed)> UpdateProjectAsync(string id, string? name,
        string[]? roots, Dictionary<string, string>? metadata, CancellationToken ct)
        => ProjectDirectory.UpdateProjectAsync(accountId, id, current =>
        {
            if ((name is null || name == current.Name) &&
                (roots is null || roots.SequenceEqual(current.Roots, StringComparer.Ordinal)) &&
                (metadata is null || metadata.Count == current.Metadata.Count &&
                    current.Metadata.All(p => metadata.TryGetValue(p.Key, out var value) && value == p.Value)))
                return current;
            return current with
            {
                Name = name ?? current.Name, Roots = roots ?? current.Roots,
                Metadata = metadata ?? current.Metadata, UpdatedAt = time.GetUtcNow().ToUnixTimeSeconds()
            };
        }, ct);

    private ICodexProjectCatalogStorage ProjectCatalog => storage as ICodexProjectCatalogStorage
        ?? throw new CodexThreadRpcException(-32601, "Atomic project storage is not configured.");

    private JsonElement AssignProject(Guid id, JsonElement body, string? expected, string? project)
    {
        var thread = Decode(body);
        RequireDurableThread(thread);
        if (thread.Id != id || expected is not null && expected != thread.ProjectId)
            throw new CodexThreadConflictException();
        var next = Encode(thread with { ProjectId = project, Revision = checked(thread.Revision + 1) },
            reserveRealtimeClosure: true);
        _ = Decode(next);
        return next;
    }

    internal Task<(CodexStoredProject Project, bool Created)> ImportProjectAsync(string key, string name,
        string[] roots, Dictionary<string, string> metadata, Guid[] threads, CancellationToken ct)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var proposed = new CodexStoredProject(Guid.CreateVersion7().ToString(), name, roots, metadata, now, now);
        return ProjectCatalog.ImportProjectAsync(accountId, key, proposed, threads,
            (id, body) => AssignProject(id, body, null, proposed.Id), ct);
    }

    internal async Task<IReadOnlyList<Guid>> DeleteProjectAsync(string project, CancellationToken ct)
    {
        var changed = await ProjectCatalog.DeleteProjectAsync(accountId, project,
            (id, body) => AssignProject(id, body, project, null), ct).ConfigureAwait(false);
        lock (ephemeralGate)
        {
            foreach (var pair in ephemeral.ToArray())
            {
                var thread = Decode(pair.Value);
                if (thread.ProjectId == project)
                    ephemeral[pair.Key] = Encode(thread with { ProjectId = null, Revision = checked(thread.Revision + 1) });
            }
        }
        return changed;
    }

    internal async Task RequireProjectAsync(string projectId, CancellationToken ct)
    {
        if (storage is not ICodexThreadProjectStorage projects)
            throw new CodexThreadRpcException(-32601, "Project membership requires the native project storage contract.");
        if (projectId.Length != 0 && !await projects.CanAssignProjectAsync(accountId, projectId, ct).ConfigureAwait(false))
            throw new ArgumentException("Project not found.");
    }

    internal Task<CodexThreadDocument> UpdateMetadataAsync(Guid id, long revision, JsonElement? git, bool? daybreakEnabled, CancellationToken ct, string? projectId = null)
        => ChangeAsync(id, revision, thread =>
        {
            if (thread.Settings.TryGetProperty("ephemeral", out var ephemeral) && ephemeral.ValueKind == JsonValueKind.True)
                throw new ArgumentException("Ephemeral threads do not support persisted metadata.");
            var info = thread.GitInfo;
            if (git is { } patch)
            {
                var previous = info ?? new CodexStoredGitInfo();
                info = new CodexStoredGitInfo
                {
                    Sha = PatchGitField(patch, "sha", previous.Sha),
                    Branch = PatchGitField(patch, "branch", previous.Branch),
                    OriginUrl = PatchGitField(patch, "originUrl", previous.OriginUrl)
                };
                if (info.Sha is null && info.Branch is null && info.OriginUrl is null) info = null;
            }
            return thread with
            {
                GitInfo = info, DaybreakEnabled = daybreakEnabled ?? thread.DaybreakEnabled,
                ProjectId = projectId switch { null => thread.ProjectId, "" => null, _ => projectId }
            };
        }, ct);

    private static string? PatchGitField(JsonElement patch, string field, string? previous)
    {
        if (!patch.TryGetProperty(field, out var value)) return previous;
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString()?.Trim() is not { Length: > 0 } text)
            throw new ArgumentException("gitInfo." + field + " must be a nonempty string or null.");
        return text;
    }
}
