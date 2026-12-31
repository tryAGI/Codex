using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Connection-bound server request. The host authenticates each actor separately
/// from the wire envelope. An observed response is never an execution receipt.</summary>
public sealed class CodexApprovalExchange
{
    private readonly CodexApprovalRpcBridge bridge;
    private readonly JsonElement id;
    private readonly string method;

    private CodexApprovalExchange(CodexApprovalRpcBridge bridge, JsonElement id, string method,
        CodexApprovalRpcAdmission admission)
    {
        this.bridge = bridge;
        this.id = id;
        this.method = method;
        Admission = admission;
    }

    /// <summary>Snapshot at creation or reattachment. Use the durable store for subsequent revisions.</summary>
    public CodexApprovalRpcAdmission Admission { get; }

    /// <summary>Send only after a fresh durable admission. If delivery is ambiguous, reattach
    /// with the identical request and expiry. An existing admission never triggers a resend.</summary>
    public static async Task<CodexApprovalExchange> OpenAsync(CodexApprovalRpcBridge bridge,
        JsonElement requestId, string method, JsonElement parameters, CodexApprovalAction action,
        DateTimeOffset expiresAt, Func<JsonElement, CancellationToken, ValueTask> send,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(send);
        cancellationToken.ThrowIfCancellationRequested();
        var request = new CodexApprovalEnvelope(requestId.Clone(), method, parameters.Clone());
        var envelope = JsonSerializer.SerializeToElement(request, CodexApprovalEnvelopeJson.Default.CodexApprovalEnvelope);
        var admission = await bridge.AdmitAsync(request.Id, method, envelope.GetProperty("params"), action,
            expiresAt, cancellationToken).ConfigureAwait(false);
        if (admission.Created)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await send(envelope, cancellationToken).ConfigureAwait(false);
        }
        return new(bridge, request.Id, method, admission);
    }

    /// <summary>Process a single JSON-RPC success response. Errors and malformed envelopes
    /// leave the request undecided. Cancel explicitly using a trusted actor on disconnect.</summary>
    public Task<CodexApprovalRpcResult> RespondAsync(JsonElement response, string authenticatedActor,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (response.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(response.GetRawText()) > 270336)
            throw new InvalidDataException("Invalid approval response envelope.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in response.EnumerateObject())
        {
            if (!names.Add(property.Name) || property.Name is not ("id" or "result" or "jsonrpc"))
                throw new InvalidDataException("Unexpected approval response field.");
        }
        if ((response.TryGetProperty("jsonrpc", out var version) &&
                (version.ValueKind != JsonValueKind.String || version.GetString() != "2.0")) ||
            !response.TryGetProperty("id", out var received) || received.ValueKind != id.ValueKind ||
            (id.ValueKind == JsonValueKind.String ? received.GetString() != id.GetString() :
                received.GetRawText() != id.GetRawText()) || !response.TryGetProperty("result", out var result))
            throw new InvalidDataException("Approval response correlation failed.");
        return bridge.RespondAsync(id, method, Admission.Record.Action, Admission.Record.Revision,
            authenticatedActor, result.Clone(), cancellationToken);
    }

    /// <summary>Cancel at an explicitly observed durable revision. A race requires reconciliation.</summary>
    public Task<CodexApprovalRecord> CancelAsync(long revision, string authenticatedActor,
        CancellationToken cancellationToken = default) =>
        bridge.CancelAsync(id, method, Admission.Record.Action, revision, authenticatedActor, cancellationToken);
}

internal sealed record CodexApprovalEnvelope(
    [property: JsonPropertyName("id")] JsonElement Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] JsonElement Parameters)
{
    public override string ToString() => "Approval envelope [redacted]";
}

[JsonSerializable(typeof(CodexApprovalEnvelope))]
internal sealed partial class CodexApprovalEnvelopeJson : JsonSerializerContext;
