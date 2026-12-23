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

    /// <summary>Keep the latest three caller-selected JPEG or PNG samples, in order.</summary>
    public void Capture(string sessionId, ReadOnlyMemory<byte> image, string mediaType)
    {
        if (image.Length is 0 or > 196608 || mediaType is not ("image/jpeg" or "image/png"))
            throw new ArgumentException("Expected a bounded JPEG or PNG sample.", nameof(image));
        lock (gate)
        {
            Check(sessionId);
            var frame = CodexImageInput.FromBytes(image.Span, mediaType);
            if (frames.Count == 3) frames.Dequeue();
            frames.Enqueue((clock.GetTimestamp(), frame));
        }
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
