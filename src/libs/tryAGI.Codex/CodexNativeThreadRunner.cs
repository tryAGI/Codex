namespace tryAGI.Codex;

/// <summary>Native execute callback for CodexThreadRpc. Use a single authenticated store for
/// both the RPC connection and the agent. Host tools retain the turn's patch notification sink.</summary>
public sealed class CodexNativeThreadRunner
{
    private readonly CodexThreadAgent agent;
    private readonly Func<CodexThreadRun, CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute;
    private readonly int maximumRequests;

    /// <summary>Install a budgeted native agent and host dispatch callback for non-native tools.</summary>
    public CodexNativeThreadRunner(CodexThreadAgent agent,
        Func<CodexThreadRun, CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute,
        int maximumRequests = 8)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(execute);
        if (maximumRequests is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(maximumRequests));
        this.agent = agent;
        this.execute = execute;
        this.maximumRequests = maximumRequests;
    }

    /// <summary>Resolve an authorized memory session per turn. Null opts out. The host owns
    /// the binding's lifetime. Access failures propagate before the turn starts.</summary>
    public Func<Guid, CancellationToken, ValueTask<CodexMemoryTurnBinding?>>? ResolveMemory { get; init; }

    /// <summary>Optional caller-scoped message board. The host owns its lifetime and the root transport.</summary>
    public Func<Guid, CodexAgentBoardMcp.Binding?>? ResolveBoard { get; init; }

    /// <summary>Pass as the execute delegate of CodexThreadRpc.</summary>
    public async Task<CodexThreadDocument> ExecuteAsync(CodexThreadRun run,
        Func<CodexThreadDocument, Task> started, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(started);
        cancellationToken.ThrowIfCancellationRequested();
        var thread = run.Thread;
        var memory = ResolveMemory is { } resolve
            ? await resolve(thread.Id, cancellationToken).ConfigureAwait(false) : null;
        var board = ResolveBoard?.Invoke(thread.Id);
        CodexMcpToolCatalog? catalog = null;
        var options = run.Options;
        if (board is not null)
            (options, catalog) = await board.AttachAsync(agent, thread.Id, options, cancellationToken).ConfigureAwait(false);
        Task<CodexToolOutput> Dispatch(CodexToolCall call, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (board is not null && catalog is not null && call.Namespace == CodexAgentBoardMcp.ServerName)
                return board.ExecuteAsync(catalog, call, ct);
            if (call.Kind == CodexToolCallKind.Function && call.Name == CodexTurnPlan.ToolName &&
                CodexToolCalls.NormalizeNamespace(call.Namespace) == "functions" && run.ExecutePlan is { } plan)
                return plan(call.Input, ct);
            return execute(run, call, ct);
        }

        Task Started(CodexThreadDocument document, CancellationToken _) => started(document);
        var result = memory is null
            ? await agent.RunAsync(thread.Id, thread.Revision, run.TurnId, run.OwnerId, options,
                run.Input, Dispatch, maximumRequests, turnStarted: Started, cancellationToken: cancellationToken,
                control: run.Control, validatedItem: run.ValidatedItem, observeAsync: run.ObserveProvider).ConfigureAwait(false)
            : await memory.RunWithMemoryAsync(agent, thread, run.TurnId, run.OwnerId, options,
                run.Input, Dispatch, maximumRequests, turnStarted: Started, cancellationToken: cancellationToken,
                control: run.Control, validatedItem: run.ValidatedItem, observeAsync: run.ObserveProvider).ConfigureAwait(false);
        return result.Thread;
    }
}
