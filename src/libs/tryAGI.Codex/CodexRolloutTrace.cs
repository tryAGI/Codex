using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Thread-local identity of a wire item or a distinct compaction marker.</summary>
public readonly record struct CodexTraceItemKey(string ThreadId, int Generation, string Id, bool IsMarker = false)
{
    /// <inheritdoc/>
    public override string ToString() => nameof(CodexTraceItemKey);
}

/// <summary>Ordered context on each side of a compaction, excluding configuration updates.</summary>
public sealed record CodexTraceCompaction(CodexTraceItemKey Marker, ulong Sequence,
    IReadOnlyList<CodexTraceItemKey> Input, IReadOnlyList<CodexTraceItemKey> Replacement)
{
    /// <inheritdoc/>
    public override string ToString() => nameof(CodexTraceCompaction);
}

/// <summary>Local provenance for an identified item. No prompt, result body or harness annotations are retained.</summary>
/// <param name="ThreadId">Owning thread, including for inherited prefill.</param>
/// <param name="Generation">Zero initially, incremented at each installed compaction.</param>
/// <param name="ItemId">Original history identity.</param>
/// <param name="FirstSeen">Sequence of the first history observation.</param>
/// <param name="AcceptedAt">Explicit acceptance sequence, if observed.</param>
/// <param name="InferenceId">Local sampling attempt, absent for inherited prefill and replacements.</param>
/// <param name="ToolCallId">Source tool identified at acceptance.</param>
/// <param name="ReplacementFor">Compaction which installed this item.</param>
public sealed record CodexTraceHistoryItem(string ThreadId, int Generation, string ItemId, ulong FirstSeen,
    ulong? AcceptedAt, string? InferenceId, string? ToolCallId, string? ReplacementFor)
{
    /// <summary>Identity scoped to the receiving thread and history generation.</summary>
    public CodexTraceItemKey Key => new(ThreadId, Generation, ItemId);
    /// <summary>Wall time paired with the earliest acceptance sequence, even when clocks regress.</summary>
    public long? AcceptedAtUnixMs { get; init; }
    /// <summary>Turn on the first acceptance event, if present.</summary>
    public string? AcceptedTurnId { get; init; }
    /// <inheritdoc/>
    public override string ToString() => nameof(CodexTraceHistoryItem);
}

/// <summary>One inference attempt, including discarded and incomplete attempts.</summary>
/// <param name="ThreadId">Originating thread.</param>
/// <param name="Generation">History generation at dispatch.</param>
/// <param name="Diagnostic">Identifiers and timing for the attempt.</param>
/// <param name="OutputIds">Identified outputs, independent of history acceptance.</param>
public sealed record CodexTraceInference(string ThreadId, int Generation,
    CodexResponseDiagnostic Diagnostic, IReadOnlyList<string> OutputIds)
{
    /// <summary>Turn identity at dispatch, if recorded.</summary>
    public string? TurnId { get; init; }
    /// <summary>Identified prefill in request order, including inherited items.</summary>
    public IReadOnlyList<string> InputIds { get; init; } = [];
    /// <summary>Ordered prefill identities scoped to this attempt.</summary>
    public IReadOnlyList<CodexTraceItemKey> InputKeys { get; internal init; } = [];
    /// <summary>Sampled identities, including discarded results, in the original dispatch generation.</summary>
    public IReadOnlyList<CodexTraceItemKey> OutputKeys { get; internal init; } = [];
    /// <summary>True if a turn boundary closed this attempt before transport completion.</summary>
    public bool ClosedByTurn { get; init; }
    /// <inheritdoc/>
    public override string ToString() => nameof(CodexTraceInference);
}

/// <summary>Metadata index over decoded Rust v3 rollout bundles. No file access, callbacks or external effects.</summary>
public sealed class CodexRolloutTrace
{
    private sealed record Acceptance(ulong Sequence, long Time, string? Turn, string? Tool);
    private Dictionary<(string Thread, string Item), JsonElement> Metadata { get; init; } = new();

    private Dictionary<CodexTraceItemKey, JsonElement> ToolOutputs { get; init; } = new();

    /// <summary>Read a locally retained tool output. Prefill takes precedence over the untrimmed receipt.
    /// Disabled by default. The private value is never part of serialized trace diagnostics.</summary>
    public bool TryGetToolOutput(CodexTraceItemKey key, out JsonElement output) =>
        ToolOutputs.TryGetValue(key, out output);

