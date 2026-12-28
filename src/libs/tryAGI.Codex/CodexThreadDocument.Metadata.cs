namespace tryAGI.Codex;

public sealed partial record CodexThreadDocument
{
    /// <summary>Explicit display name, independent of the first user message.</summary>
    public string? Name { get; init; }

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
