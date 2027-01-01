using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sql = tryAGI.Codex.CodexMacOsAgentSqlite.Connection;

namespace tryAGI.Codex;

internal sealed record BoardRow(CodexBoardPost Metadata, Guid? Caller, string? Dispatch,
    string Text, string[] Notify, bool Created,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Silent = false);
internal sealed record BoardSubscription(string Name, Guid? Thread, Guid Recipient, bool Enabled);
internal sealed record BoardSnapshot(Guid Root, Dictionary<string, string?> Channels, BoardRow[] Posts,
    BoardSubscription[] Subscriptions, Dictionary<string, BoardOrigin>? Origins = null)
{
    internal BoardSnapshot RemoveMembers(HashSet<Guid> removed) => this with
    {
        // Shared discussions retain historical authorship, not deleted actors' dispatch authority.
        Posts = Posts.Select(row => row.Caller is { } id && removed.Contains(id)
            ? row with { Caller = null, Dispatch = null, Notify = [] } : row).ToArray(),
        Subscriptions = Subscriptions.Where(entry => !removed.Contains(entry.Recipient)).ToArray()
    };

    internal byte[] Encode()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, BoardJson.Default.BoardSnapshot);
        if (bytes.Length > 32 * 1024 * 1024) throw new InvalidOperationException("Board snapshot exceeds storage limit.");
        return bytes;
    }

    internal static BoardSnapshot Decode(byte[] body, Guid root)
    {
        var snapshot = JsonSerializer.Deserialize(body, BoardJson.Default.BoardSnapshot);
        if (snapshot is null || snapshot.Root != root || snapshot.Channels is not { Count: <= 4096 } ||
            snapshot.Posts is not { Length: <= 65536 } || snapshot.Subscriptions is null)
            throw new InvalidDataException("Invalid board snapshot.");
        return snapshot;
    }
}

[JsonSerializable(typeof(BoardSnapshot))]
internal sealed partial class BoardJson : JsonSerializerContext;

public sealed partial class CodexInMemoryAgentBoard
{
    // Used only on a private, single-operation working copy with no live notification sinks.
    internal BoardSnapshot Capture()
    {
        lock (gate)
        {
            var byMessage = requests.ToDictionary(pair => pair.Value.Metadata.MessageId, pair => pair.Key);
            var rows = posts.Values.Select(entry =>
            {
                var registered = byMessage.TryGetValue(entry.Metadata.MessageId, out var key);
                return new BoardRow(entry.Metadata, registered ? key.Item1 : null, registered ? key.Item2 : null,
                    entry.Text, entry.Notify, entry.CreatedChannel, entry.Silent);
            }).ToArray();
            var subscriptionsCopy = subscriptions.SelectMany(pair => pair.Value.Select(member =>
                new BoardSubscription(pair.Key.Item1, pair.Key.Item2, member.Key, member.Value))).ToArray();
            return new(root, new(channels, StringComparer.Ordinal), rows, subscriptionsCopy, new(origins, StringComparer.Ordinal));
        }
    }

    internal void Restore(BoardSnapshot snapshot)
    {
        if (snapshot.Root != root) throw new InvalidDataException("Board root mismatch.");
        foreach (var (name, description) in snapshot.Channels)
        {
            ValidateName(name);
            if (description is not null && Encoding.UTF8.GetByteCount(description) > 1600) throw new InvalidDataException("Invalid channel description.");
            Create(name, description, snapshot.Origins?.GetValueOrDefault(name));
        }
        foreach (var row in snapshot.Posts)
        {
            var meta = row.Metadata;
            if (!channels.ContainsKey(meta.ChannelName) || meta.MessageId == Guid.Empty || meta.ThreadId == Guid.Empty ||
                string.IsNullOrEmpty(row.Text) || Encoding.UTF8.GetByteCount(row.Text) > 65536 ||
                row.Notify is not { Length: <= 256 } || row.Silent && row.Notify.Length != 0 ||
                (row.Caller is null) != (row.Dispatch is null))
                throw new InvalidDataException("Invalid board post.");
            _ = CodexAgentPath.Parse(meta.Author);
            var entry = new Entry(meta, row.Text, row.Notify, row.Created, row.Silent, row.Text.EnumerateRunes().Count());
            posts.Add(meta.MessageId, entry);
            if (row.Caller is { } caller && row.Dispatch is { } dispatch)
            {
                if (caller == Guid.Empty || dispatch.Length == 0 || Encoding.UTF8.GetByteCount(dispatch) > 512)
                    throw new InvalidDataException("Invalid board receipt.");
                requests.Add((caller, dispatch), entry);
                retainedBytes += Encoding.UTF8.GetByteCount(dispatch);
            }
            retainedBytes += Encoding.UTF8.GetByteCount(meta.ChannelName) + Encoding.UTF8.GetByteCount(row.Text);
            foreach (var path in row.Notify) retainedBytes += Encoding.UTF8.GetByteCount(CodexAgentPath.Parse(path));
        }
        foreach (var row in snapshot.Posts) RequireTarget(row.Metadata.ChannelName, row.Metadata.ThreadId);
        foreach (var subscription in snapshot.Subscriptions)
        {
            if (subscription.Recipient == Guid.Empty) throw new InvalidDataException("Invalid subscriber.");
            RequireTarget(subscription.Name, subscription.Thread);
            Subscribers(subscription.Name, subscription.Thread).Add(subscription.Recipient, subscription.Enabled);
        }
    }
}

