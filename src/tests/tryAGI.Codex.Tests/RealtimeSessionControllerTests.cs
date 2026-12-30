using System.Threading.Channels;

namespace tryAGI.Codex.Tests;

public sealed class RealtimeSessionControllerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static CodexRealtimeReconnectOptions Policy => new()
    {
        MaximumAttempts = 3, RetryDelay = TimeSpan.Zero, Timeout = TimeSpan.FromSeconds(5),
        DrainTimeout = TimeSpan.FromSeconds(2),
    };

    private sealed class OAuth : ICodexCredentialProvider
    {
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No network credentials are needed by caller-owned streams.");
    }

    private sealed class Factory : IDisposable
    {
        private readonly CodexClient client = new(new OAuth());
        public List<CodexRealtimeAttachRequest> Requests { get; } = [];
        public Channel<string> Incoming { get; private set; } = Channel.CreateUnbounded<string>();
        public Channel<string> Outgoing { get; private set; } = Channel.CreateUnbounded<string>();
        public Func<CodexRealtimeAttachRequest, CancellationToken, Task>? BeforeConnect { get; set; }
        public int? IncomingCapacity { get; set; }

        public async Task<CodexRealtimeAttachedCall> Join(CodexRealtimeAttachRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (BeforeConnect is not null) await BeforeConnect(request, ct);
            Incoming = IncomingCapacity is { } capacity ? Channel.CreateBounded<string>(capacity) : Channel.CreateUnbounded<string>();
            Outgoing = Channel.CreateUnbounded<string>();
            return await client.AttachExistingRealtimeCallAsync(request.CallId,
                new CodexRealtimeAttachmentStream(Incoming.Reader, Outgoing.Writer), request.Protocol, request.StartBefore, ct);
        }
        public void Dispose() => client.Dispose();
    }

    private static async Task<(RealtimeHistoryTests.Storage Storage, CodexThreadStore Store, CodexThreadDocument Thread)> Detached()
    {
        var (storage, store, thread, old) = await RealtimeHistoryTests.Setup();
        thread = await store.DetachRealtimeSessionAsync(thread.Id, thread.Revision, "session", "owner", old, Ct);
        return (storage, store, thread);
    }

    [Fact]
    public async Task BufferedObservationsCommitInBatchesAndReconcileLostReceiptWithoutRedeliveringOldDuplicates()
    {
        var (storage, store, thread) = await Detached();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        var attachment = Assert.Single(factory.Requests).AttachmentId;
        const string old = """{"type":"input_transcript.added","event_id":"old","item":{"text":"start "}}""";
        thread = await store.ReadAsync(thread.Id, Ct);
        thread = (await store.RecordRealtimeObservationAsync(thread.Id, thread.Revision, "session", "owner", attachment,
            "provider:old", RealtimeHistoryTests.Event(old), Ct)).Thread;
        var initialWrites = storage.Writes;
        storage.ThrowAfterCommit = true;
        Assert.True(factory.Incoming.Writer.TryWrite(old));
        for (var i = 0; i < 32; i++)
            Assert.True(factory.Incoming.Writer.TryWrite($$$"""{"type":"input_transcript.added","event_id":"new-{{{i}}}","item":{"text":"x"}}"""));
        Assert.True(factory.Incoming.Writer.TryWrite("""{"type":"turn.done","event_id":"final","turn":{"role":"user","transcript":"start xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx!"}}"""));
        var seen = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pump = controller.PumpAsync((item, _) =>
        {
            seen.Add(CodexRealtimeProtocol.Text(item.Payload, "event_id")!);
            if (seen[^1] == "final") done.TrySetResult();
            return Task.CompletedTask;
        }, Ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(Enumerable.Range(0, 32).Select(i => "new-" + i).Append("final"), seen);
        var committed = await store.ReadAsync(thread.Id, Ct);
        var history = RealtimeHistoryTests.Session(committed).History!;
        Assert.Equal(34, history.Events.Length);
        Assert.Equal("start " + new string('x', 32) + "!", Assert.Single(history.Frames).Text);
        Assert.InRange(storage.Writes - initialWrites, 1, 32);
        Assert.Contains(history.Events.GroupBy(e => e.CommitRevision), group => group.Count() > 1);
        Assert.Equal(CodexRealtimeLifecycleStatus.Detached, await controller.DetachAsync(Ct));
        Assert.Equal(CodexRealtimeLifecycleStatus.Cancelled, await pump);
    }

    [Fact]
    public async Task ReconnectSameCallAfterTransportLossAndPreserveVoiceOnlyHistory()
    {
        var (_, store, thread) = await Detached();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        var old = Assert.Single(factory.Requests).AttachmentId;
        await factory.Incoming.Writer.WriteAsync("""{"type":"input_transcript.added","item":{"text":"first "}}""", Ct);
        factory.Incoming.Writer.TryComplete(new IOException("connection lost"));
        Assert.Equal(CodexRealtimeLifecycleStatus.Retryable, await controller.PumpAsync(cancellationToken: Ct));
        var fenced = RealtimeHistoryTests.Session(await store.ReadAsync(thread.Id, Ct));
        Assert.Equal("recoveryRequired", fenced.State);
        Assert.Equal("first ", Assert.Single(fenced.History!.Frames).Text);
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, await controller.AttachAsync(Ct));
        Assert.Single(factory.Requests);
        var result = await controller.RecoverAsync((context, _) =>
        {
            Assert.Equal("rtc_test", context.Session.CallId);
            Assert.Equal("first ", Assert.Single(context.Session.History!.Frames).Text);
            return Task.FromResult(CodexRealtimeRecoveryDecision.Open);
        }, cancellationToken: Ct);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, result);
        Assert.Equal(2, factory.Requests.Count);
        Assert.All(factory.Requests, r => Assert.Equal("rtc_test", r.CallId));
        Assert.NotEqual(old, factory.Requests[1].AttachmentId);

        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pump = controller.PumpAsync((_, _) => { seen.TrySetResult(); return Task.CompletedTask; }, Ct);
        await factory.Incoming.Writer.WriteAsync("""{"type":"turn.done","turn":{"role":"user","transcript":"first second"}}""", Ct);
        await seen.Task.WaitAsync(Ct);
        Assert.Equal(CodexRealtimeLifecycleStatus.Detached, await controller.DetachAsync(Ct));
        Assert.Equal(CodexRealtimeLifecycleStatus.Cancelled, await pump);
        Assert.False(factory.Outgoing.Reader.TryRead(out _));
        var end = Guid.NewGuid();
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(end, cancellationToken: Ct));
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(end, cancellationToken: Ct));
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.AttachAsync(Ct));
        var finished = await store.ReadAsync(thread.Id, Ct);
        Assert.Equal("first second", Assert.Single(RealtimeHistoryTests.Session(finished).History!.Frames).Text);
        Assert.Single(CodexThreadStore.RealtimeCarryoverBeforeTurn(finished, 0));
        Assert.Empty(finished.Turns);
    }

    [Fact]
    public async Task DetachDrainsAcceptedChannelInputWithoutWaitingForTheProducerOrAnExistingPump()
    {
        var (_, store, thread) = await Detached();
        using var factory = new Factory { IncomingCapacity = 64 };
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join,
            Policy with { DrainTimeout = TimeSpan.FromSeconds(10) });
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        for (var i = 0; i < 63; i++)
            Assert.True(factory.Incoming.Writer.TryWrite("""{"type":"input_transcript.added","item":{"text":"x"}}"""));

        // The host keeps the channel open; there may never be another write.
        Assert.Equal(CodexRealtimeLifecycleStatus.Detached, await controller.DetachAsync(Ct));
        var detached = await store.ReadAsync(thread.Id, Ct);
        var history = RealtimeHistoryTests.Session(detached).History!;
        Assert.Equal(63, history.Events.Count(e => e.Kind == "observation" && e.EventType == "input_transcript.added"));
        Assert.Equal(new string('x', 63), string.Concat(history.Frames.Select(f => f.Text)));
        Assert.True(factory.Incoming.Writer.TryWrite("host retains its channel"));
        Assert.True(factory.Incoming.Reader.TryRead(out var retained));
        Assert.Equal("host retains its channel", retained);
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(Guid.NewGuid(), cancellationToken: Ct));
        var closed = await store.ReadAsync(thread.Id, Ct);
        Assert.Single(RealtimeHistoryTests.Session(closed).History!.Carryover);
        Assert.Empty(closed.Turns);
    }

    [Fact]
    public async Task EndDrainsWhileObserverIsBlockedAndPreservesAuthorizedEndOutput()
    {
        var (_, store, thread) = await Detached();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = 0;
        var pump = controller.PumpAsync(async (_, ct) =>
        {
            callbacks++;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, Ct);
        Assert.True(factory.Incoming.Writer.TryWrite("""{"type":"input_transcript.added","item":{"text":"first"}}"""));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(factory.Incoming.Writer.TryWrite("""{"type":"input_transcript.added","item":{"text":" second"}}"""));
        Assert.True(factory.Incoming.Writer.TryWrite("""{"type":"turn.done","turn":{"role":"user","transcript":"first second third"}}"""));
        var effects = 0;
        var status = await controller.EndAsync(Guid.NewGuid(), async (connection, ct) =>
        {
            effects++;
            Assert.NotNull(connection);
            Assert.Equal("local_drain", connection.Closure?.End);
            await connection.SendEventAsync(new System.Text.Json.Nodes.JsonObject { ["type"] = "session.close" }, ct);
        }, Ct);
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, status);
        Assert.Equal(CodexRealtimeLifecycleStatus.Cancelled, await pump);
        Assert.Equal(1, callbacks);
        Assert.Equal(1, effects);
        Assert.True(factory.Outgoing.Reader.TryRead(out var command));
        Assert.Contains("session.close", command);
        Assert.False(factory.Outgoing.Reader.TryRead(out _));
        var closed = await store.ReadAsync(thread.Id, Ct);
        var history = RealtimeHistoryTests.Session(closed).History!;
        Assert.Equal("first second third", string.Concat(history.Frames.Select(f => f.Text)));
        Assert.Single(history.Carryover);
        Assert.Empty(closed.Turns);
    }

    [Fact]
    public async Task MalformedQueuedFrameFencesDrainRatherThanSilentlyReportingDetach()
    {
        var (_, store, thread) = await Detached();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        Assert.True(factory.Incoming.Writer.TryWrite("""{"type":"input_transcript.added","item":{"text":"preserved"}}"""));
        Assert.True(factory.Incoming.Writer.TryWrite("{"));
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, await controller.DetachAsync(Ct));
        var session = RealtimeHistoryTests.Session(await store.ReadAsync(thread.Id, Ct));
        Assert.Equal("recoveryRequired", session.State);
        Assert.Equal("preserved", Assert.Single(session.History!.Frames).Text);
        Assert.Null(controller.Connection);
    }

    [Theory]
    [InlineData(404, CodexRealtimeLifecycleStatus.Ended, 1)]
    [InlineData(410, CodexRealtimeLifecycleStatus.Ended, 1)]
    [InlineData(401, CodexRealtimeLifecycleStatus.AuthenticationRejected, 1)]
    [InlineData(403, CodexRealtimeLifecycleStatus.AuthenticationRejected, 1)]
    [InlineData(429, CodexRealtimeLifecycleStatus.QuotaRejected, 1)]
    [InlineData(500, CodexRealtimeLifecycleStatus.Retryable, 3)]
    public async Task HandshakeClassificationDoesNotCreateReplacementCall(int status, CodexRealtimeLifecycleStatus expected, int attempts)
    {
        var (_, store, thread) = await Detached();
        using var factory = new Factory { BeforeConnect = (_, _) => throw new CodexProtocolException("synthetic failure", status) };
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(expected, await controller.AttachAsync(Ct));
        Assert.Equal(attempts, factory.Requests.Count);
        Assert.All(factory.Requests, r => Assert.Equal("rtc_test", r.CallId));
        Assert.Equal(expected == CodexRealtimeLifecycleStatus.Ended ? "ended" : "recoveryRequired",
            RealtimeHistoryTests.Session(await store.ReadAsync(thread.Id, Ct)).State);
        Assert.Null(controller.Connection);
    }

    // Rust 0.180 core/tests/suite/realtime_attachment.rs:
    // attachment_deadline_releases_a_pending_handshake and
    // cancelled_attachments_release_the_queue_and_preserve_the_next_call.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbandonedHandshakeReleasesQueueAndLateSocketCannotTakeOver(bool deadline)
    {
        var (_, store, thread) = await Detached();
        using var factory = new Factory();
        using var late = new DirectRealtimeTestSocket();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        watchdog.CancelAfter(TimeSpan.FromSeconds(10));
        var token = watchdog.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource<CodexRealtimeAttachedCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        Task<CodexRealtimeAttachedCall> Join(CodexRealtimeAttachRequest request, CancellationToken ct)
        {
            if (++attempts > 1) return factory.Join(request, ct);
            entered.SetResult();
            return held.Task;
        }
        var policy = deadline ? Policy with { Timeout = TimeSpan.FromSeconds(1) } : Policy;
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", Join, policy);
        var pending = controller.AttachAsync(stop.Token);
        try
        {
            await entered.Task.WaitAsync(token);
            if (!deadline) await stop.CancelAsync();
            Assert.Equal(CodexRealtimeLifecycleStatus.Cancelled, await pending.WaitAsync(token));
            Assert.Null(controller.Connection);
            Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.RecoverAsync(
                (_, _) => Task.FromResult(CodexRealtimeRecoveryDecision.Open), cancellationToken: token));
        }
        finally
        {
            held.TrySetResult(new CodexRealtimeAttachedCall("rtc_test", new CodexRealtimeConnection(late, 8192, "v3")));
        }
        while (Volatile.Read(ref late.Disposals) == 0) await Task.Delay(10, token);
        Assert.Equal(1, late.Disposals);
        Assert.Equal(0, late.CloseCommands);
        var current = controller.Connection;
        Assert.NotNull(current);
        await current.AppendUserTextAsync("current only", token);
        Assert.Contains("current only", await factory.Outgoing.Reader.ReadAsync(token));
        Assert.False(late.Outgoing.Reader.TryRead(out _));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task AccountMismatchIsNotRetried()
    {
        var (_, store, thread) = await Detached();
        using var factory = new Factory { BeforeConnect = (_, _) => throw new CodexRealtimeAccountMismatchException() };
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.AuthenticationRejected, await controller.AttachAsync(Ct));
        Assert.Single(factory.Requests);
    }

    [Fact]
    public async Task RecoveryDoesNotStealAnotherAttachmentWithoutProof()
    {
        var (_, store, thread, lost) = await RealtimeHistoryTests.Setup();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        var probes = 0;
        Task<CodexRealtimeRecoveryDecision> Probe(CodexRealtimeRecoveryContext _, CancellationToken __)
        {
            probes++;
            return Task.FromResult(CodexRealtimeRecoveryDecision.Open);
        }
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, await controller.RecoverAsync(Probe, cancellationToken: Ct));
        Assert.Equal(0, probes);
        Assert.Empty(factory.Requests);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.RecoverAsync(Probe,
            provenLostAttachmentId: lost, cancellationToken: Ct));
        Assert.Equal(1, probes);
        Assert.NotEqual(lost, Assert.Single(factory.Requests).AttachmentId);
    }

    [Fact]
    public async Task LostObservationReceiptIsReconciledBeforeObserverAndNeverDuplicated()
    {
        var (storage, store, thread) = await Detached();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        storage.ThrowAfterCommit = true;
        const string evt = """{"type":"input_transcript.added","event_id":"one","item":{"text":"once"}}""";
        await factory.Incoming.Writer.WriteAsync(evt, Ct);
        await factory.Incoming.Writer.WriteAsync(evt, Ct);
        factory.Incoming.Writer.TryComplete();
        var deliveries = 0;
        Assert.Equal(CodexRealtimeLifecycleStatus.Retryable, await controller.PumpAsync(async (_, ct) =>
        {
            deliveries++;
            var snapshot = await store.ReadAsync(thread.Id, ct);
            Assert.Equal("once", Assert.Single(RealtimeHistoryTests.Session(snapshot).History!.Frames).Text);
        }, Ct));
        Assert.Equal(1, deliveries);
        var history = RealtimeHistoryTests.Session(await store.ReadAsync(thread.Id, Ct)).History!;
        Assert.Single(history.Events);
        Assert.Single(history.Frames);
    }

    [Fact]
    public async Task CloseDuringJoinCancelsRetryAndDoesNotOpenAnotherTransport()
    {
        var (_, store, thread) = await Detached();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new Factory { BeforeConnect = async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        } };
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        var joining = controller.AttachAsync(Ct);
        await entered.Task.WaitAsync(Ct);
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, await controller.DetachAsync(Ct));
        Assert.Equal(CodexRealtimeLifecycleStatus.Cancelled, await joining);
        Assert.Single(factory.Requests);
        Assert.Null(controller.Connection);
    }

    [Fact]
    public async Task AmbiguousEndCommitDoesNotRunProviderEffectAndCannotReopen()
    {
        var (storage, store, thread) = await Detached();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        storage.ThrowAfterCommit = true;
        var end = Guid.NewGuid();
        var effects = 0;
        Task Effect(CodexRealtimeConnection? _, CancellationToken __) { effects++; return Task.CompletedTask; }
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, await controller.EndAsync(end, Effect, Ct));
        Assert.Equal(0, effects);
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, await controller.EndAsync(end, Effect, Ct));
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired,
            await controller.RecoverAsync((_, _) => Task.FromResult(CodexRealtimeRecoveryDecision.Open), cancellationToken: Ct));
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended,
            await controller.RecoverAsync((_, _) => Task.FromResult(CodexRealtimeRecoveryDecision.Ended), cancellationToken: Ct));
        Assert.Equal(0, effects);
        Assert.Single(factory.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostTransportRetiresUnadmittedHandoffOnlyAfterVerifiedRecovery(bool ended)
    {
        var (_, store, thread, lost) = await RealtimeHistoryTests.Setup();
        thread = await RealtimeHistoryTests.Observe(store, thread, lost, "speech",
            """{"type":"input_transcript.added","item":{"text":"please"}}""");
        thread = await RealtimeHistoryTests.Observe(store, thread, lost, "handoff",
            """{"type":"delegation.created","item":{"id":"orphan","type":"delegation","target":"client","content":[{"type":"input_text","text":"please"}]}}""");
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);

        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired,
            await controller.RecoverAsync((_, _) => Task.FromResult(CodexRealtimeRecoveryDecision.Unknown),
                provenLostAttachmentId: lost, cancellationToken: Ct));
        var fenced = await store.ReadAsync(thread.Id, Ct);
        Assert.Equal("pending", Assert.Single(RealtimeHistoryTests.Session(fenced).History!.Handoffs).State);
        Assert.Empty(fenced.Turns);

        var result = await controller.RecoverAsync((_, _) => Task.FromResult(
            ended ? CodexRealtimeRecoveryDecision.Ended : CodexRealtimeRecoveryDecision.Open), cancellationToken: Ct);
        Assert.Equal(ended ? CodexRealtimeLifecycleStatus.Ended : CodexRealtimeLifecycleStatus.Attached, result);
        var recovered = await store.ReadAsync(thread.Id, Ct);
        var history = RealtimeHistoryTests.Session(recovered).History!;
        Assert.Equal("rejected", Assert.Single(history.Handoffs).State);
        Assert.Single(history.Events, e => e.Reason == "attachmentRetired");
        Assert.Equal("please", Assert.Single(history.Frames).Text);
        Assert.Empty(recovered.Turns);

        if (!ended)
        {
            Assert.Equal(CodexRealtimeLifecycleStatus.Detached, await controller.DetachAsync(Ct));
            Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(Guid.NewGuid(), cancellationToken: Ct));
        }

        var closed = await store.ReadAsync(thread.Id, Ct);
        Assert.Single(RealtimeHistoryTests.Session(closed).History!.Carryover);
        Assert.Contains("please", CodexThreadStore.RealtimeCarryoverBeforeTurn(closed, 0).Single().GetRawText());
        Assert.Empty(closed.Turns);
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(Guid.NewGuid(), cancellationToken: Ct));
        Assert.Equal(closed.Revision, (await store.ReadAsync(thread.Id, Ct)).Revision);
    }

    [Fact]
    public async Task RejectedHandoffWithoutSpeechCannotBecomeCarryover()
    {
        var (_, store, thread, attachment) = await RealtimeHistoryTests.Setup();
        thread = await RealtimeHistoryTests.Observe(store, thread, attachment, "handoff",
            """{"type":"delegation.created","item":{"id":"pending","type":"delegation","target":"client","content":[{"type":"input_text","text":"task only"}]}}""");
        var detached = await store.DetachRealtimeSessionAsync(thread.Id, thread.Revision, "session", "owner", attachment, Ct);
        var end = await store.BeginRealtimeEndAsync(thread.Id, detached.Revision, "session", "owner", null, Guid.NewGuid(), Ct);
        var history = RealtimeHistoryTests.Session(end.Thread).History;
        Assert.NotNull(history);
        Assert.Equal("rejected", Assert.Single(history.Handoffs).State);
        Assert.Empty(history.Frames);
        Assert.Empty(history.Carryover);
        Assert.Empty(end.Thread.Turns);
    }

    [Fact]
    public async Task CleanDetachRetiresPendingHandoffWithoutDiscardingSpeech()
    {
        var (_, store, thread, attachment) = await RealtimeHistoryTests.Setup();
        thread = await RealtimeHistoryTests.Observe(store, thread, attachment, "speech",
            """{"type":"input_transcript.added","item":{"text":"keep this"}}""");
        thread = await RealtimeHistoryTests.Observe(store, thread, attachment, "handoff",
            """{"type":"delegation.created","item":{"id":"pending","type":"delegation","target":"client","content":[{"type":"input_text","text":"keep this"}]}}""");
        var detached = await store.DetachRealtimeSessionAsync(thread.Id, thread.Revision, "session", "owner", attachment, Ct);
        var session = RealtimeHistoryTests.Session(detached);
        Assert.Equal("detached", session.State);
        Assert.Equal("rejected", Assert.Single(session.History!.Handoffs).State);
        Assert.Equal("pending", Assert.Single(session.History.Frames).Disposition);
        var end = await store.BeginRealtimeEndAsync(thread.Id, detached.Revision, "session", "owner", null, Guid.NewGuid(), Ct);
        Assert.Single(RealtimeHistoryTests.Session(end.Thread).History!.Carryover);
        Assert.Empty(end.Thread.Turns);
    }

    [Fact]
    public async Task EndRetriesDefinitiveRevisionConflictAndExecutesProviderOnlyOnce()
    {
        var (storage, store, thread) = await Detached();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        storage.CompetingWriteOnce = (old, proposed) =>
        {
            var previous = store.ValidateSnapshot(old);
            var next = store.ValidateSnapshot(proposed);
            return CodexThreadStore.Encode(previous with
            {
                Revision = next.Revision, UpdatedAt = next.UpdatedAt,
                Settings = RealtimeHistoryTests.Json("""{"instructions":"concurrent reasoning update"}"""),
            });
        };
        var effects = 0;
        var operation = Guid.NewGuid();
        Task Effect(CodexRealtimeConnection? connection, CancellationToken _)
        {
            Assert.NotNull(connection);
            effects++;
            return Task.CompletedTask;
        }
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(operation, Effect, Ct));
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(operation, Effect, Ct));
        Assert.Equal(1, effects);
        var closed = await store.ReadAsync(thread.Id, Ct);
        Assert.Equal(operation, RealtimeHistoryTests.Session(closed).EndOperationId);
        Assert.Equal("concurrent reasoning update", closed.Settings.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task EndDoesNotFenceCompetingEndIntentOrDispatchAnotherProviderEffect()
    {
        var (storage, store, thread) = await Detached();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        var competingEnd = Guid.NewGuid();
        storage.CompetingWriteOnce = (_, proposed) =>
        {
            var next = store.ValidateSnapshot(proposed);
            return CodexThreadStore.Encode(next with
            {
                RealtimeSessions = [RealtimeHistoryTests.Session(next) with { EndOperationId = competingEnd }],
            });
        };
        var effects = 0;
        var status = await controller.EndAsync(Guid.NewGuid(), (_, _) =>
        {
            effects++;
            return Task.CompletedTask;
        }, Ct);
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, status);
        Assert.Equal(0, effects);
        Assert.Null(controller.Connection);
        var session = RealtimeHistoryTests.Session(await store.ReadAsync(thread.Id, Ct));
        Assert.Equal("ending", session.State);
        Assert.Equal(competingEnd, session.EndOperationId);
    }

    [Fact]
    public async Task RecoveryCannotFenceAnEndInProgressOnAnotherController()
    {
        var (_, store, thread) = await Detached();
        using var factory = new Factory();
        await using var closing = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        await using var recovering = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await closing.AttachAsync(Ct));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = 0;
        var operation = Guid.NewGuid();
        var end = closing.EndAsync(operation, async (_, ct) =>
        {
            effects++;
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        }, Ct);
        try
        {
            await entered.Task.WaitAsync(Ct);
            var before = await store.ReadAsync(thread.Id, Ct);
            foreach (var decision in new[] { CodexRealtimeRecoveryDecision.Unknown, CodexRealtimeRecoveryDecision.Open })
            {
                Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired,
                    await recovering.RecoverAsync((context, _) =>
                    {
                        Assert.Equal("ending", context.Session.State);
                        Assert.Equal(operation, context.Session.EndOperationId);
                        return Task.FromResult(decision);
                    }, cancellationToken: Ct));
                var after = await store.ReadAsync(thread.Id, Ct);
                Assert.Equal(before.Revision, after.Revision);
                Assert.Equal("ending", RealtimeHistoryTests.Session(after).State);
            }
            Assert.Single(factory.Requests);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await end);
        Assert.Equal(1, effects);
    }

    [Fact]
    public async Task RecoveryCompletesExactPersistedEndWithoutReplayingAnEffect()
    {
        var (storage, store, thread) = await Detached();
        var operation = Guid.NewGuid();
        var admission = await store.BeginRealtimeEndAsync(thread.Id, thread.Revision, "session", "owner", null, operation, Ct);
        Assert.True(admission.Admitted);
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        storage.CompetingWriteOnce = (old, proposed) =>
        {
            var previous = store.ValidateSnapshot(old);
            var next = store.ValidateSnapshot(proposed);
            return CodexThreadStore.Encode(previous with { Revision = next.Revision, UpdatedAt = next.UpdatedAt });
        };
        var probes = 0;
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.RecoverAsync((context, _) =>
        {
            probes++;
            Assert.Equal("ending", context.Session.State);
            Assert.Equal(operation, context.Session.EndOperationId);
            return Task.FromResult(CodexRealtimeRecoveryDecision.Ended);
        }, cancellationToken: Ct));
        Assert.Equal(2, probes);
        var session = RealtimeHistoryTests.Session(await store.ReadAsync(thread.Id, Ct));
        Assert.Equal("ended", session.State);
        Assert.Equal(operation, session.EndOperationId);
        Assert.Empty(factory.Requests);
    }

    [Fact]
    public async Task EndOfDrainedAttachmentPreservesPendingHandoffAndReconcilesLostCompletionReceipt()
    {
        var (storage, store, thread) = await Detached();
        using var factory = new Factory();
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(Ct));
        var attached = await store.ReadAsync(thread.Id, Ct);
        var attachment = Assert.Single(factory.Requests).AttachmentId;
        attached = await RealtimeHistoryTests.Observe(store, attached, attachment, "speech",
            """{"type":"input_transcript.added","item":{"text":"save my speech"}}""");
        await RealtimeHistoryTests.Observe(store, attached, attachment, "handoff",
            """{"type":"delegation.created","item":{"id":"pending","type":"delegation","target":"client","content":[{"type":"input_text","text":"save my speech"}]}}""");
        var effects = 0;
        var operation = Guid.NewGuid();
        Task Effect(CodexRealtimeConnection? _, CancellationToken __)
        {
            effects++;
            storage.ThrowAfterCommit = true;
            return Task.CompletedTask;
        }
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(operation, Effect, Ct));
        Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(operation, Effect, Ct));
        Assert.Equal(1, effects);
        var closed = await store.ReadAsync(thread.Id, Ct);
        var session = RealtimeHistoryTests.Session(closed);
        Assert.Equal(operation, session.EndOperationId);
        Assert.Equal("ended", session.State);
        Assert.Equal("rejected", Assert.Single(session.History!.Handoffs).State);
        Assert.Single(session.History.Carryover);
        Assert.Contains("save my speech", CodexThreadStore.RealtimeCarryoverBeforeTurn(closed, 0).Single().GetRawText());
        Assert.Empty(closed.Turns);
    }

    [Fact]
    public async Task ReplacementDuringConnectionFencesOldTransportWithoutTouchingNewOwner()
    {
        var (_, store, thread) = await Detached();
        var replacement = Guid.NewGuid();
        using var factory = new Factory { BeforeConnect = async (request, ct) =>
        {
            var current = await store.ReadAsync(thread.Id, ct);
            current = await store.RequireRealtimeHistoryRecoveryAsync(thread.Id, current.Revision, "session", "owner", request.AttachmentId, ct);
            current = await store.ConfirmRealtimeHistoryRecoveryAsync(thread.Id, current.Revision, "session", "owner", false, ct);
            await store.AttachRealtimeSessionAsync(thread.Id, current.Revision, "session", "owner", replacement, ct);
        } };
        await using var controller = new CodexRealtimeSessionController(store, thread.Id, "session", "owner", factory.Join, Policy);
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, await controller.AttachAsync(Ct));
        Assert.Equal(replacement, RealtimeHistoryTests.Session(await store.ReadAsync(thread.Id, Ct)).AttachmentId);
        Assert.Null(controller.Connection);
        Assert.Single(factory.Requests);
    }
}
