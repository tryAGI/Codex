using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Trusted host scope and absolute deadline. Resolve these independently of untrusted RPC parameters.</summary>
public sealed record CodexToolRequestBinding(CodexToolRequestCorrelation Correlation, DateTimeOffset ExpiresAt)
{
    /// <inheritdoc />
    public override string ToString() => "Tool request binding [redacted]";
}

/// <summary>Connection-scoped handler for dynamic tools, user input and MCP elicitation.
/// Assign HandleAsync to ServerRequestHandler or route these methods with Handles.
/// The host publishes a pending request once and submits authenticated replies through
/// CodexToolRequestLedger.RespondAsync or CancelAsync. Publication never grants approval.</summary>
public sealed class CodexToolRequestRpcBridge
{
    private readonly CodexToolRequestLedger ledger;
    private readonly string account;
    private readonly string connection;
    private readonly Func<CodexAppServerRequest, CancellationToken, ValueTask<CodexToolRequestBinding>> resolve;
    private readonly Func<CodexToolRequestRecord, CancellationToken, ValueTask> publish;

    /// <summary>Bind one authenticated account and connection. The publisher should enqueue promptly
    /// and leave response settlement to the ledger, including for nonblocking input.</summary>
    public CodexToolRequestRpcBridge(CodexToolRequestLedger ledger, string accountId, string connectionId,
        Func<CodexAppServerRequest, CancellationToken, ValueTask<CodexToolRequestBinding>> resolve,
        Func<CodexToolRequestRecord, CancellationToken, ValueTask> publish)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        this.ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.publish = publish ?? throw new ArgumentNullException(nameof(publish));
        account = accountId;
        connection = connectionId;
    }

    private static CodexToolRequestKind? Kind(string method)
    {
        if (method == CodexAppServerRequests.DynamicToolCall.Method) return CodexToolRequestKind.DynamicTool;
        if (method == CodexAppServerRequests.ToolRequestUserInput.Method) return CodexToolRequestKind.UserInput;
        if (method == CodexAppServerRequests.McpServerElicitationRequest.Method) return CodexToolRequestKind.McpElicitation;
        return null;
    }

    /// <summary>Only the three input families are eligible. Approval callbacks require a separate handler.</summary>
    public static bool Handles(string method) => Kind(method).HasValue;

    /// <summary>Admit once, notify the host, and return only an explicitly committed reply.
    /// Cancelling the transport detaches this waiter without inventing an actor or a terminal decision.</summary>
    public async ValueTask<JsonElement> HandleAsync(CodexAppServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var kind = Kind(request.Method) ?? throw new CodexAppServerException(
            CodexAppServerException.MethodNotFoundCode, "Unsupported tool callback.");
        if (request.Params is not { ValueKind: JsonValueKind.Object } body)
            throw new CodexProtocolException("Missing tool request parameters.");
        var id = CodexToolRequestId.Parse(request.Id);
        var snapshot = request with { Id = request.Id.Clone(), Params = body.Clone() };
        var binding = await resolve(snapshot, cancellationToken).ConfigureAwait(false);
        var correlation = binding.Correlation;
        RequireScope(correlation);
        if (correlation.Key.RequestId != id || correlation.Kind != kind)
            throw new CodexProtocolException("Tool callback identity mismatch.");
        cancellationToken.ThrowIfCancellationRequested();
        var admission = await ledger.AdmitAsync(correlation, snapshot.Params.GetValueOrDefault(),
            binding.ExpiresAt, cancellationToken).ConfigureAwait(false);
        if (!admission.Created)
            throw new CodexProtocolException("Duplicate tool callback.");
        cancellationToken.ThrowIfCancellationRequested();
        await publish(admission.Record, cancellationToken).ConfigureAwait(false);
        var terminal = await ObserveAsync(correlation, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (terminal.State == CodexToolRequestState.Completed && terminal.Response is { } response)
            return response.Clone();
        throw new CodexAppServerException(CodexAppServerException.ServerErrorCode,
            terminal.State == CodexToolRequestState.Expired ? "Tool request expired." : "Tool request cancelled.");
    }

    /// <summary>Resume observation using a trusted correlation without repeating publication,
    /// dispatching a tool or sending a second response to the transport.</summary>
    public Task<CodexToolRequestRecord> ObserveAsync(CodexToolRequestCorrelation correlation,
        CancellationToken cancellationToken = default)
    {
        RequireScope(correlation);
        return ledger.WaitAsync(correlation, cancellationToken);
    }

    private void RequireScope(CodexToolRequestCorrelation correlation)
    {
        if (correlation.Key.AccountId != account || correlation.Key.ConnectionId != connection)
            throw new CodexProtocolException("Foreign tool request scope.");
    }
}
