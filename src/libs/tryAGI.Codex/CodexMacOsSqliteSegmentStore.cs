using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Opt-in encrypted segment journal for one account in a dedicated private macOS file.
/// The host owns the independent 256-bit storage key, directory protection, retention and rollback
/// protection. Never replace an active database with an earlier backup. All staged and historical pages are retained. No automatic garbage collection.</summary>
public sealed partial class CodexMacOsSqliteSegmentStore : ICodexThreadRootMigrationHost, ICodexThreadForkHost, ICodexThreadRootCompareExchange, IAsyncDisposable
{
    private const int Header = 28;
    private readonly CodexMacOsAgentSqlite database;
    private readonly string account;
    private readonly AesGcm cipher;
    private static readonly CodexSegmentStoreJson Json = CodexSegmentStoreJson.Default;

    private CodexMacOsSqliteSegmentStore(CodexMacOsAgentSqlite database, string account, AesGcm cipher)
    {
        this.database = database;
        this.account = account;
        this.cipher = cipher;
        Storage = new(this, this, account, indexHistory: true, enableRealtimeCheckpoints: true);
    }

    /// <summary>Use this adapter for normal thread reads and commits. Raw storage operations
    /// are reserved for the representation adapter. Logical retirement requires explicit host admission. Pages are retained.</summary>
    public CodexSegmentedThreadStorage Storage { get; }

