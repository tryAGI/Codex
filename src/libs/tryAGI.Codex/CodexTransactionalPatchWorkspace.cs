namespace tryAGI.Codex;

/// <summary>Host-owned confined transaction over a single workspace revision. Dispose without
/// publishing rolls back staged data. Reads and staging must reject links, aliases and paths
/// outside the authenticated root. A read-only transaction must never publish.</summary>
public interface ICodexPatchTransaction : IAsyncDisposable
{
    /// <summary>Stable absolute root authorized by the host.</summary>
    string Root { get; }
    /// <summary>Immutable generation binding filesystem identity and effective policy.</summary>
    string Generation { get; }
    /// <summary>Read at most the remaining budget. Represent absence explicitly, never on error.</summary>
    ValueTask<CodexWorkspaceFile> ReadAsync(string path, int remainingBytes, CancellationToken cancellationToken);
    /// <summary>Stage a create, update or deletion without changing the visible workspace.</summary>
    ValueTask StageAsync(CodexWorkspaceChange change, CancellationToken cancellationToken);
    /// <summary>Atomically recheck the current grant, identity, expiry and snapshot revision,
    /// then publish all staged changes and the receipt in the same transaction.</summary>
    ValueTask PublishAsync(CodexApprovalRecord receipt, CancellationToken cancellationToken);
}

/// <summary>Exact-action patch adapter for transactional hosts. Snapshot locks are released
/// before human review. A fresh write transaction compares every input before staging anything.</summary>
public static class CodexTransactionalPatchWorkspace
{
    /// <summary>Create a patch route. The host opens a confined read transaction when the
    /// receipt is null and an independently authorized write transaction otherwise.</summary>
    public static CodexNativePatchToolExecutor Create(CodexWorkspacePatchOptions options,
        Func<CodexEffectAttempt, CodexApprovalRecord?, CancellationToken, ValueTask<ICodexPatchTransaction>> open,
        Func<CodexNativePatchReview, CancellationToken, ValueTask<Guid>> review,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(open);
        if (options.MaximumFiles is < 1 or > 256 || options.MaximumTotalBytes is < 1 or > 64 * 1024 * 1024 ||
            options.UpdateMode is not (CodexPatchUpdateMode.NormalizeToLf or CodexPatchUpdateMode.PreserveLineEndings))
            throw new ArgumentOutOfRangeException(nameof(options));
        return new(new Workspace(options, open, clock ?? TimeProvider.System), review);
    }

    private sealed class Workspace(CodexWorkspacePatchOptions options,
        Func<CodexEffectAttempt, CodexApprovalRecord?, CancellationToken, ValueTask<ICodexPatchTransaction>> open,
        TimeProvider clock) : ICodexNativePatchWorkspace
    {
        public async ValueTask<CodexNativePatchSnapshot> CaptureAsync(CodexEffectAttempt attempt,
            string patch, CancellationToken cancellationToken)
        {
            if (options.EnvironmentId != attempt.Policy.EnvironmentId)
                throw new UnauthorizedAccessException("Wrong workspace environment.");
            if (patch.Length > options.MaximumTotalBytes ||
                System.Text.Encoding.UTF8.GetByteCount(patch) > options.MaximumTotalBytes)
                throw new CodexPatchException("Patch exceeds workspace byte budget.");
            var document = CodexPatch.Parse(patch);
            if (document.EnvironmentId is not null && document.EnvironmentId != options.EnvironmentId)
                throw new UnauthorizedAccessException("Patch environment mismatch.");
            var paths = CodexWorkspacePatch.Paths(document, options.CaseSensitivePaths);
            if (paths.Count == 0 || paths.Count > options.MaximumFiles)
                throw new CodexPatchException("Invalid number of patch paths.");
            await using var tx = await open(attempt, null, cancellationToken).ConfigureAwait(false);
            var root = tx.Root;
            var generation = tx.Generation;
            var originals = new List<CodexWorkspaceFile>(paths.Count);
            int remaining = options.MaximumTotalBytes;
            foreach (var path in paths)
            {
                var file = await ReadAsync(tx, path, remaining, cancellationToken).ConfigureAwait(false);
                remaining -= file.Contents?.Length ?? 0;
                originals.Add(file with
                {
                    Contents = file.Contents is { } bytes
                        ? new ReadOnlyMemory<byte>(bytes.ToArray()) : (ReadOnlyMemory<byte>?)null
                });
            }
            CheckRevision(tx, root, generation);
            return new(root, generation, originals.AsReadOnly(), options);
        }

        private static async ValueTask<CodexWorkspaceFile> ReadAsync(ICodexPatchTransaction tx, string path,
            int remaining, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var file = await tx.ReadAsync(path, remaining, token).ConfigureAwait(false);
            if (file is null || file.Path != path || file.Contents?.Length > remaining ||
                (file.Contents is null && file.Permissions is not null))
                throw new IOException("Invalid workspace snapshot entry.");
            return file;
        }

        private static void CheckRevision(ICodexPatchTransaction tx, string root, string generation)
        {
            if (tx.Root != root || tx.Generation != generation || string.IsNullOrWhiteSpace(generation))
                throw new IOException("Workspace revision changed.");
        }

        public async Task CommitAsync(CodexEffectAttempt attempt, string root, string generation,
            CodexWorkspacePatchPlan plan, IReadOnlyList<CodexWorkspacePatchPrecondition> conditions,
            CodexApprovalRecord approval, CancellationToken cancellationToken)
        {
            void CheckAuthority()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (approval.State != CodexApprovalState.Consumed || approval.ExpiresAt <= clock.GetUtcNow() ||
                    approval.Action.Kind != CodexApprovalKind.FileChange ||
                    approval.Action.ConnectionId != attempt.ConnectionId ||
                    approval.Action.ActionId != attempt.AttemptId.ToString("D"))
                    throw new UnauthorizedAccessException("Invalid or expired patch admission.");
            }

            CheckAuthority();
            await using var tx = await open(attempt, approval, cancellationToken).ConfigureAwait(false);
            CheckRevision(tx, root, generation);
            int remaining = options.MaximumTotalBytes;
            foreach (var condition in conditions)
            {
                var current = await ReadAsync(tx, condition.Path, remaining, cancellationToken).ConfigureAwait(false);
                remaining -= current.Contents?.Length ?? 0;
                var digest = current.Contents is { } data ? CodexWorkspacePatch.Hash(data.Span) : null;
                if (digest != condition.Sha256 || current.Permissions != condition.Permissions)
                    throw new IOException("Patch input changed after review.");
            }
            foreach (var change in plan.Changes)
            {
                CheckAuthority();
                await tx.StageAsync(change, cancellationToken).ConfigureAwait(false);
            }
            CheckRevision(tx, root, generation);
            CheckAuthority();
            await tx.PublishAsync(approval, cancellationToken).ConfigureAwait(false);
        }
    }
}
