using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

internal sealed record RemotePong(string Type, string Status, string ClientId, string StreamId, ulong SeqId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RemotePong))]
internal partial class RemotePongJson : JsonSerializerContext { }

/// <summary>Bounded server delivery window for one authorized remote enrollment. The caller
/// serializes writes, including reconnect replay, and discards the window on grant loss.</summary>
public sealed class CodexRemoteControlOutbox
{
    private sealed record Packet(ulong Sequence, int Index, byte[] Bytes);
    private sealed class StreamState
    {
        internal ulong Next = 1;
        internal readonly Queue<Packet> Pending = new();
    }

    private readonly Lock gate = new();
    private readonly Dictionary<(string Client, string Stream), StreamState> streams = [];
    private readonly int capacity;
    private readonly long byteLimit;
    private int used;
    private long bytes;

    /// <summary>Limits include unacknowledged wire frames across all clients.</summary>
    public CodexRemoteControlOutbox(int maximumFrames = 4096, long maximumBytes = 160L * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFrames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        capacity = maximumFrames;
        byteLimit = maximumBytes;
    }

    /// <summary>Admit all segments or none. A null return means backpressure before any write.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>>? Enqueue(string client, string stream, JsonElement message)
        => Add(client, stream, sequence => CodexRemoteControlFrames.Encode(client, stream, sequence, message));

    /// <summary>Respond to a client-level ping using the same sequence space as server messages.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>>? Pong(string client, string stream, bool active)
        => Add(client, stream, sequence => [JsonSerializer.SerializeToUtf8Bytes(
            new RemotePong("pong", active ? "active" : "unknown", client, stream, sequence),
            RemotePongJson.Default.RemotePong)]);

    private IReadOnlyList<ReadOnlyMemory<byte>>? Add(string client, string stream,
        Func<ulong, IReadOnlyList<byte[]>> encode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        if (client.Length > 4096 || stream.Length > 4096 || client.Any(char.IsControl) || stream.Any(char.IsControl))
            throw new JsonException("Invalid remote address.");
        lock (gate)
        {
            if (used >= capacity || bytes >= byteLimit) return null;
            if (!streams.TryGetValue((client, stream), out var state))
            {
                if (streams.Count >= 4096) return null;
                state = new();
            }
            if (state.Next == ulong.MaxValue) throw new InvalidOperationException("Remote sequence exhausted.");
            var packets = encode(state.Next);
            var size = packets.Sum(packet => packet.LongLength);
            if (packets.Count > capacity - used || size > byteLimit - bytes) return null;
            var result = new ReadOnlyMemory<byte>[packets.Count];
            streams[(client, stream)] = state;
            for (var i = 0; i < packets.Count; i++)
            {
                state.Pending.Enqueue(new(state.Next, i, packets[i]));
                result[i] = packets[i];
            }
            used += packets.Count;
            bytes += size;
            state.Next++;
            return result;
        }
    }

    /// <summary>Apply a backend cumulative cursor only to its own client and stream.</summary>
    public void Acknowledge(CodexRemoteClientFrame ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        if (ack.Type != "ack" || ack.SegmentId is < 0 or >= 1024) throw new JsonException("Invalid acknowledgement.");
        if (ack.StreamId is not { } stream || ack.SeqId is not { } sequence) return;
        lock (gate)
        {
            if (!streams.TryGetValue((ack.ClientId, stream), out var state)) return;
            if (sequence >= state.Next) throw new JsonException("Remote acknowledgement exceeds published sequence.");
            while (state.Pending.TryPeek(out var packet) &&
                (packet.Sequence < sequence || packet.Sequence == sequence && packet.Index <= (ack.SegmentId ?? int.MaxValue)))
            {
                used--;
                bytes -= state.Pending.Dequeue().Bytes.Length;
            }
        }
    }

    /// <summary>Take an ordered snapshot for reconnect. Recheck authorization before each write.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> Pending(string client, string stream)
    {
        lock (gate)
            return streams.TryGetValue((client, stream), out var state)
                ? state.Pending.Select(packet => (ReadOnlyMemory<byte>)packet.Bytes).ToArray() : [];
    }

    /// <summary>Current streams with unacknowledged data, including partially sent responses.</summary>
    public IReadOnlyList<(string Client, string Stream)> PendingStreams()
    {
        lock (gate) return streams.Where(pair => pair.Value.Pending.Count != 0).Select(pair => pair.Key).ToArray();
    }

    /// <summary>Retire a closed stream or all streams for a revoked client.</summary>
    public void Retire(string client, string? stream = null)
    {
        lock (gate)
        {
            foreach (var key in streams.Keys.Where(key => key.Client == client &&
                (stream is null || key.Stream == stream)).ToArray())
            {
                var state = streams[key];
                used -= state.Pending.Count;
                bytes -= state.Pending.Sum(packet => packet.Bytes.LongLength);
                streams.Remove(key);
            }
        }
    }
}
