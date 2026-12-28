namespace tryAGI.Codex;

/// <summary>One loaded named agent. Each tool call must satisfy the live host policy of every
/// ancestor and the target. The host retains responsibility for final effect admission.</summary>
public sealed class CodexRestoredAgent
{
    private readonly CodexThreadStore store;
    private readonly string revision;
    private readonly Func<CodexToolCall, CancellationToken, Task<bool>> allows;

    internal CodexRestoredAgent(CodexThreadStore store, string revision, CodexNamedAgentIdentity identity,
        CodexThreadDocument thread, CodexRestoredAgent? parent,
        Func<CodexToolCall, CancellationToken, Task<bool>> allows)
    {
        this.store = store;
        this.revision = revision;
        this.allows = allows;
        Identity = identity;
        Thread = thread;
        Parent = parent;
    }

    /// <summary>Validated identity at restoration.</summary>
    public CodexNamedAgentIdentity Identity { get; }
    /// <summary>Stored session snapshot, not a current permission grant.</summary>
    public CodexThreadDocument Thread { get; }
    /// <summary>Immediate loaded parent, null only for the root.</summary>
    public CodexRestoredAgent? Parent { get; }

    internal async Task CheckGraphAsync(CancellationToken ct)
    {
        var current = await store.ReadAgentIdentitiesAsync(Identity.RootThreadId, ct).ConfigureAwait(false);
        if (revision != current.Graph.Revision) throw new CodexThreadConflictException();
        for (CodexRestoredAgent? agent = this; agent is not null; agent = agent.Parent)
            if (current.GetActive(agent.Identity.ThreadId) != agent.Identity) throw new CodexThreadConflictException();
    }

    /// <summary>Bind the inherited policy to the executor supplied to RunWakeAsync or RunAsync.
    /// Policy callbacks must check current authority and must not themselves perform the effect.</summary>
    public Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> BindExecutor(
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return async (call, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var chain = new Stack<CodexRestoredAgent>();
            for (CodexRestoredAgent? agent = this; agent is not null; agent = agent.Parent)
                chain.Push(agent);
            foreach (var agent in chain)
                if (!await agent.allows(call, ct).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("Named agent tool denied by inherited policy.");
            await CheckGraphAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return await execute(call, ct).ConfigureAwait(false);
        };
    }
}

public sealed partial class CodexThreadStore
{
    /// <summary>Cold-load the root and the exact active path to a suspended descendant.
    /// The host constructs a live policy per loaded session using its actual immediate parent.
    /// No wake, model request or tool execution occurs during restoration.</summary>
    public async Task<CodexRestoredAgent> RestoreNamedAgentAsync(Guid rootThreadId, Guid childThreadId,
        Func<CodexRestoredAgent?, CodexNamedAgentIdentity, CodexThreadDocument, CancellationToken,
            Task<Func<CodexToolCall, CancellationToken, Task<bool>>>> loadPolicy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(loadPolicy);
        if (childThreadId == rootThreadId) throw new ArgumentException("Expected a descendant.", nameof(childThreadId));
        var directory = await ReadAgentIdentitiesAsync(rootThreadId, cancellationToken).ConfigureAwait(false);
        var chain = directory.RestoreChain(childThreadId);
        CodexRestoredAgent? parent = null;
        foreach (var identity in chain.Prepend(directory.GetActive(rootThreadId)))
        {
            var thread = await ReadAsync(identity.ThreadId, cancellationToken).ConfigureAwait(false);
            if (thread.ArchivedAt is not null || identity.ParentThreadId != parent?.Identity.ThreadId)
                throw new InvalidDataException("Named agent ancestry unavailable.");
            var policy = await loadPolicy(parent, identity, thread, cancellationToken).ConfigureAwait(false)
                ?? throw new UnauthorizedAccessException("Missing named agent policy.");
            parent = new(this, directory.Graph.Revision, identity, thread, parent, policy);
        }
        if (parent is null) throw new InvalidDataException("Missing named agent.");
        await parent.CheckGraphAsync(cancellationToken).ConfigureAwait(false);
        return parent;
    }
}
