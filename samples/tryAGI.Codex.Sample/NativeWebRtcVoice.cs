using tryAGI.Codex;

namespace NativeSample;

/// <summary>Host-owned WebRTC peer. Capture starts only in RunMediaAsync. DisposeAsync
/// stops capture, flushes playback and closes the peer even when negotiation failed.</summary>
public interface INativeVoicePeer : IAsyncDisposable
{
    Task<string> OfferAsync(CancellationToken ct);
    Task AcceptAnswerAsync(string answerSdp, CancellationToken ct);
    Task RunMediaAsync(CancellationToken ct);
}

/// <summary>One subscription WebRTC call with native reasoning and a distinct control socket.</summary>
public static class NativeWebRtcVoice
{
    /// <summary>The caller must reserve sessionId and endOperation durably, enforce the
    /// account grant, and supply a dedicated peer. Ownership of the peer transfers here.</summary>
    public static async Task RunAsync(CodexClient voice, CodexThreadStore store, CodexThreadAgent agent,
        CodexThreadRpc rpc, Guid threadId, string accountId, string owner, string sessionId, Guid endOperation,
        string instructions, string reasoningModel, string reasoningInstructions, INativeVoicePeer peer,
        Func<string, CancellationToken, Task> saveCallId,
        Func<CodexRealtimeEvent, CancellationToken, Task> present,
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> authorizedTool,
        CancellationToken cancellationToken)
    {
        await using var media = peer ?? throw new ArgumentNullException(nameof(peer));
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentNullException.ThrowIfNull(saveCallId);
        ArgumentNullException.ThrowIfNull(present);
        ArgumentNullException.ThrowIfNull(authorizedTool);
        if (endOperation == Guid.Empty) throw new ArgumentException("Reserve an end operation.", nameof(endOperation));
        var thread = await store.ReadAsync(threadId, cancellationToken);
        if (thread.AccountId != accountId) throw new UnauthorizedAccessException();
        if (thread.RealtimeSessions?.Any(s => s.SessionId == sessionId || s.State != "ended") == true ||
            thread.Settings.TryGetProperty("ephemeral", out var ephemeral) &&
            ephemeral.ValueKind == System.Text.Json.JsonValueKind.True)
            throw new InvalidOperationException("A durable thread and a fresh session are required.");

        var settings = new CodexRealtimeSessionOptions(instructions)
        {
            Protocol = "v3", VoiceSessionId = sessionId, SessionId = sessionId,
        };
        CodexRealtimeAttachmentOptions Attachment(DateTimeOffset? before = null) => new()
        {
            SessionId = sessionId, VoiceSessionId = sessionId, ExpectedAccountId = accountId, StartBefore = before,
        };
        var offer = await media.OfferAsync(cancellationToken);
        var call = await voice.CreateSubscriptionRealtimeCallAsync(offer, settings, accountId, cancellationToken);
        async Task HangupAsync(CodexRealtimeConnection? live, CancellationToken ct)
        {
            if (live is not null)
            {
                await live.CloseSessionAsync(ct);
                return;
            }
            await using var sideband = await voice.AttachExistingRealtimeCallAsync(call.CallId,
                Attachment(DateTimeOffset.UtcNow.AddSeconds(5)), ct);
            if (sideband.CallId != call.CallId) throw new InvalidOperationException("Unexpected sideband identity.");
            await sideband.Connection.CloseSessionAsync(ct);
        }

        // A cancelled registration could already have committed. A separate call-ID
        // receipt lets the host reconcile that case without creating a second call.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CodexRealtimeSessionController? controller = null;
        CodexRealtimeCoordinator? coordinator = null;
        Task? pump = null;
        Task? capture = null;
        var registering = false;
        try
        {
            using (var record = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                await saveCallId(call.CallId, record.Token);
            cancellationToken.ThrowIfCancellationRequested();
            registering = true;
            await store.CreateRealtimeSessionAsync(threadId, thread.Revision, sessionId, call.CallId,
                "v3", owner, cancellationToken);
            controller = voice.CreateRealtimeSessionController(store, threadId, sessionId, owner, Attachment(),
                new CodexRealtimeReconnectOptions { MaximumAttempts = 1, Timeout = TimeSpan.FromSeconds(15),
                    DrainTimeout = TimeSpan.FromSeconds(5) });
            coordinator = new CodexRealtimeCoordinator(store, agent, rpc, controller, threadId, sessionId,
                owner, accountId, snapshot => new(reasoningModel, reasoningInstructions)
                {
                    Identity = new(snapshot.Id.ToString(), snapshot.Id.ToString(), Guid.NewGuid().ToString()),
                }, authorizedTool, new() { DirectAudio = false, MaximumReasoningRequests = 2,
                    ChannelMode = CodexRealtimeReasoningChannelMode.BemTags });

            await media.AcceptAnswerAsync(call.AnswerSdp, cancellationToken);
            if (await coordinator.AttachAsync(cancellationToken) != CodexRealtimeLifecycleStatus.Attached)
                throw new IOException("Sideband attachment was not confirmed.");
            pump = coordinator.RunAsync(observer: present, ct: lifetime.Token);
            capture = media.RunMediaAsync(lifetime.Token);
            if (await Task.WhenAny(pump, capture) == pump)
            {
                await pump;
                cancellationToken.ThrowIfCancellationRequested();
                throw new IOException("Sideband stopped before media shutdown.");
            }
            await capture;
            if (coordinator.ReasoningFailure is not null) throw new IOException("Native handoff failed.");
        }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                if (controller is not null)
                {
                    var status = await controller.EndAsync(endOperation, HangupAsync, cleanup.Token);
                    if (status != CodexRealtimeLifecycleStatus.Ended)
                        throw new IOException("Reconcile the recorded end operation before recovery.");
                }
                else if (!registering)
                    await HangupAsync(null, cleanup.Token);
                else
                {
                    // Close directly only after a fresh read proves the call has no journal owner.
                    var actual = await store.ReadAsync(threadId, cleanup.Token);
                    if (actual.RealtimeSessions?.Any(s => s.CallId == call.CallId) != true)
                        await HangupAsync(null, cleanup.Token);
                }
            }
            finally
            {
                try
                {
                    await lifetime.CancelAsync();
                    if (capture is not null) await capture.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (pump is not null) await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                finally
                {
                    if (coordinator is not null) await coordinator.DisposeAsync();
                    else if (controller is not null) await controller.DisposeAsync();
                }
            }
        }
    }
}
