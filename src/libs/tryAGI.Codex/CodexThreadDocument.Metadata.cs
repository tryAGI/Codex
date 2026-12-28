namespace tryAGI.Codex;

public sealed partial record CodexThreadDocument
{
    /// <summary>Explicit display name, independent of the first user message.</summary>
    public string? Name { get; init; }

    /// <summary>Independent section assignment maintained by the section transaction.</summary>
    public CodexThreadSectionMembership? SectionMembership { get; init; }

    /// <summary>Account-scoped project membership. Does not confer permissions.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Stored Git metadata, independent of model settings.</summary>
    public CodexStoredGitInfo? GitInfo { get; init; }

    /// <summary>Saved client preference; never grants execution privileges.</summary>
    public bool? DaybreakEnabled { get; init; }

    /// <summary>Durable archive timestamp; null for an unarchived thread.</summary>
    public DateTimeOffset? ArchivedAt { get; init; }
}

/// <summary>Persisted Git identity with credentials removed from the remote.</summary>
public sealed record CodexStoredGitInfo
{
    /// <summary>Commit identity.</summary>
    public string? Sha { get; init; }
    /// <summary>Branch name.</summary>
    public string? Branch { get; init; }
    private string? originUrl;
    /// <summary>Sanitized remote, preserving the Git path spelling.</summary>
    public string? OriginUrl { get => originUrl; init => originUrl = value is null ? null : CodexGitRemote.Sanitize(value); }
}

/// <summary>Optional host capability for account-scoped project membership.
/// Every write (including creation and mutation snapshots) must atomically check any
/// assigned project against the authenticated account in the thread transaction.
/// Reject deleted or invisible projects without writing. Deletion must clear membership
/// and advance affected thread versions in the same transaction.</summary>
public interface ICodexThreadProjectStorage : ICodexThreadStorage
{
    /// <summary>Preflight only. Does not replace the mandatory check at commit.</summary>
    Task<bool> CanAssignProjectAsync(string accountId, string projectId, CancellationToken cancellationToken);
}

/// <summary>Account-owned project snapshot. Timestamps are Unix seconds.</summary>
public sealed record CodexStoredProject(string Id, string Name, IReadOnlyList<string> Roots,
    IReadOnlyDictionary<string, string> Metadata, long CreatedAt, long UpdatedAt, long? RecencyAt = null);

/// <summary>Host transaction for project creation, import and deletion. The host must authenticate
/// the account and authorize and canonicalize roots in its own filesystem scope. Never grant
/// filesystem access from membership. All rows, version checks and the idempotency record must
/// commit atomically in the same store. Use the supplied transform on each locked thread row.</summary>
public interface ICodexProjectCatalogStorage : ICodexThreadProjectStorage
{
    /// <summary>Return the existing project without applying any changes on account/key replay.
    /// On creation reject missing, foreign or non-durable rows and publish all changes together.</summary>
    Task<(CodexStoredProject Project, bool Created)> ImportProjectAsync(string accountId, string key,
        CodexStoredProject proposed, IReadOnlyList<Guid> threads, Func<Guid, System.Text.Json.JsonElement,
        System.Text.Json.JsonElement> assign, CancellationToken cancellationToken);

    /// <summary>Remove the project and clear every membership atomically. Return the affected
    /// non-archived thread IDs in delivery order. Reject missing or unauthorized projects.</summary>
    Task<IReadOnlyList<Guid>> DeleteProjectAsync(string accountId, string projectId,
        Func<Guid, System.Text.Json.JsonElement, System.Text.Json.JsonElement> clear, CancellationToken cancellationToken);
}

/// <summary>Storage sort values retain millisecond precision even though the RPC returns seconds.</summary>
public sealed record CodexProjectRow(CodexStoredProject Project, long Position, long? RecencyMilliseconds);

/// <summary>Exclusive seek in a single account. A null anchor ID starts at the beginning.
/// Null recency sorts last in both directions. IDs break ties in the requested direction.</summary>
public sealed record CodexProjectQuery(bool ByRecency, bool Descending, int Take, string? AnchorId, long? AnchorValue)
{
    /// <summary>Returns the exact sort value for a row.</summary>
    public long? Value(CodexProjectRow row) => ByRecency ? row.RecencyMilliseconds : row.Position;

