namespace tryAGI.Codex;

/// <summary>Bounded mono PCM16 playback for one realtime session. Feed local VAD onset directly
/// to <see cref="SpeechStarted"/>. Pull samples with <see cref="Read"/> on the output callback.
/// WebRTC hosts can feed decoded PCM through a captured <see cref="Response"/>.</summary>
public sealed class CodexRealtimePlayback
{
    private readonly Lock gate = new();
    private readonly Action stopAndFlush;
    private readonly byte[] buffer;
    private int head, count;
    private Response? current;
    private bool flushing;

    /// <summary>Audio rate shared by the decoder and output device.</summary>
    public int SampleRate { get; }

    /// <summary>Create a one-second buffer. The host must synchronously stop and discard
    /// any audio already submitted to its device when stopAndFlush is called.</summary>
    public CodexRealtimePlayback(Action stopAndFlush, int sampleRate = 24000)
    {
        ArgumentNullException.ThrowIfNull(stopAndFlush);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sampleRate, 192000);
        this.stopAndFlush = stopAndFlush;
        SampleRate = sampleRate;
        buffer = new byte[sampleRate * 2];
        current = new Response(this);
    }

    /// <summary>Capture before asynchronous decode. Null while interrupted.</summary>
    public Response? Current { get { lock (gate) return current; } }

    /// <summary>Audio ownership for one response. Superseded writers cannot release stale audio.</summary>
    public sealed class Response
    {
        private readonly CodexRealtimePlayback owner;
        internal Response(CodexRealtimePlayback owner) => this.owner = owner;

        /// <summary>Copy a frame. Returns false for an interrupted or superseded response.</summary>
        public bool Write(CodexRealtimeAudio audio)
        {
            ArgumentNullException.ThrowIfNull(audio);
            lock (owner.gate)
            {
                if (!ReferenceEquals(owner.current, this)) return false;
                var data = audio.Pcm16.Span;
                if (audio.SampleRate != owner.SampleRate || audio.Channels != 1 || data.Length % 2 != 0)
                    throw new ArgumentException("Expected mono PCM16 at the playback rate.", nameof(audio));
                if (data.Length > owner.buffer.Length - owner.count)
                    throw new InvalidOperationException("Realtime playback buffer is full.");
                var start = (owner.head + owner.count) % owner.buffer.Length;
                var first = Math.Min(data.Length, owner.buffer.Length - start);
                data[..first].CopyTo(owner.buffer.AsSpan(start));
                data[first..].CopyTo(owner.buffer);
                owner.count += data.Length;
                return true;
            }
        }
    }

    /// <summary>Immediately silence the output and flush the device once per interruption.
    /// No network acknowledgement or provider cancellation is required.</summary>
    public void SpeechStarted()
    {
        lock (gate)
        {
            if (current is null) return;
            current = null;
            head = count = 0;
            flushing = true;
        }
        try { stopAndFlush(); }
        finally { lock (gate) flushing = false; }
    }

    /// <summary>Resume only on a confirmed new assistant response, never on silence or a late delta.</summary>
    public Response BeginResponse()
    {
        lock (gate)
        {
            if (flushing) throw new InvalidOperationException("Playback is still flushing.");
            return current = new Response(this);
        }
    }

    /// <summary>Fill an output block with queued PCM and silence. Returns the number of audio bytes read.</summary>
    public int Read(Memory<byte> destination)
    {
        if (destination.Length % 2 != 0) throw new ArgumentException("Expected whole PCM16 samples.", nameof(destination));
        lock (gate)
        {
            var output = destination.Span;
            var length = Math.Min(count, output.Length);
            var first = Math.Min(length, buffer.Length - head);
            buffer.AsSpan(head, first).CopyTo(output);
            buffer.AsSpan(0, length - first).CopyTo(output[first..]);
            output[length..].Clear();
            head = (head + length) % buffer.Length;
            count -= length;
            return length;
        }
    }
}
