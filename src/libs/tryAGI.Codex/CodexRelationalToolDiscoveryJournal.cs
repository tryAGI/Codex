using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>One account and thread on a trusted primary database. Store only keyed fingerprints.
/// Supply a persistent dedicated 32-byte secret shared by all writers for this store. Changing
/// the policy version invalidates old disclosures but does not free previously used call IDs.
/// Apply the schema separately and disable ambient enlistment, automatic retries and rollback
/// to earlier snapshots. Each factory call must return an independent open connection.</summary>
public sealed class CodexRelationalToolDiscoveryJournal : ICodexToolDiscoveryJournal, IDisposable
{
    /// <summary>SQLite migration for the host to install once.</summary>
    public const string SqliteSchema = """
        CREATE TABLE codex_discovery_v1 (
            identity_hash BLOB NOT NULL PRIMARY KEY CHECK(length(identity_hash)=32),
            receipt_hash BLOB NOT NULL CHECK(length(receipt_hash)=32)
        ) WITHOUT ROWID;
        """;

    /// <summary>PostgreSQL migration. Pin the connection to a trusted schema.</summary>
    public const string PostgresSchema = """
        CREATE TABLE codex_discovery_v1 (
            identity_hash bytea NOT NULL PRIMARY KEY CHECK(octet_length(identity_hash)=32),
            receipt_hash bytea NOT NULL CHECK(octet_length(receipt_hash)=32)
        );
        """;

    private readonly Func<CancellationToken, ValueTask<DbConnection>> open;
    private readonly string account;
    private readonly Guid thread;
    private readonly string policy;
    private readonly byte[] secret;
    private readonly object gate = new();
    private bool disposed;

    /// <summary>Bind a journal to the authenticated host scope and exact catalog policy.</summary>
    public CodexRelationalToolDiscoveryJournal(Func<CancellationToken, ValueTask<DbConnection>> open,
        string accountId, Guid threadId, string policyVersion, ReadOnlySpan<byte> key)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyVersion);
        if (key.Length != 32 || accountId.Length > 1024 || policyVersion.Length > 1024 ||
            threadId == Guid.Empty || accountId.Any(char.IsControl) || policyVersion.Any(char.IsControl))
            throw new ArgumentException("Invalid tool discovery scope or key.");
        this.open = open;
        account = accountId;
        thread = threadId;
        policy = policyVersion;
        secret = key.ToArray();
    }

    private byte[] Sign(string purpose, params string[] parts)
    {
        IncrementalHash digest;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            digest = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, secret);
        }
        using (digest)
        {
            var encoding = new UTF8Encoding(false, true);
            digest.AppendData(encoding.GetBytes(purpose));
            Span<byte> length = stackalloc byte[4];
            foreach (var part in parts)
            {
                var bytes = encoding.GetBytes(part);
                try
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
                    digest.AppendData(length);
                    digest.AppendData(bytes);
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            return digest.GetHashAndReset();
        }
    }

    private static string Compact(JsonElement element)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) element.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private (byte[] Id, byte[] Signature) Fingerprint(CodexToolDiscoveryReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var output = receipt.Output;
        if (!CodexToolDiscovery.ValidCall(receipt.Call) ||
            CodexRealtimeProtocol.Text(receipt.Call, "call_id") != receipt.CallId ||
            output.ValueKind != JsonValueKind.Object ||
            CodexRealtimeProtocol.Text(output, "type") != "tool_search_output" ||
            CodexRealtimeProtocol.Text(output, "execution") != "client" ||
            CodexRealtimeProtocol.Text(output, "status") != "completed" ||
            CodexRealtimeProtocol.Text(output, "call_id") != receipt.CallId ||
            !output.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array ||
            tools.GetArrayLength() > 128)
            throw new CodexProtocolException("Invalid discovery receipt.");
        var id = Sign("codex.discovery.id.v1", account, thread.ToString("N"), receipt.CallId);
        var signature = Sign("codex.discovery.receipt.v1", Convert.ToHexString(id), policy,
            Compact(receipt.Call), Compact(output));
        return (id, signature);
    }

    private async ValueTask<DbConnection> ConnectAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connection = await open(ct).ConfigureAwait(false);
        if (connection.State == ConnectionState.Open) return connection;
        await connection.DisposeAsync().ConfigureAwait(false);
        throw new InvalidOperationException("Expected an open discovery database connection.");
    }

    private static void Bind(DbCommand command, string name, byte[] value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.Binary;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    /// <inheritdoc/>
    public async ValueTask CommitAsync(IReadOnlyList<CodexToolDiscoveryReceipt> receipts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipts);
        cancellationToken.ThrowIfCancellationRequested();
        var batch = receipts.Take(17).ToArray();
        if (batch.Length is 0 or > 16) throw new ArgumentException("Invalid discovery batch.", nameof(receipts));
        var rows = batch.Select(Fingerprint).ToArray();
        await using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO codex_discovery_v1(identity_hash,receipt_hash)
                VALUES(@id,@receipt) ON CONFLICT(identity_hash) DO NOTHING
                """;
            Bind(command, "@id", row.Id);
            Bind(command, "@receipt", row.Signature);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new CodexProtocolException("Tool discovery call ID already consumed.");
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> MatchesAsync(CodexToolDiscoveryReceipt receipt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var row = Fingerprint(receipt);
        await using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT receipt_hash FROM codex_discovery_v1 WHERE identity_hash=@id";
        Bind(command, "@id", row.Id);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is byte[] signature && CryptographicOperations.FixedTimeEquals(signature, row.Signature);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            CryptographicOperations.ZeroMemory(secret);
        }
    }
}
