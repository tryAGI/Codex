namespace tryAGI.Codex;

/// <summary>A host-authorized snapshot with explicit absence entries for new files.
/// Root and generation must identify the same protected workspace throughout the attempt.</summary>
public sealed record CodexNativePatchSnapshot(string Root, string Generation,
    IReadOnlyList<CodexWorkspaceFile> Originals, CodexWorkspacePatchOptions Options)
{
    /// <inheritdoc/>
    public override string ToString() => "Patch snapshot [redacted]";
}

/// <summary>Transactional host boundary. Snapshot reads must be confined and authorized.
/// Commit must compare workspace identity, generation, permissions, existence and hashes under
/// the same write fence as current policy and receipt expiry. Publish the whole plan atomically
/// or throw. Never fall back to unguarded file writes. An uncertain commit must not be retried.</summary>
public interface ICodexNativePatchWorkspace
{
    /// <summary>Capture only the inputs required by this patch without writing any files.</summary>
    ValueTask<CodexNativePatchSnapshot> CaptureAsync(CodexEffectAttempt attempt, string patch,
        CancellationToken cancellationToken);

    /// <summary>Return only after durable commit under the authenticated account and approval.</summary>
    Task CommitAsync(CodexEffectAttempt attempt, string root, string generation, CodexWorkspacePatchPlan plan,
        IReadOnlyList<CodexWorkspacePatchPrecondition> conditions, CodexApprovalRecord approval,
        CancellationToken cancellationToken);
}

/// <summary>Exact workspace and input shown to the authorized reviewer. The action digest
/// also binds every original hash, permission and resulting change.</summary>
public sealed record CodexNativePatchReview(CodexApprovalAction Action, string Root, string Generation, string Patch)
{
    /// <inheritdoc/>
    public override string ToString() => "Patch review [redacted]";
}

/// <summary>Post-hook apply_patch route for CodexThreadToolApprovals. The reviewer receives the
/// exact file-change action and the final patch. It must return the original durable identity
/// for redeliveries, or an empty identity to deny.</summary>
public sealed class CodexNativePatchToolExecutor
{
    private readonly ICodexNativePatchWorkspace workspace;
    private readonly Func<CodexNativePatchReview, CancellationToken, ValueTask<Guid>> review;

    /// <summary>Bind the transactional workspace and reviewer to one authenticated host.</summary>
    public CodexNativePatchToolExecutor(ICodexNativePatchWorkspace workspace,
        Func<CodexNativePatchReview, CancellationToken, ValueTask<Guid>> review)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        this.review = review ?? throw new ArgumentNullException(nameof(review));
    }

    internal async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CodexEffectAttempt attempt,
        CodexApprovalDispatcher dispatcher, Func<CancellationToken, ValueTask> recheck, CancellationToken token)
    {
        if (call.Kind != CodexToolCallKind.Custom || string.IsNullOrWhiteSpace(call.Input))
            throw new ArgumentException("Expected a custom apply_patch input.", nameof(call));
        var identity = CodexApprovedEffects.ToolAction(attempt, call);
        var snapshot = await workspace.CaptureAsync(attempt, call.Input, token).ConfigureAwait(false)
            ?? throw new UnauthorizedAccessException("Workspace snapshot unavailable.");
        if (string.IsNullOrWhiteSpace(snapshot.Generation) || !Path.IsPathFullyQualified(snapshot.Root))
            throw new UnauthorizedAccessException("Workspace identity unavailable.");

        var target = CodexApprovedEffects.Bind(attempt, CodexApprovalKind.FileChange,
            "apply_patch/snapshot", [identity.ActionSha256, snapshot.Generation]);
        var bound = attempt with { Target = target.ActionSha256 };
        var effect = CodexApprovedEffects.Patch<CodexToolOutput>(bound, snapshot.Root, call.Input,
            snapshot.Originals, snapshot.Options, async (root, plan, conditions, receipt, ct) =>
            {
                await recheck(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                await workspace.CommitAsync(attempt, root, snapshot.Generation, plan, conditions, receipt, ct)
                    .ConfigureAwait(false);
                return new CodexToolOutput($"Applied patch to {plan.Changes.Count} file(s).");
            });
        token.ThrowIfCancellationRequested();
        Guid id = await review(new(effect.Action, snapshot.Root, snapshot.Generation, call.Input), token).ConfigureAwait(false);
        if (id == Guid.Empty) throw new UnauthorizedAccessException("Patch approval denied.");
        return await effect.DispatchAsync(dispatcher, id, token).ConfigureAwait(false);
    }
}
