using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>One authenticated caller's V1 tool namespace. A missing capability is neither
/// advertised nor dispatched. Keep this binding separate from the V2 task-path protocol.</summary>
public sealed class CodexAgentToolsV1
{
    private readonly CodexNamedAgentRuntime runtime;
    private readonly Guid caller;
    private sealed record Route(Func<CodexToolCall, bool> Handles,
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> Execute);
    private readonly Dictionary<string, Route> routes = new(StringComparer.Ordinal);

    internal bool Matches(CodexThreadStore store, Guid thread) =>
        ReferenceEquals(runtime.Store, store) && caller == thread;

    /// <summary>Resolve all enabled tools against one account, root and calling thread. Policy
    /// callbacks authorize effects independently. A submitter requires explicit input authorization.</summary>
    public CodexAgentToolsV1(CodexNamedAgentRuntime runtime, Guid callerThreadId,
        CodexAgentSpawnPolicy? spawn = null, bool wait = false,
        Func<CodexAgentInputRequest, CancellationToken, ValueTask<bool>>? sendInput = null,
        Func<CodexAgentInputRequest, CancellationToken, Task<Guid>>? submit = null,
        Func<CodexAgentResumeRequest, CancellationToken, ValueTask<bool>>? resume = null,
        Func<CodexAgentCloseRequest, CancellationToken, ValueTask<bool>>? close = null,
        CodexAgentCloseInterruptPolicy? interruptOnClose = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (callerThreadId == Guid.Empty) throw new ArgumentException("Missing agent caller.", nameof(callerThreadId));
        if (submit is not null && sendInput is null) throw new ArgumentException("Missing input policy.", nameof(sendInput));
        if (interruptOnClose is not null && close is null)
            throw new ArgumentException("Missing subtree closure policy.", nameof(close));
        this.runtime = runtime;
        caller = callerThreadId;
        var definitions = new List<JsonObject>();
        void Register(IReadOnlyList<JsonElement> tools, Func<CodexToolCall, bool> handles,
            Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute)
        {
            var group = tools.Single();
            if (group.GetProperty("type").GetString() != "namespace" ||
                group.GetProperty("name").GetString() != CodexAgentWaitToolV1.Scope)
                throw new InvalidOperationException("Unexpected V1 namespace.");
            foreach (var tool in group.GetProperty("tools").EnumerateArray())
            {
                if (tool.GetProperty("type").GetString() != "function" ||
                    tool.GetProperty("name").GetString() is not { Length: > 0 } name ||
                    !routes.TryAdd(name, new(handles, execute)) || JsonNode.Parse(tool.GetRawText()) is not JsonObject definition)
                    throw new InvalidOperationException("Ambiguous V1 tool registration.");
                definitions.Add(definition);
            }
        }

        if (spawn is not null)
        {
            var tool = new CodexAgentSpawnToolV1(runtime.Store, runtime.Root, callerThreadId, spawn);
            Register(tool.Tools, tool.Handles, tool.ExecuteAsync);
        }
        if (sendInput is not null)
        {
            var tool = new CodexAgentSendInputToolV1(runtime.Store, runtime.Root, callerThreadId, sendInput, submit);
            Register(tool.Tools, tool.Handles, tool.ExecuteAsync);
        }
        if (resume is not null)
        {
            var tool = new CodexAgentResumeToolV1(runtime.Store, runtime.Root, callerThreadId, resume);
            Register(tool.Tools, tool.Handles, tool.ExecuteAsync);
        }
        if (wait)
        {
            var tool = new CodexAgentWaitToolV1(runtime.Store, runtime.Root, callerThreadId);
            Register(tool.Tools, tool.Handles, tool.ExecuteAsync);
        }
        if (close is not null)
        {
            var tool = new CodexAgentCloseToolV1(runtime, callerThreadId, close) { InterruptPolicy = interruptOnClose };
            Register(tool.Tools, tool.Handles, tool.ExecuteAsync);
        }
        Tools = definitions.Count == 0 ? Array.Empty<JsonElement>() :
            CodexAgentMessageToolsV2.Wrap(definitions, CodexAgentWaitToolV1.Scope);
    }

    /// <summary>One namespace for CodexResponseOptions.Tools, or empty if all capabilities are off.</summary>
    public IReadOnlyList<JsonElement> Tools { get; }

    /// <summary>Check the full name, namespace and wire tool kind against installed handlers.</summary>
    public bool Handles(CodexToolCall call) => routes.TryGetValue(call.Name, out var route) && route.Handles(call);

    /// <summary>Route to the same authorized implementation that provided the advertised schema.</summary>
    public Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!routes.TryGetValue(call.Name, out var route) || !route.Handles(call))
            throw new UnauthorizedAccessException("V1 agent tool is unavailable.");
        return route.Execute(call, cancellationToken);
    }
}
