using Sql = tryAGI.Codex.CodexMacOsAgentSqlite.Connection;

namespace tryAGI.Codex;

public sealed partial class CodexMacOsSqliteAgentStorage : ICodexPendingSpawnStorage, ICodexThreadDeletionStorage
{
    private static bool Deleted(Sql sql, Guid id)
        => sql.Query("SELECT 1 FROM agent_deleted WHERE id=?1;", row => row.Number(0), 1, id).Count != 0;

    private static byte[] DispatchDigest(CodexAgentSpawnOrigin origin)
        => System.Security.Cryptography.SHA256.HashData(CodexMacOsAgentSqlite.Text(origin.SourceDispatchId));

    /// <inheritdoc />
    public Task<CodexThreadDeletionPlan> ReadDeletionPlanAsync(string accountId, Guid rootThreadId,
        CancellationToken cancellationToken)
    {
        Account(accountId);
        Id(rootThreadId);
        if (!SupportsPermanentDeletion) throw new InvalidOperationException("Deletion requires a store with deletion support.");
        return database.ReadAsync(sql => PlanDeletion(sql, rootThreadId, cancellationToken)
            ?? throw new InvalidOperationException("Deletion scope unavailable or still owned."), cancellationToken);
    }

    private CodexThreadDeletionPlan? PlanDeletion(Sql sql, Guid requested, CancellationToken ct)
    {
        var root = Edge(sql, requested)?.Root ?? requested;
        if (RootRevision(sql, root) is not { } revision) return null;
        var rows = TreeRows(sql, root);
        _ = validator.ValidateAgentIdentitySnapshot(Snapshot(root, revision, rows), root);
        var descendants = Descendants(requested, rows);
        if (descendants.Length >= MaximumEdges) return null;
        var ids = descendants.Select(row => row.Edge.ChildThreadId).Append(requested).ToHashSet();
        var targets = new List<CodexThreadDeletionTarget>();
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        hash.AppendData(root.ToByteArray());
        hash.AppendData(BitConverter.GetBytes(revision));
        if (SupportsBoards) hash.AppendData(BitConverter.GetBytes(BoardRevision(sql, root)));
        foreach (var id in ids.Order())
        {
            ct.ThrowIfCancellationRequested();
            if (!Settled(sql, id)) return null;
            if (sql.Query("SELECT 1 FROM agent_forks WHERE source=?1 LIMIT 1;",
                row => row.Number(0), 1, id).Count != 0) return null;
            hash.AppendData(id.ToByteArray());
            var mailRevision = sql.Query("SELECT revision FROM agent_mail WHERE recipient=?1;",
                row => row.Number(0), 1, id).SingleOrDefault();
            hash.AppendData(BitConverter.GetBytes(mailRevision));
        }
        // Reject retained pending mail referring to a removed sender.
        foreach (var id in rows.Select(row => row.Edge.ChildThreadId).Append(root))
        {
            ct.ThrowIfCancellationRequested();
            if (!ids.Contains(id) && Header(sql, id) is not null &&
                ReadMailbox(sql, root, id).Pending.Any(mail => ids.Contains(mail.SenderThreadId))) return null;
        }
        foreach (var row in descendants.Reverse())
            targets.Add(new(row.Edge.ChildThreadId, row.Edge.ParentThreadId, Header(sql, row.Edge.ChildThreadId)?.Revision));
        targets.Add(new(requested, null, Header(sql, requested)?.Revision));
        return new(accountId, requested, Convert.ToHexString(hash.GetHashAndReset()), targets.AsReadOnly());
    }

    /// <inheritdoc />
    public Task<bool> CompareDeleteAsync(CodexThreadDeletionPlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        Account(plan.AccountId);
        Id(plan.RootThreadId);
        if (!SupportsPermanentDeletion) throw new InvalidOperationException("Deletion requires a store with deletion support.");
        var targets = plan.Targets.ToArray();
        return database.WriteAsync(sql =>
        {
            var current = PlanDeletion(sql, plan.RootThreadId, cancellationToken);
            if (current is null || current.GraphRevision != plan.GraphRevision ||
                !current.Targets.SequenceEqual(targets)) return false;
            var root = Edge(sql, plan.RootThreadId)?.Root ?? plan.RootThreadId;
            var revision = RequireRoot(sql, root);
            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = target.ThreadId;
                var row = Edge(sql, id);
                if (row?.Identity?.SpawnOrigin is { } origin)
                    ExpectOne(sql.Change("INSERT INTO agent_deleted_dispatch(parent,turn,digest) VALUES(?1,?2,?3);",
                        row.Edge.ParentThreadId, origin.ParentTurnId, DispatchDigest(origin)));
                ExpectOne(sql.Change("INSERT INTO agent_deleted(id) VALUES(?1);", id));
                sql.Change("DELETE FROM agent_mail WHERE recipient=?1;", id);
                sql.Change("DELETE FROM agent_grants WHERE recipient=?1;", id);
                sql.Change("DELETE FROM agent_forks WHERE child=?1;", id);
                if (row is not null) ExpectOne(sql.Change("DELETE FROM agent_edges WHERE child=?1;", id));
                if (target.Revision is { } expected)
                    ExpectOne(sql.Change("DELETE FROM agent_threads WHERE id=?1 AND revision=?2;", id, expected));
            }
            if (SupportsBoards)
                DeleteBoardReferences(sql, root, targets.Select(target => target.ThreadId).ToHashSet());
            if (root == plan.RootThreadId) ExpectOne(sql.Change("DELETE FROM agent_roots WHERE id=?1;", root));
            else AdvanceRoot(sql, root, revision);
            return true;
        }, cancellationToken);
    }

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
