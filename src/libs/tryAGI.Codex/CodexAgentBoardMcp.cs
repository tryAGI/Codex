using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Backend selected by the authenticated host. Selection does not open a board.</summary>
public enum CodexAgentBoardBackend
{
    /// <summary>No board for this thread.</summary>
    Disabled,
    /// <summary>Explicit host connection.</summary>
    Connected,
    /// <summary>Host-launched streamable HTTP MCP board.</summary>
    Mcp,
    /// <summary>Remote board service.</summary>
    Remote,
    /// <summary>Ephemeral board scoped to a tree.</summary>
    InMemory,
    /// <summary>Host-provided persistent board.</summary>
    Local,
}

/// <summary>Effective feature gates at thread startup, following the Rust board host's precedence.</summary>
public sealed record CodexAgentBoardOptions(bool MultiAgentV2, bool Enabled, bool Mcp = false,
    bool Ephemeral = false, bool InMemory = false, bool Remote = false, bool Connected = false)
{
    /// <summary>Choose the backend without inspecting credentials or performing I/O.</summary>
    public CodexAgentBoardBackend Select()
    {
        if (Connected) return CodexAgentBoardBackend.Connected;
        if (!MultiAgentV2 || !(Enabled || Mcp)) return CodexAgentBoardBackend.Disabled;
        if (Mcp) return CodexAgentBoardBackend.Mcp;
        if (Remote) return CodexAgentBoardBackend.Remote;
        if (InMemory) return CodexAgentBoardBackend.InMemory;
        return Ephemeral ? CodexAgentBoardBackend.Disabled : CodexAgentBoardBackend.Local;
    }
}

public sealed partial class CodexMcpClient
{
    internal Task<JsonElement> CallDiscussionAsync(string name, JsonElement arguments, Guid root, Guid caller,
        CancellationToken cancellationToken)
    {
        RequireUniqueObject(arguments, "Board arguments");
        var request = Named(name, arguments);
        request["_meta"] = new JsonObject { ["threadId"] = caller, ["sessionId"] = root };
        if (System.Text.Encoding.UTF8.GetByteCount(request.ToJsonString()) > 512 * 1024)
            throw new CodexProtocolException("Board request exceeds the size limit.");
        return InvokeAsync("tools/call", "tools", request, cancellationToken);
    }
}

/// <summary>One host-owned MCP board session per authenticated store and tree.
/// The host launches the authorized server, binds each member there and supplies its transport.
/// Dispose thread bindings on thread stop and this session when the tree closes.</summary>
public sealed class CodexAgentBoardMcp : IAsyncDisposable
{
    /// <summary>Rust MCP contribution name.</summary>
    public const string ServerName = "codex_message_board";

    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly CodexMcpClient client;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private readonly CancellationToken lifetime;
    private readonly Dictionary<Guid, Binding> members = [];
    private readonly Func<CodexBoardAdmission, CancellationToken, ValueTask<bool>> allow;
    private readonly Lock stopGate = new();
    private Task? stopping;