public sealed partial class CodexMacOsSqliteAgentStorage
{
    /// <summary>True only for an explicitly opened format-3 database.</summary>
    public bool SupportsBoards { get; private init; }

    /// <summary>Create or reopen an isolated format-3 store with transactional board deletion.
    /// The host must provide the same private storage and exclusive ownership as OpenWithDeletionAsync.
    /// This never upgrades a format-1 or format-2 database.</summary>
    public static async Task<CodexMacOsSqliteAgentStorage> OpenWithBoardsAsync(string path, string accountId,
        bool createNew = false, CancellationToken cancellationToken = default)
    {
        Token(accountId);
        var db = await CodexMacOsAgentSqlite.OpenAsync(path, accountId, createNew, cancellationToken,
            deletion: true, boards: true).ConfigureAwait(false);
        return new(db, accountId) { SupportsPermanentDeletion = true, SupportsBoards = true };
    }

    /// <summary>Bind a host-authorized actor to a durable discussion. Each operation rechecks current membership.
    /// Snapshot size is bounded at 32 MiB. Concurrent updates fail with a conflict, without automatic replay.</summary>
    public CodexPersistentAgentBoard OpenBoard(Guid root, Guid caller,
        Func<CodexNamedAgentIdentity, string, CodexBoardRights> rights)
    {
        if (!SupportsBoards) throw new InvalidOperationException("Board storage requires format 3.");
        Id(root);
        Id(caller);
        ArgumentNullException.ThrowIfNull(rights);
        return new(this, validator, root, caller, rights);
    }

    private static long BoardRevision(Sql sql, Guid root) =>
        sql.Query("SELECT revision FROM agent_boards WHERE root=?1;", row => row.Number(0), 1, root).SingleOrDefault();

    private static BoardSnapshot? LoadBoard(Sql sql, Guid root) =>
        sql.Query("SELECT body FROM agent_boards WHERE root=?1;", row => BoardSnapshot.Decode(row.Blob(0), root),
            1, root).SingleOrDefault();

    private static void DeleteBoardReferences(Sql sql, Guid root, HashSet<Guid> removed)
    {
        if (removed.Contains(root))
        {
            sql.Change("DELETE FROM agent_boards WHERE root=?1;", root);
            return;
        }
        if (LoadBoard(sql, root) is not { } snapshot) return;
        var body = snapshot.RemoveMembers(removed).Encode();
        ExpectOne(sql.Change("UPDATE agent_boards SET revision=?2,body=?3 WHERE root=?1;",
            root, checked(BoardRevision(sql, root) + 1), body));
    }

    internal Task<(long Graph, long Version, BoardSnapshot? Data)> ReadBoardAsync(Guid root, Guid caller, CancellationToken ct)
        => database.ReadAsync(sql =>
        {
            var graph = RequireRoot(sql, root);
            if (Edge(sql, root) is not null) throw new InvalidDataException("Expected an agent root.");
            var tree = validator.ValidateAgentIdentitySnapshot(Snapshot(root, graph, TreeRows(sql, root)), root);
            _ = tree.GetActive(caller);
            return (graph, BoardRevision(sql, root), LoadBoard(sql, root));
        }, ct);

