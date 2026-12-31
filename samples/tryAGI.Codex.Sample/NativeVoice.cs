using tryAGI.Codex;

namespace NativeSample;

/// <summary>A single authorized direct V3 conversation. The host owns the account, voice
/// admission, model budget, journal, tool policy, audio devices and presentation.</summary>
public static class NativeVoice
{
    /// <summary>Capture live PCM16 until the host signals that the conversation is over.
    /// Capture must remain open through the final audio response. Never replay dropped frames.</summary>
    public static async Task RunAsync(CodexClient voice, CodexThreadStore store, CodexThreadAgent agent,
        CodexThreadRpc rpc, Guid threadId, string accountId, string owner, string sessionId, Guid endOperation,
        string instructions, string reasoningModel, string reasoningInstructions,
        IAsyncEnumerable<ReadOnlyMemory<byte>> microphone,
        Func<CodexRealtimeEvent, CancellationToken, Task> present,
        Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> authorizedTool,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (endOperation == Guid.Empty) throw new ArgumentException("A durable close ID is required.", nameof(endOperation));
        var thread = await store.ReadAsync(threadId, cancellationToken);
        if (thread.AccountId != accountId) throw new UnauthorizedAccessException();
        var options = new CodexRealtimeSessionOptions(instructions)
        {
            Protocol = "v3", SessionId = sessionId, VoiceSessionId = sessionId,
        };
        await store.CreateDirectRealtimeSessionAsync(threadId, thread.Revision, sessionId, "v3", owner, cancellationToken);
        var controller = voice.CreateDirectRealtimeSessionController(store, threadId, sessionId, owner,
            options, new CodexRealtimeReconnectOptions { MaximumAttempts = 1, Timeout = TimeSpan.FromSeconds(15),
                DrainTimeout = TimeSpan.FromSeconds(5) });
        await using var call = new CodexRealtimeCoordinator(store, agent, rpc, controller,
            threadId, sessionId, owner, accountId, snapshot => new(reasoningModel, reasoningInstructions)
            {
                Identity = new(snapshot.Id.ToString(), snapshot.Id.ToString(), Guid.NewGuid().ToString()),
            }, authorizedTool, new() { DirectAudio = true, MaximumReasoningRequests = 2,
                ChannelMode = CodexRealtimeReasoningChannelMode.BemTags });

        if (await call.AttachAsync(cancellationToken) != CodexRealtimeLifecycleStatus.Attached)
            throw new InvalidOperationException("Inspect session ownership before attempting recovery.");

        var closeRequested = false;
        using var capture = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Observe(CodexRealtimeEvent item, CancellationToken ct)
        {
            if (item.Error is not null) throw new IOException("Voice provider error.");
            if (item.Session is not null) ready.TrySetResult();
            await present(item, ct);
        }

        async Task SendAsync()
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), capture.Token);
            await foreach (var frame in microphone.WithCancellation(capture.Token))
            {
                capture.Token.ThrowIfCancellationRequested();
                if (!call.TryAppendAudio(frame)) throw new IOException("Voice input queue unavailable.");
            }
        }

        try
        {
            var pump = call.RunAsync(observer: Observe, ct: cancellationToken);
            var sender = SendAsync();
            try
            {
                if (await Task.WhenAny(pump, sender) == pump)
                {
                    await pump;
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new IOException("Provider stopped before capture ended.");
                }
                await sender;
            }
            finally
            {
                await capture.CancelAsync();
                try { await sender; }
                catch (OperationCanceledException) when (capture.IsCancellationRequested) { }
            }
            if (call.ReasoningFailure is not null) throw new IOException("Reasoning handoff failed.");
            await CloseAsync();
            await pump;
        }
        finally
        {
            if (!closeRequested) await CloseAsync();
        }

        async Task CloseAsync()
        {
            closeRequested = true;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (await call.EndAsync(endOperation, ct: cleanup.Token) != CodexRealtimeLifecycleStatus.Ended)
                throw new IOException("Close unconfirmed. Reconcile the recorded operation before retry.");
        }
    }
}