    /// <summary>Compares a row with another row or the exclusive cursor.</summary>
    public int Compare(CodexProjectRow row, long? value, string id)
    {
        var current = Value(row);
        if (current.HasValue != value.HasValue) return current.HasValue ? -1 : 1;
        var order = Nullable.Compare(current, value);
        if (order == 0) order = string.CompareOrdinal(row.Project.Id, id);
        return Descending ? -order : order;
    }

    /// <summary>Applies the server ordering to a small authorized snapshot. Database hosts
    /// can perform the same seek and limit directly in their index.</summary>
    public IReadOnlyList<CodexProjectRow> SelectPage(IEnumerable<CodexProjectRow> rows)
        => rows.Where(row => AnchorId is null || Compare(row, AnchorValue, AnchorId) > 0)
            .Order(Comparer<CodexProjectRow>.Create((left, right) => Compare(left, Value(right), right.Project.Id)))
            .Take(Take).ToArray();
}

/// <summary>Optional authorized directory operations on the same project and thread store.
/// Resolve IDs only within the authenticated account. Reject unknown IDs with ArgumentException.
/// Check roots in the host's authorized filesystem before applying a patch.</summary>
public interface ICodexProjectDirectoryStorage : ICodexProjectCatalogStorage
{
    /// <summary>Read a single visible project.</summary>
    Task<CodexStoredProject> ReadProjectAsync(string accountId, string id, CancellationToken cancellationToken);

    /// <summary>Read at most query.Take ordered rows including one lookahead row.</summary>
    Task<IReadOnlyList<CodexProjectRow>> ListProjectsAsync(string accountId, CodexProjectQuery query,
        CancellationToken cancellationToken);

    /// <summary>Apply the transform to the locked current project. A reference-identical
    /// result means no write. Return the committed row and whether it changed.</summary>
    Task<(CodexStoredProject Project, bool Changed)> UpdateProjectAsync(string accountId, string id,
        Func<CodexStoredProject, CodexStoredProject> update, CancellationToken cancellationToken);

    /// <summary>Move before an existing target, or append if null. Return false on unchanged
    /// order. Do not update metadata timestamps when reordering projects.</summary>
    Task<bool> MoveProjectAsync(string accountId, string id, string? beforeId, CancellationToken cancellationToken);
}

/// <summary>Optional presentation data for a thread section.</summary>
public sealed record CodexSectionAppearance(string? Icon, string? Color);

/// <summary>Named account-owned section, independent of its member threads.</summary>
public sealed record CodexThreadSection(string Id, string Name, CodexSectionAppearance? Appearance)
{
    /// <summary>Built-in immutable section shared with Rust.</summary>
    public static CodexThreadSection Pinned { get; } = new("01984de2-8f74-7c91-a3b2-5c5e937cf318", "Pinned", null);
}

/// <summary>Member projection in the thread journal. Position is private to storage.</summary>
public sealed record CodexThreadSectionMembership(CodexThreadSection Section, long Position, long EnteredAt);

/// <summary>Transactional account-scoped section extension. Include Pinned when listing.
/// Every write must authorize all IDs and lock affected rows in the same thread store.
/// Update all member projections on rename, and clear even archived memberships on deletion.
/// Reject foreign or missing targets and before IDs outside the destination without writing.</summary>
public interface ICodexThreadSectionStorage : ICodexThreadStorage
{
    /// <summary>Return at most take rows ordered by ID strictly after the cursor.</summary>
    Task<IReadOnlyList<CodexThreadSection>> ListSectionsAsync(string accountId, string? cursor, int take, CancellationToken ct);

    /// <summary>Create, rename or delete a section. A null previous value is allowed only on
    /// creation. Apply project to each locked member's body and commit changes together.</summary>
    Task<CodexThreadSection?> EditSectionAsync(string accountId, string id, bool create,
        Func<CodexThreadSection?, CodexThreadSection?> edit,
        Func<Guid, System.Text.Json.JsonElement, CodexThreadSectionMembership?, System.Text.Json.JsonElement> project,
        CancellationToken ct);

    /// <summary>Move or remove one member. Preserve entry time within a section. Apply project
    /// to any rows whose position changes and commit atomically with membership.</summary>
    Task MoveSectionMemberAsync(string accountId, Guid threadId, string? sectionId, Guid? before,
        Func<Guid, System.Text.Json.JsonElement, CodexThreadSectionMembership?, System.Text.Json.JsonElement> project,
        CancellationToken ct);
}
