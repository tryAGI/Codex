namespace tryAGI.Codex;

/// <summary>One authorized video track and one client-managed realtime session.
/// Feed sampled encoded images at capture time. Dispose on track change, consent
/// withdrawal or disconnect. No capture, persistence or automatic retry is performed.</summary>
public sealed class CodexRealtimeVideoHandoff : IDisposable
{
    private readonly Lock gate = new();
    private readonly string session;
    private readonly TimeProvider clock;
    private readonly Queue<(long At, CodexImageInput Frame)> frames = new();
    private readonly HashSet<string> submitted = new(StringComparer.Ordinal);
    private bool closed;
    private bool native;
    private long generation;
    private bool attached;

    internal void BeginAttachment()
    {
        lock (gate)
        {
            if (closed) return;
            frames.Clear();
            generation++;
            attached = true;
        }
    }

    /// <summary>Capture a writer before beginning asynchronous encoding. Returns null while
    /// disconnected. A writer for an earlier connection cannot submit frames after reconnect.</summary>
    public NativeWriter? GetNativeWriter(string sessionId)
    {
        lock (gate)
        {
            Check(sessionId);
            return native && attached ? new NativeWriter(this, generation) : null;
        }
    }

    /// <summary>A writer bound to the current native voice attachment.</summary>
    public sealed class NativeWriter
    {
        private readonly CodexRealtimeVideoHandoff source;
        private readonly long generation;
        internal NativeWriter(CodexRealtimeVideoHandoff source, long generation)
        {
            this.source = source;
            this.generation = generation;
        }

        /// <summary>Return false for a retired track or attachment.</summary>
        public bool TryCapture(ReadOnlyMemory<byte> image, string mediaType)
        {
            lock (source.gate)
            {
                if (source.closed || !source.attached || generation != source.generation) return false;
                source.AddFrame(image, mediaType);
                return true;
            }
        }
    }

    internal void BindNative(string sessionId)
    {
        lock (gate)
        {
            Check(sessionId);
            if (native || submitted.Count != 0) throw new InvalidOperationException("Video track already bound.");
            native = true;
            frames.Clear();
        }
    }

    internal void RetireAttachment()
    {
        lock (gate)
        {
            frames.Clear();
            generation++;
            attached = false;
        }
    }

    // Capture on receipt rather than after an asynchronous transcript or tool wait.
    // A duplicate provider event must not consume samples for a later question.
    internal Snapshot? TakeNative(string sessionId, CodexRealtimeEvent message)
    {
        if (message.StaleForFeedback || message.Protocol != "v3" || message.Type != "delegation.created" ||
            message.Delegation is not { } question || string.IsNullOrWhiteSpace(question.Id) ||
            question.Id.Length > 512 || string.IsNullOrWhiteSpace(question.Transcript)) return null;
        lock (gate)
        {
            if (closed) return null;
            Check(sessionId);
            if (!native || !attached || submitted.Contains(question.Id)) return null;
            if (submitted.Count >= 4096) throw new InvalidOperationException("Video session delegation limit reached.");
            submitted.Add(question.Id);
            var now = clock.GetTimestamp();
            while (frames.TryPeek(out var first) && clock.GetElapsedTime(first.At, now) >= TimeSpan.FromSeconds(10))
                frames.Dequeue();
            if (frames.Count == 0) return null;
            var result = new Snapshot(this, generation, frames.ToArray());
            frames.Clear();
            return result;
        }
    }

    internal sealed class Snapshot(CodexRealtimeVideoHandoff source, long generation,
        (long At, CodexImageInput Frame)[] samples)
    {
        internal int EncodedBytes { get; } = samples.Sum(sample => sample.Frame.Url?.Length ?? 0);

        internal CodexImageInput[] Current()
        {
            lock (source.gate)
            {
                if (source.closed || source.generation != generation) return [];
                var now = source.clock.GetTimestamp();
                return samples.Where(x => source.clock.GetElapsedTime(x.At, now) < TimeSpan.FromSeconds(10))
                    .Select(x => x.Frame).ToArray();
            }
        }

        public override string ToString() => "Realtime samples [redacted]";
    }

    /// <summary>Bind a fresh track to the provider session reporting its delegations.</summary>
    public CodexRealtimeVideoHandoff(string sessionId, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        session = sessionId;
        clock = timeProvider ?? TimeProvider.System;
    }

    private void Check(string sessionId)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (!string.Equals(session, sessionId, StringComparison.Ordinal))
            throw new InvalidOperationException("Realtime video session changed.");
    }

    /// <summary>Keep the latest three caller-selected samples for client-managed delegation.
    /// Use GetNativeWriter for a track bound to a native coordinator.</summary>
    public void Capture(string sessionId, ReadOnlyMemory<byte> image, string mediaType)
    {
        lock (gate)
        {
            Check(sessionId);
            if (native) throw new InvalidOperationException("Use an attachment-bound video writer.");
            AddFrame(image, mediaType);
        }
    }

    private void AddFrame(ReadOnlyMemory<byte> image, string mediaType)
    {
        if (image.Length is 0 or > 196608 || mediaType is not ("image/jpeg" or "image/png"))
            throw new ArgumentException("Expected a bounded JPEG or PNG sample.", nameof(image));
        var frame = CodexImageInput.FromBytes(image.Span, mediaType);
        if (frames.Count == 3) frames.Dequeue();
        frames.Enqueue((clock.GetTimestamp(), frame));
    }

    internal CodexAppServerTurnStartParams Prepare(string sessionId, CodexRealtimeEvent message, string threadId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentNullException.ThrowIfNull(message);
        if (message.StaleForFeedback || message.Protocol != "v3" || message.Type != "delegation.created" ||
            message.Delegation is not { } question || question.Id.Length > 512 ||
            string.IsNullOrWhiteSpace(question.Id) || string.IsNullOrWhiteSpace(question.Transcript) ||
            question.Transcript.Length > 16384)
            throw new ArgumentException("Expected a current V3 client delegation with a question.", nameof(message));
        lock (gate)
        {
            Check(sessionId);
            if (native) throw new InvalidOperationException("Track is owned by the native coordinator.");
            var now = clock.GetTimestamp();
            while (frames.TryPeek(out var first) && clock.GetElapsedTime(first.At, now) >= TimeSpan.FromSeconds(10))
                frames.Dequeue();
            if (frames.Count == 0) throw new InvalidOperationException("No recent authorized video frames.");
            if (submitted.Count >= 4096 || !submitted.Add(question.Id))
                throw new InvalidOperationException("Repeated delegation or session limit reached.");
            List<CodexUserInput> inputs = [new CodexTextInput(question.Transcript)];
            foreach (var entry in frames) inputs.Add(entry.Frame);
            frames.Clear();
            return CodexAppServerTurnStartParams.Create(threadId, inputs) with
            {
                Model = "gpt-6.3-astra",
                ClientUserMessageId = question.Id,
            };
        }
    }

    /// <summary>Submit the question and recent frames together to a caller-authorized,
    /// dedicated Astra thread. Only use with clientManagedHandoffs enabled. A lost
    /// result is not permission to repeat the request.</summary>
    public Task<CodexAppServerTurnStartResponse> StartAsync(CodexAppServerClient client, string sessionId,
        CodexRealtimeEvent message, string threadId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        cancellationToken.ThrowIfCancellationRequested();
        return client.RequestAsync(CodexAppServerMethods.TurnStart, Prepare(sessionId, message, threadId), cancellationToken);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            frames.Clear();
            submitted.Clear();
        }
    }
}
