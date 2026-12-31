using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>One immutable, LF-terminated batch. Compare both the bytes and checkpoint
/// before accepting a previously ambiguous append as successful.</summary>
public sealed record CodexStoredRolloutBatch(string? PreviousRevision, CodexRolloutReplayCheckpoint Checkpoint,
    ReadOnlyMemory<byte> Bytes)
{
    /// <inheritdoc/>
    public override string ToString() => $"Rollout batch ({Bytes.Length} bytes)";
}

/// <summary>Append-only log for one host-authorized account and thread. The host supplies
/// private encrypted storage, durable commits, an immutable database schema, and a dedicated
/// open primary connection for each operation. Do not enable automatic retries or ambient
/// transactions. Revoke grants in the connection factory and cancel in-flight operations
/// on revocation. No DDL, background work or connection at construction.</summary>
public sealed class CodexRelationalRolloutStore : ICodexRolloutAppendStore
{
    /// <summary>SQLite migration. One successor per predecessor, including the empty root.</summary>
    public const string SqliteSchema = """
        CREATE TABLE codex_rollout_v1 (
            scope BLOB NOT NULL, revision BLOB NOT NULL, parent BLOB NOT NULL,
            checkpoint BLOB NOT NULL CHECK(length(checkpoint) BETWEEN 1 AND 65536),
            payload BLOB NOT NULL CHECK(length(payload) BETWEEN 1 AND 33554432),
            PRIMARY KEY(scope,revision), UNIQUE(scope,parent),
            CHECK(length(revision)>0 AND revision<>parent)
        ) WITHOUT ROWID;
        """;

    /// <summary>PostgreSQL migration. Use a trusted schema search path.</summary>
    public const string PostgresSchema = """
        CREATE TABLE codex_rollout_v1 (
            scope bytea NOT NULL, revision bytea NOT NULL, parent bytea NOT NULL,
            checkpoint bytea NOT NULL CHECK(octet_length(checkpoint) BETWEEN 1 AND 65536),
            payload bytea NOT NULL CHECK(octet_length(payload) BETWEEN 1 AND 33554432),
            PRIMARY KEY(scope,revision), UNIQUE(scope,parent),
            CHECK(octet_length(revision)>0 AND revision<>parent)
        );
        """;

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Func<CancellationToken, ValueTask<DbConnection>> open;
    private readonly Guid thread;
    private readonly byte[] scope;

