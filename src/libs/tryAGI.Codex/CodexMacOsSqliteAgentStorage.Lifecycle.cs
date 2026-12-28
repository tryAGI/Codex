namespace tryAGI.Codex;

public sealed partial class CodexMacOsSqliteAgentStorage : ICodexPendingSpawnStorage
{
    /// <inheritdoc />
    public Task<bool> CompareClosePendingSpawnAsync(string accountId, CodexNamedAgentIdentity child,
        string expectedGraphRevision, CancellationToken cancellationToken)
    {
        Account(accountId);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedGraphRevision);
        if (child.SpawnOrigin is not { IsValid: true } origin || child.ThreadId == child.RootThreadId)
            throw new ArgumentException("Expected a named spawn.", nameof(child));
        return database.WriteAsync(sql =>
        {
            var root = child.RootThreadId;
            var revision = RequireRoot(sql, root);
            if (Revision(revision) != expectedGraphRevision ||
                Edge(sql, child.ThreadId) is not { Edge.Status: CodexThreadSpawnEdgeStatus.Open } row ||
                row.Root != root || row.Identity != child ||
                Header(sql, child.ThreadId) is not { Revision: 1, Turns: 0, Archived: false } ||
                TreeRows(sql, root).Any(edge => edge.Edge.ParentThreadId == child.ThreadId) ||
                !Settled(sql, child.ThreadId)) return false;
            var mailbox = ReadMailbox(sql, root, child.ThreadId);
            if (mailbox.Revision != 1 || mailbox.Claim is not null || mailbox.Pending.Count != 1 ||
                mailbox.Pending[0].Id != origin.InitialMessageId) return false;
            ExpectOne(sql.Change("UPDATE agent_edges SET status=?2 WHERE child=?1 AND status=?3;",
                child.ThreadId, (int)CodexThreadSpawnEdgeStatus.Closed, (int)CodexThreadSpawnEdgeStatus.Open));
            AdvanceRoot(sql, root, revision);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> CompareCloseNamedAgentSubtreeAsync(string accountId, Guid rootThreadId, Guid childThreadId,
        string expectedGraphRevision, CancellationToken cancellationToken)
    {
        Account(accountId);
        Id(rootThreadId); Id(childThreadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedGraphRevision);
        if (rootThreadId == childThreadId) throw new ArgumentException("The root cannot be closed as a spawned agent.");
        return database.WriteAsync(sql =>
        {
            var revision = RequireRoot(sql, rootThreadId);
            if (Revision(revision) != expectedGraphRevision) return false;
            var rows = TreeRows(sql, rootThreadId);
            var directory = validator.ValidateAgentIdentitySnapshot(Snapshot(rootThreadId, revision, rows), rootThreadId);
            var incoming = rows.SingleOrDefault(row => row.Edge.ChildThreadId == childThreadId);
            if (incoming?.Identity is null) return false;
            _ = directory.GetRecorded(childThreadId);
            var subtree = Descendants(childThreadId, rows).Prepend(incoming).ToArray();
            // SQLite serializes this preflight with every grant, journal and graph writer.
            // Never close an active runtime or lose an outstanding admission.
            if (subtree.Any(row => !Settled(sql, row.Edge.ChildThreadId)))
                return false;
            var open = subtree.Where(row => row.Edge.Status == CodexThreadSpawnEdgeStatus.Open).ToArray();
            if (open.Length == 0) return true;
            // Reverse breadth-first order is child-first. All edges commit together.
            foreach (var row in open.Reverse())
                ExpectOne(sql.Change("UPDATE agent_edges SET status=?2 WHERE child=?1 AND status=?3;",
                    row.Edge.ChildThreadId, (int)CodexThreadSpawnEdgeStatus.Closed, (int)CodexThreadSpawnEdgeStatus.Open));
            AdvanceRoot(sql, rootThreadId, revision);
            return true;
        }, cancellationToken);
    }

}
