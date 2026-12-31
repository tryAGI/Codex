namespace tryAGI.Codex;

/// <summary>Host-resolved registration. Pin the executor and target generation together.
/// Resolve the same attempt identity for redeliveries of one invocation.</summary>
public sealed record CodexToolExecutionBinding(CodexEffectAttempt Attempt,
    Func<CodexToolCall, CodexApprovalRecord, CancellationToken, Task<CodexToolOutput>> Execute)
{
    /// <inheritdoc/>
    public override string ToString() => "Tool execution binding [redacted]";
}

/// <summary>Supply ExecuteAsync as the native agent's innermost execution delegate.
/// Resolution runs after hook transformations. The reviewer must return the original
/// journal identity on recovery. No automatic retry or unapproved fallback is performed.</summary>
public sealed class CodexApprovedToolExecutor
{
    private readonly CodexApprovalDispatcher dispatcher;
    private readonly Func<CodexToolCall, CancellationToken, ValueTask<CodexToolExecutionBinding>> resolve;
    private readonly Func<CodexApprovalAction, CancellationToken, ValueTask<Guid>> review;

    /// <summary>Bind the tool resolver, reviewer and journal to one authenticated session.</summary>
    public CodexApprovedToolExecutor(CodexApprovalDispatcher dispatcher,
        Func<CodexToolCall, CancellationToken, ValueTask<CodexToolExecutionBinding>> resolve,
        Func<CodexApprovalAction, CancellationToken, ValueTask<Guid>> review)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.review = review ?? throw new ArgumentNullException(nameof(review));
    }

    internal CodexNativePatchToolExecutor? Patches { get; init; }

    /// <summary>Request admission for the resolved call and use only that registered handler.</summary>
    public async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();
        var binding = await resolve(call, cancellationToken).ConfigureAwait(false)
            ?? throw new UnauthorizedAccessException("Tool registration unavailable.");
        if (Patches is { } patches && call.Name == "apply_patch" && call.Namespace is null)
        {
            async ValueTask Recheck(CancellationToken token)
            {
                var current = await resolve(call, token).ConfigureAwait(false);
                if (current is null || current.Attempt != binding.Attempt)
                    throw new UnauthorizedAccessException("Patch target or policy changed after review.");
            }
            return await patches.ExecuteAsync(call, binding.Attempt, dispatcher, Recheck, cancellationToken)
                .ConfigureAwait(false);
        }
        var effect = CodexApprovedEffects.Tool(binding.Attempt, call, binding.Execute);
        cancellationToken.ThrowIfCancellationRequested();
        var approval = await review(effect.Action, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (approval == Guid.Empty) throw new UnauthorizedAccessException("Tool approval unavailable.");
        return await effect.DispatchAsync(dispatcher, approval, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Optional exact-action fence for an agent's fully resolved function and custom calls.
/// Goal operations retain their separate journal and policy. The host must resolve immutable
/// target generations, provide the same attempt for redelivery, and recheck policy at effect time.</summary>
public sealed class CodexThreadToolApprovals
{
    private readonly CodexApprovalDispatcher dispatcher;
    private readonly Func<Guid, Guid, CodexToolCall, CancellationToken, ValueTask<CodexEffectAttempt>> resolve;
    private readonly Func<CodexApprovalAction, CancellationToken, ValueTask<Guid>> review;

    /// <summary>Configure once per authenticated connection. Use the existing dispatcher's durable
    /// journal and current-policy check. Never wrap the same attempt in another consumer.</summary>
    public CodexThreadToolApprovals(CodexApprovalDispatcher dispatcher,
        Func<Guid, Guid, CodexToolCall, CancellationToken, ValueTask<CodexEffectAttempt>> resolve,
        Func<CodexApprovalAction, CancellationToken, ValueTask<Guid>> review)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.review = review ?? throw new ArgumentNullException(nameof(review));
    }

    /// <summary>When configured, reserve the global apply_patch call for exact file-change review.
    /// This replaces generic tool review only for that call, with the same resolver and journal.</summary>
    public CodexNativePatchToolExecutor? Patches { get; init; }

    internal CodexApprovedToolExecutor Bind(Guid thread, Guid turn,
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute)
    {
        async ValueTask<CodexToolExecutionBinding> Resolve(CodexToolCall call, CancellationToken ct)
        {
            var target = await resolve(thread, turn, call, ct).ConfigureAwait(false)
                ?? throw new UnauthorizedAccessException("No authorized target for this call.");
            if (target.Policy is null || !Guid.TryParse(target.Policy.ThreadId, out var threadId) || threadId != thread ||
                !Guid.TryParse(target.Policy.TurnId, out var turnId) || turnId != turn || target.Policy.ItemId != call.Id)
                throw new UnauthorizedAccessException("Approval scope does not match this invocation.");
            return new(target, async (actual, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                var current = await resolve(thread, turn, actual, token).ConfigureAwait(false);
                if (current is null || CodexApprovedEffects.ToolAction(target, actual) !=
                    CodexApprovedEffects.ToolAction(current, actual))
                    throw new UnauthorizedAccessException("Tool target or policy changed after approval.");
                token.ThrowIfCancellationRequested();
                return await execute(actual, token).ConfigureAwait(false);
            });
        }
        return new CodexApprovedToolExecutor(dispatcher, Resolve, review) { Patches = this.Patches };
    }
}