    /// <summary>Bind the authenticated owner and logical destination once.</summary>
    public CodexRelationalRolloutStore(string accountId, Guid threadId, Func<CancellationToken, ValueTask<DbConnection>> open)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(open);
        if (accountId.Length > 1024 || accountId.Any(char.IsControl) || threadId == Guid.Empty)
            throw new ArgumentException("Invalid rollout scope.");
        scope = System.Security.Cryptography.SHA256.HashData(Utf8.GetBytes(threadId.ToString("N") + "/" + accountId));
        thread = threadId;
        this.open = open;
    }

    private static byte[] Revision(string revision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        if (revision.Length > 512 || revision.Any(char.IsControl))
            throw new ArgumentException("Invalid revision.", nameof(revision));
        return Utf8.GetBytes(revision);
    }

    private static void Bind(DbCommand command, string name, byte[] bytes)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.Binary;
        parameter.Value = bytes;
        command.Parameters.Add(parameter);
    }

    private async ValueTask<DbConnection> ConnectAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connection = await open(ct).ConfigureAwait(false);
        if (connection.State == ConnectionState.Open) return connection;
        await connection.DisposeAsync().ConfigureAwait(false);
        throw new InvalidOperationException("Expected an open rollout connection.");
    }

    private CodexRolloutReplayCheckpoint Decode(byte[] bytes, string revision)
    {
        if (bytes.Length is 0 or > 65536) throw new InvalidDataException("Invalid checkpoint length.");
        var checkpoint = JsonSerializer.Deserialize(bytes, RolloutDatabaseJson.Default.CodexRolloutReplayCheckpoint)
            ?? throw new InvalidDataException("Missing rollout checkpoint.");
        _ = CodexRolloutReplayFence.RestoreCheckpoint(checkpoint, thread, revision);
        return checkpoint;
    }

    private async Task ValidateAsync(CodexRolloutReplayCheckpoint? expected, byte[] bytes,
        CodexRolloutReplayCheckpoint next, CancellationToken ct)
    {
        var revision = next.Cursor.SourceRevision;
        var offset = expected?.Cursor.ByteOffset ?? 0;
        var lines = (expected?.Cursor.NextLineNumber ?? 1) - 1;
        var fence = expected is null ? null : CodexRolloutReplayFence.RestoreCheckpoint(
            expected with { Cursor = expected.Cursor with { SourceRevision = revision } }, thread, revision);
        using var stream = new MemoryStream(bytes, writable: false);
        var count = 0;
        await foreach (var entry in CodexRolloutReader.ReadAsync(stream, revision, cancellationToken: ct).ConfigureAwait(false))
        {
            if (++count > 256 || !entry.HasNewline || entry.Status != CodexRolloutLineStatus.Record)
                throw new InvalidDataException("Invalid rollout suffix.");
            var adjusted = entry with
            {
                StartOffset = checked(offset + entry.StartOffset),
                LineNumber = checked(lines + entry.LineNumber),
                NextCursor = new(revision, checked(offset + entry.NextCursor.ByteOffset),
                    checked(lines + entry.NextCursor.NextLineNumber)),
            };
            if (fence is null) fence = CodexRolloutReplayFence.Begin(adjusted, thread);
            else fence.Observe(adjusted);
        }
        if (fence is null || fence.CaptureCheckpoint() != next)
            throw new InvalidDataException("Rollout checkpoint does not describe the supplied bytes.");
    }

    /// <inheritdoc/>
    public async Task<bool> TryAppendAsync(CodexRolloutReplayCheckpoint? expected, ReadOnlyMemory<byte> suffix,
        CodexRolloutReplayCheckpoint next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);
        cancellationToken.ThrowIfCancellationRequested();
        if (next.Cursor is null || next.ThreadId != thread || suffix.Length is 0 or > 33554432 ||
            expected is not null && (expected.Cursor is null || expected.ThreadId != thread ||
                expected.Cursor.SourceRevision == next.Cursor.SourceRevision))
            throw new InvalidDataException("Invalid rollout append request.");
        var revision = Revision(next.Cursor.SourceRevision);
        var parent = expected is null ? Array.Empty<byte>() : Revision(expected.Cursor.SourceRevision);
        var payload = suffix.ToArray();
        await ValidateAsync(expected, payload, next, cancellationToken).ConfigureAwait(false);
        var checkpoint = JsonSerializer.SerializeToUtf8Bytes(next, RolloutDatabaseJson.Default.CodexRolloutReplayCheckpoint);
        await using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (expected is not null)
        {
            await using var read = connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT checkpoint FROM codex_rollout_v1 WHERE scope=@scope AND revision=@parent";
            Bind(read, "@scope", scope);
            Bind(read, "@parent", parent);
            if (await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not byte[] prior ||
                Decode(prior, expected.Cursor.SourceRevision) != expected) return false;
        }
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO codex_rollout_v1(scope,revision,parent,checkpoint,payload)
            VALUES(@scope,@revision,@parent,@checkpoint,@payload) ON CONFLICT DO NOTHING
            """;
        Bind(insert, "@scope", scope);
        Bind(insert, "@revision", revision);
        Bind(insert, "@parent", parent);
        Bind(insert, "@checkpoint", checkpoint);
        Bind(insert, "@payload", payload);
        var affected = await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected == 0) return false;
        if (affected != 1) throw new IOException("Unknown rollout append result.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Return the latest durable cursor at the time of this read. Pin that
    /// checkpoint for a bounded export even if another writer subsequently appends.</summary>
    public async Task<CodexRolloutReplayCheckpoint?> ReadHeadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT b.revision,b.checkpoint FROM codex_rollout_v1 b
            WHERE b.scope=@scope AND NOT EXISTS (
                SELECT 1 FROM codex_rollout_v1 child
                WHERE child.scope=b.scope AND child.parent=b.revision
            ) LIMIT 2
            """;
        Bind(command, "@scope", scope);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var head = Decode(reader.GetFieldValue<byte[]>(1), Utf8.GetString(reader.GetFieldValue<byte[]>(0)));
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("Ambiguous rollout head.");
        return head;
    }

    private async Task RequireCheckpointAsync(DbConnection connection, CodexRolloutReplayCheckpoint checkpoint,
        CancellationToken ct)
    {
        if (checkpoint.Cursor is null || checkpoint.ThreadId != thread)
            throw new InvalidDataException("Foreign rollout cursor.");
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT checkpoint FROM codex_rollout_v1 WHERE scope=@scope AND revision=@revision";
        Bind(command, "@scope", scope);
        Bind(command, "@revision", Revision(checkpoint.Cursor.SourceRevision));
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not byte[] body ||
            Decode(body, checkpoint.Cursor.SourceRevision) != checkpoint)
            throw new InvalidDataException("Unknown rollout checkpoint.");
    }

    /// <summary>Read complete, validated suffixes in ascending order up to and including
    /// the specified revision. Pass the last processed checkpoint to resume. No transaction
    /// or database connection is retained while the consumer handles a yielded batch.</summary>
    public async IAsyncEnumerable<CodexStoredRolloutBatch> ReadThroughAsync(
        CodexRolloutReplayCheckpoint through, CodexRolloutReplayCheckpoint? after = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(through);
        await using (var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false))
        {
            await RequireCheckpointAsync(connection, through, cancellationToken).ConfigureAwait(false);
            if (after is not null)
            {
                await RequireCheckpointAsync(connection, after, cancellationToken).ConfigureAwait(false);
                if (after.Cursor.ByteOffset > through.Cursor.ByteOffset || after.SessionId != through.SessionId)
                    throw new InvalidDataException("Invalid rollout replay range.");
            }
        }
        while (after != through)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CodexRolloutReplayCheckpoint next;
            byte[] bytes;
            await using (var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT revision,checkpoint,payload FROM codex_rollout_v1
                    WHERE scope=@scope AND parent=@parent
                    """;
                Bind(command, "@scope", scope);
                Bind(command, "@parent", after is null ? Array.Empty<byte>() : Revision(after.Cursor.SourceRevision));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    throw new InvalidDataException("Rollout chain ended before the pinned revision.");
                next = Decode(reader.GetFieldValue<byte[]>(1), Utf8.GetString(reader.GetFieldValue<byte[]>(0)));
                bytes = reader.GetFieldValue<byte[]>(2);
            }
            if (next.Cursor.ByteOffset > through.Cursor.ByteOffset || next.SessionId != through.SessionId ||
                (next.Cursor.ByteOffset == through.Cursor.ByteOffset && next != through) ||
                bytes.Length is 0 or > 33554432)
                throw new InvalidDataException("Rollout suffix exceeds the pinned range.");
            await ValidateAsync(after, bytes, next, cancellationToken).ConfigureAwait(false);
            yield return new(after?.Cursor.SourceRevision, next, bytes);
            after = next;
        }
    }

    /// <summary>Read an exact immutable revision for reconciliation, even after later appends.</summary>
    public async Task<CodexStoredRolloutBatch?> ReadBatchAsync(string revision, CancellationToken cancellationToken = default)
    {
        var key = Revision(revision);
        await using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT b.parent,b.checkpoint,b.payload,p.checkpoint FROM codex_rollout_v1 b
            LEFT JOIN codex_rollout_v1 p ON p.scope=b.scope AND p.revision=b.parent
            WHERE b.scope=@scope AND b.revision=@revision
            """;
        Bind(command, "@scope", scope);
        Bind(command, "@revision", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var parentBytes = reader.GetFieldValue<byte[]>(0);
        var parent = parentBytes.Length == 0 ? null : Utf8.GetString(parentBytes);
        var checkpoint = Decode(reader.GetFieldValue<byte[]>(1), revision);
        var payload = reader.GetFieldValue<byte[]>(2);
        if (payload.Length is 0 or > 33554432 || (parent is null) != reader.IsDBNull(3))
            throw new InvalidDataException("Broken rollout revision chain.");
        var prior = parent is null ? null : Decode(reader.GetFieldValue<byte[]>(3), parent);
        await ValidateAsync(prior, payload, checkpoint, cancellationToken).ConfigureAwait(false);
        return new(parent, checkpoint, payload);
    }
}

[JsonSerializable(typeof(CodexRolloutReplayCheckpoint))]
internal partial class RolloutDatabaseJson : JsonSerializerContext;