    internal Task<bool> CommitBoardAsync(Guid root, long graph, long version, byte[]? body, CancellationToken ct)
    {
        bool Apply(Sql sql)
        {
            if (RootRevision(sql, root) != graph || BoardRevision(sql, root) != version)
                throw new CodexThreadConflictException();
            if (body is null) return true;
            if (version == 0)
                ExpectOne(sql.Change("INSERT INTO agent_boards(root,revision,body) VALUES(?1,1,?2);", root, body));
            else
                ExpectOne(sql.Change("UPDATE agent_boards SET revision=?2,body=?3 WHERE root=?1;",
                    root, checked(version + 1), body));
            return true;
        }
        return body is null ? database.ReadAsync(Apply, ct) : database.WriteAsync(Apply, ct);
    }
}

/// <summary>Local format-3 SQLite board. Successful writes mean durable commit only.
/// This adapter does not deliver live previews or wake agents.</summary>
public sealed partial class CodexPersistentAgentBoard
{
    private readonly CodexMacOsSqliteAgentStorage storage;
    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly Guid caller;
    private readonly Func<CodexNamedAgentIdentity, string, CodexBoardRights> rights;

    internal CodexPersistentAgentBoard(CodexMacOsSqliteAgentStorage storage, CodexThreadStore store,
        Guid root, Guid caller, Func<CodexNamedAgentIdentity, string, CodexBoardRights> rights)
        => (this.storage, this.store, this.root, this.caller, this.rights) = (storage, store, root, caller, rights);

    private async Task<T> RunAsync<T>(Func<CodexInMemoryAgentBoard, Task<T>> operation, bool write, CancellationToken ct)
    {
        var (graph, version, data) = await storage.ReadBoardAsync(root, caller, ct).ConfigureAwait(false);
        using var board = new CodexInMemoryAgentBoard(store, root, rights);
        if (data is not null) board.Restore(data);
        var result = await operation(board).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var body = write ? board.Capture().Encode() : null;
        if (body is not null && data is not null && body.AsSpan().SequenceEqual(data.Encode())) body = null;
        await storage.CommitBoardAsync(root, graph, version, body, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>Create an explicitly named discussion channel.</summary>
    public Task CreateChannelAsync(string name, string? description = null, bool subscribe = false,
        CancellationToken cancellationToken = default) => RunAsync(async board =>
        {
            await board.CreateChannelAsync(caller, name, description, subscribe, cancellationToken).ConfigureAwait(false);
            return true;
        }, true, cancellationToken);

    /// <summary>Post once using the original host dispatch identity.</summary>
    public Task<CodexBoardPost> PostAsync(string dispatchId, string name, string text, Guid? thread = null,
        bool createChannel = false, CancellationToken cancellationToken = default)
        => RunAsync(board => board.PostAsync(caller, dispatchId, name, text, thread, createChannel,
            cancellationToken: cancellationToken), true, cancellationToken);

    /// <summary>Persist a post without creating implicit subscriptions or notifications.</summary>
    public Task<CodexBoardPost> AppendAsync(string dispatchId, string name, string text, Guid? thread = null,
        bool createChannel = false, CancellationToken cancellationToken = default)
        => RunAsync(board => board.AppendAsync(caller, dispatchId, name, text, thread, createChannel,
            cancellationToken), true, cancellationToken);

    /// <summary>Read one post by scalar offsets.</summary>
    public Task<CodexBoardContent> ReadPostAsync(Guid message, int offset, int limit,
        CancellationToken cancellationToken = default)
        => RunAsync(board => board.ReadPostAsync(caller, message, offset, limit, cancellationToken), false, cancellationToken);

    /// <summary>Change the caller's subscription to a channel or thread.</summary>
    public Task SetSubscriptionAsync(string name, Guid? thread, bool enabled, CancellationToken cancellationToken = default)
        => SetMemberSubscriptionAsync(name, thread, enabled, caller, cancellationToken);

    /// <summary>Change an active member's subscription with board permission management rights.</summary>
    public Task SetMemberSubscriptionAsync(string name, Guid? thread, bool enabled, Guid recipient,
        CancellationToken cancellationToken = default)
        => RunAsync(async board =>
        {
            await board.SetSubscriptionAsync(caller, name, thread, enabled, recipient, cancellationToken).ConfigureAwait(false);
            return true;
        }, true, cancellationToken);
}
