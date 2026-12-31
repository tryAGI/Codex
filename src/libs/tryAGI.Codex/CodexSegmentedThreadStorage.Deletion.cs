using System.Security.Cryptography;
using System.Text;

namespace tryAGI.Codex;

/// <summary>Identity of the exact durable root read during deletion preparation.
/// Null digest denotes a graph-only target. The digest covers literal UTF-8 root JSON,
/// including the complete reference list of a segmented manifest.</summary>
public sealed record CodexDeletionRoot(Guid ThreadId, long? Revision, string? RootSha256, int SegmentCount);

/// <summary>Single transactional host for graph, roots and immutable pages. The host must
/// fence outstanding snapshots and writers and atomically maintain references from every
/// retained root. Ordinary root-only deletion is never used by the segmented adapter.</summary>
public interface ICodexSegmentedDeletionHost : ICodexThreadDeletionStorage, ICodexThreadSegmentStorage
{
    /// <summary>In the deletion transaction verify the full plan and each root digest, including
    /// expected absence. Remove only references owned by those roots. Never reclaim pages held
    /// by other roots, readers, snapshots or staging attempts. Reject incomplete reference data.
    /// False means no mutation. Exceptions are ambiguous and must not trigger a retry.</summary>
    Task<bool> CompareDeleteSegmentsAsync(CodexThreadDeletionPlan plan, IReadOnlyList<CodexDeletionRoot> roots,
        CancellationToken cancellationToken);
}

public sealed partial class CodexSegmentedThreadStorage : ICodexThreadDeletionStorage
{
    private ICodexSegmentedDeletionHost? DeletionHost =>
        ReferenceEquals(roots, pages) && roots is ICodexSegmentedDeletionHost { SupportsPermanentDeletion: true } host
            ? host : null;

    /// <inheritdoc/>
    public bool SupportsPermanentDeletion => DeletionHost is not null;

    /// <inheritdoc/>
    public async Task<CodexThreadDeletionPlan> ReadDeletionPlanAsync(string accountId, Guid rootThreadId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireThreadId(rootThreadId);
        if (this.accountId != accountId) throw new UnauthorizedAccessException("Thread account mismatch.");
        var host = DeletionHost ?? throw new NotSupportedException("Atomic segmented deletion unavailable.");
        var plan = await host.ReadDeletionPlanAsync(accountId, rootThreadId, cancellationToken).ConfigureAwait(false);
        return FreezeDeletion(plan, rootThreadId);
    }

    private CodexThreadDeletionPlan FreezeDeletion(CodexThreadDeletionPlan plan, Guid id)
    {
        if (plan is null || plan.AccountId != accountId || id == Guid.Empty || plan.RootThreadId != id ||
            string.IsNullOrWhiteSpace(plan.GraphRevision) || plan.GraphRevision.Length > 1024 ||
            plan.Targets is null || plan.Targets.Count is < 1 or > 4096)
            throw new InvalidDataException("Invalid segmented deletion plan.");
        var targets = plan.Targets.Take(4097).ToArray();
        if (targets.Length is < 1 or > 4096 ||
            targets[^1] is not { ParentThreadId: null } root || root.ThreadId != id)
            throw new InvalidDataException("Invalid segmented deletion root.");
        var seen = new HashSet<Guid>();
        for (var i = targets.Length - 1; i >= 0; i--)
        {
            var target = targets[i];
            if (target is null || target.ThreadId == Guid.Empty || target.Revision is <= 0 ||
                (target.ThreadId != id && (target.ParentThreadId is not { } parent || !seen.Contains(parent))) ||
                !seen.Add(target.ThreadId))
                throw new InvalidDataException("Invalid segmented deletion subtree.");
        }
        return plan with { Targets = Array.AsReadOnly(targets) };
    }

    /// <inheritdoc/>
    public async Task<bool> CompareDeleteAsync(CodexThreadDeletionPlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        var host = DeletionHost ?? throw new NotSupportedException("Atomic segmented deletion unavailable.");
        var frozen = FreezeDeletion(plan, plan.RootThreadId);
        var captured = new List<CodexDeletionRoot>(frozen.Targets.Count);
        foreach (var target in frozen.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = await roots.ReadAsync(target.ThreadId, cancellationToken).ConfigureAwait(false);
            if (value is not { } raw)
            {
                if (target.Revision.HasValue) return false;
                captured.Add(new(target.ThreadId, null, null, 0));
                continue;
            }
            var (revision, manifest) = ReadRoot(target.ThreadId, raw);
            if (revision != target.Revision) return false;
            if (manifest is not null)
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                foreach (var page in manifest.Pages)
                {
                    var data = await pages.ReadSegmentAsync(target.ThreadId, page.Sha256, cancellationToken)
                        .ConfigureAwait(false);
                    if (data is not { } bytes || bytes.Length != page.Length)
                        throw new InvalidDataException("Missing deletion source segment.");
                    var copy = bytes.ToArray();
                    if (Digest(copy) != page.Sha256)
                        throw new InvalidDataException("Invalid deletion source segment.");
                    hash.AppendData(copy);
                }
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != manifest.DocumentSha256)
                    throw new InvalidDataException("Deletion source document digest mismatch.");
            }
            captured.Add(new(target.ThreadId, revision, Digest(Encoding.UTF8.GetBytes(raw.GetRawText())),
                manifest?.Pages.Length ?? 0));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return await host.CompareDeleteSegmentsAsync(frozen, captured.AsReadOnly(), cancellationToken).ConfigureAwait(false);
    }
}