    /// <summary>Read the first local passthrough annotation. Never included in serialized diagnostics.</summary>
    public bool TryGetAcceptanceMetadata(string threadId, string itemId, out JsonElement value) =>
        Metadata.TryGetValue((threadId, itemId), out value);

    /// <summary>Installed checkpoints in event order.</summary>
    public IReadOnlyList<CodexTraceCompaction> Compactions { get; private init; } = [];
    /// <summary>History keys and compaction markers with injected results placed at their first request position.</summary>
    public IReadOnlyList<CodexTraceItemKey> Conversation { get; private init; } = [];
    private sealed record Start(string Thread, int Generation, long Time, ulong Sequence);

    private CodexRolloutTrace() { }

    /// <summary>Identified history observations in first-seen order, across all generations.</summary>
    public IReadOnlyList<CodexTraceHistoryItem> History { get; private init; } = [];
    /// <summary>Attempts in dispatch order.</summary>
    public IReadOnlyList<CodexTraceInference> Attempts { get; private init; } = [];
    /// <summary>True only when the final recording marker was observed.</summary>
    public bool RecordingCompleted { get; private init; }
    /// <summary>Number of non-configuration observations without a stable history ID.</summary>
    public int UnidentifiedItems { get; private init; }

    /// <summary>
    /// Indexes a local manifest, ordered JSONL events and already reconstructed payloads keyed by raw_payload_id.
    /// Requires complete referenced bodies. Anonymous items are counted and never matched by text.
    /// This is a read-only projection, not authorization to replay tools.
    /// </summary>
    public static CodexRolloutTrace Read(JsonElement manifest, IEnumerable<JsonElement> events,
        IReadOnlyDictionary<string, JsonElement> payloads) => Read(manifest, events, payloads, false);

    /// <summary>Index decoded local payloads, optionally retaining private acceptance metadata for local inspection.</summary>
    public static CodexRolloutTrace Read(JsonElement manifest, IEnumerable<JsonElement> events,
        IReadOnlyDictionary<string, JsonElement> payloads, bool retainAcceptanceMetadata) =>
        Read(manifest, events, payloads, retainAcceptanceMetadata, false);

