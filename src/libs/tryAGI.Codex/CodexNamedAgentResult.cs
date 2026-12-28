using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Provenance of an agent result bound to a validated durable terminal response.
/// An acceptance receipt is not evidence that the parent sampled this message.</summary>
/// <param name="TurnId">Completed child turn.</param>
/// <param name="RootTurnId">Original reasoning root turn.</param>
/// <param name="ResponseId">Validated final provider response.</param>
/// <param name="OutputSha256">Digest of the validated final response items.</param>
public sealed record CodexAgentCompletedResult(Guid TurnId, Guid RootTurnId, string ResponseId, string OutputSha256)
{
    /// <summary>Exact terminal tool dispatch when no model answer followed.</summary>
    public string? DirectToolCallId { get; init; }

    internal bool IsValid => (DirectToolCallId is null || DirectToolCallId is { Length: > 0 and <= 512 } &&
        DirectToolCallId.All(c => c is >= '!' and <= '~')) && TurnId != Guid.Empty && RootTurnId != Guid.Empty &&
        ResponseId is { Length: > 0 and <= 512 } && ResponseId.All(c => c is >= '!' and <= '~') &&
        OutputSha256 is { Length: 64 } && OutputSha256.All(Uri.IsHexDigit);

    /// <summary>Stable result delivery identity. Repeated inspection of one completed child turn
    /// yields the same ID across process restarts. Different turns never intentionally reuse it.</summary>
    public static Guid DeliveryId(Guid childThreadId, Guid turnId)
    {
        if (childThreadId == Guid.Empty || turnId == Guid.Empty)
            throw new ArgumentException("Child and completed turn identities must be nonempty.");
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(
            "codex:agent-result:v1:" + childThreadId.ToString("N") + turnId.ToString("N")));
        // RFC 9562 UUID version 8: the domain-separated digest supplies the remaining bits.
        hash[6] = (byte)((hash[6] & 0x0f) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    /// <summary>Derive the immutable result from the original completed journal. Do not use
    /// commentary from earlier requests, a caller-supplied text, or a speculative tool result.
    /// Unsupported legacy/direct-tool completions are refused rather than fabricating an answer.</summary>
    public static CodexAgentMail FromCompletedTurn(Guid childThreadId, CodexStoredTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        if (turn.Status != "completed" || turn.CompletedAt is null)
            throw new InvalidOperationException("Agent result requires an observed completed turn.");
        var receipt = turn.Dispatches.LastOrDefault(item => item.Kind == "inference");
        if (receipt is not { State: "succeeded", InferenceCompletion: { } completion } ||
            !new CodexAgentCompletedResult(turn.Id, turn.RootTurnId, completion.ResponseId, completion.OutputSha256).IsValid ||
            completion.OutputStart < 0 || completion.OutputCount < 0 ||
            completion.OutputStart > turn.Output.Length - completion.OutputCount)
            throw new InvalidOperationException("Agent result requires an exact validated final response.");
        // Existing recovery logic verifies the original prefix, response digest and persisted output.
        if (CodexInferenceRecovery.RecoverOutput(turn).Length != turn.Output.Length)
            throw new InvalidDataException("Completed agent output is not fully durable.");
        var output = turn.Output.Skip(completion.OutputStart).Take(completion.OutputCount).ToArray();
        if (turn.DirectToolCallId is { } id)
        {
            var end = completion.OutputStart + completion.OutputCount;
            var tail = turn.Output.AsSpan(end);
            var dispatch = turn.Dispatches.SkipWhile(item => item != receipt).SingleOrDefault(item =>
                item.Kind == "tool" && item.CallId == id);
            var actual = turn.Output.Skip(end).Where(item => CodexRealtimeProtocol.Text(item, "type") is
                "function_call_output" or "custom_tool_call_output" && CodexRealtimeProtocol.Text(item, "call_id") == id).ToArray();
            if (!output.Any(item => CodexRealtimeProtocol.Text(item, "type") is "function_call" or "custom_tool_call" &&
                    CodexRealtimeProtocol.Text(item, "call_id") == id) ||
                dispatch is not { State: "succeeded", Result: { } stored } ||
                !CodexThreadStore.SameHistory([stored], actual))
                throw new InvalidDataException("Missing direct tool evidence.");
            var answer = CodexRealtimeProtocol.Text(tail[^1], "role") == "assistant"
                ? CodexRealtimeProtocol.Text(tail[^1], "content") ?? throw new InvalidDataException("Missing direct narration.")
                : string.Empty;
            return new CodexAgentMail(DeliveryId(childThreadId, turn.Id), childThreadId, CodexAgentMailMode.Result, answer)
            {
                CompletedResult = new(turn.Id, turn.RootTurnId, completion.ResponseId, completion.OutputSha256)
                    { DirectToolCallId = id },
            };
        }
        if (output.Any(item => CodexRealtimeProtocol.Text(item, "type") is "function_call" or "custom_tool_call"))
            throw new InvalidOperationException("Tool-only terminal result requires separate durable result evidence.");
        var text = string.Concat(output.Where(item => CodexRealtimeProtocol.Text(item, "type") == "message" &&
                CodexRealtimeProtocol.Text(item, "role") == "assistant")
            .SelectMany(item => item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                ? content.EnumerateArray().Where(part => CodexRealtimeProtocol.Text(part, "type") == "output_text")
                    .Select(part => CodexRealtimeProtocol.Text(part, "text") ?? string.Empty)
                : Enumerable.Empty<string>()));
        return new CodexAgentMail(DeliveryId(childThreadId, turn.Id), childThreadId, CodexAgentMailMode.Result, text)
        {
            CompletedResult = new(turn.Id, turn.RootTurnId, completion.ResponseId, completion.OutputSha256),
        };
    }

    /// <summary>Compare a proposed bound result against the original completed child turn.
    /// A host adapter uses this check inside its own atomic recipient mailbox transaction.</summary>
    public static bool Matches(CodexAgentMail mail, CodexStoredTurn turn)
        => mail.CompletedResult is not null && FromCompletedTurn(mail.SenderThreadId, turn) == mail;
}

/// <summary>A host can throw this from an agent callback to explicitly certify a public stop.
/// Ordinary exceptions remain private and do not authorize a notification.</summary>
public sealed class CodexAgentStoppedException : Exception
{
    /// <summary>Validated public outcome.</summary>
    public CodexAgentStop Stop { get; }

