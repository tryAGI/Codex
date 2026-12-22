using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Authoritative host availability snapshot for a single captured compaction prefix.
    /// Unknown availability is not evidence of absence; only positively confirmed unavailable IDs belong here.</summary>
public sealed class CodexCompactionAudioAvailability
{
    /// <summary>Creates an immutable, case-sensitive snapshot of unavailable file IDs.</summary>
    public CodexCompactionAudioAvailability(IEnumerable<string> unavailableFileIds)
    {
        ArgumentNullException.ThrowIfNull(unavailableFileIds);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in unavailableFileIds)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl))
                throw new ArgumentException("Invalid audio file ID.", nameof(unavailableFileIds));
            ids.Add(id);
            if (ids.Count > 32768) throw new ArgumentException("Too many unavailable file IDs.", nameof(unavailableFileIds));
        }
        UnavailableFileIds = ids.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>Host-confirmed unavailable file IDs; immutable for the lifetime of this snapshot.</summary>
    public IReadOnlySet<string> UnavailableFileIds { get; }

    private readonly FrozenDictionary<string, long>? fileSamples;
    private readonly FrozenDictionary<string, long>? inlineSamples;

    /// <summary>Enable Rust 0.179 combined audio budgeting for a captured OpenAI audio compaction request.</summary>
    /// <param name="unavailableFileIds">File references confirmed unavailable by the host.</param>
    /// <param name="fileDurations">Trusted durations by uploaded file ID. Unknown durations reserve twenty minutes.</param>
    /// <param name="inlineDurations">Trusted durations by exact audio URL. These keys stay in the host snapshot.</param>
    public CodexCompactionAudioAvailability(IEnumerable<string> unavailableFileIds,
        IReadOnlyDictionary<string, TimeSpan> fileDurations,
        IReadOnlyDictionary<string, TimeSpan>? inlineDurations = null) : this(unavailableFileIds)
    {
        ArgumentNullException.ThrowIfNull(fileDurations);
        fileSamples = Capture(fileDurations);
        inlineSamples = inlineDurations is null ? null : Capture(inlineDurations);
    }

    private static FrozenDictionary<string, long> Capture(IReadOnlyDictionary<string, TimeSpan> durations)
    {
        if (durations.Count > 32768) throw new ArgumentException("Too many audio durations.", nameof(durations));
        return durations.ToFrozenDictionary(pair => pair.Key, pair =>
            pair.Value <= TimeSpan.Zero ? 0L : (long)decimal.Ceiling(pair.Value.Ticks * 24000m / TimeSpan.TicksPerSecond),
            StringComparer.Ordinal);
    }

    internal long Samples(string? file, string? url)
    {
        var samples = file is not null ? fileSamples?.GetValueOrDefault(file) :
            url is not null ? inlineSamples?.GetValueOrDefault(url) : null;
        return samples is > 0 ? samples.Value : 1200L * 24000;
    }

    /// <summary>Project a remote compaction request and aligned metadata without modifying its original journal.</summary>
    public IReadOnlyList<CodexRetainedContextEntry> ProjectForCompaction(IReadOnlyList<CodexRetainedContextEntry> history)
    {
        var available = CodexRetainedContext.ProjectUnavailableFileAudio(history, UnavailableFileIds);
        return fileSamples is null ? available : CodexRetainedContext.TrimCompactionAudio(available, this);
    }

    internal IReadOnlyList<JsonElement> Project(IReadOnlyList<JsonElement> history) =>
        Array.AsReadOnly(ProjectForCompaction(history.Select(item => new CodexRetainedContextEntry(item)).ToArray())
            .Select(entry => entry.Item).ToArray());
}

/// <summary>A model-context checkpoint, not a replacement for the host's original journal.
/// Retain this result with its model identity and executed call IDs before using its projection.</summary>
public sealed record CodexCompactionResult(string Model, string ResponseId, JsonElement Item,
    JsonElement? Usage, IReadOnlyList<JsonElement> OriginalHistory, IReadOnlyList<string> ExecutedCallIds)
{
    /// <summary>Availability snapshot used to build the submitted compaction request.</summary>
    public CodexCompactionAudioAvailability? AudioAvailability { get; internal init; }

    /// <summary>Exact projected input before appending the request-only trigger.</summary>
    public IReadOnlyList<JsonElement> SubmittedHistory => AudioAvailability?.Project(OriginalHistory) ?? OriginalHistory;

    /// <summary>Compatibility overload for hosts selecting retained messages themselves. OriginalHistory remains intact.</summary>
    public IReadOnlyList<JsonElement> CreatePrompt(IReadOnlyList<JsonElement> retainedMessages)
    {
        if (retainedMessages.Any(item => item.ValueKind != JsonValueKind.Object ||
            CodexRealtimeProtocol.Text(item, "role") is not ("user" or "developer") ||
            CodexRealtimeProtocol.Text(item, "type") is not (null or "message")))
            throw new ArgumentException("Retain only user or explicitly client-authored developer messages.", nameof(retainedMessages));
        var projected = AudioAvailability?.Project(retainedMessages) ?? retainedMessages;
        return projected.Select(item => item.Clone()).Append(Item.Clone()).ToArray();
    }

    /// <summary>Build a retained context projection from original history and optional host metadata.</summary>
    public CodexRetainedContextSelection SelectRetainedContext(CodexRetainedContextOptions? options = null,
        IReadOnlyList<JsonElement?>? metadata = null)
    {
        if (metadata is not null && metadata.Count != OriginalHistory.Count)
            throw new ArgumentException("Metadata must correspond exactly to original history.", nameof(metadata));
        var entries = OriginalHistory.Select((item, index) =>
            new CodexRetainedContextEntry(item, metadata?[index])).ToArray();
        return CodexRetainedContext.Select(AudioAvailability is { } availability
            ? availability.ProjectForCompaction(entries)
            : entries, options);
    }
}

