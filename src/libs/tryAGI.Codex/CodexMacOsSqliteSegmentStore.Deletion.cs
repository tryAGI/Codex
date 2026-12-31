using System.Security.Cryptography;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Durable logical deletion receipt bound to the verified pre-deletion root.
/// No physical erasure or downstream cancellation is implied.</summary>
public sealed record CodexThreadRetirement(Guid OperationId, CodexThreadRepresentation Source, long Revision);

public sealed partial class CodexMacOsSqliteSegmentStore
{
    // NUL cannot prefix a JSON root. The marker and receipt share the authenticated
    // account/thread/revision binding of a live root. A legacy reader fails closed.
    private static CodexThreadRetirement? Deleted(Guid threadId, byte[] bytes, long revision)
    {
        if (bytes.Length == 0) throw new InvalidDataException("Empty journal root.");
        if (bytes[0] != 0) return null;
        var receipt = JsonSerializer.Deserialize(bytes.AsSpan(1), Json.CodexThreadRetirement);
        if (receipt is null || receipt.OperationId == Guid.Empty || receipt.Revision != revision ||
            receipt.Source is not { Revision: > 0, ManifestVersion: >= 0 and <= 4 } source ||
            source.ThreadId != threadId || source.Revision != revision - 1 ||
            !IsDigest(source.RootSha256) || !IsDigest(source.DocumentSha256))
            throw new InvalidDataException("Invalid journal retirement.");
        return receipt;

        static bool IsDigest(string? digest) => digest is { Length: 64 } &&
            digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    /// <summary>Reconcile an uncertain acknowledgement without writing or resuming a turn.
    /// Null means no committed retirement was visible at read time.</summary>
    public Task<CodexThreadRetirement?> ReadRetirementAsync(Guid threadId,
        CancellationToken cancellationToken = default)
    {
        var id = RootKey(threadId);
        return database.ReadAsync<CodexThreadRetirement?>(sql =>
        {
            var bytes = Read(sql, id, out var revision);
            return bytes is null ? null : Deleted(threadId, bytes, revision);
        }, cancellationToken);
    }

    /// <summary>Remove a verified journal from active reads while permanently reserving
    /// its identity. The storage owner must authorize this operation, fence live workers
    /// and settle outstanding effects first. Use InspectRepresentationAsync to select
    /// the exact source. Only an identical replay returns the earlier receipt.
    /// Captured snapshots remain readable. This never reclaims immutable pages.</summary>
    public async Task<CodexThreadRetirement> RetireAsync(CodexThreadRepresentation expected,
        Guid operationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (operationId == Guid.Empty) throw new ArgumentException("Missing retirement identity.", nameof(operationId));
        if (expected.Revision is <= 0 or long.MaxValue) throw new ArgumentOutOfRangeException(nameof(expected));
        var threadId = expected.ThreadId;
        var id = RootKey(threadId);
        var candidate = new CodexThreadRetirement(operationId, expected, checked(expected.Revision + 1));

        var committed = await database.WriteAsync(sql =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previous = Read(sql, id, out var current) ?? throw new CodexThreadConflictException();
            if (Deleted(threadId, previous, current) is { } prior)
                return prior == candidate;
            var digest = Convert.ToHexStringLower(SHA256.HashData(previous));
            if (current != expected.Revision || digest != expected.RootSha256)
                throw new CodexThreadConflictException();
            var root = Decode(previous, current);
            var manifest = Storage.StorageManifest(threadId, root);
            if ((manifest?.Version ?? 0) != expected.ManifestVersion ||
                (manifest?.DocumentSha256 ?? digest) != expected.DocumentSha256)
                throw new CodexThreadConflictException();
            ValidatePages(sql, threadId, root, cancellationToken);
            var data = JsonSerializer.SerializeToUtf8Bytes(candidate, Json.CodexThreadRetirement);
            var marker = new byte[1 + data.Length];
            data.CopyTo(marker, 1);
            cancellationToken.ThrowIfCancellationRequested();
            if (!Write(sql, id, current, Seal(id, candidate.Revision, marker)))
                throw new CodexThreadConflictException();
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return committed ? candidate : throw new CodexThreadConflictException();
    }
}
