using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Host-owned attempt and its exact consent. The transport-generated JSON-RPC id is
/// not an approval identity. Resolve the target to the registered server, environment and generation.</summary>
public sealed record CodexMcpToolPermit(CodexEffectAttempt Attempt, Guid ApprovalId);

/// <summary>Bind an MCP client to a durable tool dispatcher. Prepare resolves a single existing
/// operation identity, including on retries. Do not automatically mint new grants on recovery.</summary>
public sealed class CodexMcpToolAdmission
{
    private readonly CodexApprovalDispatcher dispatcher;
    private readonly Func<JsonElement, CancellationToken, ValueTask<CodexMcpToolPermit>> prepare;

    /// <summary>Use a connection-bound dispatcher with a current policy and generation check.</summary>
    public CodexMcpToolAdmission(CodexApprovalDispatcher dispatcher,
        Func<JsonElement, CancellationToken, ValueTask<CodexMcpToolPermit>> prepare)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));
    }

    /// <summary>Bind all final wire parameters, including resolved connector, task and extension
    /// metadata. Called by the reviewer before granting and again at the transport write boundary.</summary>
    public static CodexApprovalAction Action(CodexEffectAttempt attempt, JsonElement parameters)
    {
        CodexApprovedEffects.ValidateObject(parameters);
        if (!parameters.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(name.GetString())) throw new ArgumentException("Invalid MCP tool identity.", nameof(parameters));
        return CodexApprovedEffects.Bind(attempt, CodexApprovalKind.Tool, "mcp/tools/call", [parameters.GetRawText()]);
    }

    internal async ValueTask<CodexMcpToolPermit> PrepareAsync(JsonElement parameters, CancellationToken ct)
    {
        CodexApprovedEffects.ValidateObject(parameters);
        var permit = await prepare(parameters.Clone(), ct).ConfigureAwait(false);
        if (permit is null || permit.ApprovalId == Guid.Empty) throw new UnauthorizedAccessException("MCP tool approval unavailable.");
        return permit;
    }

    internal Task<bool> SendAsync(CodexMcpToolPermit permit, JsonElement parameters, Func<CancellationToken, Task<bool>> send,
        CancellationToken ct) => dispatcher.DispatchAsync(permit.ApprovalId, Action(permit.Attempt, parameters),
            (_, token) => send(token), ct);
}

public sealed partial class CodexMcpClient
{
    /// <summary>Additional durable approval at actual tools/call send time. Existing host
    /// authorization is always required. Preparation runs outside the serialized writer.</summary>
    public CodexMcpToolAdmission? ToolAdmission { get; init; }
}
