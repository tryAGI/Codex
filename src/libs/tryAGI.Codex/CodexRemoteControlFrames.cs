using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>One logical remote-control event. The message must still pass the authorized RPC dispatcher.</summary>
public sealed record CodexRemoteClientFrame(string Type, string ClientId, string? StreamId,
    ulong? SeqId, string? Cursor, JsonElement? Message, int? SegmentId, int? SegmentCount,
    int? MessageSizeBytes, byte[]? MessageChunkBase64)
{
    /// <inheritdoc/>
    public override string ToString() => "Remote client frame [redacted]";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(CodexRemoteClientFrame))]
internal partial class RemoteFramesJson : JsonSerializerContext { }

/// <summary>One ordered reader and one serialized writer per enrolled server. Retain across
/// transport reconnects only under the same identity and authorization. Never replay an RPC.</summary>
public sealed class CodexRemoteControlFrames
{
    private const int WireLimit = 150 * 1024;
    private const int Target = 100 * 1024;
    private const int MaxMessage = 100 * 1024 * 1024;
    private const int MaxStreams = 4096;
    private sealed class Assembly(string stream, ulong sequence, int count, int size)
    {
        internal readonly string Stream = stream;
        internal readonly ulong Sequence = sequence;
        internal readonly int Count = count;
        internal readonly int Size = size;
        internal readonly ArrayBufferWriter<byte> Data = new();
        internal int Next;
        internal long Order;
    }

