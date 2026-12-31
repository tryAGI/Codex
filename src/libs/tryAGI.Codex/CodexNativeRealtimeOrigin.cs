using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Input contributing to a particular native model step. Never grants authorization.</summary>
public enum CodexNativeInputKind
{
    /// <summary>No accepted input, mixed input or an unverified source.</summary>
    Ambiguous,
    /// <summary>Only ordinary user submissions have been accepted.</summary>
    Typed,
    /// <summary>Accepted handoffs from a single host-attested existing media call.</summary>
    Voice,
}

/// <summary>Transient local tool provenance. The media identity is never part of a model
/// request, serialized tool arguments, the MCP wire contract or durable replay.</summary>
public sealed class CodexNativeRealtimeOrigin
{
    private CodexNativeRealtimeOrigin(CodexNativeInputKind kind, string? mediaCallId = null)
        => (Kind, MediaCallId) = (kind, mediaCallId);

    /// <summary>The source at model request capture time.</summary>
    public CodexNativeInputKind Kind { get; }

    /// <summary>Host-private media call identity, only when confirmed. Do not log or forward.</summary>
    [JsonIgnore]
    public string? MediaCallId { get; }

    internal static CodexNativeRealtimeOrigin Unknown { get; } = new(CodexNativeInputKind.Ambiguous);
    internal static CodexNativeRealtimeOrigin Typed { get; } = new(CodexNativeInputKind.Typed);
    internal static CodexNativeRealtimeOrigin Attested(string? id) =>
        id is { Length: > 0 and <= 256 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? new(CodexNativeInputKind.Voice, id) : Unknown;

    /// <inheritdoc/>
    public override string ToString() => Kind.ToString();
}

// Mirrors core/src/session/input_origin.rs. A transcript can constrain the source
// but only an accepted input from the same source can confirm it.
internal sealed class CodexTurnInputOrigin
{
    private CodexNativeRealtimeOrigin? source;
    private bool accepted;

    internal void Record(CodexNativeRealtimeOrigin next, bool transcript = false)
    {
        if (source is not null && (source.Kind != next.Kind || source.MediaCallId != next.MediaCallId))
        {
            source = CodexNativeRealtimeOrigin.Unknown;
            accepted = true;
            return;
        }
        source = next;
        accepted |= !transcript;
    }

    internal CodexNativeRealtimeOrigin ForTools => accepted && source is not null
        ? source : CodexNativeRealtimeOrigin.Unknown;
}