    /// <summary>Take ownership of one established transport. Both connection and agent policy must allow a call.</summary>
    public CodexAgentBoardMcp(CodexThreadStore store, Guid root, ICodexMcpTransport transport,
        Func<CodexMcpRequest, CancellationToken, ValueTask<bool>> authorizeRequest,
        Func<CodexBoardAdmission, CancellationToken, ValueTask<bool>> authorizeAgent)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        if (root == Guid.Empty) throw new ArgumentException("Missing board root.", nameof(root));
        this.root = root;
        allow = authorizeAgent ?? throw new ArgumentNullException(nameof(authorizeAgent));
        client = new CodexMcpClient(transport, authorizeRequest);
        lifetime = shutdown.Token;
    }

    private static bool Discussion(string? name) => name is "create_channel" or "get_channels" or
        "list_threads" or "search_posts" or "read_thread" or "read_post" or "subscribe" or "unsubscribe" or "post";

    private async ValueTask<CodexBoardAdmission> AdmitAsync(Guid caller, string operation, JsonElement args, CancellationToken ct)
    {
        var tree = await store.ReadAgentIdentitiesAsync(root, ct).ConfigureAwait(false);
        var identity = tree.GetActive(caller);
        var admission = new CodexBoardAdmission(tree.Graph.AccountId, root, caller, identity.Path,
            tree.Graph.Revision, operation, args);
        if (!await allow(admission, ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException("Board operation denied.");
        await admission.RequireCurrentAsync(store, ct).ConfigureAwait(false);
        return admission;
    }

    /// <summary>Bind a host-authenticated caller. The first step refresh is pending even on an existing connection.</summary>
    public async Task<Binding> BindAsync(Guid caller, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken);
        var ct = linked.Token;
        await serial.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (members.ContainsKey(caller)) throw new InvalidOperationException("Caller already bound.");
            var admission = await AdmitAsync(caller, "bind", default, ct).ConfigureAwait(false);
            if (client.State == CodexMcpState.Created)
                await client.InitializeAsync("tryAGI.Codex", "1", ct).ConfigureAwait(false);
            if (client.State != CodexMcpState.Ready) throw new InvalidOperationException("Board connection unavailable.");
            ct.ThrowIfCancellationRequested();
            await admission.RequireCurrentAsync(store, ct).ConfigureAwait(false);
            var binding = new Binding(this, caller);
            members.Add(caller, binding);
            return binding;
        }
        finally { serial.Release(); }
    }

    /// <summary>Thread-local catalog and dispatch authority. The underlying board is shared.</summary>
    public sealed class Binding : IAsyncDisposable
    {
        private readonly CodexAgentBoardMcp owner;
        private readonly Guid caller;
        private readonly CancellationTokenSource stopped = new();
        private readonly CancellationToken lifetime;
        private CodexMcpToolCatalog? catalog;
        private int closed;

        internal Binding(CodexAgentBoardMcp owner, Guid caller)
        {
            this.owner = owner;
            this.caller = caller;
            lifetime = stopped.Token;
        }

        /// <summary>True for a newly bound caller or when the service invalidated its tool list.</summary>
        public bool RefreshPending => !lifetime.IsCancellationRequested &&
            (Volatile.Read(ref catalog) is not { } snapshot || snapshot.Revision != owner.client.ToolListRevision ||
                !owner.client.IsToolCatalogCurrent);

        /// <summary>Refresh only when pending. Failed discovery never consumes the pending refresh.</summary>
        public async Task<CodexMcpToolCatalog> CatalogForStepAsync(CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, owner.lifetime, cancellationToken);
            var ct = linked.Token;
            await owner.serial.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var admission = await owner.AdmitAsync(caller, "tools/list", default, ct).ConfigureAwait(false);
                if (catalog is { } current && !RefreshPending) return current;
                var all = await owner.client.RefreshToolsAsync(cancellationToken: ct).ConfigureAwait(false);
                await admission.RequireCurrentAsync(owner.store, ct).ConfigureAwait(false);
                if (all.Revision != owner.client.ToolListRevision || !owner.client.IsToolCatalogCurrent)
                    throw new CodexProtocolException("Board catalog changed during discovery.");
                var tools = all.Tools.Where(t => Discussion(CodexRealtimeProtocol.Text(t, "name"))).ToArray();
                ct.ThrowIfCancellationRequested();
                var result = all with { Tools = Array.AsReadOnly(tools) };
                Volatile.Write(ref catalog, result);
                return result;
            }
            finally { owner.serial.Release(); }
        }

        internal async Task<(CodexResponseOptions Options, CodexMcpToolCatalog Catalog)> AttachAsync(
            CodexThreadAgent agent, Guid thread, CodexResponseOptions options, CancellationToken ct)
        {
            if (!agent.IsBoundTo(owner.store) || thread != caller)
                throw new UnauthorizedAccessException("Board binding belongs to another thread or store.");
            if (CodexToolCalls.Advertised(options.Tools, true).Keys.Any(key => key.Namespace == ServerName))
                throw new ArgumentException("The board namespace is already in use.", nameof(options));
            var snapshot = await CatalogForStepAsync(ct).ConfigureAwait(false);
            if (snapshot.Tools.Count == 0) return (options, snapshot);
            var definitions = snapshot.Tools.Select(tool => new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.GetProperty("name").GetString(),
                ["description"] = CodexRealtimeProtocol.Text(tool, "description") ?? "",
                ["parameters"] = JsonNode.Parse(tool.GetProperty("inputSchema").GetRawText()),
            });
            var group = CodexAgentMessageToolsV2.Wrap(definitions, ServerName);
            var effective = options with { Tools = [.. options.Tools, .. group] };
            CodexToolCalls.Advertised(effective.Tools, true);
            return (effective, snapshot);
        }

        internal async Task<CodexToolOutput> ExecuteAsync(CodexMcpToolCatalog snapshot, CodexToolCall call,
            CancellationToken ct)
        {
            if (call.Kind != CodexToolCallKind.Function || call.Namespace != ServerName ||
                System.Text.Encoding.UTF8.GetByteCount(call.Input) > 512 * 1024)
                throw new CodexProtocolException("Invalid board call.");
            using var args = JsonDocument.Parse(call.Input);
            var result = await CallCoreAsync(call.Name, args.RootElement, snapshot, ct).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array ||
                result.TryGetProperty("isError", out var error) && error.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new CodexProtocolException("Malformed board result.");
            // Transport metadata may contain private host fields. Only model-facing content leaves this binding.
            var failed = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
            var visible = new JsonObject { ["content"] = JsonNode.Parse(content.GetRawText()), ["isError"] = failed };
            if (result.TryGetProperty("structuredContent", out var data) && data.ValueKind == JsonValueKind.Object)
                visible["structuredContent"] = JsonNode.Parse(data.GetRawText());
            return new CodexToolOutput(visible.ToJsonString())
            {
                Outcome = failed ? CodexToolOutcome.CompletedUnsuccessful : CodexToolOutcome.CompletedSuccess,
            };
        }

        /// <summary>Call only an advertised discussion tool. Identity comes from this binding, never from model input.</summary>
        public Task<JsonElement> CallAsync(string name, JsonElement arguments, CancellationToken cancellationToken = default)
            => CallCoreAsync(name, arguments, null, cancellationToken);

        private async Task<JsonElement> CallCoreAsync(string name, JsonElement arguments,
            CodexMcpToolCatalog? expected, CancellationToken cancellationToken)
        {
            if (!Discussion(name) || arguments.ValueKind != JsonValueKind.Object ||
                arguments.TryGetProperty("_meta", out _) || arguments.TryGetProperty("threadId", out _) ||
                arguments.TryGetProperty("sessionId", out _))
                throw new CodexProtocolException("Invalid board invocation.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, owner.lifetime, cancellationToken);
            var ct = linked.Token;
            await owner.serial.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (RefreshPending || catalog is not { } current || expected is not null && !ReferenceEquals(expected, current) ||
                    !current.Tools.Any(t => CodexRealtimeProtocol.Text(t, "name") == name))
                    throw new CodexProtocolException("Board tool unavailable for this step.");
                var snapshot = arguments.Clone();
                var admission = await owner.AdmitAsync(caller, name, snapshot, ct).ConfigureAwait(false);
                if (RefreshPending) throw new CodexProtocolException("Board catalog changed during admission.");
                var result = await owner.client.CallDiscussionAsync(name, snapshot, owner.root, caller, ct).ConfigureAwait(false);
                if (System.Text.Encoding.UTF8.GetByteCount(result.GetRawText()) > 1024 * 1024)
                    throw new CodexProtocolException("Board response exceeds the size limit.");
                await admission.RequireCurrentAsync(owner.store, ct).ConfigureAwait(false);
                return result;
            }
            finally { owner.serial.Release(); }
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            await stopped.CancelAsync().ConfigureAwait(false);
            await owner.serial.WaitAsync().ConfigureAwait(false);
            try
            {
                if (owner.members.TryGetValue(caller, out var current) && ReferenceEquals(current, this))
                    owner.members.Remove(caller);
                Volatile.Write(ref catalog, null);
            }
            finally
            {
                owner.serial.Release();
                stopped.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (stopGate) return new(stopping ??= StopAsync());
    }

    private async Task StopAsync()
    {
        await shutdown.CancelAsync().ConfigureAwait(false);
        await serial.WaitAsync().ConfigureAwait(false);
        Binding[] active;
        try { active = members.Values.ToArray(); }
        finally { serial.Release(); }
        foreach (var binding in active) await binding.DisposeAsync().ConfigureAwait(false);
        await client.DisposeAsync().ConfigureAwait(false);
        shutdown.Dispose();
    }
}
