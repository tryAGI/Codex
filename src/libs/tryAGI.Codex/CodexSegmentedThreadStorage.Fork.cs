using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Optional host operation. Check the source account, exact live source root,
/// revision, absent destination and staged destination pages in the same transaction.
/// A lost acknowledgement must be reconciled by reading the destination, never by retry.</summary>
public interface ICodexThreadForkHost : ICodexThreadStorage, ICodexThreadSegmentStorage
{
    /// <summary>Publish a first revision with matching source lineage or return false on definite conflict.</summary>
    Task<bool> CompareCreateForkAsync(string accountId, Guid sourceId, long sourceRevision,
        string sourceRootSha256, Guid destinationId, JsonElement destinationRoot, CancellationToken cancellationToken);
}

public sealed partial class CodexSegmentedThreadStorage
{
    /// <summary>Whether this journal can atomically compare the parent while creating a fork.</summary>
    public bool SupportsAtomicFork => ReferenceEquals(roots, pages) && roots is ICodexThreadForkHost;

    internal async Task<bool> CreateForkAsync(Guid sourceId, long sourceRevision, Guid destinationId,
        JsonElement document, CancellationToken ct)
    {
        if (!SupportsAtomicFork || roots is not ICodexThreadForkHost host)
            throw new NotSupportedException("Atomic journal fork is unavailable.");
        RequireThreadId(sourceId);
        RequireThreadId(destinationId);
        ct.ThrowIfCancellationRequested();
        if (sourceRevision < 1 || sourceId == destinationId || ReadDocumentRevision(destinationId, document) != 1)
            throw new InvalidDataException("Invalid fork identity or revision.");
        var parent = await roots.ReadAsync(sourceId, ct).ConfigureAwait(false);
        if (parent is not { } source || ReadRoot(sourceId, source).Revision != sourceRevision ||
            await roots.ReadAsync(destinationId, ct).ConfigureAwait(false) is not null) return false;
        var rootDigest = Digest(Encoding.UTF8.GetBytes(source.GetRawText()));
        var bytes = Encoding.UTF8.GetBytes(document.GetRawText());
        var candidate = await PrepareManifestAsync(destinationId, 1, document, bytes, null, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return await host.CompareCreateForkAsync(accountId, sourceId, sourceRevision, rootDigest, destinationId,
            candidate, ct).ConfigureAwait(false);
    }
}