    private readonly Dictionary<string, Assembly> partials = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, string), ulong> delivered = [];
    private long order;
    private int buffered;
    private CodexRemoteClientFrame? awaiting;

    /// <summary>Last acknowledged delivery, suitable for the subscribe header of this same server.</summary>
    public string? Cursor { get; private set; }

    private static void Id(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(char.IsControl))
            throw new JsonException("Invalid remote control identifier.");
    }

    private static void Message(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a JSON-RPC object.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!fields.Add(property.Name)) throw new JsonException("Duplicate JSON-RPC field.");
        var method = value.TryGetProperty("method", out var name);
        var result = fields.Contains("result");
        var error = fields.Contains("error");
        if (method ? name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString()) || result || error
            : !fields.Contains("id") || result == error)
            throw new JsonException("Invalid JSON-RPC message.");
    }

    private void Remove(string client)
    {
        if (partials.Remove(client, out var state)) buffered -= state.Data.WrittenCount;
    }

    /// <summary>Consumes a single complete WebSocket text frame. Null indicates an incomplete,
    /// stale or out-of-order message. Invalid envelopes raise JsonException before dispatch.</summary>
    public CodexRemoteClientFrame? Receive(ReadOnlySpan<byte> frame)
    {
        if (awaiting is not null) throw new InvalidOperationException("Previous remote delivery is unsettled.");
        if (frame.Length > WireLimit) throw new JsonException("Oversize remote frame.");
        using var doc = JsonDocument.Parse(frame.ToArray());
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Expected remote envelope.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in doc.RootElement.EnumerateObject())
            if (!fields.Add(property.Name)) throw new JsonException("Duplicate remote envelope field.");
        var item = doc.RootElement.Deserialize(RemoteFramesJson.Default.CodexRemoteClientFrame)
            ?? throw new JsonException("Missing remote frame.");
        Id(item.ClientId);
        if (item.StreamId is { } stream) Id(stream);
        if (item.Cursor is { } cursor) Id(cursor);
        switch (item.Type)
        {
            case "client_message":
                Message(item.Message ?? throw new JsonException("Missing RPC message."));
                item = item with { SegmentCount = null, SegmentId = null, MessageSizeBytes = null, MessageChunkBase64 = null };
                break;
            case "client_message_chunk":
                var joined = Join(item);
                if (joined is null) return null;
                item = joined;
                break;
            case "ack" when item.SegmentId is null or >= 0 and < 1024:
            case "ping":
            case "client_closed":
                item = item with { Message = null, MessageChunkBase64 = null };
                break;
            default: throw new JsonException("Unsupported remote event.");
        }
        awaiting = item;
        return item;
    }

    private CodexRemoteClientFrame? Join(CodexRemoteClientFrame item)
    {
        var client = item.ClientId;
        if (item.StreamId is not { } stream || item.SeqId is not { } sequence ||
            item.SegmentId is not { } index) return null;
        if (delivered.TryGetValue((client, stream), out var last))
        {
            if (sequence <= last) return null;
        }
        else if (delivered.Count >= MaxStreams) throw new InvalidOperationException("Remote stream capacity exhausted.");
        if (partials.TryGetValue(client, out var state) && state.Stream == stream &&
            (sequence < state.Sequence || sequence == state.Sequence && index < state.Next)) return null;
        if (item.SegmentCount is not { } count || count is < 1 or > 1024 || index < 0 || index >= count ||
            item.MessageSizeBytes is not { } size || size is < 1 or > MaxMessage ||
            item.MessageChunkBase64 is not { Length: > 0 } bytes)
        {
            if (state?.Stream == stream) Remove(client);
            return null;
        }
        if (state is null || state.Stream != stream)
        {
            Remove(client);
            if (index != 0) return null;
            if (partials.Count >= 128) Remove(partials.MinBy(pair => pair.Value.Order).Key);
            partials[client] = state = new(stream, sequence, count, size);
        }
        if (sequence != state.Sequence || count != state.Count || size != state.Size || state.Next != index ||
            bytes.Length > size - state.Data.WrittenCount || bytes.Length > MaxMessage - buffered)
        {
            Remove(client);
            return null;
        }
        state.Data.Write(bytes);
        buffered += bytes.Length;
        state.Order = ++order;
        if (++state.Next < count) return null;
        Remove(client);
        if (state.Data.WrittenCount != size) return null;
        using var document = JsonDocument.Parse(state.Data.WrittenMemory);
        Message(document.RootElement);
        return item with { Type = "client_message", Message = document.RootElement.Clone(), MessageChunkBase64 = null };
    }

    /// <summary>Advance only after the owner accepted this exact event. A delivery of unknown
    /// outcome intentionally leaves the reader fenced pending host reconciliation.</summary>
    public void Delivered(CodexRemoteClientFrame item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!ReferenceEquals(awaiting, item)) throw new InvalidOperationException("Uncorrelated remote delivery.");
        if (item.Type == "client_message" && item.SegmentCount.HasValue && item.StreamId is { } stream &&
            item.SeqId is { } seq) delivered[(item.ClientId, stream)] = seq;
        if (item.Type == "client_closed")
        {
            if (item.StreamId is { } closed)
            {
                delivered.Remove((item.ClientId, closed));
                if (partials.TryGetValue(item.ClientId, out var state) && state.Stream == closed) Remove(item.ClientId);
            }
            else
            {
                Remove(item.ClientId);
                foreach (var key in delivered.Keys.Where(key => key.Item1 == item.ClientId).ToArray()) delivered.Remove(key);
            }
        }
        Cursor = item.Cursor ?? Cursor;
        awaiting = null;
    }

    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Encode a response, notification or server request using the Rust segment limits.
    /// Every segment of a message shares its stream sequence number.</summary>
    public static IReadOnlyList<byte[]> Encode(string client, string stream, ulong sequence, JsonElement message)
    {
        Id(client);
        Id(stream);
        Message(message);
        var raw = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(raw, Options)) message.WriteTo(writer);
        var size = raw.WrittenCount;
        if (size > MaxMessage) throw new JsonException("Oversize remote message.");
        byte[] Write(int index, int count, int width)
        {
            var data = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(data, Options))
            {
                writer.WriteStartObject();
                writer.WriteString("type", count == 1 ? "server_message" : "server_message_chunk");
                if (count == 1)
                {
                    writer.WritePropertyName("message");
                    writer.WriteRawValue(raw.WrittenSpan, skipInputValidation: true);
                }
                else
                {
                    writer.WriteNumber("segment_id", index);
                    writer.WriteNumber("segment_count", count);
                    writer.WriteNumber("message_size_bytes", size);
                    var start = index * width;
                    writer.WriteBase64String("message_chunk_base64", raw.WrittenSpan.Slice(start, Math.Min(width, size - start)));
                }
                writer.WriteString("client_id", client);
                writer.WriteString("stream_id", stream);
                writer.WriteNumber("seq_id", sequence);
                writer.WriteEndObject();
            }
            return data.WrittenSpan.ToArray();
        }
        if (size <= WireLimit && Write(0, 1, size) is { Length: <= WireLimit } single) return [single];
        for (var count = Math.Max(2, (size + Target - 1) / Target); count <= 1024; count++)
        {
            var width = (size + count - 1) / count;
            var actual = (size + width - 1) / width;
            var longest = Write(actual - 2, actual, width);
            var last = Write(actual - 1, actual, width);
            if (longest.Length > WireLimit || last.Length > WireLimit) continue;
            var chunks = new byte[actual][];
            for (var i = 0; i < actual - 2; i++) chunks[i] = Write(i, actual, width);
            chunks[^2] = longest;
            chunks[^1] = last;
            return chunks;
        }
        throw new JsonException("Remote message cannot fit the transport limits.");
    }
}
