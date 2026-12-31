using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Encrypted approval CAS using a host-supplied relational provider. Requires SQLite
/// or PostgreSQL syntax, a trusted fixed schema, durable commits, no rollback to earlier backups,
/// a dedicated stable encryption key and a new independently owned primary connection per operation.
/// Do not enlist in ambient transactions or configure automatic command retries. The host applies
/// the table migration explicitly. No schema changes or network calls at construction.</summary>
public sealed class CodexRelationalApprovalStorage : ICodexApprovalStorage, IDisposable
{
    /// <summary>Host migration for SQLite. Keep the table across restarts and credential rotations.</summary>
    public const string SqliteSchema = """
        CREATE TABLE codex_approval_v1 (
            identity_hash BLOB NOT NULL PRIMARY KEY CHECK(length(identity_hash)=32),
            revision INTEGER NOT NULL CHECK(revision>0),
            envelope BLOB NOT NULL CHECK(length(envelope) BETWEEN 29 AND 65564)
        ) WITHOUT ROWID;
        """;

    /// <summary>Host migration for PostgreSQL. Pin the schema search path to the trusted owner.</summary>
    public const string PostgresSchema = """
        CREATE TABLE codex_approval_v1 (
            identity_hash bytea NOT NULL PRIMARY KEY CHECK(octet_length(identity_hash)=32),
            revision bigint NOT NULL CHECK(revision>0),
            envelope bytea NOT NULL CHECK(octet_length(envelope) BETWEEN 29 AND 65564)
        );
        """;

    private readonly Func<CancellationToken, ValueTask<DbConnection>> open;
    private readonly AesGcm cipher;
    private readonly object gate = new();
    private bool disposed;

    /// <summary>The factory must return an open, non-enlisted connection. Use a separate
    /// 256-bit key for this database and purpose. The key must never be stored in the database.</summary>
    public CodexRelationalApprovalStorage(Func<CancellationToken, ValueTask<DbConnection>> open,
        ReadOnlySpan<byte> key)
    {
        this.open = open ?? throw new ArgumentNullException(nameof(open));
        if (key.Length != 32) throw new ArgumentException("A dedicated 256-bit key is required.", nameof(key));
        cipher = new AesGcm(key, 16);
    }

    private static byte[] Identity(string account, Guid request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        if (account.Length > 1024 || account.Any(char.IsControl) || request == Guid.Empty)
            throw new ArgumentException("Invalid approval identity.");
        return SHA256.HashData(new UTF8Encoding(false, true).GetBytes("codex-approval-v1/" + request.ToString("N") + "/" + account));
    }

    private static byte[] Context(byte[] id, long revision)
    {
        var value = new byte[40];
        id.CopyTo(value, 0);
        BinaryPrimitives.WriteInt64BigEndian(value.AsSpan(32), revision);
        return value;
    }

    private byte[] Protect(byte[] id, CodexApprovalRecord record)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(record, CodexApprovalStorageJson.Default.CodexApprovalRecord);
        try
        {
            if (plain.Length > 65536) throw new InvalidDataException("Approval record exceeds its bound.");
            var bytes = new byte[plain.Length + 28];
            RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cipher.Encrypt(bytes.AsSpan(0, 12), plain, bytes.AsSpan(28), bytes.AsSpan(12, 16),
                    Context(id, record.Revision));
            }
            return bytes;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private CodexApprovalRecord Unprotect(byte[] id, long revision, byte[] bytes)
    {
        if (revision <= 0 || bytes.Length is < 29 or > 65564) throw new InvalidDataException("Invalid approval envelope.");
        var plain = new byte[bytes.Length - 28];
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cipher.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain, Context(id, revision));
            }
            return JsonSerializer.Deserialize(plain, CodexApprovalStorageJson.Default.CodexApprovalRecord)
                ?? throw new InvalidDataException("Empty approval record.");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private async ValueTask<DbConnection> ConnectAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("Approval commits must be independent of ambient transactions.");
        var connection = await open(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Approval store unavailable.");
        if (connection.State == ConnectionState.Open) return connection;
        await connection.DisposeAsync().ConfigureAwait(false);
        throw new InvalidOperationException("Expected an open approval database connection.");
    }

    private static void Bind(DbCommand command, string name, DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    /// <inheritdoc/>
    public async Task<CodexApprovalRecord?> ReadAsync(string accountId, Guid requestId, CancellationToken cancellationToken)
    {
        var id = Identity(accountId, requestId);
        await using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT revision,envelope FROM codex_approval_v1 WHERE identity_hash=@id";
        Bind(command, "@id", DbType.Binary, id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var revision = reader.GetInt64(0);
        var record = Unprotect(id, revision, reader.GetFieldValue<byte[]>(1));
        if (record.Id != requestId || record.AccountId != accountId || record.Revision != revision ||
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("Approval identity or revision mismatch.");
        return record;
    }

    /// <inheritdoc/>
    public async Task<bool> CompareExchangeAsync(string accountId, Guid requestId, long? expectedRevision,
        CodexApprovalRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var id = Identity(accountId, requestId);
        if (record.Id != requestId || record.AccountId != accountId || expectedRevision is <= 0 or long.MaxValue ||
            record.Revision != (expectedRevision ?? 0) + 1)
            throw new ArgumentException("Approval identity or revision mismatch.", nameof(record));
        var bytes = Protect(id, record);
        await using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = expectedRevision is null
            ? "INSERT INTO codex_approval_v1(identity_hash,revision,envelope) VALUES(@id,@next,@body) ON CONFLICT(identity_hash) DO NOTHING"
            : "UPDATE codex_approval_v1 SET revision=@next,envelope=@body WHERE identity_hash=@id AND revision=@prior";
        Bind(command, "@id", DbType.Binary, id);
        Bind(command, "@next", DbType.Int64, record.Revision);
        Bind(command, "@body", DbType.Binary, bytes);
        if (expectedRevision is { } prior) Bind(command, "@prior", DbType.Int64, prior);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected is not (0 or 1)) throw new InvalidDataException("Unexpected approval CAS count.");
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return affected == 1;
    }

    /// <summary>Release key material after all requests have drained.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            cipher.Dispose();
        }
    }
}
