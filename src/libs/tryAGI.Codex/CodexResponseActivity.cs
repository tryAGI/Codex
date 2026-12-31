using System.Diagnostics;

namespace tryAGI.Codex;

/// <summary>Opt-in, metadata-only bridge for the native observeDiagnostics callback.
/// Uses the exact host-owned Activity, never ambient state. Does not create an exporter.
/// Use a dedicated activity and stop it only after its observers have drained.</summary>
public sealed class CodexResponseActivity
{
    private readonly Activity activity;
    private readonly Func<bool> consent;
    private readonly int limit;
    private readonly object gate = new();
    private readonly Dictionary<Guid, int> requestOrdinals = new();
    private int emitted;
    private long dropped;

    /// <summary>Consent must report current authorization to record metadata in this trace.</summary>
    public CodexResponseActivity(Activity activity, Func<bool> consent, int maximumEvents = 128)
    {
        this.activity = activity ?? throw new ArgumentNullException(nameof(activity));
        this.consent = consent ?? throw new ArgumentNullException(nameof(consent));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumEvents, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumEvents, 4096);
        limit = maximumEvents;
    }

    /// <summary>Number of authorized events omitted because the local limit was reached.</summary>
    public long Dropped => Interlocked.Read(ref dropped);

    /// <summary>Attach only allowlisted phase names and numeric values to the selected trace.</summary>
    public void Observe(CodexResponseDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        if (!activity.IsAllDataRequested || activity.IsStopped ||
            !double.IsFinite(diagnostic.ElapsedMilliseconds) || diagnostic.ElapsedMilliseconds < 0) return;
        var phase = SafePhase(diagnostic.Phase, out var reason, out var after);
        if (phase is null) return;
        lock (gate)
        {
            try
            {
                if (!consent()) return;
            }
            catch (Exception)
            {
                // A consent lookup failure suppresses telemetry, never the model operation.
                return;
            }
            if (activity.IsStopped) return;
            if (emitted >= limit)
            {
                Interlocked.Increment(ref dropped);
                return;
            }
            var tags = new ActivityTagsCollection { ["codex.elapsed_ms"] = diagnostic.ElapsedMilliseconds };
            void Count(string name, long? value)
            {
                if (value is >= 0) tags[name] = value.Value;
            }
            // Distinguish simultaneous runs with the same request number without
            // exporting a bearer-adjacent upstream ID or the accounting identity.
            if (Guid.TryParseExact(diagnostic.RequestId, "N", out var request) && request != Guid.Empty)
            {
                if (!requestOrdinals.TryGetValue(request, out var ordinal))
                {
                    ordinal = requestOrdinals.Count + 1;
                    requestOrdinals.Add(request, ordinal);
                }
                tags["codex.request_ordinal"] = ordinal;
            }
            if (reason is not null) tags["codex.failure_category"] = reason;
            if (after is not null) tags["codex.last_phase"] = after;
            if (phase is "transport.connected" or "transport.reused")
                tags["codex.connection_reused"] = phase == "transport.reused";
            if (phase is "tool.started" or "tool.completed" or "tool.failed" or "tool.cancelled")
            {
                if (diagnostic.ToolDurationMilliseconds is { } duration && double.IsFinite(duration) && duration >= 0)
                    tags["codex.tool_duration_ms"] = duration;
                if (diagnostic.ParallelDispatch is { } parallel) tags["codex.parallel_dispatch"] = parallel;
                Count("codex.argument_characters", diagnostic.ArgumentCharacters);
            }
            Count("codex.request_number", diagnostic.RequestNumber);
            Count("codex.input_items", diagnostic.InputItems);
            Count("codex.tool_count", diagnostic.ToolCount);
            Count("codex.request_bytes", diagnostic.RequestBytes);
            Count("gen_ai.usage.input_tokens", diagnostic.InputTokens);
            Count("gen_ai.usage.output_tokens", diagnostic.OutputTokens);
            Count("gen_ai.usage.cache_read.input_tokens", diagnostic.CachedInputTokens);
            Count("gen_ai.usage.reasoning.output_tokens", diagnostic.ReasoningTokens);
            activity.AddEvent(new ActivityEvent("codex." + phase, tags: tags));
            emitted++;
        }
    }

    private static string? Milestone(string phase) => phase switch
    {
        "request.prepared" or "request.started" or "request.body_ready" or
        "response.first_text" or "response.first_output" or "response.created" or "response.headers" or
        "response.stream_ended" or "response.completed" or "response.failed" or "response.incomplete" or
        "response.buffering" or "response.released" or "response.function_item_completed" or
        "response.quota_headers" or "transport.connected" or "transport.reused" or
        "transport.first_frame" or "transport.opening" or "transport.sent" or "transport.websocket" or
        "transport.websocket_cancelled" or "transport.websocket_fallback_sse" or "transport.websocket_prewarm" or
        "tool.started" or "tool.completed" or "tool.failed" or "tool.cancelled" or
        "usage.persisted" or "usage.persisted_after_interrupt" or "usage.reserved" => phase,
        _ => null,
    };

    private static string? SafePhase(string? raw, out string? reason, out string? after)
    {
        reason = after = null;
        if (raw is not { Length: > 0 and <= 128 }) return null;
        if (Milestone(raw) is { } known) return known;
        if (raw.StartsWith("response.protocol_rejected.", StringComparison.Ordinal))
            return "response.protocol_rejected";
        var boundary = raw.IndexOf(".after.", StringComparison.Ordinal);
        if (boundary > 0)
        {
            var cause = raw[..boundary];
            if (cause is not ("request.timeout" or "request.caller_cancelled" or "request.interrupted"))
                return null;
            after = Milestone(raw[(boundary + ".after.".Length)..]);
            return cause;
        }
        var split = raw.LastIndexOf('.');
        if (split <= 0) return null;
        var phase = raw[..split];
        if (phase is not ("response.failed" or "response.incomplete" or "error")) return null;
        reason = raw[(split + 1)..] switch
        {
            "rate_limit_exceeded" => "rate_limit_exceeded",
            "server_error" => "server_error",
            "context_length_exceeded" => "context_length_exceeded",
            "max_output_tokens" => "max_output_tokens",
            "content_filter" => "content_filter",
            "insufficient_quota" => "insufficient_quota",
            "invalid_request_error" => "invalid_request_error",
            _ => "unclassified",
        };
        return phase;
    }
}