public sealed partial class CodexClient
{
    /// <summary>Rust remote compaction V2: ordinary Responses SSE with a trailing compaction_trigger.
    /// No tools execute, no automatic retry or history mutation occurs, and normal usage admission applies.
    /// Provider acceptance and installation/retention policy remain separate host gates.</summary>
    public async Task<CodexCompactionResult> CompactAsync(CodexResponseOptions settings,
        IReadOnlyList<JsonElement> history, CancellationToken cancellationToken = default,
        Action<CodexResponseDiagnostic>? observeDiagnostics = null,
        IReadOnlyCollection<string>? previouslyExecutedCallIds = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (history.Any(item => item.ValueKind != JsonValueKind.Object ||
            CodexRealtimeProtocol.Text(item, "type") == "compaction_trigger"))
            throw new ArgumentException("Compaction requires history objects without a request trigger.", nameof(history));
        var seen = CodexAgent.ExecutedIds(history, previouslyExecutedCallIds);
        var original = history.Select(item => item.Clone()).ToArray();
        using var trigger = JsonDocument.Parse("{\"type\":\"compaction_trigger\"}");
        var submitted = settings.CompactionAudioAvailability?.Project(original) ?? original;
        var input = submitted.Append(trigger.RootElement.Clone()).ToArray();
        IReadOnlyList<JsonElement>? items = null;
        JsonElement? terminal = null;
        // Rust retains the current model/tools/instructions, enables parallel tool calls,
        // and disables the ordinary final-answer schema for this request.
        var options = settings with
        {
            ParallelToolCalls = true, OutputSchema = null, RequestKind = "compaction", PrewarmWebSocket = false,
        };
        using var activity = ActivitySource.StartActivity("codex.responses.compact");
        await foreach (var response in StreamResponseAsync(options, input, cancellationToken, observeDiagnostics).ConfigureAwait(false))
        {
            if (response.Type == "response.completed")
            {
                terminal = response.Payload.GetProperty("response").Clone();
                items = response.CompletedOutput;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (terminal is not { } result || items is null ||
            string.IsNullOrWhiteSpace(CodexRealtimeProtocol.Text(result, "id")) ||
            CodexRealtimeProtocol.Text(result, "status") is not (null or "completed"))
            throw new CodexProtocolException("Compaction requires a completed response with an ID and validated output.");
        var checkpoints = items.Where(item => CodexRealtimeProtocol.Text(item, "type") is "compaction" or "compaction_summary").ToArray();
        if (checkpoints.Length != 1 || string.IsNullOrWhiteSpace(CodexRealtimeProtocol.Text(checkpoints[0], "encrypted_content")))
            throw new CodexProtocolException("Compaction requires exactly one nonempty encrypted compaction item.");
        // Rust accepts other output items but installs only the compaction checkpoint.
        // In particular an accompanying function call never reaches any executor.
        var checkpoint = checkpoints[0];
        if (CodexRealtimeProtocol.Text(checkpoint, "type") == "compaction_summary")
        {
            var canonical = (JsonNode.Parse(checkpoint.GetRawText()) ?? throw new InvalidDataException("Required data was null.")).AsObject();
            canonical["type"] = "compaction";
            using var parsed = JsonDocument.Parse(canonical.ToJsonString());
            checkpoint = parsed.RootElement.Clone();
        }
        return new(settings.Model, (CodexRealtimeProtocol.Text(result, "id") ?? throw new InvalidDataException("Required data was null.")), checkpoint.Clone(),
            result.TryGetProperty("usage", out var usage) ? usage.Clone() : null, original, seen.Order(StringComparer.Ordinal).ToArray())
        { AudioAvailability = settings.CompactionAudioAvailability };
    }
}
