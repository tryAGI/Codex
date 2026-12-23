using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Server measurements for one response. Independent of network and playback latency.</summary>
public sealed record CodexEngineTiming(double? FirstTokenMs, double? GenerationMs, CodexPreVisibleTiming? PreVisible);

/// <summary>Version-one inference measurements up to the stated visibility boundary.</summary>
public sealed record CodexPreVisibleTiming(bool Complete, string Boundary, uint EngineCalls, double? FirstTokenMs, double? SamplingMs);

/// <summary>Provider buffering state. A model suggestion never initiates a retry.</summary>
public sealed record CodexSafetyBuffering(bool Active, IReadOnlyList<string> UseCases, IReadOnlyList<string> Reasons, string? RetryModel)
{
    internal const string Header = "x-codex-safety-buffering-faster-model";

    internal static CodexSafetyBuffering? Read(string type, JsonElement payload, string? fallback)
    {
        if (!payload.TryGetProperty("safety_buffering", out var data) || data.ValueKind == JsonValueKind.Null)
        {
            if (type != "response.metadata" || !payload.TryGetProperty("metadata", out data)) return null;
            switch (CodexRealtimeProtocol.Text(data, "type"))
            {
                case "safety_buffering_released": return new(false, [], [], null);
                case "safety_buffering": break;
                default: return null;
            }
        }
        if (data.ValueKind != JsonValueKind.Object || Strings(data, "use_cases") is not { } uses ||
            Strings(data, "reasons") is not { } reasons) return null;
        if (data.TryGetProperty("retry_model", out var model))
        {
            if (model.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) return null;
            fallback = model.GetString();
        }
        return new(true, uses, reasons, fallback);
    }

    private static string[]? Strings(JsonElement data, string key)
    {
        if (!data.TryGetProperty(key, out var array) || array.ValueKind != JsonValueKind.Array) return null;
        var result = new string[array.GetArrayLength()];
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text) return null;
            result[index++] = text;
        }
        return result;
    }
}

// One tracker per WebSocket request, including when reusing an established connection.
internal sealed class CodexEngineTimingTracker
{
    private int responses, paths, boundaries;
    private string? pathId, boundaryId;
    private double firstToken, generation;
    private CodexPreVisibleTiming? preVisible;

    internal void Observe(string type, JsonElement payload)
    {
        if (type == "response.created") responses++;
        if (type != "responsesapi.websocket_timing" || !payload.TryGetProperty("timing_metrics", out var metrics) ||
            CodexRealtimeProtocol.Text(metrics, "response_id") is not { Length: > 0 and <= 512 } id) return;

        if (metrics.TryGetProperty("critical_path", out var path) && CodexRealtimeProtocol.Text(path, "scope") == "response" &&
            path.TryGetProperty("num_engine_calls", out var calls) && calls.ValueKind == JsonValueKind.Number &&
            calls.TryGetUInt32(out var count) && count == 1 &&
            Duration(path, "engine_iapi_total_ms") is { } total &&
            Duration(path, "sampling_and_stream_total_ms") is { } sampling && sampling <= total)
        {
            paths++;
            pathId = id;
            firstToken = total - sampling;
            generation = sampling;
        }
        if (metrics.TryGetProperty("pre_visible_inference", out var pre) && ParseBoundary(pre) is { } valid)
        {
            boundaries++;
            boundaryId = id;
            preVisible = valid;
        }
    }

    internal CodexEngineTiming? Match(string? id)
    {
        var completed = paths == 1 && responses == 1 && pathId == id;
        var pre = boundaries == 1 && boundaryId == id ? preVisible : null;
        return !completed && pre is null ? null : new(completed ? firstToken : null, completed ? generation : null, pre);
    }

    private static double? Duration(JsonElement data, string key) =>
        data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && number is >= 0 and < 1.8446744073709552e22 ? number : null;

    private static CodexPreVisibleTiming? ParseBoundary(JsonElement data)
    {
        var boundary = CodexRealtimeProtocol.Text(data, "boundary");
        if (boundary is not ("first_output_text_or_refusal" or "response_end") ||
            !data.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetUInt32(out var v) || v != 1 ||
            !data.TryGetProperty("complete", out var complete) || complete.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !(data.TryGetProperty("numEngineCalls", out var calls) || data.TryGetProperty("num_engine_calls", out calls)) ||
            calls.ValueKind != JsonValueKind.Number || !calls.TryGetUInt32(out var count)) return null;
        var first = Duration(data, "engineServiceTtftMs") ?? Duration(data, "engine_service_ttft_ms");
        var sampling = Duration(data, "engineServiceSamplingMs") ?? Duration(data, "engine_service_sampling_ms");
        if (complete.GetBoolean() && (count == 0 || first is null || sampling is null)) return null;
        return new(complete.GetBoolean(), boundary, count, first, sampling);
    }
}
