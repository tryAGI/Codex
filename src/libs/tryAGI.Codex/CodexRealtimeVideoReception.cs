namespace tryAGI.Codex;

/// <summary>Remote observations for one sender SSRC. A receiver report covers RTP,
/// never successful decoding. Only independent receiver telemetry supplies frame counts.</summary>
public sealed class CodexRealtimeVideoReception(uint videoSource)
{
    private readonly Lock gate = new();
    private uint? highest;
    private int lost;
    private long sent;
    private long advanced;
    private long reports;
    private long discontinuities;
    private long? decoded;

    /// <summary>Consume an authenticated RTCP SR/RR report block parsed by the media peer.
    /// Ignore other SSRCs. A discontinuity starts a new baseline without inventing progress.</summary>
    public void ObserveReport(uint source, uint highestSequence, int cumulativeLost, long sentPackets)
    {
        if (source != videoSource) return;
        ArgumentOutOfRangeException.ThrowIfNegative(sentPackets);
        if (cumulativeLost is < -8388608 or > 8388607) throw new ArgumentOutOfRangeException(nameof(cumulativeLost));
        lock (gate)
        {
            if (sentPackets < sent) throw new ArgumentException("Sender count moved backward.", nameof(sentPackets));
            if (highest is { } prior)
            {
                var delta = unchecked(highestSequence - prior);
                if (delta > int.MaxValue) { discontinuities++; return; }
                if (delta > sentPackets - advanced)
                    discontinuities++;
                else
                    advanced += delta;
            }
            highest = highestSequence;
            sent = sentPackets;
            lost = cumulativeLost;
            reports++;
        }
    }

    /// <summary>Only feed a receiver-reported cumulative decoded frame count for this track.</summary>
    public void ObserveRemoteDecodedFrames(uint source, long count)
    {
        if (source != videoSource) return;
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (gate)
        {
            if (decoded is { } prior && count < prior)
                throw new ArgumentException("Decoder count moved backward.", nameof(count));
            decoded = count;
        }
    }

    /// <summary>Read the current evidence. Sequence advance is not a decoded frame count.</summary>
    public Snapshot Read()
    {
        lock (gate) return new(reports, advanced, discontinuities, highest is null ? null : lost, decoded);
    }

    /// <summary>Counts for one media source since attachment.</summary>
    public sealed record Snapshot(long Reports, long SequenceAdvance, long Discontinuities,
        int? CumulativePacketsLost, long? RemoteFramesDecoded);
}
