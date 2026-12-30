using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace tryAGI.Codex.Tests;

/// <summary>Independent scripted transport acceptance, derived from the pinned Rust lifecycle suite.</summary>
public sealed class RustParityLifecycleTests
{
    // core/tests/suite/realtime_conversation.rs: conversation_existing_call_stop_closes_only_observer_transport
    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task ExistingCallStopClosesOnlyTheObserverTransport(string version)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var store = new CodexThreadStore(new MemoryStorage(), "fixture-account");
        var thread = await store.CreateAsync(Guid.NewGuid(), Parse("{}"), ct);
        const string call = "rtc_frontend_owned";
        const string session = "observer-session";
        using var socket = new DirectRealtimeTestSocket();
        var lifecycle = Channel.CreateUnbounded<(string Name, JsonElement Body)>();
        var agent = new CodexThreadAgent(store, new NoNetworkCredentials(), new SyntheticBudget());
        var rpc = new CodexThreadRpc(store, _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]),
            Parse("{}"), (_, _, _) => throw new InvalidOperationException("Unexpected reasoning."),
            (name, body) =>
            {
                if (name is "thread/realtime/started" or "thread/realtime/closed" or "thread/realtime/error")
                    lifecycle.Writer.TryWrite((name, body.Clone()));
                return Task.CompletedTask;
            });
        rpc.EnableRealtime(async (request, token) =>
        {
            await store.CreateRealtimeSessionAsync(thread.Id, request.Thread.Revision, session, call, version, "owner", token);
            var controller = new CodexRealtimeSessionController(store, thread.Id, session, "owner", (attach, _) =>
            {
                Assert.Equal(call, attach.CallId);
                Assert.Equal(version, attach.Protocol);
                return Task.FromResult(new CodexRealtimeAttachedCall(call, new CodexRealtimeConnection(socket, 8192, version)));
            });
            return new CodexNativeRealtimeBinding(new CodexRealtimeCoordinator(store, agent, rpc, controller,
                thread.Id, session, "owner", "fixture-account", _ => throw new InvalidOperationException("Unexpected inference."),
                (_, _) => throw new InvalidOperationException("Unexpected tool."), request.CoordinatorOptions));
        });
        try
        {
            await rpc.InvokeAsync("thread/realtime/start", Parse($$"""
                {"threadId":"{{thread.Id}}","realtimeSessionId":"{{session}}","version":"{{version}}",
                 "outputModality":"audio","includeStartupContext":false,
                 "transport":{"type":"existingCall","callId":"{{call}}"} }
                """), ct);
            Assert.Equal("thread/realtime/started", (await lifecycle.Reader.ReadAsync(ct)).Name);
            await rpc.InvokeAsync("thread/realtime/stop", Parse($$"""{"threadId":"{{thread.Id}}"}"""), ct);
            var closed = await lifecycle.Reader.ReadAsync(ct);
            Assert.Equal("thread/realtime/closed", closed.Name);
            Assert.Equal("requested", closed.Body.GetProperty("reason").GetString());
            Assert.False(socket.Outgoing.Reader.TryRead(out _));
            Assert.Equal(1, socket.CloseCommands);
            Assert.Equal(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, socket.SentCloseStatus);
            Assert.Equal(string.Empty, socket.SentCloseDescription);
            Assert.Equal(1, socket.Disposals);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rpc.StopAsync(cleanup.Token);
        }
    }

    // core/tests/suite/realtime_attachment.rs: initiated_sideband_end_preserves_queued_transcript_in_history
    [Fact]
    public Task SidebandEndPreservesQueuedTranscriptExactlyOnce() => VerifyTerminalSpeechAsync(8, 32);

    // core/tests/suite/realtime_attachment.rs: frame_enrolled_v3_saves_input_even_when_legacy_flush_setting_is_false
    [Fact]
    public Task CanonicalV3SavesUnfinishedSpeechWithLegacyFlushDisabled() => VerifyTerminalSpeechAsync(1, 1);

    private static async Task VerifyTerminalSpeechAsync(int sessionCount, int capacity)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var storage = new MemoryStorage();
        var store = new CodexThreadStore(storage, "fixture-account");
        var thread = await store.CreateAsync(Guid.NewGuid(), Parse("{}"), ct);
        using var client = new CodexClient(new NoNetworkCredentials());
        var agent = new CodexThreadAgent(store, new NoNetworkCredentials(), new SyntheticBudget());
        var observed = Channel.CreateUnbounded<JsonElement>();
        var rpc = new CodexThreadRpc(store, _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]),
            Parse("{}"), (_, _, _) => throw new InvalidOperationException("Unexpected reasoning."),
            (name, body) =>
            {
                if (name is "thread/realtime/transcript/delta" or "thread/realtime/transcript/done" or "thread/realtime/error")
                    observed.Writer.TryWrite(body.Clone());
                return Task.CompletedTask;
            });
        var streams = Channel.CreateUnbounded<ChannelWriter<string>>();
        rpc.EnableRealtime(async (request, token) =>
        {
            var session = request.SessionOptions.SessionId ?? throw new InvalidOperationException("Missing session.");
            var call = "rtc_" + session;
            Assert.Equal("v3", request.SessionOptions.Protocol);
            var created = await store.CreateRealtimeSessionAsync(thread.Id, request.Thread.Revision, session, call, "v3", "owner", token);
            await store.ConfigureRealtimeHistoryAsync(thread.Id, created.Revision, session, "owner", CodexRealtimeHistoryMode.Canonical, token);
            var incoming = Channel.CreateBounded<string>(capacity);
            var outgoing = Channel.CreateBounded<string>(capacity);
            var controller = new CodexRealtimeSessionController(store, thread.Id, session, "owner",
                (attach, cancel) => client.AttachExistingRealtimeCallAsync(attach.CallId,
                    new CodexRealtimeAttachmentStream(incoming.Reader, outgoing.Writer), attach.Protocol, attach.StartBefore, cancel));
            streams.Writer.TryWrite(incoming.Writer);
            return new CodexNativeRealtimeBinding(new CodexRealtimeCoordinator(store, agent, rpc, controller,
                thread.Id, session, "owner", "fixture-account", _ => throw new InvalidOperationException("Unexpected inference."),
                (_, _) => throw new InvalidOperationException("Unexpected tool."), request.CoordinatorOptions));
        });
        try
        {
            for (var index = 0; index < sessionCount; index++)
            {
                var session = $"hangup-{index}";
                var complete = index % 2 == 1;
                var text = sessionCount == 1 ? "save this at hangup" :
                    (complete ? string.Concat(Enumerable.Repeat("completed words ", 800)) : "") + $"final words before hangup {index}";
                var flush = !complete && sessionCount > 1 ? "true" : "false";
                await rpc.InvokeAsync("thread/realtime/start", Parse($$"""
                    {"threadId":"{{thread.Id}}","realtimeSessionId":"{{session}}","version":"v3",
                     "outputModality":"audio","includeStartupContext":false,"flushTranscriptTailOnSessionEnd":{{flush}},
                     "transport":{"type":"existingCall","callId":"rtc_{{session}}"} }
                    """), ct);
                var writer = await streams.Reader.ReadAsync(ct);
                var frame = complete
                    ? $$$"""{"type":"turn.done","turn":{"role":"user","transcript":"{{{text}}}"}}"""
                    : $$$"""{"type":"input_transcript.added","item":{"text":"{{{text}}}"}}""";
                Assert.True(writer.TryWrite(frame));
                var receipt = await observed.Reader.ReadAsync(ct);
                Assert.Equal("user", receipt.GetProperty("role").GetString());
                Assert.Equal(text, receipt.GetProperty(complete ? "text" : "delta").GetString());
                await rpc.InvokeAsync("thread/realtime/stop", Parse($$"""{"threadId":"{{thread.Id}}"}"""), ct);
                writer.TryComplete();
                var reopened = await new CodexThreadStore(storage, "fixture-account").ReadAsync(thread.Id, ct);
                var inputs = CodexThreadStore.RealtimeCarryoverBeforeTurn(reopened, 0);
                Assert.Equal(index + 1, inputs.Count);
                var saved = Assert.Single(inputs, input => input.GetProperty("content").GetString()?.Contains(text, StringComparison.Ordinal) == true);
                Assert.Equal("user", saved.GetProperty("role").GetString());
                var page = await rpc.InvokeAsync("thread/realtime/list",
                    Parse($$"""{"threadId":"{{thread.Id}}","order":"position","sessionId":"{{session}}"}"""), ct);
                var rows = page.GetProperty("data").EnumerateArray().Select(row => row.GetProperty("item"));
                var item = Assert.Single(rows, row => row.GetProperty("type").GetString() == "sessionInputSaved");
                Assert.Equal(complete ? "chunk" : "sessionEnd", item.GetProperty("reason").GetString());
                Assert.Contains(text, item.GetProperty("input").GetString());
            }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rpc.StopAsync(cleanup.Token);
        }
    }

    // core/tests/suite/realtime_conversation.rs: conversation_audio_before_start_emits_error,
    // conversation_text_before_start_emits_error and conversation_second_start_replaces_runtime.
    [Theory]
    [InlineData("appendAudio")]
    [InlineData("appendText")]
    [InlineData("appendSpeech")]
    public async Task InputBeforeStartFailsWithoutOpeningTransport(string method)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new CodexThreadStore(new MemoryStorage(), "fixture-account");
        var thread = await store.CreateAsync(Guid.NewGuid(), Parse("{}"), ct);
        var rpc = new CodexThreadRpc(store, _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]),
            Parse("{}"), (_, _, _) => throw new InvalidOperationException(), (_, _) => Task.CompletedTask);
        rpc.EnableRealtime((_, _) => throw new InvalidOperationException("Unexpected transport."));
        try
        {
            var input = method == "appendAudio"
                ? Parse($$"""{"threadId":"{{thread.Id}}","audio":{"data":"AAA=","sampleRate":24000,"numChannels":1} }""")
                : Parse($$"""{"threadId":"{{thread.Id}}","text":"hello"}""");
            var error = await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
                rpc.InvokeAsync("thread/realtime/" + method, input, ct));
            Assert.Equal(-32602, error.Code);
            Assert.Equal("conversation is not running", error.Message);
            Assert.Equal(thread.Revision, (await store.ReadAsync(thread.Id, ct)).Revision);
        }
        finally { await rpc.StopAsync(ct); }
    }

    [Fact]
    public async Task SecondDirectStartDrainsOldSessionBeforeRoutingAudioToReplacement()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var store = new CodexThreadStore(new MemoryStorage(), "fixture-account");
        var thread = await store.CreateAsync(Guid.NewGuid(), Parse("{}"), ct);
        using var first = new DirectRealtimeTestSocket
        {
            FinalObservation = """{"type":"input_transcript.added","item":{"text":"prior tail"}}""",
        };
        using var second = new DirectRealtimeTestSocket();
        var events = Channel.CreateUnbounded<string>();
        var agent = new CodexThreadAgent(store, new NoNetworkCredentials(), new SyntheticBudget());
        var rpc = new CodexThreadRpc(store, _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]),
            Parse("{}"), (_, _, _) => throw new InvalidOperationException("Unexpected inference."),
            (name, body) =>
            {
                if (name == "thread/realtime/started") events.Writer.TryWrite(body.GetProperty("realtimeSessionId").GetString() ?? "");
                if (name is "thread/realtime/closed" or "thread/realtime/error") events.Writer.TryWrite(name);
                return Task.CompletedTask;
            });
        var opened = 0;
        rpc.EnableRealtime(async (request, token) =>
        {
            var session = request.SessionOptions.SessionId ?? throw new InvalidOperationException();
            var socket = session == "old" ? first : second;
            if (session == "new")
            {
                Assert.Equal(1, first.Disposals);
                var ended = Assert.Single(request.Thread.RealtimeSessions ?? []);
                Assert.Equal("ended", ended.State);
                Assert.NotNull(ended.History);
                Assert.Equal("prior tail", Assert.Single(ended.History.Frames).Text);
            }
            await store.CreateDirectRealtimeSessionAsync(thread.Id, request.Thread.Revision, session, "v3", "owner", token);
            opened++;
            socket.Incoming.Writer.TryWrite("""{"type":"session.started","session":{"id":"provider"}}""");
            var controller = CodexRealtimeSessionController.CreateDirect(store, thread.Id, session, "owner",
                (_, cancel) => CodexClient.InitializeDirectRealtimeWebSocketAsync(socket, request.SessionOptions, cancellationToken: cancel));
            return new CodexNativeRealtimeBinding(new CodexRealtimeCoordinator(store, agent, rpc, controller,
                thread.Id, session, "owner", "fixture-account", _ => throw new InvalidOperationException(),
                (_, _) => throw new InvalidOperationException(), request.CoordinatorOptions));
        });
        Task<JsonElement> Start(string session) => rpc.InvokeAsync("thread/realtime/start",
            Parse($$"""{"threadId":"{{thread.Id}}","realtimeSessionId":"{{session}}","version":"v3","outputModality":"audio"}"""), ct);
        Task<JsonElement> Audio(string frame) => rpc.InvokeAsync("thread/realtime/appendAudio",
            Parse($$"""{"threadId":"{{thread.Id}}","audio":{{frame}} }"""), ct);
        try
        {
            await Start("old");
            Assert.Equal("old", await events.Reader.ReadAsync(ct));
            await Assert.ThrowsAsync<CodexThreadRpcException>(() => Start("old"));
            await Assert.ThrowsAsync<CodexThreadRpcException>(() => Start("invalid/session"));
            foreach (var frame in new[]
            {
                """{"data":"AAA=","sampleRate":"24000","numChannels":1}""",
                """{"data":"AAA=","sampleRate":24000,"numChannels":false}""",
                """{"data":"AAA=","sampleRate":24000,"numChannels":1,"samplesPerChannel":"1"}""",
                """{"data":"AQ==","sampleRate":24000,"numChannels":1}""",
                """{"data":"","sampleRate":24000,"numChannels":1}""",
                """{"data":"AAA=","sampleRate":24000,"numChannels":1,"samplesPerChannel":2}""",
            })
                Assert.Equal(-32602, (await Assert.ThrowsAsync<CodexThreadRpcException>(() => Audio(frame))).Code);
            Assert.Equal(0, first.CloseCommands);
            Assert.Equal(1, opened);
            await Start("new");
            Assert.Equal("thread/realtime/closed", await events.Reader.ReadAsync(ct));
            Assert.Equal("new", await events.Reader.ReadAsync(ct));
            await Assert.ThrowsAsync<CodexThreadRpcException>(() => Start("old"));
            await Audio("""{"data":"AQI=","sampleRate":24000,"numChannels":1,"samplesPerChannel":1}""");
            string sent;
            do { sent = await second.Outgoing.Reader.ReadAsync(ct); }
            while (!sent.Contains("input_audio.append", StringComparison.Ordinal));
            Assert.Contains("AQI=", sent);
            Assert.Equal(2, opened);
            await rpc.InvokeAsync("thread/realtime/stop", Parse($$"""{"threadId":"{{thread.Id}}"}"""), ct);
            Assert.Equal("thread/realtime/closed", await events.Reader.ReadAsync(ct));
            Assert.Equal(1, second.CloseCommands);
            Assert.Equal(1, second.Disposals);
            Assert.All((await store.ReadAsync(thread.Id, ct)).RealtimeSessions ?? [], s => Assert.Equal("ended", s.State));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rpc.StopAsync(cleanup.Token);
        }
    }

    private sealed class MemoryStorage : ICodexThreadStorage
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, JsonElement> rows = [];

        public Task<JsonElement?> ReadAsync(Guid id, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
                return Task.FromResult(rows.TryGetValue(id, out var row) ? (JsonElement?)row.Clone() : null);
        }

        public Task<bool> CompareExchangeAsync(Guid id, long? expectedRevision, JsonElement body,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                long? revision = rows.TryGetValue(id, out var old) ? old.GetProperty("revision").GetInt64() : null;
                if (revision != expectedRevision) return Task.FromResult(false);
                rows[id] = body.Clone();
                return Task.FromResult(true);
            }
        }
    }

    private sealed class NoNetworkCredentials : ICodexCredentialProvider
    {
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Offline lifecycle tests must not acquire provider credentials.");
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("v3")]
    public async Task DirectSessionOpeningSurvivesRestart(string protocol)
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new MemoryStorage();
        var store = new CodexThreadStore(storage, "fixture-account");
        var thread = await store.CreateAsync(Guid.NewGuid(), Parse("{}"), ct);
        thread = await store.RegisterDirectRealtimeSessionAsync(thread.Id, thread.Revision, protocol, "owner", ct);
        var reopened = await new CodexThreadStore(storage, "fixture-account").ReadAsync(thread.Id, ct);
        var session = Assert.Single(reopened.RealtimeSessions ?? []);
        Assert.True(Guid.TryParseExact(session.SessionId, "D", out var uuid));
        Assert.NotEqual(thread.Id, uuid);
        Assert.Null(session.CallId);
        var opening = Assert.Single(CodexThreadStore.ProjectRealtimeTimeline(reopened).Rows);
        Assert.Equal("realtime-session-start:" + session.SessionId, opening.Id);
        Assert.Equal(session.SessionId, opening.SessionId);
    }

    [Fact]
    public async Task ErrorReceiptRejectsDifferentContentWithoutKeepingProviderText()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, store, thread, attachment) = await RealtimeHistoryTests.Setup();
        var error = new CodexRealtimeEvent("error", Parse("""{"type":"error","error":{"message":"sensitive"}}"""), 0);
        var first = await store.RecordRealtimeObservationAsync(thread.Id, thread.Revision, "session", "owner",
            attachment, "error-id", error, ct);
        var duplicate = await store.RecordRealtimeObservationAsync(thread.Id, first.Thread.Revision, "session", "owner",
            attachment, "error-id", error, ct);
        Assert.Equal(first.Thread.Revision, duplicate.Thread.Revision);
        var changed = error with { Payload = Parse("""{"type":"error","error":{"message":"different"}}""") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RecordRealtimeObservationAsync(thread.Id,
            first.Thread.Revision, "session", "owner", attachment, "error-id", changed, ct));
        var history = Assert.Single(first.Thread.RealtimeSessions ?? []).History;
        Assert.NotNull(history);
        var item = Assert.Single(history.Events, e => e.EventType == "error");
        Assert.DoesNotContain("sensitive", item.Payload?.GetRawText() ?? "");
    }

    // Rust core/tests/suite/realtime_conversation.rs: conversation_records_history_without_an_event_observer.
    // Use two logical sessions on the same backing thread and a scripted caller-owned sideband.
    // A closed stream is not proof that the logical call ended: reconcile before ending it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TwoSequentialSessionsWithoutObserverRetainOrderedSpeechExactlyOnce(bool unclean, bool providerError)
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new MemoryStorage();
        var store = new CodexThreadStore(storage, "fixture-account");
        using var settings = JsonDocument.Parse("{}");
        var thread = await store.CreateAsync(Guid.NewGuid(), settings.RootElement, ct);
        using var client = new CodexClient(new NoNetworkCredentials());
        var providerIds = new[] { "voice-1", "voice-2" };
        var sessionIds = new List<string>();
        for (var i = 0; i < providerIds.Length; i++)
        {
            var callId = "rtc_fixture_" + (i + 1);
            thread = await store.RegisterRealtimeCallAsync(thread.Id, thread.Revision, callId, "v2", "fixture-owner", ct);
            var sessionId = (thread.RealtimeSessions ?? []).Last().SessionId;
            Assert.True(Guid.TryParseExact(sessionId, "D", out var uuid));
            Assert.NotEqual(thread.Id, uuid);
            Assert.DoesNotContain(sessionId, sessionIds);
            sessionIds.Add(sessionId);
            thread = await store.ConfigureRealtimeHistoryAsync(thread.Id, thread.Revision, sessionId,
                "fixture-owner", CodexRealtimeHistoryMode.Canonical, ct);
            var incoming = Channel.CreateUnbounded<string>();
            var outgoing = Channel.CreateUnbounded<string>();
            var attachments = new List<Guid>();
            await using var controller = new CodexRealtimeSessionController(store, thread.Id, sessionId,
                "fixture-owner", async (request, cancellationToken) =>
                {
                    Assert.Equal(callId, request.CallId);
                    attachments.Add(request.AttachmentId);
                    return await client.AttachExistingRealtimeCallAsync(request.CallId,
                        new CodexRealtimeAttachmentStream(incoming.Reader, outgoing.Writer), request.Protocol,
                        request.StartBefore, cancellationToken);
                }, new CodexRealtimeReconnectOptions
                {
                    MaximumAttempts = 1, Timeout = TimeSpan.FromSeconds(5), DrainTimeout = TimeSpan.FromSeconds(2),
                    RetryDelay = TimeSpan.Zero,
                });

            Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(ct));
            await incoming.Writer.WriteAsync(JsonSerializer.Serialize(new
            {
                type = "session.updated", session = new { id = providerIds[i] },
            }), ct);
            await incoming.Writer.WriteAsync("""{"type":"response.output_text.delta","event_id":"fixture-assistant","delta":"assistant first"}""", ct);
            await incoming.Writer.WriteAsync("""{"type":"conversation.item.input_audio_transcription.delta","event_id":"fixture-user","delta":"user second"}""", ct);
            // Replay the same provider identity. Deduplication is session-scoped, not thread-scoped.
            await incoming.Writer.WriteAsync("""{"type":"conversation.item.input_audio_transcription.delta","event_id":"fixture-user","delta":"user second"}""", ct);
            if (providerError)
            {
                const string error = """{"type":"error","event_id":"fixture-error","error":{"message":"private fixture failure"}}""";
                await incoming.Writer.WriteAsync(error, ct);
                await incoming.Writer.WriteAsync(error, ct);
            }
            incoming.Writer.TryComplete(unclean ? new IOException("Synthetic transport failure.") : null);
            Assert.Equal(CodexRealtimeLifecycleStatus.Retryable, await controller.PumpAsync(cancellationToken: ct));

            var recoveredStore = new CodexThreadStore(storage, "fixture-account");
            thread = await recoveredStore.ReadAsync(thread.Id, ct);
            var fenced = (thread.RealtimeSessions ?? []).Single(s => s.SessionId == sessionId);
            Assert.Equal("recoveryRequired", fenced.State);
            Assert.Equal(new[] { "assistant first", "user second" }, fenced.History!.Frames.Select(f => f.Text));
            Assert.Empty(fenced.History.Carryover);
            Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, await controller.AttachAsync(ct));

            var checks = 0;
            Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.RecoverAsync((context, _) =>
            {
                checks++;
                Assert.Equal(sessionId, context.Session.SessionId);
                Assert.Equal(callId, context.Session.CallId);
                Assert.Equal(new[] { "assistant first", "user second" }, context.Session.History!.Frames.Select(f => f.Text));
                return Task.FromResult(CodexRealtimeRecoveryDecision.Ended);
            }, reconnect: false, cancellationToken: ct));
            Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.RecoverAsync((_, _) =>
                throw new InvalidOperationException("An already ended call must not be probed again."),
                reconnect: false, cancellationToken: ct));
            Assert.Equal(1, checks);
            Assert.Single(attachments);
            Assert.False(outgoing.Reader.TryRead(out _));

            thread = await recoveredStore.ReadAsync(thread.Id, ct);
            var ended = (thread.RealtimeSessions ?? []).Single(s => s.SessionId == sessionId);
            Assert.Equal("ended", ended.State);
            var errors = ended.History?.Events.Where(e => e.EventType == "error").ToArray() ?? [];
            if (providerError)
                Assert.DoesNotContain("private fixture failure", Assert.Single(errors).Payload?.GetRawText() ?? "");
            else
                Assert.Empty(errors);
            Assert.All(ended.History!.Frames, f => Assert.Equal("carried", f.Disposition));
            var carryover = Assert.Single(ended.History.Carryover);
            Assert.Equal(ended.History.Frames.Select(f => f.Id), carryover.SourceFrameIds);
            Assert.Contains("assistant: assistant first\nuser: user second", carryover.Input.GetProperty("content").GetString());
        }

        var reopened = await new CodexThreadStore(storage, "fixture-account").ReadAsync(thread.Id, ct);
        Assert.Equal(sessionIds, (reopened.RealtimeSessions ?? []).Select(s => s.SessionId));
        var timeline = CodexThreadStore.ProjectRealtimeTimeline(reopened);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Assert.All(timeline.Rows, row => Assert.True(seen.Add(row.Id)));
        foreach (var id in sessionIds)
        {
            var items = timeline.Rows.Where(row => row.SessionId == id).Select(row => row.Materialize()).ToArray();
            Assert.Equal("realtime-session-start:" + id, (string?)items[0]["id"]);
            Assert.Equal("realtimeSessionStarted", (string?)items[0]["type"]);
            Assert.Equal("realtimeSessionClosed", (string?)items[^1]["type"]);
            Assert.Equal(providerError ? "failed" : "ended", (string?)items[^1]["outcome"]);
            Assert.All(items, item => Assert.Equal(id, (string?)item["realtimeSessionId"]));
        }
        Assert.Empty(reopened.Turns);
        var inputs = CodexThreadStore.RealtimeCarryoverBeforeTurn(reopened, 0);
        Assert.Equal(2, inputs.Count);
        Assert.All(inputs, input => Assert.Contains("assistant: assistant first\nuser: user second",
            input.GetProperty("content").GetString()));
    }

    // core/tests/suite/realtime_conversation.rs: two_existing_calls_on_one_thread_keep_distinct_openings_and_saved_tails
    [Fact]
    public async Task ExistingCallsKeepDistinctOpeningsAndSavedTails()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new MemoryStorage();
        var store = new CodexThreadStore(storage, "fixture-account");
        var thread = await store.CreateAsync(Guid.NewGuid(), Parse("{}"), ct);
        using var client = new CodexClient(new NoNetworkCredentials());
        (string Id, string Tail)[] calls = [("rtc_first", "first tail"), ("rtc_second", "second tail")];
        foreach (var (id, tail) in calls)
        {
            thread = await store.CreateRealtimeSessionAsync(thread.Id, thread.Revision, id, id, "v3", "owner", ct);
            thread = await store.ConfigureRealtimeHistoryAsync(thread.Id, thread.Revision, id, "owner",
                CodexRealtimeHistoryMode.Canonical, ct);
            var incoming = Channel.CreateUnbounded<string>();
            var outgoing = Channel.CreateUnbounded<string>();
            await using var controller = new CodexRealtimeSessionController(store, thread.Id, id, "owner",
                async (request, token) =>
                {
                    Assert.Equal(id, request.CallId);
                    return await client.AttachExistingRealtimeCallAsync(request.CallId,
                        new CodexRealtimeAttachmentStream(incoming.Reader, outgoing.Writer), request.Protocol,
                        request.StartBefore, token);
                });
            Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await controller.AttachAsync(ct));
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pump = controller.PumpAsync((item, _) =>
            {
                if (item.Type == "input_transcript.added") received.TrySetResult();
                return Task.CompletedTask;
            }, ct);
            await incoming.Writer.WriteAsync($$$"""{"type":"session.updated","session":{"id":"{{{id}}}","instructions":"fixture"}}""", ct);
            await incoming.Writer.WriteAsync($$$"""{"type":"input_transcript.added","item":{"text":"{{{tail}}}"}}""", ct);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(CodexRealtimeLifecycleStatus.Ended, await controller.EndAsync(Guid.NewGuid(), cancellationToken: ct));
            Assert.Equal(CodexRealtimeLifecycleStatus.Cancelled, await pump);
            thread = await store.ReadAsync(thread.Id, ct);
        }

        var rpc = new CodexThreadRpc(new CodexThreadStore(storage, "fixture-account"),
            _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]), Parse("{}"),
            (_, _, _) => throw new InvalidOperationException("Unexpected reasoning request."), (_, _) => Task.CompletedTask);
        foreach (var (id, tail) in calls)
        {
            var page = await rpc.InvokeAsync("thread/realtime/list",
                Parse($$"""{"threadId":"{{thread.Id}}","order":"position","sessionId":"{{id}}","limit":20}"""), ct);
            Assert.Equal("ready", page.GetProperty("coverage").GetString());
            var items = page.GetProperty("data").EnumerateArray().Select(row => row.GetProperty("item")).ToArray();
            Assert.All(items, item => Assert.Equal(id, item.GetProperty("realtimeSessionId").GetString()));
            Assert.Single(items, item => item.GetProperty("type").GetString() == "realtimeSessionStarted");
            var saved = Assert.Single(items, item => item.GetProperty("type").GetString() == "sessionInputSaved"
                && item.GetProperty("reason").GetString() == "sessionEnd");
            var input = saved.GetProperty("input").GetString();
            Assert.Contains($"user: {tail}", input);
            Assert.DoesNotContain(calls.Single(call => call.Id != id).Tail, input);
        }
    }

    private sealed class SyntheticCredentials : ICodexCredentialProvider
    {
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new CodexCredentials("synthetic-acceptance-token", "fixture-account"));
    }

    private sealed class SyntheticBudget : ICodexUsageObserver
    {
        internal int Reserved, Completed, Incomplete, NotDispatched;
        public Task ReserveAsync(string id, string model, CancellationToken ct)
        { Interlocked.Increment(ref Reserved); return Task.CompletedTask; }
        public Task CompleteAsync(string id, string model, JsonElement response, CancellationToken ct)
        { Interlocked.Increment(ref Completed); return Task.CompletedTask; }
        public Task IncompleteAsync(string id, string model, CancellationToken ct)
        { Interlocked.Increment(ref Incomplete); return Task.CompletedTask; }
        public Task NotDispatchedAsync(string id, string model, CancellationToken ct)
        { Interlocked.Increment(ref NotDispatched); return Task.CompletedTask; }
    }

    private static JsonElement Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private sealed class SyntheticResponses : HttpMessageHandler
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<JsonElement> Requests = new();
        internal readonly System.Collections.Concurrent.ConcurrentQueue<JsonElement[]> Replies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.DoesNotContain("synthetic-acceptance-token", body.GetRawText());
            Requests.Enqueue(body);
            if (!Replies.TryDequeue(out var output))
                throw new InvalidOperationException("Unexpected reasoning request.");
            var id = "resp_fixture_" + Requests.Count;
            var frames = new List<JsonElement> { JsonSerializer.SerializeToElement(new { type = "response.created", response = new { id } }) };
            frames.AddRange(output.Select((item, output_index) => JsonSerializer.SerializeToElement(new { type = "response.output_item.done", output_index, item })));
            frames.Add(JsonSerializer.SerializeToElement(new { type = "response.completed", response = new { id, output } }));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(string.Concat(frames.Select(frame => $"data: {JsonSerializer.Serialize(frame)}\n\n")),
                    Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    [Fact]
    public async Task ObservedLiveDecisionsSelectHostRoutesOnceAndRejectRetiredAttachmentEvents()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        var storage = new MemoryStorage();
        var store = new CodexThreadStore(storage, "fixture-account");
        var defaults = JsonSerializer.SerializeToElement(new
        {
            model = "fixture-model", baseInstructions = "fixture instructions", cwd = Path.GetFullPath(Path.GetTempPath()),
            modelProvider = "openai", sandbox = "read-only", approvalPolicy = "never", approvalsReviewer = "user",
        });
        var thread = await store.CreateAsync(Guid.NewGuid(), defaults, ct);
        const string session = "decision-fixture";
        const string owner = "fixture-owner";
        thread = await store.CreateRealtimeSessionAsync(thread.Id, thread.Revision, session, "rtc_decision_fixture", "v3", owner, ct);
        using var voice = new CodexClient(new NoNetworkCredentials());
        var incoming = Channel.CreateUnbounded<string>();
        var outgoing = Channel.CreateUnbounded<string>();
        var observed = Channel.CreateUnbounded<CodexRealtimeEvent>();
        var controller = new CodexRealtimeSessionController(store, thread.Id, session, owner,
            (request, token) => voice.AttachExistingRealtimeCallAsync(request.CallId,
                new CodexRealtimeAttachmentStream(incoming.Reader, outgoing.Writer), request.Protocol, request.StartBefore, token));
        var budget = new SyntheticBudget();
        using var provider = new SyntheticResponses();
        provider.Replies.Enqueue([Parse("""{"type":"message","id":"decision_answer","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":"fixture routed reasoning"}]}""")]);
        var agent = new CodexThreadAgent(store, new SyntheticCredentials(), budget, clientFactory:
            (auth, usage) => new CodexClient(auth, handler: new NonOwningHandler(provider), usageObserver: usage));
        Task<CodexToolOutput> RejectTool(CodexToolCall _, CancellationToken __)
            => throw new InvalidOperationException("A decision does not authorize tools.");
        var rpc = new CodexThreadRpc(store, _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]), defaults,
            async (run, started, token) => (await agent.RunAsync(run.Thread.Id, run.Thread.Revision, run.TurnId, run.OwnerId,
                run.Options, run.Input, RejectTool, maximumRequests: 1, control: run.Control,
                turnStarted: (snapshot, _) => started(snapshot), validatedItem: run.ValidatedItem,
                observeAsync: run.ObserveProvider, cancellationToken: token)).Thread,
            (_, _) => Task.CompletedTask);
        await using var coordinator = new CodexRealtimeCoordinator(store, agent, rpc, controller, thread.Id,
            session, owner, "fixture-account", _ => new CodexResponseOptions("fixture-model", "fixture instructions"),
            RejectTool, new() { ChannelMode = CodexRealtimeReasoningChannelMode.BemTags });
        var policy = new CodexLiveDecisionPolicy("trigger", new("session.input_transcript.delta",
            [new("route", "Select route", ["reasoning", "speech", "none"])]), "route",
            new Dictionary<string, CodexLiveDecisionRoute>
            {
                ["reasoning"] = CodexLiveDecisionRoute.Reasoning,
                ["speech"] = CodexLiveDecisionRoute.Speech,
                ["none"] = CodexLiveDecisionRoute.None,
            });
        Task<CodexRealtimeLifecycleStatus> Pump() => coordinator.RunAsync(observer: (item, _) =>
        {
            observed.Writer.TryWrite(item);
            return Task.CompletedTask;
        }, ct: ct);
        async Task<(CodexRealtimeEvent Source, CodexRealtimeEvent Decision)> Pair(string id, string choice)
        {
            await incoming.Writer.WriteAsync(JsonSerializer.Serialize(new
                { type = "session.input_transcript.delta", event_id = id, delta = "synthetic transcript" }), ct);
            await incoming.Writer.WriteAsync(JsonSerializer.Serialize(new
            {
                type = "decision.event", source_event_id = id, source_event_type = "session.input_transcript.delta", trigger_id = "trigger",
                @event = new { type = "decision.completed", decision = new { answers = new[] { new { type = "choice", name = "route", choice } } } },
            }), ct);
            var source = await observed.Reader.ReadAsync(ct);
            var decision = await observed.Reader.ReadAsync(ct);
            Assert.Equal("session.input_transcript.delta", source.Type);
            Assert.Equal("decision.event", decision.Type);
            return (source, decision);
        }
        Task<CodexLiveDecisionAdmission?> Admit((CodexRealtimeEvent Source, CodexRealtimeEvent Decision) pair) =>
            coordinator.AdmitLiveDecisionAsync(policy, pair.Source, pair.Decision, ct);
        async Task<JsonElement> Wire()
        {
            var frame = Parse(await outgoing.Reader.ReadAsync(ct));
            Assert.Equal("session.context.append", frame.GetProperty("type").GetString());
            Assert.Equal("speakable", frame.GetProperty("channel").GetString());
            return frame;
        }

        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await coordinator.AttachAsync(ct));
        var pump = Pump();
        try
        {
            var none = await Pair("none-source", "none");
            var noAction = Assert.IsType<CodexLiveDecisionAdmission>(await Admit(none));
            Assert.True(noAction.Admitted);
            Assert.Equal(CodexLiveDecisionRoute.None, noAction.Receipt.Route);
            Assert.False((await Admit(none))!.Admitted);
            Assert.Empty((await store.ReadAsync(thread.Id, ct)).Turns);
            Assert.False(outgoing.Reader.TryRead(out _));

            var speech = await Pair("speech-source", "speech");
            var speak = Assert.IsType<CodexLiveDecisionAdmission>(await Admit(speech));
            Assert.True(speak.Admitted);
            Assert.Equal(CodexLiveDecisionRoute.Speech, speak.Receipt.Route);
            // The embedding host explicitly chooses the existing standalone speech path.
            Assert.True(coordinator.TryAppendSpeech("fixture routed speech"));
            Assert.Contains("fixture routed speech", (await Wire()).GetRawText());
            Assert.False((await Admit(speech))!.Admitted);
            Assert.Empty(provider.Requests);

            var reasoning = await Pair("reasoning-source", "reasoning");
            var reason = Assert.IsType<CodexLiveDecisionAdmission>(await Admit(reasoning));
            Assert.True(reason.Admitted);
            Assert.Equal(CodexLiveDecisionRoute.Reasoning, reason.Receipt.Route);
            Assert.Empty(provider.Requests); // Admission itself never dispatches inference.
            await rpc.InvokeAsync("thread/resume", JsonSerializer.SerializeToElement(new { threadId = thread.Id }), ct);
            await rpc.InvokeAsync("turn/start", JsonSerializer.SerializeToElement(new
            {
                threadId = thread.Id,
                input = new[] { new { type = "text", text = "fixture host-authorized reasoning" } },
            }), ct);
            Assert.Contains("fixture routed reasoning", (await Wire()).GetRawText());
            CodexThreadDocument loaded;
            do
            {
                loaded = await store.ReadAsync(thread.Id, ct);
                if (loaded.Turns is [{ Status: "completed" }]) break;
                await Task.Delay(10, ct);
            } while (true);
            Assert.Single(provider.Requests);
            Assert.Equal(1, budget.Completed);
            Assert.Equal(3, Assert.Single(loaded.RealtimeSessions!).LiveDecisionAdmissions!.Length);
            Assert.Null(Assert.Single(loaded.RealtimeSessions!).HandoffAdmissions);

            var old = await Pair("retired-source", "speech");
            Assert.Equal(CodexRealtimeLifecycleStatus.Detached, await coordinator.DetachAsync(ct));
            await pump.WaitAsync(ct);
            incoming = Channel.CreateUnbounded<string>();
            outgoing = Channel.CreateUnbounded<string>();
            Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await coordinator.AttachAsync(ct));
            pump = Pump();
            var replay = await Pair("speech-source", "speech");
            Assert.Null(await Admit(old));
            Assert.False((await Admit(replay))!.Admitted);
            Assert.False(outgoing.Reader.TryRead(out _));
            Assert.Single(provider.Requests);
            Assert.Equal(3, Assert.Single((await new CodexThreadStore(storage, "fixture-account")
                .ReadAsync(thread.Id, ct)).RealtimeSessions!).LiveDecisionAdmissions!.Length);
            Assert.Equal(CodexRealtimeLifecycleStatus.Detached, await coordinator.DetachAsync(ct));
            await pump.WaitAsync(ct);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rpc.StopAsync(cleanup.Token);
            await deadline.CancelAsync();
        }
    }

    [Theory]
    [InlineData("websocket")]
    [InlineData("webrtc")]
    [InlineData("existingCall")]
    public async Task NativeRealtimeRpcRoutesAllMethodsToTheOwnedSession(string transport)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var store = new CodexThreadStore(new MemoryStorage(), "fixture-account");
        var thread = await store.CreateAsync(Guid.NewGuid(), Parse("{}"), ct);
        var originalTurn = Guid.NewGuid();
        thread = await store.StartTurnAsync(thread.Id, thread.Revision, originalTurn, "original-owner",
            [Parse("""{"role":"user","content":"prior request"}""")], cancellationToken: ct);
        thread = await store.CompleteAsync(thread.Id, thread.Revision, originalTurn, "original-owner", "completed",
            [Parse("""{"type":"message","role":"assistant","content":[{"type":"output_text","text":"prior answer"}]}""")], ct);
        const string sessionId = "rpc-fixture-voice";
        const string owner = "rpc-fixture-owner";
        const string callId = "rtc_rpc_fixture";
        var direct = transport == "websocket";
        var incoming = Channel.CreateUnbounded<string>();
        var outgoing = Channel.CreateUnbounded<string>();
        var notices = Channel.CreateUnbounded<(string Method, JsonElement Parameters)>();
        using var socket = new DirectRealtimeTestSocket();
        using var voice = new CodexClient(new NoNetworkCredentials());
        var agent = new CodexThreadAgent(store, new NoNetworkCredentials(), new SyntheticBudget());
        var rpc = new CodexThreadRpc(store, _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]),
            Parse("{}"), (_, _, _) => throw new InvalidOperationException("Unexpected alternate reasoning executor."),
            (method, parameters) => { notices.Writer.TryWrite((method, parameters.Clone())); return Task.CompletedTask; });
        var factoryCalls = 0;
        var providerEnds = 0;
        CodexRealtimeCoordinator? coordinator = null;
        rpc.EnableRealtime(async (request, token) =>
        {
            factoryCalls++;
            Assert.Equal(thread.Id, request.Thread.Id);
            Assert.Equal(originalTurn, Assert.Single(request.Thread.Turns).Id);
            Assert.Equal("v3", request.SessionOptions.Protocol);
            Assert.Equal(direct, request.CoordinatorOptions.DirectAudio);
            Assert.Equal(sessionId, request.SessionOptions.SessionId);
            Assert.Equal(transport == "existingCall" ? "" : "explicit fixture prompt", request.SessionOptions.Instructions);
            CodexRealtimeSessionController controller;
            if (direct)
            {
                await store.CreateDirectRealtimeSessionAsync(thread.Id, request.Thread.Revision, sessionId, "v3", owner, token);
                socket.Incoming.Writer.TryWrite("""{"type":"session.started","session":{"id":"rpc-provider"}}""");
                controller = CodexRealtimeSessionController.CreateDirect(store, thread.Id, sessionId, owner,
                    (_, cancel) => CodexClient.InitializeDirectRealtimeWebSocketAsync(socket, request.SessionOptions, cancellationToken: cancel));
            }
            else
            {
                await store.CreateRealtimeSessionAsync(thread.Id, request.Thread.Revision, sessionId, callId, "v3", owner, token);
                controller = new CodexRealtimeSessionController(store, thread.Id, sessionId, owner,
                    (attach, cancel) => voice.AttachExistingRealtimeCallAsync(attach.CallId,
                        new CodexRealtimeAttachmentStream(incoming.Reader, outgoing.Writer), attach.Protocol, attach.StartBefore, cancel));
            }
            coordinator = new CodexRealtimeCoordinator(store, agent, rpc, controller, thread.Id, sessionId,
                owner, "fixture-account", _ => throw new InvalidOperationException("Unexpected inference."),
                (_, _) => throw new InvalidOperationException("Unexpected tool call."), request.CoordinatorOptions);
            return new CodexNativeRealtimeBinding(coordinator,
                transport == "webrtc" ? "synthetic-answer-sdp" : null,
                transport == "webrtc" ? (_, _) => { providerEnds++; return Task.CompletedTask; } : null);
        });

        JsonElement Parameters(object values) => JsonSerializer.SerializeToElement(values);
        var identity = Parameters(new { threadId = thread.Id });
        Task<JsonElement> Invoke(string method, JsonElement p) => rpc.InvokeAsync("thread/realtime/" + method, p, ct);
        async Task<JsonElement> Notice(string method)
        {
            while (true)
            {
                var item = await notices.Reader.ReadAsync(ct);
                if (item.Method == "thread/realtime/error") throw new InvalidOperationException("Unexpected realtime error notification.");
                if (item.Method == "thread/realtime/" + method) return item.Parameters;
            }
        }
        async Task<JsonElement> Wire(string type)
        {
            var reader = direct ? socket.Outgoing.Reader : outgoing.Reader;
            while (true)
            {
                var frame = Parse(await reader.ReadAsync(ct));
                if (frame.GetProperty("type").GetString() == type) return frame;
            }
        }
        async Task Receive(string json) => await (direct ? socket.Incoming.Writer : incoming.Writer).WriteAsync(json, ct);

        try
        {
            var voices = await Invoke("listVoices", Parse("{}"));
            Assert.Contains("cove", voices.GetProperty("voices").GetProperty("v3").EnumerateArray().Select(x => x.GetString()));
            var transportParams = new System.Text.Json.Nodes.JsonObject { ["type"] = transport };
            if (transport == "webrtc") transportParams["sdp"] = "synthetic-offer-sdp";
            if (transport == "existingCall") transportParams["callId"] = callId;
            var start = new System.Text.Json.Nodes.JsonObject
            {
                ["threadId"] = thread.Id.ToString(), ["version"] = "v3", ["outputModality"] = "audio",
                ["realtimeSessionId"] = sessionId,
                ["includeStartupContext"] = false, ["transport"] = transportParams,
            };
            if (transport != "existingCall") start["prompt"] = "explicit fixture prompt";
            await Invoke("start", JsonSerializer.SerializeToElement(start));
            var started = await Notice("started");
            Assert.Equal(thread.Id, started.GetProperty("threadId").GetGuid());
            Assert.Equal(sessionId, started.GetProperty("realtimeSessionId").GetString());
            Assert.Equal("v3", started.GetProperty("version").GetString());
            if (transport == "webrtc")
                Assert.Equal("synthetic-answer-sdp", (await Notice("sdp")).GetProperty("sdp").GetString());
            await Assert.ThrowsAsync<CodexThreadRpcException>(() => Invoke("start", JsonSerializer.SerializeToElement(start)));
            Assert.Equal(1, factoryCalls);

            var audioParams = Parameters(new { threadId = thread.Id, audio = new { data = "AQACAA==", sampleRate = 24000, numChannels = 1, samplesPerChannel = 2 } });
            if (direct)
            {
                await Invoke("appendAudio", audioParams);
                Assert.Equal("AQACAA==", (await Wire("input_audio.append")).GetProperty("audio").GetString());
                await Assert.ThrowsAsync<CodexThreadRpcException>(() => Invoke("appendAudio",
                    Parameters(new { threadId = thread.Id, audio = new { data = "AQACAA==", sampleRate = 48000, numChannels = 1 } })));
            }
            else await Assert.ThrowsAsync<CodexThreadRpcException>(() => Invoke("appendAudio", audioParams));

            await Invoke("appendText", Parameters(new { threadId = thread.Id, role = "user", text = "rpc typed input" }));
            var typed = await Wire("session.context.append");
            Assert.Equal("rpc typed input", typed.GetProperty("content")[0].GetProperty("text").GetString());
            await Invoke("appendSpeech", Parameters(new { threadId = thread.Id, text = "rpc standalone speech" }));
            var speech = await Wire("session.context.append");
            Assert.Equal("speakable", speech.GetProperty("channel").GetString());
            Assert.Equal("rpc standalone speech", speech.GetProperty("content")[0].GetProperty("text").GetString());
            Assert.False(speech.TryGetProperty("delegation_item_id", out _));

            await Receive("""{"type":"input_transcript.added","event_id":"rpc-delta","item":{"text":"rpc voice"}}""");
            await Receive("""{"type":"turn.done","event_id":"rpc-final","turn":{"role":"user","transcript":"rpc voice transcript"}}""");
            var delta = await Notice("transcript/delta");
            Assert.Equal("user", delta.GetProperty("role").GetString());
            Assert.Equal("rpc voice", delta.GetProperty("delta").GetString());
            var final = await Notice("transcript/done");
            Assert.Equal("rpc voice transcript", final.GetProperty("text").GetString());
            await Receive("""{"type":"output_audio.delta","audio":"AwAEAA=="}""");
            var heard = (await Notice("outputAudio/delta")).GetProperty("audio");
            Assert.Equal("AwAEAA==", heard.GetProperty("data").GetString());
            Assert.Equal(24000, heard.GetProperty("sampleRate").GetInt32());
            Assert.Equal(1, heard.GetProperty("numChannels").GetInt32());

            await Invoke("stop", identity);
            await Notice("closed");
            var history = await Invoke("list", Parameters(new { threadId = thread.Id, order = "position", sessionId }));
            Assert.Equal("ready", history.GetProperty("coverage").GetString());
            Assert.Contains("rpc voice transcript", history.GetProperty("data").GetRawText());
            var stored = await store.ReadAsync(thread.Id, ct);
            Assert.Equal(originalTurn, Assert.Single(stored.Turns).Id);
            Assert.Equal("ended", Assert.Single(stored.RealtimeSessions!).State);
            Assert.Equal(direct ? 1 : 0, socket.CloseCommands);
            Assert.Equal(transport == "webrtc" ? 1 : 0, providerEnds);
            await Assert.ThrowsAsync<CodexThreadRpcException>(() => Invoke("appendSpeech", Parameters(new { threadId = thread.Id, text = "after stop" })));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await rpc.StopAsync(cleanup.Token);
            if (coordinator is not null) await coordinator.DisposeAsync();
        }
    }

    // Native orchestration against synthetic transports: no real provider and no audio playback.
    [Fact]
    public async Task AudioDelegationToolFeedbackFollowupAndStandaloneSpeechStayOnOneThread()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var storage = new MemoryStorage();
        var store = new CodexThreadStore(storage, "fixture-account");
        var thread = await store.CreateAsync(Guid.NewGuid(), Parse("{}"), ct);
        const string sessionId = "fixture-voice";
        const string owner = "fixture-owner";
        thread = await store.CreateRealtimeSessionAsync(thread.Id, thread.Revision, sessionId, "rtc_fixture", "v3", owner, ct);
        thread = await store.ConfigureRealtimeHistoryAsync(thread.Id, thread.Revision, sessionId, owner,
            CodexRealtimeHistoryMode.Canonical, ct);

        var credentials = new SyntheticCredentials();
        var budget = new SyntheticBudget();
        using var provider = new SyntheticResponses();
        provider.Replies.Enqueue([
            Parse("""{"type":"reasoning","id":"rs_fixture","summary":[],"encrypted_content":"synthetic-opaque"}"""),
            Parse("""{"type":"function_call","id":"fc_fixture","call_id":"call_fixture","name":"read_fixture","arguments":"{}"}"""),
        ]);
        provider.Replies.Enqueue([Parse("""{"type":"message","id":"msg_first","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":"fixture answer one"}]}""")]);
        provider.Replies.Enqueue([Parse("""{"type":"message","id":"msg_second","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":"fixture answer two"}]}""")]);
        // The reasoning client is created per turn. Keep one shared synthetic transport alive.
        var agent = new CodexThreadAgent(store, credentials, budget, clientFactory:
            (auth, usage) => new CodexClient(auth, handler: new NonOwningHandler(provider), usageObserver: usage));
        var rpc = new CodexThreadRpc(store, _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]),
            Parse("{}"), (_, _, _) => throw new InvalidOperationException("Unexpected alternate reasoning executor."),
            (_, _) => Task.CompletedTask);
        using var voice = new CodexClient(new NoNetworkCredentials());
        var incoming = Channel.CreateUnbounded<string>();
        var outgoing = Channel.CreateUnbounded<string>();
        var heard = Channel.CreateUnbounded<byte[]>();
        var controller = new CodexRealtimeSessionController(store, thread.Id, sessionId, owner,
            (request, token) => voice.AttachExistingRealtimeCallAsync(request.CallId,
                new CodexRealtimeAttachmentStream(incoming.Reader, outgoing.Writer), request.Protocol,
                request.StartBefore, token));
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolCount = 0;
        var tool = Parse("""{"type":"function","name":"read_fixture","parameters":{"type":"object","properties":{},"additionalProperties":false}}""");
        await using var coordinator = new CodexRealtimeCoordinator(store, agent, rpc, controller, thread.Id, sessionId,
            owner, "fixture-account", _ => new CodexResponseOptions("fixture-model", "fixture instructions")
            {
                Identity = new("fixture-reasoning", thread.Id.ToString(), Guid.NewGuid().ToString()),
                Tools = [tool],
            }, async (call, token) =>
            {
                Assert.Equal("read_fixture", call.Name);
                Assert.Equal("call_fixture", call.Id);
                Assert.Equal("{}", call.Input);
                Interlocked.Increment(ref toolCount);
                toolStarted.TrySetResult();
                await releaseTool.Task.WaitAsync(token);
                return new CodexToolOutput("synthetic tool receipt");
            }, new CodexRealtimeCoordinatorOptions { DirectAudio = true, ChannelMode = CodexRealtimeReasoningChannelMode.BemTags });

        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await coordinator.AttachAsync(ct));
        var pump = coordinator.RunAsync(audioObserver: (item, _) =>
        {
            Assert.NotNull(item.Audio);
            heard.Writer.TryWrite(item.Audio!.Pcm16.ToArray());
            return Task.CompletedTask;
        }, ct: ct);
        var trace = new List<JsonElement>();

        async Task<JsonElement> Wire(Func<JsonElement, bool> match)
        {
            while (true)
            {
                var frame = Parse(await outgoing.Reader.ReadAsync(ct));
                trace.Add(frame);
                if (match(frame)) return frame;
            }
        }

        static string? Type(JsonElement frame) => frame.GetProperty("type").GetString();
        static string? Text(JsonElement frame) => frame.TryGetProperty("content", out var content)
            ? content.EnumerateArray().Select(item => item.GetProperty("text").GetString()).FirstOrDefault()
            : null;
        async Task Send(string json) => await incoming.Writer.WriteAsync(json, ct);
        async Task WaitUntil(Func<bool> predicate)
        {
            while (!predicate())
            {
                if (coordinator.ReasoningFailure is { } error) throw new InvalidOperationException("Native reasoning failed.", error);
                if (pump.IsCompleted) throw new InvalidOperationException("Native realtime pump ended early.", pump.Exception);
                await Task.Delay(10, ct);
            }
        }
        async Task<CodexThreadDocument> WaitTurns(int count)
        {
            while (true)
            {
                var current = await store.ReadAsync(thread.Id, ct);
                if (current.Turns.Length == count && current.Turns.All(t => t.Status == "completed")) return current;
                if (coordinator.ReasoningFailure is { } error) throw new InvalidOperationException("Native reasoning failed.", error);
                await Task.Delay(10, ct);
            }
        }

        try
        {
            await WaitUntil(() => coordinator.TryAppendAudio(new byte[] { 0, 0, 1, 0 }));
            var audio = await Wire(frame => Type(frame) == "input_audio.append");
            Assert.Equal("AAABAA==", audio.GetProperty("audio").GetString());
            await Send("""{"type":"input_transcript.added","event_id":"fixture-transcript","item":{"text":"read fixture"}}""");
            const string handoff = """{"type":"delegation.created","event_id":"fixture-handoff-1","item":{"type":"delegation","id":"handoff_one","target":"client","content":[{"type":"input_text","text":"read fixture"}]}}""";
            await Send(handoff);
            await WaitUntil(() => toolStarted.Task.IsCompleted);
            await Send(handoff);
            Assert.True(coordinator.TryAppendAudio(new byte[] { 2, 0, 3, 0 }));
            var duringTool = await Wire(frame => Type(frame) == "input_audio.append");
            Assert.Equal("AgADAA==", duringTool.GetProperty("audio").GetString());
            await Send("""{"type":"output_audio.delta","audio":"BAAFAA=="}""");
            Assert.Equal(new byte[] { 4, 0, 5, 0 }, await heard.Reader.ReadAsync(ct));
            Assert.Single(provider.Requests);
            Assert.False(releaseTool.Task.IsCompleted);

            releaseTool.TrySetResult();
            var first = await Wire(frame => Type(frame) == "delegation.context.append" && Text(frame)!.Contains("fixture answer one"));
            Assert.Equal("handoff_one", first.GetProperty("delegation_item_id").GetString());
            Assert.Equal("speakable", first.GetProperty("channel").GetString());
            await Send("""{"type":"output_audio.delta","audio":"BgAHAA=="}""");
            Assert.Equal(new byte[] { 6, 0, 7, 0 }, await heard.Reader.ReadAsync(ct));
            var completed = await WaitTurns(1);
            Assert.Equal(1, toolCount);
            Assert.Equal(2, provider.Requests.Count);
            Assert.Contains("synthetic-opaque", provider.Requests.Last().GetRawText());
            Assert.Contains("synthetic tool receipt", provider.Requests.Last().GetRawText());

            Assert.True(coordinator.TryAppendSpeech("fixture unsolicited speech"));
            var standalone = await Wire(frame => Type(frame) == "session.context.append" && Text(frame) == "fixture unsolicited speech");
            Assert.Equal("speakable", standalone.GetProperty("channel").GetString());
            Assert.False(standalone.TryGetProperty("delegation_item_id", out _));
            await Send("""{"type":"output_audio.delta","audio":"CAAJAA=="}""");
            Assert.Equal(new byte[] { 8, 0, 9, 0 }, await heard.Reader.ReadAsync(ct));
            Assert.Equal(2, provider.Requests.Count);
            Assert.Single((await store.ReadAsync(thread.Id, ct)).Turns);

            await Send("""{"type":"delegation.created","event_id":"fixture-handoff-2","item":{"type":"delegation","id":"handoff_two","target":"client","content":[{"type":"input_text","text":"follow up"}]}}""");
            var second = await Wire(frame => Type(frame) == "delegation.context.append" && Text(frame)!.Contains("fixture answer two"));
            Assert.Equal("handoff_two", second.GetProperty("delegation_item_id").GetString());
            var final = await WaitTurns(2);
            Assert.Equal(completed.Turns[0].Id, final.Turns[0].Id);
            Assert.Equal(3, provider.Requests.Count);
            Assert.Contains("fixture answer one", provider.Requests.Last().GetRawText());
            Assert.Equal(2, final.RealtimeSessions!.Single().HandoffAdmissions!.Length);
            Assert.Equal(1, toolCount);
            Assert.Equal(3, budget.Reserved);
            Assert.Equal(3, budget.Completed);
            Assert.Equal(0, budget.Incomplete);
            Assert.Equal(0, budget.NotDispatched);
            Assert.Equal(CodexRealtimeLifecycleStatus.Detached, await coordinator.DetachAsync(ct));
            await pump.WaitAsync(ct);
        }
        finally
        {
            releaseTool.TrySetResult();
            await deadline.CancelAsync();
        }
    }


    // Pinned Rust core/tests/suite/realtime_conversation.rs:
    // conversation_webrtc_live_reconnects_sideband_after_unclean_disconnect.
    // This exercises the native controller/coordinator with a synthetic sideband, not live WebRTC.
    [Fact]
    public async Task RecoveredSidebandAdmitsNewHandoffOnlyAfterDurableTranscript()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var store = new CodexThreadStore(new MemoryStorage(), "fixture-account");
        var thread = await store.CreateAsync(Guid.NewGuid(), Parse("{}"), ct);
        const string session = "reconnect-fixture";
        const string call = "rtc_reconnect_fixture";
        const string owner = "fixture-owner";
        thread = await store.CreateRealtimeSessionAsync(thread.Id, thread.Revision, session, call, "v3", owner, ct);
        thread = await store.ConfigureRealtimeHistoryAsync(thread.Id, thread.Revision, session, owner,
            CodexRealtimeHistoryMode.Canonical, ct);
        using var provider = new SyntheticResponses();
        provider.Replies.Enqueue([Parse("""{"type":"message","id":"msg_after_recovery","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":"recovered answer"}]}""")]);
        var budget = new SyntheticBudget();
        var credentials = new SyntheticCredentials();
        var agent = new CodexThreadAgent(store, credentials, budget, clientFactory:
            (auth, usage) => new CodexClient(auth, handler: new NonOwningHandler(provider), usageObserver: usage));
        var rpc = new CodexThreadRpc(store, _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]),
            Parse("{}"), (_, _, _) => throw new InvalidOperationException("Unexpected alternate executor."),
            (_, _) => Task.CompletedTask);
        using var voice = new CodexClient(new NoNetworkCredentials());
        var inputs = new[] { Channel.CreateUnbounded<string>(), Channel.CreateUnbounded<string>() };
        var outputs = new[] { Channel.CreateUnbounded<string>(), Channel.CreateUnbounded<string>() };
        var requests = new List<CodexRealtimeAttachRequest>();
        var controller = new CodexRealtimeSessionController(store, thread.Id, session, owner,
            (request, token) =>
            {
                Assert.Equal(call, request.CallId);
                var index = requests.Count;
                requests.Add(request);
                return voice.AttachExistingRealtimeCallAsync(request.CallId,
                    new CodexRealtimeAttachmentStream(inputs[index].Reader, outputs[index].Writer),
                    request.Protocol, request.StartBefore, token);
            }, new CodexRealtimeReconnectOptions
            {
                MaximumAttempts = 1, Timeout = TimeSpan.FromSeconds(3),
                DrainTimeout = TimeSpan.FromSeconds(2), RetryDelay = TimeSpan.Zero,
            });
        await using var coordinator = new CodexRealtimeCoordinator(store, agent, rpc, controller,
            thread.Id, session, owner, "fixture-account",
            _ => new CodexResponseOptions("fixture-model", "fixture instructions")
            {
                Identity = new("fixture-reasoning", thread.Id.ToString(), Guid.NewGuid().ToString()),
            }, (_, _) => throw new InvalidOperationException("No tool was advertised."),
            new CodexRealtimeCoordinatorOptions { ChannelMode = CodexRealtimeReasoningChannelMode.BemTags });

        const string first = """{"type":"input_transcript.added","event_id":"before","item":{"text":"before disconnect "}}""";
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached, await coordinator.AttachAsync(ct));
        var firstPump = coordinator.RunAsync(ct: ct);
        await inputs[0].Writer.WriteAsync(first, ct);
        inputs[0].Writer.TryComplete(new IOException("Synthetic sideband loss."));
        Assert.Equal(CodexRealtimeLifecycleStatus.Retryable, await firstPump.WaitAsync(ct));
        var fenced = await store.ReadAsync(thread.Id, ct);
        var state = Assert.Single(fenced.RealtimeSessions!);
        Assert.Equal("recoveryRequired", state.State);
        Assert.Equal("before disconnect ", Assert.Single(state.History!.Frames).Text);
        Assert.Empty(fenced.Turns);
        Assert.Empty(provider.Requests);
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired, await coordinator.AttachAsync(ct));
        Assert.Single(requests);
        Assert.Equal(CodexRealtimeLifecycleStatus.HistoryRecoveryRequired,
            await controller.RecoverAsync((_, _) => Task.FromResult(CodexRealtimeRecoveryDecision.Unknown),
                cancellationToken: ct));
        Assert.Single(requests);
        Assert.Equal(CodexRealtimeLifecycleStatus.Attached,
            await controller.RecoverAsync((context, _) =>
            {
                Assert.Equal(session, context.Session.SessionId);
                Assert.Equal(call, context.Session.CallId);
                Assert.Equal("before disconnect ", Assert.Single(context.Session.History!.Frames).Text);
                return Task.FromResult(CodexRealtimeRecoveryDecision.Open);
            }, cancellationToken: ct));
        Assert.Equal(2, requests.Count);
        Assert.NotEqual(requests[0].AttachmentId, requests[1].AttachmentId);

        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPump = coordinator.RunAsync(observer: async (item, token) =>
        {
            if (item.Payload.TryGetProperty("event_id", out var eventId) && eventId.GetString() == "after")
            {
                // The observer must see the committed transcript, never an optimistic projection.
                var saved = await store.ReadAsync(thread.Id, token);
                Assert.Contains("after reconnect", string.Concat(Assert.Single(saved.RealtimeSessions!).History!.Frames.Select(f => f.Text)));
                observed.TrySetResult();
            }
        }, ct: ct);
        await inputs[1].Writer.WriteAsync(first, ct); // Provider replay on a new attachment.
        await inputs[1].Writer.WriteAsync("""{"type":"input_transcript.added","event_id":"after","item":{"text":"after reconnect"}}""", ct);
        await observed.Task.WaitAsync(ct);
        const string handoff = """{"type":"delegation.created","event_id":"handoff-after","item":{"type":"delegation","id":"recovered-handoff","target":"client","content":[{"type":"input_text","text":"summarize"}]}}""";
        await inputs[1].Writer.WriteAsync(handoff, ct);
        await inputs[1].Writer.WriteAsync(handoff, ct);

        try
        {
            while (true)
            {
                var frame = Parse(await outputs[1].Reader.ReadAsync(ct));
                if (frame.GetProperty("type").GetString() != "delegation.context.append") continue;
                Assert.Equal("recovered-handoff", frame.GetProperty("delegation_item_id").GetString());
                Assert.Contains("recovered answer", frame.GetRawText());
                break;
            }
            CodexThreadDocument final;
            while (true)
            {
                if (coordinator.ReasoningFailure is { } error) throw new InvalidOperationException("Recovered reasoning failed.", error);
                final = await store.ReadAsync(thread.Id, ct);
                if (final.Turns.Length == 1 && final.Turns[0].Status == "completed") break;
                await Task.Delay(10, ct);
            }
            var input = Assert.Single(provider.Requests).GetRawText();
            Assert.Contains("before disconnect", input);
            Assert.Contains("after reconnect", input);
            Assert.Equal(1, input.Split("before disconnect", StringSplitOptions.None).Length - 1);
            var history = Assert.Single(final.RealtimeSessions!);
            Assert.Single(history.HandoffAdmissions!);
            Assert.Equal("recovered-handoff", history.HandoffAdmissions![0].HandoffId);
            Assert.False(outputs[0].Reader.TryRead(out _));
            Assert.Equal(1, budget.Reserved);
            Assert.Equal(1, budget.Completed);
            Assert.Equal(0, budget.Incomplete);
            Assert.Equal(CodexRealtimeLifecycleStatus.Detached, await coordinator.DetachAsync(ct));
            await secondPump.WaitAsync(ct);
        }
        finally { await deadline.CancelAsync(); }
    }

    // HttpClient disposes its handler per client. A new adapter borrows the shared synthetic fixture.
    private sealed class NonOwningHandler(HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker invoker = new(inner, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => invoker.SendAsync(request, ct);
        protected override void Dispose(bool disposing)
        {
            if (disposing) invoker.Dispose();
            base.Dispose(disposing);
        }
    }
}