    /// <summary>Attest a host-observed stop without copying exception text into the journal.</summary>
    public CodexAgentStoppedException(CodexAgentStop stop) : base("Named agent stopped.")
    {
        ArgumentNullException.ThrowIfNull(stop);
        if (!stop.Valid) throw new ArgumentException("Invalid agent stop evidence.", nameof(stop));
        Stop = stop;
    }
}

/// <summary>Host-observed reason a named agent stopped.</summary>
public enum CodexAgentStopKind
{
    /// <summary>Public execution failure.</summary>
    Failed = 1,
    /// <summary>Repeated Guardian denials.</summary>
    GuardianDenied,
    /// <summary>Cancellation without parent notification.</summary>
    Interrupted,
    /// <summary>Explicit agent shutdown.</summary>
    Shutdown,
}

/// <summary>Execution-owner evidence. The diagnostic must be safe to share with the parent model.</summary>
public sealed record CodexAgentStop(CodexAgentStopKind Kind, string? PublicDiagnostic = null)
{
    internal string Status => Kind is CodexAgentStopKind.Failed or CodexAgentStopKind.GuardianDenied ? "failed" : "interrupted";
    internal bool Valid => Kind switch
    {
        CodexAgentStopKind.Failed or CodexAgentStopKind.GuardianDenied =>
            PublicDiagnostic is { Length: <= 16384 } && !string.IsNullOrWhiteSpace(PublicDiagnostic) &&
            !PublicDiagnostic.Contains('\0') && Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(PublicDiagnostic)) == PublicDiagnostic,
        CodexAgentStopKind.Shutdown or CodexAgentStopKind.Interrupted => PublicDiagnostic is null,
        _ => false,
    };

    /// <summary>Reconstruct a queue-only notice. An ordinary interruption produces no mail.</summary>
    public static CodexAgentMail? FromStoppedTurn(Guid child, CodexStoredTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        if (turn.CompletedAt is null || turn.AgentStop is not { Valid: true } stop || stop.Status != turn.Status ||
            turn.DirectToolCallId is not null || turn.RootTurnId == Guid.Empty)
            throw new InvalidOperationException("No verified agent stop.");
        if (stop.Kind == CodexAgentStopKind.Interrupted) return null;
        var detail = CodexThreadRpc.TruncateContext(stop.PublicDiagnostic ?? string.Empty, 900);
        var text = stop.Kind switch
        {
            CodexAgentStopKind.Failed => "Agent errored: " + detail + "\n\nThis agent's turn failed. If you still need this agent, use the available collaboration tools to give it another task.",
            CodexAgentStopKind.GuardianDenied => "Agent interrupted by Guardian: " + detail + "\n\nTell the user this agent stopped after repeated Guardian denials. Do not resume this agent or retry its blocked work until the user explicitly confirms that it should continue.",
            CodexAgentStopKind.Shutdown => "Agent shut down.",
            _ => throw new InvalidOperationException("Unknown agent stop."),
        };
        return new CodexAgentMail(CodexAgentCompletedResult.DeliveryId(child, turn.Id), child,
            CodexAgentMailMode.Result, text) { StopResult = new(turn.Id, turn.RootTurnId, stop.Kind) };
    }
}

/// <summary>Identifies the original non-success terminal turn for transactional mailbox verification.</summary>
public sealed record CodexAgentStopResult(Guid TurnId, Guid RootTurnId, CodexAgentStopKind Kind);
