using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

// App Server wire models. Open string labels and extension fields preserve new server variants.
// Variant-specific required fields are checked on both read and write.

/// <summary>App Server <c>ThreadRealtimeStartParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeStartParams(
    [property: JsonRequired] string OutputModality,
    [property: JsonRequired] string ThreadId,
    bool? BackendReasoningStatus = null,
    bool? ClientManagedHandoffs = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? CodexResponseHandoffChannelPrefixes = null,
    string? CodexResponseHandoffMode = null,
    string? CodexResponseItemPrefix = null,
    bool? CodexResponsesAsItems = null,
    bool? DelegationAckFiller = null,
    bool? FlushTranscriptTailOnSessionEnd = null,
    bool? IncludeStartupContext = null,
    IReadOnlyList<CodexAppServerThreadRealtimeInitialItem>? InitialItems = null,
    string? Model = null,
    string? Prompt = null,
    string? RealtimeEndInstructions = null,
    string? RealtimeSessionId = null,
    string? RealtimeStartInstructions = null,
    CodexAppServerThreadRealtimeStartTransport? Transport = null,
    string? Version = null,
    string? VoiceSessionId = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeStartParams [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeStartResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeStartResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeStartResponse [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeAppendAudioParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeAppendAudioParams(
    [property: JsonRequired] CodexAppServerThreadRealtimeAudioChunk Audio,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeAppendAudioParams [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeAppendAudioResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeAppendAudioResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeAppendAudioResponse [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeAppendTextParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeAppendTextParams(
    [property: JsonRequired] string Text,
    [property: JsonRequired] string ThreadId,
    string? Role = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeAppendTextParams [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeAppendTextResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeAppendTextResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeAppendTextResponse [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeAppendSpeechParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeAppendSpeechParams(
    [property: JsonRequired] string Text,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeAppendSpeechParams [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeAppendSpeechResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeAppendSpeechResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeAppendSpeechResponse [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeStopParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeStopParams(
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeStopParams [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeStopResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeStopResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeStopResponse [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeListParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeListParams(
    [property: JsonRequired] string ThreadId,
    ulong? AfterPosition = null,
    string? Cursor = null,
    string? EventId = null,
    long? FromObservedAtMs = null,
    uint? Limit = null,
    string? Order = null,
    ulong? RequiredThroughPosition = null,
    string? SessionId = null,
    ulong? SnapshotEnd = null,
    long? ToObservedAtMs = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeListParams [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeListResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeListResponse(
    [property: JsonRequired] string Coverage,
    [property: JsonRequired] IReadOnlyList<CodexAppServerThreadRealtimeEntry> Data,
    [property: JsonRequired] ulong ProjectedThroughItemIndex,
    [property: JsonRequired] ulong SnapshotEnd,
    string? NextCursor = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeListResponse [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeListVoicesParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeListVoicesParams : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeListVoicesParams [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeListVoicesResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeListVoicesResponse(
    [property: JsonRequired] CodexAppServerRealtimeVoicesList Voices) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeListVoicesResponse [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeStartedNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeStartedNotification(
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string Version,
    string? RealtimeSessionId = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeStartedNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeItemAddedNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeItemAddedNotification(
    [property: JsonRequired] JsonElement Item,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeItemAddedNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeItemStartedNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeItemStartedNotification(
    [property: JsonRequired] CodexAppServerThreadRealtimeItem Item,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeItemStartedNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeItemTranscriptDeltaNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeItemTranscriptDeltaNotification(
    [property: JsonRequired] string Delta,
    [property: JsonRequired] string ItemId,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeItemTranscriptDeltaNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeItemCompletedNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeItemCompletedNotification(
    [property: JsonRequired] CodexAppServerThreadRealtimeItem Item,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeItemCompletedNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeTranscriptDeltaNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeTranscriptDeltaNotification(
    [property: JsonRequired] string Delta,
    [property: JsonRequired] string Role,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeTranscriptDeltaNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeTranscriptDoneNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeTranscriptDoneNotification(
    [property: JsonRequired] string Role,
    [property: JsonRequired] string Text,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeTranscriptDoneNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeOutputAudioDeltaNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeOutputAudioDeltaNotification(
    [property: JsonRequired] CodexAppServerThreadRealtimeAudioChunk Audio,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeOutputAudioDeltaNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeSdpNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeSdpNotification(
    [property: JsonRequired] string Sdp,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeSdpNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeErrorNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeErrorNotification(
    [property: JsonRequired] string Message,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeErrorNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeClosedNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeClosedNotification(
    [property: JsonRequired] string ThreadId,
    string? Reason = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeClosedNotification [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeAudioChunk</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeAudioChunk(
    [property: JsonRequired] string Data,
    [property: JsonRequired] ushort NumChannels,
    [property: JsonRequired] uint SampleRate,
    string? ItemId = null,
    uint? SamplesPerChannel = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeAudioChunk [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeInitialItem</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeInitialItem(
    [property: JsonRequired] string Role,
    [property: JsonRequired] string Text) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeInitialItem [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeStartTransport</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeStartTransport(
    [property: JsonRequired] string Type,
    string? Sdp = null,
    string? CallId = null) : CodexAppServerPayload, IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        var invalid = Type switch
        {
            null or "" => true,
            "websocket" => Sdp is not null || CallId is not null,
            "webrtc" => string.IsNullOrWhiteSpace(Sdp) || CallId is not null,
            "existingCall" => string.IsNullOrWhiteSpace(CallId) || Sdp is not null,
            _ => false,
        };
        if (invalid) throw new JsonException("Invalid ThreadRealtimeStartTransport variant.");
    }

    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeStartTransport [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeEntry</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeEntry(
    [property: JsonRequired] CodexAppServerThreadRealtimeItem Item,
    [property: JsonRequired] ulong Position) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeEntry [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeItem</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeItem(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string RealtimeSessionId,
    [property: JsonRequired] string Type,
    long? ObservedAtMs = null,
    CodexAppServerThreadRealtimeFrameChannels? Channels = null,
    string? Role = null,
    string? Text = null,
    [property: JsonPropertyName("item_id")] string? ItemId = null,
    CodexAppServerThreadRealtimeBemItemPresentation? Presentation = null,
    [property: JsonPropertyName("turn_id")] string? TurnId = null,
    string? Outcome = null,
    [property: JsonPropertyName("handoff_id")] string? HandoffId = null,
    string? Input = null,
    [property: JsonPropertyName("input_item_id")] string? InputItemId = null,
    string? Mode = null,
    [property: JsonPropertyName("source_event_ids")] IReadOnlyList<string>? SourceEventIds = null,
    string? Reason = null) : CodexAppServerPayload, IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        var invalid = Type switch
        {
            null or "" => true,
            "frame" => Channels is null,
            "transcriptSegment" => Role is null || Text is null,
            "bemItemPromoted" => ItemId is null || Presentation is null || TurnId is null,
            "realtimeSessionClosed" => Outcome is null,
            "turnInputAccepted" => HandoffId is null || Input is null || InputItemId is null || Mode is null || SourceEventIds is null || TurnId is null,
            "sessionInputSaved" => Input is null || InputItemId is null || Reason is null || SourceEventIds is null,
            _ => false,
        };
        if (invalid) throw new JsonException("Invalid ThreadRealtimeItem variant.");
    }

    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeItem [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeFrameChannels</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeFrameChannels(
    [property: JsonRequired, JsonPropertyName("voice_transcript")] CodexAppServerThreadRealtimeVoiceTranscript VoiceTranscript) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeFrameChannels [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeVoiceTranscript</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeVoiceTranscript(
    [property: JsonRequired] string Role,
    [property: JsonRequired] string Text) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeVoiceTranscript [redacted]";
}

/// <summary>App Server <c>ThreadRealtimeBemItemPresentation</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerThreadRealtimeBemItemPresentation(
    [property: JsonRequired] string Type,
    uint? Index = null) : CodexAppServerPayload, IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        var invalid = Type switch
        {
            null or "" => true,
            "inlineVisualization" => Index is null,
            _ => false,
        };
        if (invalid) throw new JsonException("Invalid ThreadRealtimeBemItemPresentation variant.");
    }

    /// <inheritdoc />
    public override string ToString() => "CodexAppServerThreadRealtimeBemItemPresentation [redacted]";
}

/// <summary>App Server <c>RealtimeVoicesList</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerRealtimeVoicesList(
    [property: JsonRequired] string DefaultV1,
    [property: JsonRequired] string DefaultV2,
    [property: JsonRequired] IReadOnlyList<string> V1,
    [property: JsonRequired] IReadOnlyList<string> V2,
    IReadOnlyList<string>? V3 = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerRealtimeVoicesList [redacted]";
}

public static partial class CodexAppServerMethods
{
    /// <summary><c>thread/realtime/start</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerThreadRealtimeStartParams, CodexAppServerThreadRealtimeStartResponse> ThreadRealtimeStart { get; } =
        new("thread/realtime/start", CodexAppServerJson.Default.CodexAppServerThreadRealtimeStartParams,
            CodexAppServerJson.Default.CodexAppServerThreadRealtimeStartResponse);

    /// <summary><c>thread/realtime/appendAudio</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerThreadRealtimeAppendAudioParams, CodexAppServerThreadRealtimeAppendAudioResponse> ThreadRealtimeAppendAudio { get; } =
        new("thread/realtime/appendAudio", CodexAppServerJson.Default.CodexAppServerThreadRealtimeAppendAudioParams,
            CodexAppServerJson.Default.CodexAppServerThreadRealtimeAppendAudioResponse);

    /// <summary><c>thread/realtime/appendText</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerThreadRealtimeAppendTextParams, CodexAppServerThreadRealtimeAppendTextResponse> ThreadRealtimeAppendText { get; } =
        new("thread/realtime/appendText", CodexAppServerJson.Default.CodexAppServerThreadRealtimeAppendTextParams,
            CodexAppServerJson.Default.CodexAppServerThreadRealtimeAppendTextResponse);

    /// <summary><c>thread/realtime/appendSpeech</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerThreadRealtimeAppendSpeechParams, CodexAppServerThreadRealtimeAppendSpeechResponse> ThreadRealtimeAppendSpeech { get; } =
        new("thread/realtime/appendSpeech", CodexAppServerJson.Default.CodexAppServerThreadRealtimeAppendSpeechParams,
            CodexAppServerJson.Default.CodexAppServerThreadRealtimeAppendSpeechResponse);

    /// <summary><c>thread/realtime/stop</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerThreadRealtimeStopParams, CodexAppServerThreadRealtimeStopResponse> ThreadRealtimeStop { get; } =
        new("thread/realtime/stop", CodexAppServerJson.Default.CodexAppServerThreadRealtimeStopParams,
            CodexAppServerJson.Default.CodexAppServerThreadRealtimeStopResponse);

    /// <summary><c>thread/realtime/list</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerThreadRealtimeListParams, CodexAppServerThreadRealtimeListResponse> ThreadRealtimeList { get; } =
        new("thread/realtime/list", CodexAppServerJson.Default.CodexAppServerThreadRealtimeListParams,
            CodexAppServerJson.Default.CodexAppServerThreadRealtimeListResponse);

    /// <summary><c>thread/realtime/listVoices</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerThreadRealtimeListVoicesParams, CodexAppServerThreadRealtimeListVoicesResponse> ThreadRealtimeListVoices { get; } =
        new("thread/realtime/listVoices", CodexAppServerJson.Default.CodexAppServerThreadRealtimeListVoicesParams,
            CodexAppServerJson.Default.CodexAppServerThreadRealtimeListVoicesResponse);
}

public static partial class CodexAppServerNotifications
{
    /// <summary><c>thread/realtime/started</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeStartedNotification> ThreadRealtimeStarted { get; } =
        new("thread/realtime/started", CodexAppServerJson.Default.CodexAppServerThreadRealtimeStartedNotification);

    /// <summary><c>thread/realtime/itemAdded</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeItemAddedNotification> ThreadRealtimeItemAdded { get; } =
        new("thread/realtime/itemAdded", CodexAppServerJson.Default.CodexAppServerThreadRealtimeItemAddedNotification);

    /// <summary><c>thread/realtime/item/started</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeItemStartedNotification> ThreadRealtimeItemStarted { get; } =
        new("thread/realtime/item/started", CodexAppServerJson.Default.CodexAppServerThreadRealtimeItemStartedNotification);

    /// <summary><c>thread/realtime/item/transcript/delta</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeItemTranscriptDeltaNotification> ThreadRealtimeItemTranscriptDelta { get; } =
        new("thread/realtime/item/transcript/delta", CodexAppServerJson.Default.CodexAppServerThreadRealtimeItemTranscriptDeltaNotification);

    /// <summary><c>thread/realtime/item/completed</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeItemCompletedNotification> ThreadRealtimeItemCompleted { get; } =
        new("thread/realtime/item/completed", CodexAppServerJson.Default.CodexAppServerThreadRealtimeItemCompletedNotification);

    /// <summary><c>thread/realtime/transcript/delta</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeTranscriptDeltaNotification> ThreadRealtimeTranscriptDelta { get; } =
        new("thread/realtime/transcript/delta", CodexAppServerJson.Default.CodexAppServerThreadRealtimeTranscriptDeltaNotification);

    /// <summary><c>thread/realtime/transcript/done</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeTranscriptDoneNotification> ThreadRealtimeTranscriptDone { get; } =
        new("thread/realtime/transcript/done", CodexAppServerJson.Default.CodexAppServerThreadRealtimeTranscriptDoneNotification);

    /// <summary><c>thread/realtime/outputAudio/delta</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeOutputAudioDeltaNotification> ThreadRealtimeOutputAudioDelta { get; } =
        new("thread/realtime/outputAudio/delta", CodexAppServerJson.Default.CodexAppServerThreadRealtimeOutputAudioDeltaNotification);

    /// <summary><c>thread/realtime/sdp</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeSdpNotification> ThreadRealtimeSdp { get; } =
        new("thread/realtime/sdp", CodexAppServerJson.Default.CodexAppServerThreadRealtimeSdpNotification);

    /// <summary><c>thread/realtime/error</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeErrorNotification> ThreadRealtimeError { get; } =
        new("thread/realtime/error", CodexAppServerJson.Default.CodexAppServerThreadRealtimeErrorNotification);

    /// <summary><c>thread/realtime/closed</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadRealtimeClosedNotification> ThreadRealtimeClosed { get; } =
        new("thread/realtime/closed", CodexAppServerJson.Default.CodexAppServerThreadRealtimeClosedNotification);
}
