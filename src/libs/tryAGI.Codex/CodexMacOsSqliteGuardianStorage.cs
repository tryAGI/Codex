using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex;

/// <summary>Opt-in encrypted Guardian journal for one account in a dedicated private macOS file.
/// The host owns the independent 256-bit storage key, directory protection, retention and rollback
/// protection. Never replace an active database with an earlier backup. Confirmation is not a grant.</summary>
public sealed class CodexMacOsSqliteGuardianStorage : ICodexGuardianTurnStorage, ICodexGuardianReviewStorage, IAsyncDisposable
{
    private const int Header = 28;
    private readonly CodexMacOsAgentSqlite database;
    private readonly string account;
    private readonly AesGcm cipher;
    private static readonly CodexGuardianStorageJson Json = CodexGuardianStorageJson.Default;

    private CodexMacOsSqliteGuardianStorage(CodexMacOsAgentSqlite database, string account, AesGcm cipher)
    {
        this.database = database;
        this.account = account;
        this.cipher = cipher;
    }

    /// <summary>Use exclusive creation once, then reopen with the same protected key and account.
    /// Missing schema, key mismatch and partial initialization fail closed.</summary>
    public static async Task<CodexMacOsSqliteGuardianStorage> OpenAsync(string path, string accountId,
        ReadOnlyMemory<byte> key, bool createNew = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (key.Length != 32) throw new ArgumentException("Expected a dedicated 256-bit Guardian key.", nameof(key));
        var partition = "guardian-v1:" + Convert.ToHexString(Key("account", accountId));
        var db = await CodexMacOsAgentSqlite.OpenAsync(path, partition, createNew, cancellationToken).ConfigureAwait(false);
        CodexMacOsSqliteGuardianStorage? storage = null;
        try
        {
            storage = new(db, accountId, new AesGcm(key.Span, 16));
            var marker = Key("guardian-v1", accountId);
            if (createNew)
            {
                await db.WriteAsync(sql =>
                {
                    sql.Raw("CREATE TABLE guardian_v1(id BLOB PRIMARY KEY, revision INTEGER NOT NULL CHECK(revision>0), body BLOB NOT NULL) WITHOUT ROWID;");
                    if (!Write(sql, marker, 0, storage.Seal(marker, 1, marker)))
                        throw new InvalidDataException("Guardian initialization conflict.");
                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            await db.ReadAsync(sql =>
            {
                var row = sql.Query("SELECT revision,body FROM guardian_v1 WHERE id=?1;",
                    r => (Revision: r.Number(0), Body: r.Blob(1)), 1, marker).Single();
                if (row.Revision != 1 || !storage.Unseal(marker, row.Revision, row.Body).AsSpan().SequenceEqual(marker))
                    throw new InvalidDataException("Invalid Guardian partition.");
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return storage;
        }
        catch
        {
            storage?.cipher.Dispose();
            await db.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static byte[] Key(params string[] fields)
    {
        foreach (var field in fields) ArgumentException.ThrowIfNullOrWhiteSpace(field);
        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields, Json.StringArray));
    }

    private byte[] Partition(string owner, string kind, params string[] fields)
    {
        if (owner != account) throw new UnauthorizedAccessException("Guardian account mismatch.");
        return Key([kind, owner, .. fields]);
    }

    private static byte[] Binding(byte[] id, long revision)
    {
        var data = new byte[id.Length + sizeof(long)];
        id.CopyTo(data, 0);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(id.Length), revision);
        return data;
    }

    private byte[] Seal(byte[] id, long revision, byte[] data)
    {
        if (data.Length > 32 * 1024 * 1024 - Header) throw new InvalidDataException("Guardian record exceeds storage limit.");
        var output = new byte[data.Length + Header];
        RandomNumberGenerator.Fill(output.AsSpan(0, 12));
        cipher.Encrypt(output.AsSpan(0, 12), data, output.AsSpan(Header), output.AsSpan(12, 16), Binding(id, revision));
        return output;
    }

    private byte[] Unseal(byte[] id, long revision, byte[] body)
    {
        if (body.Length <= Header || revision < 1) throw new InvalidDataException("Invalid Guardian record.");
        var data = new byte[body.Length - Header];
        cipher.Decrypt(body.AsSpan(0, 12), body.AsSpan(Header), body.AsSpan(12, 16), data, Binding(id, revision));
        return data;
    }

    private static bool Write(CodexMacOsAgentSqlite.Connection sql, byte[] id, long previous, byte[] body) =>
        previous == 0
            ? sql.Change("INSERT INTO guardian_v1(id,revision,body) VALUES(?1,1,?2) ON CONFLICT(id) DO NOTHING;", id, body) == 1
            : sql.Change("UPDATE guardian_v1 SET revision=revision+1,body=?2 WHERE id=?1 AND revision=?3;", id, body, previous) == 1;

    private T? Read<T>(CodexMacOsAgentSqlite.Connection sql, byte[] id, JsonTypeInfo<T> type,
        Func<T, long, bool> valid) where T : class =>
        sql.Query("SELECT revision,body FROM guardian_v1 WHERE id=?1;", r =>
        {
            var revision = r.Number(0);
            var bytes = Unseal(id, revision, r.Blob(1));
            try
            {
                var value = JsonSerializer.Deserialize(bytes, type);
                return value is not null && valid(value, revision) ? value : throw new InvalidDataException("Guardian identity mismatch.");
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }, 1, id).SingleOrDefault();

    private bool Save<T>(CodexMacOsAgentSqlite.Connection sql, byte[] id, long previous, T value, JsonTypeInfo<T> type)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, type);
        try { return Write(sql, id, previous, Seal(id, checked(previous + 1), bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <inheritdoc/>
    public ValueTask<CodexGuardianTurnState?> ReadAsync(CodexGuardianTurn turn, CancellationToken cancellationToken)
    {
        var id = Partition(turn.AccountId, "turn", turn.ThreadId, turn.TurnId);
        return new(database.ReadAsync(sql => Read(sql, id, Json.CodexGuardianTurnState,
            (v, rev) => v.Turn == turn && v.Revision == rev), cancellationToken));
    }

    /// <inheritdoc/>
    public ValueTask<bool> CompareExchangeAsync(CodexGuardianTurnState next, long previous, CancellationToken cancellationToken)
    {
        var turn = next.Turn;
        var id = Partition(turn.AccountId, "turn", turn.ThreadId, turn.TurnId);
        var candidate = next with { Notices = next.Notices.ToArray() };
        if (previous < 0 || candidate.Revision != checked(previous + 1) ||
            candidate.Notices.Count + (long)candidate.Notices.Count(n => n.Confirmed) != candidate.Revision ||
            candidate.Notices.Select(n => n.Id).Distinct().Count() != candidate.Notices.Count)
            throw new InvalidDataException("Invalid Guardian notice sequence.");
        return new(database.WriteAsync(sql =>
        {
            var old = Read(sql, id, Json.CodexGuardianTurnState, (v, rev) => v.Turn == turn && v.Revision == rev);
            if ((old?.Revision ?? 0) != previous) return false;
            if (old is not null)
            {
                if (candidate.Notices.Count < old.Notices.Count) throw new InvalidDataException("Guardian notice deletion.");
                for (var i = 0; i < old.Notices.Count; i++)
                {
                    var a = old.Notices[i];
                    var b = candidate.Notices[i];
                    if (a.Id != b.Id || a.Method != b.Method || a.Confirmed && !b.Confirmed ||
                        !JsonElement.DeepEquals(a.Payload, b.Payload)) throw new InvalidDataException("Guardian notice replacement.");
                }
            }
            return Save(sql, id, previous, candidate, Json.CodexGuardianTurnState);
        }, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<CodexGuardianReviewRecord?> ReadAsync(string accountId, string reviewId, CancellationToken cancellationToken)
    {
        var id = Partition(accountId, "review", reviewId);
        return database.ReadAsync(sql => Read(sql, id, Json.CodexGuardianReviewRecord,
            (v, rev) => v.Scope.AccountId == accountId && v.Scope.ReviewId == reviewId && v.Revision == rev), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> CompareExchangeAsync(string accountId, string reviewId, long? expectedRevision,
        CodexGuardianReviewRecord record, CancellationToken cancellationToken)
    {
        var id = Partition(accountId, "review", reviewId);
        var previous = expectedRevision ?? 0;
        if (expectedRevision is <= 0 || record.Revision != checked(previous + 1) ||
            record.Scope.AccountId != accountId || record.Scope.ReviewId != reviewId ||
            record.CompletedConfirmed && (!record.StartedConfirmed || record.Completed is null))
            throw new InvalidDataException("Invalid Guardian review revision.");
        return database.WriteAsync(sql =>
        {
            var old = Read(sql, id, Json.CodexGuardianReviewRecord, (v, rev) =>
                v.Scope.AccountId == accountId && v.Scope.ReviewId == reviewId && v.Revision == rev);
            if (old?.Revision != expectedRevision) return false;
            if (old is not null && (record.Scope != old.Scope || !JsonElement.DeepEquals(old.Started, record.Started) ||
                old.StartedConfirmed && !record.StartedConfirmed || old.CompletedConfirmed && !record.CompletedConfirmed ||
                old.EscalationApprovalId is not null && record.EscalationApprovalId != old.EscalationApprovalId ||
                old.Completed is { } terminal && (record.Status != old.Status || record.DenialEventSha256 != old.DenialEventSha256 ||
                    record.Completed is not { } completed || !JsonElement.DeepEquals(terminal, completed))))
                throw new InvalidDataException("Guardian review replacement.");
            return Save(sql, id, previous, record, Json.CodexGuardianReviewRecord);
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        try { await database.DisposeAsync().ConfigureAwait(false); }
        finally { cipher.Dispose(); }
    }
}

[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(CodexGuardianTurnState))]
[JsonSerializable(typeof(CodexGuardianReviewRecord))]
internal partial class CodexGuardianStorageJson : JsonSerializerContext { }