    /// <summary>Index authorized local data with independent opt-ins for private annotations and tool outputs.</summary>
    public static CodexRolloutTrace Read(JsonElement manifest, IEnumerable<JsonElement> events,
        IReadOnlyDictionary<string, JsonElement> payloads, bool retainAcceptanceMetadata, bool retainToolOutputs)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(payloads);
        var bodies = new Dictionary<string, JsonElement>(payloads, StringComparer.Ordinal);
        return ReadCore(manifest, events, reference =>
            bodies.TryGetValue(Id(reference, "raw_payload_id"), out var body) ? body : throw Invalid(), retainAcceptanceMetadata, retainToolOutputs);
    }

    /// <summary>
    /// Reads sealed numbered .zst streams from an authorized local bundle. The caller owns the streams.
    /// The byte ceiling applies independently to compressed, decoded and cumulatively expanded payloads.
    /// </summary>
    public static Task<CodexRolloutTrace> ReadBundleAsync(JsonElement manifest, IEnumerable<JsonElement> events,
        IReadOnlyDictionary<long, Stream> shards, CodexRolloutZstandard codec, int maximumBytes,
        CancellationToken cancellationToken = default) =>
        ReadBundleAsync(manifest, events, shards, codec, maximumBytes, false, false, cancellationToken);

    /// <summary>Decode a local bundle with explicit retention choices. Byte budgets apply before retention.</summary>
    public static async Task<CodexRolloutTrace> ReadBundleAsync(JsonElement manifest, IEnumerable<JsonElement> events,
        IReadOnlyDictionary<long, Stream> shards, CodexRolloutZstandard codec, int maximumBytes,
        bool retainAcceptanceMetadata, bool retainToolOutputs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shards);
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 1);
        ValidateManifest(manifest);
        var records = new Dictionary<(long, string), ReadOnlyMemory<byte>>();
        long encoded = maximumBytes, decoded = maximumBytes;
        foreach (var (number, stream) in shards)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Check(number >= 0 && encoded > 0 && decoded > 0);
            using var buffer = new MemoryStream();
            var receipt = await codec.DecodeAsync(stream, buffer, encoded, decoded, cancellationToken).ConfigureAwait(false);
            encoded -= receipt.EncodedBytes;
            decoded -= receipt.LogicalBytes;
            IndexShard(number, buffer.GetBuffer().AsMemory(0, (int)buffer.Length), records);
        }
        var budget = maximumBytes;
        return ReadCore(manifest, events, reference =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var output = new MemoryStream();
            Expand(reference, records, output, ref budget);
            using var document = JsonDocument.Parse(output.GetBuffer().AsMemory(0, (int)output.Length));
            return document.RootElement.Clone();
        }, retainAcceptanceMetadata, retainToolOutputs);
    }

    internal static void IndexShard(long number, ReadOnlyMemory<byte> bytes,
        Dictionary<(long, string), ReadOnlyMemory<byte>> records)
    {
        var utf8 = new UTF8Encoding(false, true);
        while (!bytes.IsEmpty)
        {
            Check(bytes.Length >= 10 && records.Count < 1_000_000);
            var length = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Span);
            var size = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Span[2..]);
            bytes = bytes[10..];
            Check(length is > 0 and <= 4096 && length <= bytes.Length && size <= (ulong)(bytes.Length - length));
            var id = utf8.GetString(bytes.Span[..length]);
            bytes = bytes[length..];
            Check(records.TryAdd((number, id), bytes[..(int)size]));
            bytes = bytes[(int)size..];
        }
    }

    internal static void Expand(JsonElement reference, Dictionary<(long, string), ReadOnlyMemory<byte>> records,
        Stream output, ref int budget)
    {
        if (!records.TryGetValue((Number(reference, "shard"), Id(reference, "raw_payload_id")), out var bytes))
            throw Invalid();
        if (!reference.TryGetProperty("parts", out var parts) || parts.GetArrayLength() == 0)
        {
            Check(bytes.Length <= budget);
            budget -= bytes.Length;
            output.Write(bytes.Span);
            return;
        }
        using var layout = JsonDocument.Parse(bytes);
        var fragments = layout.RootElement;
        Check(fragments.ValueKind == JsonValueKind.Array && fragments.GetArrayLength() == parts.GetArrayLength() + 1);
        var index = 0;
        var children = parts.EnumerateArray();
        foreach (var fragment in fragments.EnumerateArray())
        {
            if (index++ > 0)
            {
                Check(children.MoveNext());
                Expand(children.Current, records, output, ref budget);
            }
            Check(fragment.ValueKind == JsonValueKind.String);
            var value = fragment.GetString() ?? throw Invalid();
            var count = Encoding.UTF8.GetByteCount(value);
            Check(count <= budget);
            budget -= count;
            output.Write(Encoding.UTF8.GetBytes(value));
        }
    }

    private static void ValidateManifest(JsonElement manifest)
    {
        Check(Number(manifest, "schema_version") == 3);
        _ = Number(manifest, "started_at_unix_ms");
        _ = Id(manifest, "rollout_id");
        _ = Id(manifest, "root_thread_id");
        _ = Id(manifest, "trace_id");
        Check(Id(manifest, "raw_event_log") == "trace.jsonl" && Id(manifest, "payloads_dir") == "payloads");
    }

    private static CodexRolloutTrace ReadCore(JsonElement manifest, IEnumerable<JsonElement> events,
        Func<JsonElement, JsonElement> resolve, bool retainAcceptanceMetadata, bool retainToolOutputs)
    {
        ValidateManifest(manifest);
        var rollout = Id(manifest, "rollout_id");
        var root = Id(manifest, "root_thread_id");
        var trace = Id(manifest, "trace_id");
        var generations = new Dictionary<string, int>(StringComparer.Ordinal);
        var starts = new Dictionary<string, Start>(StringComparer.Ordinal);
        var attempts = new Dictionary<string, CodexTraceInference>(StringComparer.Ordinal);
        var turns = new Dictionary<string, string>(StringComparer.Ordinal);
        var pending = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var ended = new HashSet<string>(StringComparer.Ordinal);
        var terminal = new HashSet<string>(StringComparer.Ordinal);
        var history = new Dictionary<CodexTraceItemKey, CodexTraceHistoryItem>();
        var order = new List<CodexTraceItemKey>();
        var toolOutputs = new Dictionary<CodexTraceItemKey, JsonElement>();
        var awaitingPrefill = new Dictionary<CodexTraceItemKey, int>();
        var moved = new HashSet<int>();
        var relocated = new HashSet<int>();
        var outputs = new Dictionary<CodexTraceItemKey, string?>();
        var first = new Dictionary<(string Thread, string Id), Acceptance>();
        var annotations = new Dictionary<(string Thread, string Item), JsonElement>();
        var compactions = new List<CodexTraceCompaction>();
        var checkpoints = new HashSet<string>(StringComparer.Ordinal);
        ulong sequence = 0;
        var completed = false;
        var unidentified = 0;
        var remaining = 1_000_000;

        JsonElement Body(JsonElement payload, string name)
        {
            var reference = Field(payload, name);
            Check(IsComplete(reference));
            return resolve(reference);
        }

        CodexTraceItemKey Observe(string thread, int generation, string id, string? replacement = null)
        {
            var key = new CodexTraceItemKey(thread, generation, id);
            if (history.TryAdd(key, new(thread, generation, id, sequence, null, null, null, replacement)))
                order.Add(key);
            return key;
        }

        void Snapshot(CodexTraceItemKey key, JsonElement item, bool receipt)
        {
            if (!retainToolOutputs || !item.TryGetProperty("output", out var value) ||
                (receipt && toolOutputs.ContainsKey(key))) return;
            // Detach just the output, even when the caller passed a cloned document containing other items.
            using var isolated = JsonDocument.Parse(value.GetRawText());
            toolOutputs[key] = isolated.RootElement.Clone();
        }

        IEnumerable<string> ItemIds(JsonElement array, Dictionary<int, string>? stripped = null,
            string? inputThread = null, int generation = 0)
        {
            Check(array.ValueKind == JsonValueKind.Array);
            var index = 0;
            foreach (var item in array.EnumerateArray())
            {
                Check(--remaining >= 0);
                var type = Id(item, "type");
                var id = Optional(item, "id");
                if (stripped is not null && stripped.Remove(index, out var restored))
                {
                    Check(type is "function_call_output" or "custom_tool_call_output" && (id is null || id == restored));
                    id = restored;
                }
                index++;
                if (type == "configuration_update") continue;
                if (id is null) unidentified++;
                else
                {
                    if (inputThread is not null && type is ("function_call_output" or "custom_tool_call_output"))
                    {
                        var key = new CodexTraceItemKey(inputThread, generation, id);
                        Snapshot(key, item, receipt: false);
                        if (awaitingPrefill.Remove(key, out var position))
                        {
                            moved.Add(position);
                            relocated.Add(order.Count);
                            order.Add(key);
                        }
                    }
                    yield return id;
                }
            }
            Check(stripped is null || stripped.Count == 0);
        }

        foreach (var entry in events)
        {
            Check(!completed && ++sequence <= 1_000_000 && Number(entry, "schema_version") == 3 &&
                Number(entry, "seq") == (long)sequence && Id(entry, "rollout_id") == rollout);
            var time = Number(entry, "wall_time_unix_ms");
            var payload = Field(entry, "payload");
            var kind = Id(payload, "type");
            var context = Optional(entry, "thread_id");
            Check((sequence == 1) == (kind == "rollout_started"));
            switch (kind)
            {
                case "rollout_started":
                    Check(Id(payload, "trace_id") == trace && Id(payload, "root_thread_id") == root);
                    break;
                case "recording_completed":
                    completed = true;
                    break;
                case "codex_turn_started":
                {
                    var turn = Id(payload, "codex_turn_id");
                    var thread = Id(payload, "thread_id");
                    Check((context is null || context == thread) && turns.TryAdd(turn, thread));
                    pending.Add(turn, new(StringComparer.Ordinal));
                    break;
                }
                case "codex_turn_ended":
                {
                    var turn = Id(payload, "codex_turn_id");
                    Check(turns.TryGetValue(turn, out var thread) && (context is null || context == thread));
                    var phase = Id(payload, "status") switch
                    {
                        "running" => null,
                        "completed" or "cancelled" => "inference_cancelled",
                        "failed" => "inference_failed",
                        "aborted" => "inference_aborted",
                        _ => throw Invalid(),
                    };
                    if (phase is null) break;
                    Check(ended.Add(turn));
                    foreach (var key in pending[turn])
                    {
                        var attempt = attempts[key];
                        attempts[key] = attempt with
                        {
                            ClosedByTurn = true,
                            Diagnostic = attempt.Diagnostic with
                            {
                                Phase = phase,
                                ElapsedMilliseconds = Math.Max(0, (double)time - starts[key].Time),
                            },
                        };
                    }
                    pending.Remove(turn);
                    break;
                }
                case "history_item_accepted":
                {
                    var thread = context ?? throw Invalid();
                    var id = Id(payload, "item_id");
                    var generation = generations.GetValueOrDefault(thread);
                    var key = new CodexTraceItemKey(thread, generation, id);
                    foreach (var field in new[] { "agent_message_payload", "tool_output_payload" })
                    {
                        if (!payload.TryGetProperty(field, out var receipt) || receipt.ValueKind == JsonValueKind.Null) continue;
                        if (field == "tool_output_payload" && !history.ContainsKey(key) && !first.ContainsKey((thread, id)))
                            awaitingPrefill.Add(key, order.Count);
                        if (IsComplete(receipt))
                        {
                            var body = Body(payload, field);
                            Check(Id(body, "id") == id);
                            if (field == "tool_output_payload")
                            {
                                if (Optional(body, "type") is "function_call_output" or "custom_tool_call_output")
                                    Snapshot(key, body, receipt: true);
                            }
                        }
                        break;
                    }
                    var turn = Optional(entry, "codex_turn_id");
                    if (turn is not null) Check(turns.TryGetValue(turn, out var owner) && owner == thread);
                    var source = Optional(payload, "source_tool_call_id");
                    var identity = (thread, id);
                    if (retainAcceptanceMetadata && payload.TryGetProperty("internal_chat_message_metadata_passthrough", out var annotation) &&
                        annotation.ValueKind != JsonValueKind.Null && !annotations.ContainsKey(identity))
                        annotations.Add(identity, annotation.Clone());
                    if (first.TryAdd(identity, new(sequence, time, turn, source)))
                        Observe(thread, generations.GetValueOrDefault(thread), id);
                    else
                        Check(first[identity].Tool == source);
                    break;
                }
                case "compaction_installed":
                {
                    var thread = context ?? throw Invalid();
                    var checkpoint = Id(payload, "compaction_id");
                    Check(checkpoints.Add(checkpoint));
                    var generation = generations.GetValueOrDefault(thread);
                    var body = Body(payload, "checkpoint_payload");
                    var before = ItemIds(Field(body, "input_history"), inputThread: thread, generation: generation)
                        .Select(id => Observe(thread, generation, id)).ToArray();
                    var marker = new CodexTraceItemKey(thread, generation, checkpoint, IsMarker: true);
                    order.Add(marker);
                    var next = generation + 1;
                    generations[thread] = next;
                    var after = ItemIds(Field(body, "replacement_history"), inputThread: thread, generation: next)
                        .Select(id => Observe(thread, next, id, checkpoint)).ToArray();
                    compactions.Add(new(marker, sequence, Array.AsReadOnly(before), Array.AsReadOnly(after)));
                    break;
                }
                case "inference_started":
                {
                    var thread = Id(payload, "thread_id");
                    Check(context is null || context == thread);
                    var generation = generations.GetValueOrDefault(thread);
                    var call = Id(payload, "inference_call_id");
                    Check(starts.TryAdd(call, new(thread, generation, time, sequence)));
                    var turn = Optional(payload, "codex_turn_id");
                    if (turn is not null)
                    {
                        Check(turns.TryGetValue(turn, out var owner) && owner == thread && !ended.Contains(turn));
                        Check(Optional(entry, "codex_turn_id") is not { } envelopeTurn || envelopeTurn == turn);
                        pending[turn].Add(call);
                    }
                    var warm = payload.TryGetProperty("warmup_context_payload", out var warmup) &&
                        warmup.ValueKind != JsonValueKind.Null;
                    var request = Body(payload, warm ? "warmup_context_payload" : "request_payload");
                    var stripped = new Dictionary<int, string>();
                    if (payload.TryGetProperty("stripped_tool_output_ids", out var pairs))
                    {
                        Check(pairs.ValueKind == JsonValueKind.Array);
                        foreach (var pair in pairs.EnumerateArray())
                        {
                            Check(pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2 &&
                                pair[0].ValueKind == JsonValueKind.Number && pair[0].TryGetInt32(out var index) &&
                                index >= 0 && stripped.TryAdd(index, Text(pair[1])));
                        }
                    }
                    var input = Field(request, "input");
                    var keys = ItemIds(input, stripped, thread, generation)
                        .Select(id => Observe(thread, generation, id)).ToArray();
                    var inputs = keys.Select(key => key.Id).ToArray();
                    attempts.Add(call, new(thread, generation, new(kind, call, 0) { InputItems = input.GetArrayLength() }, [])
                    {
                        TurnId = turn,
                        InputIds = Array.AsReadOnly(inputs),
                        InputKeys = Array.AsReadOnly(keys),
                    });
                    break;
                }
                case "inference_completed":
                case "inference_cancelled":
                case "inference_failed":
                {
                    var call = Id(payload, "inference_call_id");
                    if (!starts.TryGetValue(call, out var start)) throw Invalid();
                    var attempt = attempts[call];
                    Check((context is null || context == start.Thread) && terminal.Add(call));
                    if (attempt.TurnId is { } turn && pending.TryGetValue(turn, out var active)) active.Remove(call);
                    var field = kind == "inference_completed" ? "response_payload" : "partial_response_payload";
                    var ids = new List<string>();
                    var keys = new List<CodexTraceItemKey>();
                    if (kind == "inference_completed" ||
                        (payload.TryGetProperty(field, out var partial) && partial.ValueKind != JsonValueKind.Null))
                    {
                        foreach (var id in ItemIds(Field(Body(payload, field), "output_items")))
                        {
                            ids.Add(id);
                            var key = new CodexTraceItemKey(start.Thread, start.Generation, id);
                            keys.Add(key);
                            if (!outputs.TryAdd(key, call)) outputs[key] = null;
                        }
                    }
                    attempts[call] = attempt with
                    {
                        OutputIds = ids.AsReadOnly(),
                        OutputKeys = keys.AsReadOnly(),
                        Diagnostic = attempt.Diagnostic with
                        {
                            Phase = attempt.ClosedByTurn ? attempt.Diagnostic.Phase : kind,
                            ElapsedMilliseconds = attempt.ClosedByTurn
                                ? attempt.Diagnostic.ElapsedMilliseconds : Math.Max(0, (double)time - start.Time),
                            ResponseId = Optional(payload, "response_id"),
                            UpstreamRequestId = Optional(payload, "upstream_request_id"),
                        },
                    };
                    break;
                }
            }
        }
        Check(sequence > 0);
        var items = order.Where((key, index) => !key.IsMarker && !relocated.Contains(index)).Select(key =>
        {
            var item = history[key];
            if (first.TryGetValue((key.ThreadId, key.Id), out var receipt))
                item = item with
                {
                    AcceptedAt = receipt.Sequence, AcceptedAtUnixMs = receipt.Time,
                    AcceptedTurnId = receipt.Turn, ToolCallId = receipt.Tool,
                };
            return item.ReplacementFor is null && outputs.TryGetValue(key, out var call) &&
                call is not null && starts[call].Sequence < item.FirstSeen
                ? item with { InferenceId = call } : item;
        }).ToArray();
        return new()
        {
            Metadata = annotations,
            ToolOutputs = toolOutputs,
            Conversation = Array.AsReadOnly(order.Where((_, index) => !moved.Contains(index)).ToArray()),
            Compactions = compactions.AsReadOnly(),
            History = Array.AsReadOnly(items),
            Attempts = Array.AsReadOnly(starts.OrderBy(p => p.Value.Sequence).Select(p => attempts[p.Key]).ToArray()),
            RecordingCompleted = completed,
            UnidentifiedItems = unidentified,
        };
    }

    private static bool IsComplete(JsonElement reference)
    {
        Check(reference.ValueKind == JsonValueKind.Object);
        if (reference.TryGetProperty("capture", out var capture))
        {
            var status = Id(capture, "status");
            if (status is "truncated" or "omitted") return false;
            Check(status == "complete");
        }
        if (!reference.TryGetProperty("parts", out var parts)) return true;
        Check(parts.ValueKind == JsonValueKind.Array);
        foreach (var part in parts.EnumerateArray())
            if (!IsComplete(part)) return false;
        return true;
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : throw Invalid();

    private static long Number(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var n) ? n : throw Invalid();

    private static string? Optional(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? Text(value) : null;

    private static string Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 4096 } id ? id : throw Invalid();

    private static string Id(JsonElement obj, string key) => Text(Field(obj, key));

    private static void Check(bool condition)
    {
        if (!condition) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Invalid or incomplete Rust rollout trace data.");
}
