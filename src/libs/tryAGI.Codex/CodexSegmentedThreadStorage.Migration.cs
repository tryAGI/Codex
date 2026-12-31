using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>One storage authority for inline roots, manifests, retained snapshots and pages.
/// Implement only where obsolete writers can be fenced for the entire format transition.</summary>
public interface ICodexThreadRootMigrationHost : ICodexThreadStorage, ICodexThreadSegmentStorage
{
    /// <summary>Under exclusive writer admission, compare account, thread, revision and exact
    /// old UTF-8 root digest. Replace representation without advancing logical revision. Update
    /// references atomically, preserving readers, old snapshots and in-flight stages. Return
    /// false only on definite conflict. Do not perform orphan reclamation here.</summary>
    Task<bool> CompareReplaceRepresentationAsync(string accountId, Guid threadId, long revision,
        string expectedRootSha256, JsonElement replacement, CancellationToken cancellationToken);
}

/// <summary>Read-only identity of a fully verified migration source.</summary>
public sealed record CodexThreadRepresentation(Guid ThreadId, long Revision, string RootSha256,
    string DocumentSha256, int ManifestVersion);

public sealed partial class CodexSegmentedThreadStorage
{
    /// <summary>Inspect a verified root before migration or after an uncertain acknowledgement.
    /// Version zero denotes an inline document. This does not acquire a writer lease.</summary>
    public async Task<CodexThreadRepresentation> InspectRepresentationAsync(Guid threadId,
        CancellationToken cancellationToken = default)
    {
        var (_, identity) = await CaptureRepresentationAsync(threadId, cancellationToken).ConfigureAwait(false);
        return identity;
    }

    private async Task<(JsonElement Document, CodexThreadRepresentation Identity)> CaptureRepresentationAsync(
        Guid threadId, CancellationToken ct)
    {
        RequireThreadId(threadId);
        ct.ThrowIfCancellationRequested();
        var root = await roots.ReadAsync(threadId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Thread root not found.");
        var (revision, manifest) = ReadRoot(threadId, root);
        var document = await ReadCapturedDocumentAsync(threadId, root, manifest, ct).ConfigureAwait(false);
        var digest = Digest(Encoding.UTF8.GetBytes(root.GetRawText()));
        return (document, new(threadId, revision, digest, manifest?.DocumentSha256 ?? digest, manifest?.Version ?? 0));
    }

    /// <summary>Explicitly migrate one unchanged verified document, or roll it back to inline.
    /// No automatic retries. A conflict or lost acknowledgement requires fresh inspection.</summary>
    public async Task<CodexThreadRepresentation> ChangeRepresentationAsync(CodexThreadRepresentation expected,
        bool segmented, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var version = !segmented ? 0 : expected.ManifestVersion != 0 ? expected.ManifestVersion :
            IndexCompactionInputs ? 5 : IndexTurnItems ? 4 : enableRealtimeCheckpoints ? 3 : indexHistory ? 2 : 1;
        return await ChangeManifestVersionAsync(expected, version, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Rebuild a captured thread using the requested manifest format (1 through 5)
    /// or restore inline storage (0). Requires the host to fence writers using other format
    /// settings. The entire logical document remains byte-identical. Old snapshots remain
    /// readable. A lost acknowledgement must be reconciled by inspecting the current root.</summary>
    public async Task<CodexThreadRepresentation> ChangeManifestVersionAsync(CodexThreadRepresentation expected,
        int version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (version is < 0 or > 5) throw new ArgumentOutOfRangeException(nameof(version));
        if (!ReferenceEquals(roots, pages) || roots is not ICodexThreadRootMigrationHost host)
            throw new NotSupportedException("Transactional representation migration unavailable.");
        var id = expected.ThreadId;
        var (document, current) = await CaptureRepresentationAsync(id, cancellationToken).ConfigureAwait(false);
        if (current != expected) throw new CodexThreadConflictException();
        if (current.ManifestVersion == version) return current;
        var candidate = document;
        if (version != 0)
        {
            var target = new CodexSegmentedThreadStorage(roots, pages, accountId,
                indexHistory: version >= 2, enableRealtimeCheckpoints: version >= 3)
            {
                IndexTurnItems = version >= 4,
                IndexCompactionInputs = version == 5,
            };
            var bytes = Encoding.UTF8.GetBytes(document.GetRawText());
            candidate = await target.PrepareManifestAsync(id, current.Revision, document, bytes, null,
                cancellationToken).ConfigureAwait(false);
        }
        var (revision, manifest) = ReadRoot(id, candidate);
        var restored = await ReadCapturedDocumentAsync(id, candidate, manifest, cancellationToken).ConfigureAwait(false);
        if ((manifest?.Version ?? 0) != version || revision != current.Revision ||
            restored.GetRawText() != document.GetRawText() ||
            (manifest?.DocumentSha256 ?? Digest(Encoding.UTF8.GetBytes(restored.GetRawText()))) != current.DocumentSha256)
            throw new InvalidDataException("Representation change altered thread content.");
        var result = current with
        {
            RootSha256 = Digest(Encoding.UTF8.GetBytes(candidate.GetRawText())),
            ManifestVersion = manifest?.Version ?? 0,
        };
        cancellationToken.ThrowIfCancellationRequested();
        if (!await host.CompareReplaceRepresentationAsync(accountId, id, revision, current.RootSha256, candidate,
            cancellationToken).ConfigureAwait(false)) throw new CodexThreadConflictException();
        return result;
    }
}
