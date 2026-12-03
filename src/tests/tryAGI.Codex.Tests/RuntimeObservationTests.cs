using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class RuntimeObservationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private sealed class Storage : ICodexAgentMailboxStorage
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, JsonElement> rows = [];
        private readonly Dictionary<(string Account, Guid Root, Guid Recipient), CodexAgentMailbox> mailboxes = [];

        public Task<CodexAgentMailbox> ReadAgentMailboxAsync(string accountId, Guid rootThreadId, Guid recipientThreadId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate) return Task.FromResult(mailboxes.TryGetValue((accountId, rootThreadId, recipientThreadId), out var value)
                ? value : new CodexAgentMailbox(accountId, rootThreadId, recipientThreadId, 0, [], []));
        }

        public Task<bool> CompareExchangeAgentMailboxAsync(long expectedRevision, CodexAgentMailbox next,
            CodexAgentMailboxOperation operation, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                var key = (next.AccountId, next.RootThreadId, next.RecipientThreadId);
                var previous = mailboxes.TryGetValue(key, out var value) ? value.Revision : 0;
                if (previous != expectedRevision) return Task.FromResult(false);
                mailboxes[key] = next;
                return Task.FromResult(true);
            }
        }
        public Task<JsonElement?> ReadAsync(Guid id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate) return Task.FromResult(rows.TryGetValue(id, out var row) ? (JsonElement?)row.Clone() : null);
        }

        public Task<bool> CompareExchangeAsync(Guid id, long? revision, JsonElement body, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                long? before = rows.TryGetValue(id, out var row) ? row.GetProperty("revision").GetInt64() : null;
                if (before != revision) return Task.FromResult(false);
                rows[id] = body.Clone();
                return Task.FromResult(true);
            }
        }
    }

    private static List<CodexRuntimeObservation> Drain(CodexRuntimeObservationSubscription subscription)
    {
        var items = new List<CodexRuntimeObservation>();
        while (subscription.Reader.TryRead(out var item)) items.Add(item);
        return items;
    }

    [Fact]
    public async Task HookObservationsExposeActualAdmissionAndTerminalStateWithoutContent()
    {
        var store = new CodexThreadStore(new Storage(), "account");
        var thread = Guid.NewGuid();
        var turn = Guid.NewGuid();
        using var subscription = store.SubscribeRuntimeObservations(thread);
        var runtime = new CodexHookRuntime((invocation, _) => ValueTask.FromResult(invocation.Definition.Id != "deny"),
            (_, _) => Task.FromResult(new CodexHookExecutionResult(0, Json("{\"systemMessage\":\"secret-output\"}"))),
            (_, _, _) => Task.CompletedTask) { RuntimeObservationStore = store };
        var context = new CodexHookContext("account", "private-connection", thread.ToString("D"), turn.ToString("D"),
            "private-event", "PreToolUse", "/private/workdir", ToolName: "Bash", ToolUseId: "private-tool");
        var hook = new CodexHookDefinition("private-hook", "PreToolUse", "command", "/private/hook",
            "project", "trusted", 0);
        var input = Json("{\"tool_input\":{\"command\":\"private-input\"}}");
        Assert.True((await runtime.RunAsync(context, [hook], input, cancellationToken: Ct)).CanProceed);
        Assert.False((await runtime.RunAsync(context with { EventId = "denied" }, [hook with { Id = "deny" }],
            input, cancellationToken: Ct)).CanProceed);
        await runtime.RunAsync(context with { AccountId = "another-account" }, [hook], input, cancellationToken: Ct);
        var items = Drain(subscription);
        Assert.Equal(new[] { "running", "admitted", "completed", "running", "failed" },
            items.Select(item => item.State).ToArray());
        Assert.All(items, item =>
        {
            Assert.Equal(CodexRuntimeObservationSource.HookRuntime, item.Source);
            Assert.Equal(CodexRuntimeObservationKind.HookLifecycleObserved, item.Kind);
            Assert.Equal(thread, item.ThreadId);
            Assert.Equal(turn, item.TurnId);
            Assert.Equal("PreToolUse", item.HookEventName);
            Assert.False(item.IsDurable);
        });
        Assert.Equal(items[0].HookCorrelation, items[2].HookCorrelation);
        Assert.NotEqual(items[0].HookCorrelation, items[3].HookCorrelation);
        Assert.Equal(items.Count, items.Select(item => item.EventId).Distinct().Count());
        Assert.DoesNotContain("private-", string.Join(";", items));
        Assert.DoesNotContain("secret-output", string.Join(";", items));
    }

    [Fact]
    public async Task CommittedTurnAndDispatchReceiptsAreTypedPrivateAndNotReplayed()
    {
        var store = new CodexThreadStore(new Storage(), "account");
        var id = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        using var subscription = store.SubscribeRuntimeObservations(id);
        using var other = store.SubscribeRuntimeObservations(Guid.NewGuid());
        var thread = await store.CreateAsync(id, Json("{}"), Ct);
        thread = await store.StartTurnAsync(id, thread.Revision, turnId, "owner", [], cancellationToken: Ct);
        var input = Json("{\"secret\":\"private-tool-argument\"}");
        var admission = await store.AdmitAsync(id, thread.Revision, turnId, "owner", "call", "tool", input, Ct);
        thread = admission.Thread;
        var retry = await store.AdmitAsync(id, thread.Revision, turnId, "owner", "call", "tool", input, Ct);
        Assert.False(retry.Admitted);
        thread = await store.SettleAsync(id, thread.Revision, turnId, "owner", "call", "failed", cancellationToken: Ct);
        thread = await store.CompleteAsync(id, thread.Revision, turnId, "owner", "failed", [], Ct);
        await store.ReadAsync(id, Ct);
        var items = Drain(subscription);
        Assert.Equal(new[] { "registered", "inProgress", "dispatching", "failed", "failed" }, items.Select(item => item.State).ToArray());
        Assert.Equal(new[] { 1L, 2L, 3L, 4L, 5L }, items.Select(item => item.Sequence).ToArray());
        Assert.Equal(items.Count, items.Select(item => item.EventId).Distinct().Count());
        Assert.Equal(CodexRuntimeObservationKind.DispatchStateChanged, items[2].Kind);
        Assert.Equal("call", items[2].DispatchId);
        Assert.Equal(turnId, items[2].TurnId);
        Assert.All(items, item => Assert.True(item.IsDurable));
        Assert.Empty(Drain(other));
        Assert.DoesNotContain("private-tool-argument", string.Join(";", items));
        using var late = store.SubscribeRuntimeObservations(id);
        await store.ReadAsync(id, Ct);
        Assert.Empty(Drain(late));
    }

    [Fact]
    public async Task SlowReaderHasExplicitGapWithoutBlockingAndCanUnsubscribe()
    {
        var store = new CodexThreadStore(new Storage(), "account");
        var id = Guid.NewGuid();
        using var slow = store.SubscribeRuntimeObservations(id, 1);
        using var fast = store.SubscribeRuntimeObservations(id, 8);
        var thread = await store.CreateAsync(id, Json("{}"), Ct);
        var turn = Guid.NewGuid();
        thread = await store.StartTurnAsync(id, thread.Revision, turn, "owner", [], cancellationToken: Ct);
        Assert.Equal(1L, slow.DroppedCount);
        Assert.Equal(2L, slow.LastSequence);
        Assert.Equal(1L, Assert.Single(Drain(slow)).Sequence);
        thread = await store.CompleteAsync(id, thread.Revision, turn, "owner", "interrupted", [], Ct);
        Assert.Equal(3L, Assert.Single(Drain(slow)).Sequence);
        Assert.Equal(3, Drain(fast).Count);
        slow.Dispose();
        await slow.Reader.Completion.WaitAsync(Ct);
        thread = await store.ArchiveAsync(id, thread.Revision, Ct);
        Assert.Equal(3L, slow.LastSequence);
        Assert.Equal("archived", Assert.Single(Drain(fast)).State);
    }

    [Fact]
    public async Task FailedCompareExchangeDoesNotEmitAndEphemeralIsExplicit()
    {
        var storage = new Storage();
        var store = new CodexThreadStore(storage, "account");
        using var subscription = store.SubscribeRuntimeObservations();
        var id = Guid.NewGuid();
        await store.CreateAsync(id, Json("{}"), Ct);
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => store.CreateAsync(id, Json("{}"), Ct));
        await store.CreateAsync(Guid.NewGuid(), Json("{\"ephemeral\":true}"), Ct);
        var items = Drain(subscription);
        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsDurable);
        Assert.False(items[1].IsDurable);
    }

    [Fact]
    public void ProviderMetadataRetainsExplicitCountsAndDoesNotEmitAudioOrToolContents()
    {
        var store = new CodexThreadStore(new Storage(), "account");
        var id = Guid.NewGuid();
        var turn = Guid.NewGuid();
        using var subscription = store.SubscribeRuntimeObservations(id);
        using var other = store.SubscribeRuntimeObservations(Guid.NewGuid());
        store.ObserveRuntimeResponseDiagnostic(id, turn, new("response.completed", "request", 15)
        {
            Usage = new() { EventType = "response.completed", Tokens = new() { InputTokens = 17, CachedInputTokens = 12 } },
        });
        store.ObserveRuntimeResponseDiagnostic(id, turn, new("response.quota_headers", "request", 1)
        {
            Quotas = [new() { HasCredits = true, CreditBalance = 13 }],
        });
        store.ObserveRuntimeRealtimeProvider(id, "session", new("response.output_audio.delta",
            Json("{\"type\":\"response.output_audio.delta\",\"delta\":\"private-audio\"}"), 0));
        var speech = new CodexRealtimeEvent("input_audio_buffer.speech_started",
            Json("{\"type\":\"input_audio_buffer.speech_started\",\"event_id\":\"wire-event\",\"text\":\"private-transcript\"}"), 0);
        store.ObserveRuntimeRealtimeProvider(id, "session", speech);
        store.ObserveRuntimeRealtimeProvider(id, "session", speech);
        var items = Drain(subscription);
        Assert.Equal(4, items.Count);
        Assert.Equal(17L, items[0].Usage?.Tokens?.InputTokens);
        Assert.Equal(12L, items[0].Usage?.Tokens?.CachedInputTokens);
        Assert.Equal(13m, Assert.Single(items[1].Quotas!).CreditBalance);
        Assert.Equal(CodexRuntimeObservationSource.ResponsesProvider, items[0].Source);
        Assert.Equal(CodexRuntimeObservationSource.RealtimeProvider, items[2].Source);
        Assert.Equal("input_audio_buffer.speech_started", items[2].ProviderEventType);
        Assert.Equal(items[2].EventId, items[3].EventId);
        Assert.All(items, item => { Assert.False(item.IsDurable); Assert.Equal(0L, item.ThreadRevision); });
        Assert.DoesNotContain("private-", string.Join(";", items));
        Assert.Empty(Drain(other));
    }

    [Fact]
    public async Task MailboxCommitHasIndependentRevisionAndDoesNotExposeMailOrReplay()
    {
        var store = new CodexThreadStore(new Storage(), "account");
        var root = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        using var subscription = store.SubscribeRuntimeObservations(recipient);
        using var other = store.SubscribeRuntimeObservations(root);
        var mail = new CodexAgentMail(Guid.NewGuid(), root, CodexAgentMailMode.QueueOnly, "private-mail");
        await store.EnqueueAgentMailAsync(root, recipient, 0, mail, Ct);
        await store.EnqueueAgentMailAsync(root, recipient, 1, mail, Ct);
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => store.EnqueueAgentMailAsync(root, recipient, 0, mail, Ct));
        var item = Assert.Single(Drain(subscription));
        Assert.Equal(CodexRuntimeObservationKind.AgentMailboxChanged, item.Kind);
        Assert.Equal(CodexRuntimeObservationSource.AgentMailbox, item.Source);
        Assert.Equal(1L, item.SourceRevision);
        Assert.Equal(0L, item.ThreadRevision);
        Assert.Equal(1, item.PendingMailCount);
        Assert.Equal(root, item.RootThreadId);
        Assert.True(item.IsDurable);
        Assert.DoesNotContain("private-mail", item.ToString());
        Assert.Empty(Drain(other));
    }

    [Fact]
    public async Task RealtimeStateChangesAreJournalReceiptsNotTransportAcknowledgements()
    {
        var store = new CodexThreadStore(new Storage(), "account");
        var id = Guid.NewGuid();
        var thread = await store.CreateAsync(id, Json("{}"), Ct);
        using var subscription = store.SubscribeRuntimeObservations(id);
        thread = await store.CreateRealtimeSessionAsync(id, thread.Revision, "session", "call", "v3", "owner", Ct);
        var attachment = Guid.NewGuid();
        thread = await store.AttachRealtimeSessionAsync(id, thread.Revision, "session", "owner", attachment, Ct);
        thread = await store.DetachRealtimeSessionAsync(id, thread.Revision, "session", "owner", attachment, Ct);
        var items = Drain(subscription);
        Assert.Equal(new[] { "detached", "attached", "detached" }, items.Select(item => item.State).ToArray());
        Assert.All(items, item => Assert.Equal("session", item.SessionId));
        Assert.DoesNotContain(attachment.ToString(), string.Join(";", items));
    }
}