    /// <summary>Use exclusive creation once, then reopen with the same protected key and account.
    /// Missing schema, key mismatch and partial initialization fail closed.</summary>
    public static async Task<CodexMacOsSqliteSegmentStore> OpenAsync(string path, string accountId,
        ReadOnlyMemory<byte> key, bool createNew = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (key.Length != 32) throw new ArgumentException("Expected a dedicated 256-bit segment key.", nameof(key));
        if (accountId.Length > 512 || accountId.Any(char.IsControl))
            throw new ArgumentException("Invalid account.", nameof(accountId));
        var partition = "segment-v1:" + Convert.ToHexString(Key("account", accountId));
        var db = await CodexMacOsAgentSqlite.OpenAsync(path, partition, createNew, cancellationToken).ConfigureAwait(false);
        CodexMacOsSqliteSegmentStore? storage = null;
        try
        {
            storage = new(db, accountId, new AesGcm(key.Span, 16));
            var marker = Key("segment-v1", accountId);
            if (createNew)
            {
                await db.WriteAsync(sql =>
                {
                    sql.Raw("CREATE TABLE segment_v1(id BLOB PRIMARY KEY, revision INTEGER NOT NULL CHECK(revision>0), body BLOB NOT NULL) WITHOUT ROWID;");
                    if (!Write(sql, marker, 0, storage.Seal(marker, 1, marker)))
                        throw new InvalidDataException("segment initialization conflict.");
                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            await db.ReadAsync(sql =>
            {
                var row = sql.Query("SELECT revision,body FROM segment_v1 WHERE id=?1;",
                    r => (Revision: r.Number(0), Body: r.Blob(1)), 1, marker).Single();
                if (row.Revision != 1 || !storage.Unseal(marker, row.Revision, row.Body).AsSpan().SequenceEqual(marker))
                    throw new InvalidDataException("Invalid segment partition.");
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

    private static byte[] Binding(byte[] id, long revision)
    {
        var data = new byte[id.Length + sizeof(long)];
        id.CopyTo(data, 0);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(id.Length), revision);
        return data;
    }

    private byte[] Seal(byte[] id, long revision, byte[] data)
    {
        if (data.Length > 32 * 1024 * 1024 - Header) throw new InvalidDataException("segment record exceeds storage limit.");
        var output = new byte[data.Length + Header];
        RandomNumberGenerator.Fill(output.AsSpan(0, 12));
        cipher.Encrypt(output.AsSpan(0, 12), data, output.AsSpan(Header), output.AsSpan(12, 16), Binding(id, revision));
        return output;
    }

    private byte[] Unseal(byte[] id, long revision, byte[] body)
    {
        if (body.Length <= Header || revision < 1) throw new InvalidDataException("Invalid segment record.");
        var data = new byte[body.Length - Header];
        cipher.Decrypt(body.AsSpan(0, 12), body.AsSpan(Header), body.AsSpan(12, 16), data, Binding(id, revision));
        return data;
    }

    private static bool Write(CodexMacOsAgentSqlite.Connection sql, byte[] id, long previous, byte[] body) =>
        previous == 0
            ? sql.Change("INSERT INTO segment_v1(id,revision,body) VALUES(?1,1,?2) ON CONFLICT(id) DO NOTHING;", id, body) == 1
            : sql.Change("UPDATE segment_v1 SET revision=revision+1,body=?2 WHERE id=?1 AND revision=?3;", id, body, previous) == 1;

    private byte[] RootKey(Guid id) => id != Guid.Empty ? Key("root", account, id.ToString("D"))
        : throw new ArgumentException("Missing thread identity.", nameof(id));

    private byte[] PageKey(Guid id, string sha)
    {
        if (id == Guid.Empty || sha is not { Length: 64 } ||
            sha.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Invalid segment reference.");
        return Key("page", account, id.ToString("D"), sha);
    }

    private byte[]? Read(CodexMacOsAgentSqlite.Connection sql, byte[] id, out long revision)
    {
        var rows = sql.Query("SELECT revision,body FROM segment_v1 WHERE id=?1;",
            r => (Revision: r.Number(0), Body: r.Blob(1)), 1, id);
        revision = rows.Count == 0 ? 0 : rows[0].Revision;
        return rows.Count == 0 ? null : Unseal(id, revision, rows[0].Body);
    }

    private static byte[] Serialize(JsonElement value)
    {
        var bytes = CodexMacOsAgentSqlite.Text(value.GetRawText());
        if (bytes.Length > CodexThreadStore.MaximumDocumentBytes)
            throw new InvalidDataException("Journal root exceeds its bound.");
        return bytes;
    }

    private static JsonElement Decode(byte[] data, long revision)
    {
        using var document = JsonDocument.Parse(data);
        var value = document.RootElement;
        if (value.GetProperty("revision").GetInt64() != revision)
            throw new InvalidDataException("Stored journal revision mismatch.");
        return value.Clone();
    }

    Task<JsonElement?> ICodexThreadStorage.ReadAsync(Guid threadId, CancellationToken cancellationToken)
    {
        var id = RootKey(threadId);
        return database.ReadAsync<JsonElement?>(sql =>
        {
            var bytes = Read(sql, id, out var revision);
            return bytes is null || Deleted(threadId, bytes, revision) is not null ? null : Decode(bytes, revision);
        }, cancellationToken);
    }

    Task<bool> ICodexThreadStorage.CompareExchangeAsync(Guid threadId, long? expectedRevision,
        JsonElement document, CancellationToken cancellationToken)
        => CommitRootAsync(threadId, expectedRevision, null, document, cancellationToken);

    Task<bool> ICodexThreadRootCompareExchange.CompareExchangeRootAsync(Guid threadId, long expectedRevision,
        string expectedRootSha256, JsonElement replacement, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRootSha256);
        return CommitRootAsync(threadId, expectedRevision, expectedRootSha256, replacement, cancellationToken);
    }

    private Task<bool> CommitRootAsync(Guid threadId, long? expectedRevision, string? expectedDigest,
        JsonElement document, CancellationToken cancellationToken)
    {
        var id = RootKey(threadId);
        if (expectedRevision is <= 0 or long.MaxValue) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        var next = (expectedRevision ?? 0) + 1;
        var frozen = document.Clone();
        Storage.ValidateStorageRoot(threadId, frozen, next);
        var data = Serialize(frozen);
        return database.WriteAsync(sql =>
        {
            var previous = Read(sql, id, out var revision);
            if (previous is not null && Deleted(threadId, previous, revision) is not null) return false;
            if (revision != (expectedRevision ?? 0) || (expectedDigest is not null &&
                (previous is null || Convert.ToHexStringLower(SHA256.HashData(previous)) != expectedDigest))) return false;
            if (previous is not null) Storage.ValidateStorageRoot(threadId, Decode(previous, revision), revision);
            ValidatePages(sql, threadId, frozen, cancellationToken);
            return Write(sql, id, revision, Seal(id, next, data));
        }, cancellationToken);
    }

    Task<bool> ICodexThreadForkHost.CompareCreateForkAsync(string accountId, Guid sourceId, long sourceRevision,
        string sourceRootSha256, Guid destinationId, JsonElement destinationRoot, CancellationToken cancellationToken)
    {
        if (accountId != account) throw new UnauthorizedAccessException();
        if (sourceRevision < 1 || sourceId == destinationId) throw new ArgumentException("Invalid fork.");
        var parent = RootKey(sourceId);
        var child = RootKey(destinationId);
        var frozen = destinationRoot.Clone();
        Storage.ValidateStorageRoot(destinationId, frozen, 1);
        var bytes = Serialize(frozen);
        return database.WriteAsync(sql =>
        {
            var original = Read(sql, parent, out var revision);
            if (original is null || revision != sourceRevision || Deleted(sourceId, original, revision) is not null ||
                Convert.ToHexStringLower(SHA256.HashData(original)) != sourceRootSha256 ||
                Read(sql, child, out _) is not null) return false;
            var source = Decode(original, revision);
            Storage.ValidateStorageRoot(sourceId, source, revision);
            ValidatePages(sql, sourceId, source, cancellationToken);
            var document = ValidatePages(sql, destinationId, frozen, cancellationToken);
            if (!document.TryGetProperty("forkedFromId", out var origin) || origin.ValueKind != JsonValueKind.String ||
                !origin.TryGetGuid(out var id) || id != sourceId ||
                !document.TryGetProperty("forkedFromRevision", out var previous) ||
                previous.ValueKind != JsonValueKind.Number || !previous.TryGetInt64(out var expected) || expected != revision)
                throw new InvalidDataException("Journal fork lineage mismatch.");
            cancellationToken.ThrowIfCancellationRequested();
            return Write(sql, child, 0, Seal(child, 1, bytes));
        }, cancellationToken);
    }

    private JsonElement ValidatePages(CodexMacOsAgentSqlite.Connection sql, Guid threadId, JsonElement root,
        CancellationToken ct)
    {
        if (Storage.StorageManifest(threadId, root) is not { } manifest) return root;
        // A digest of the concatenation alone does not establish that selective indexes
        // point into the right turn. Check semantic projections before publishing the root.
        var bytes = new byte[manifest.Length];
        var offset = 0;
        foreach (var page in manifest.Pages)
        {
            ct.ThrowIfCancellationRequested();
            var data = Read(sql, PageKey(threadId, page.Sha256), out var revision);
            if (revision != 1 || data is null || data.Length != page.Length ||
                Convert.ToHexStringLower(SHA256.HashData(data)) != page.Sha256)
                throw new InvalidDataException("Missing or invalid page.");
            data.CopyTo(bytes, offset);
            offset += page.Length;
        }
        return Storage.DecodeVerifiedPages(threadId, manifest, bytes, ct);
    }

    Task<ReadOnlyMemory<byte>?> ICodexThreadSegmentStorage.ReadSegmentAsync(Guid threadId, string sha256,
        CancellationToken cancellationToken)
    {
        var id = PageKey(threadId, sha256);
        return database.ReadAsync<ReadOnlyMemory<byte>?>(sql =>
        {
            var bytes = Read(sql, id, out var revision);
            if (bytes is null) return null;
            if (revision != 1 || Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha256)
                throw new InvalidDataException("Corrupt immutable segment.");
            return bytes.AsMemory();
        }, cancellationToken);
    }

    Task ICodexThreadSegmentStorage.PutSegmentAsync(Guid threadId, string sha256, ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        var id = PageKey(threadId, sha256);
        if (bytes.Length is < 1 or > 524288) throw new ArgumentOutOfRangeException(nameof(bytes));
        var copy = bytes.ToArray();
        if (Convert.ToHexStringLower(SHA256.HashData(copy)) != sha256)
            throw new InvalidDataException("Segment digest mismatch.");
        return database.WriteAsync(sql =>
        {
            var prior = Read(sql, id, out var revision);
            if (prior is null)
            {
                if (!Write(sql, id, 0, Seal(id, 1, copy))) throw new CodexThreadConflictException();
            }
            else if (revision != 1 || !prior.AsSpan().SequenceEqual(copy))
                throw new InvalidDataException("Immutable segment conflict.");
            return true;
        }, cancellationToken);
    }

    Task<bool> ICodexThreadRootMigrationHost.CompareReplaceRepresentationAsync(string accountId, Guid threadId,
        long revision, string expectedRootSha256, JsonElement replacement, CancellationToken cancellationToken)
    {
        if (accountId != account) throw new UnauthorizedAccessException("Journal account mismatch.");
        var id = RootKey(threadId);
        var frozen = replacement.Clone();
        Storage.ValidateStorageRoot(threadId, frozen, revision);
        var data = Serialize(frozen);
        return database.WriteAsync(sql =>
        {
            var previous = Read(sql, id, out var current);
            if (previous is null || current != revision || Deleted(threadId, previous, current) is not null ||
                Convert.ToHexStringLower(SHA256.HashData(previous)) != expectedRootSha256) return false;
            var old = Decode(previous, current);
            Storage.ValidateStorageRoot(threadId, old, current);
            ValidatePages(sql, threadId, old, cancellationToken);
            ValidatePages(sql, threadId, frozen, cancellationToken);
            var before = old.TryGetProperty("kind", out _) ? old.GetProperty("documentSha256").GetString() : expectedRootSha256;
            var after = frozen.TryGetProperty("kind", out _) ? frozen.GetProperty("documentSha256").GetString()
                : Convert.ToHexStringLower(SHA256.HashData(data));
            if (before != after) throw new InvalidDataException("Migration changed journal content.");
            return sql.Change("UPDATE segment_v1 SET body=?2 WHERE id=?1 AND revision=?3;",
                id, Seal(id, revision, data), revision) == 1;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        try { await database.DisposeAsync().ConfigureAwait(false); }
        finally { cipher.Dispose(); }
    }
}

public sealed partial class CodexSegmentedThreadStorage
{
    internal CodexThreadSegmentManifest? StorageManifest(Guid id, JsonElement root) => ReadRoot(id, root).Manifest;

    internal void ValidateStorageRoot(Guid id, JsonElement root, long expected)
    {
        if (ReadRoot(id, root).Revision != expected)
            throw new InvalidDataException("Unexpected journal revision.");
    }
}

[JsonSerializable(typeof(CodexThreadRetirement))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class CodexSegmentStoreJson : JsonSerializerContext;
