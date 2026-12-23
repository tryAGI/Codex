using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex.Tests;

public sealed class CodexResponsesWebSocketTests
{
    private static readonly CodexResponsesIdentity Identity = new("session", "thread", "turn");
    private sealed class Credentials : ICodexCredentialProvider
    {
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(new CodexCredentials("token", "account"));
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + Completed("sse") + "\n\n", Encoding.UTF8, "text/event-stream"),
            });
        }
    }

    private sealed class Observer : ICodexUsageObserver
    {
        internal int Completed, Incomplete, NotDispatched;
        public Task ReserveAsync(string requestId, string model, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteAsync(string requestId, string model, JsonElement response, CancellationToken ct)
        { Completed++; return Task.CompletedTask; }
        public Task IncompleteAsync(string requestId, string model, CancellationToken ct)
        { Incomplete++; return Task.CompletedTask; }
        public Task NotDispatchedAsync(string requestId, string model, CancellationToken ct)
        { NotDispatched++; return Task.CompletedTask; }
    }

    private sealed class Socket(params string?[] messages) : WebSocket
    {
        private readonly Queue<string?> queue = new(messages);
        private WebSocketState state = WebSocketState.Open;
        internal readonly List<JsonObject> Frames = [];
        public override WebSocketState State => state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => state = WebSocketState.Aborted;
        public override void Dispose() => state = WebSocketState.Closed;
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
        { Dispose(); return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
        { Dispose(); return Task.CompletedTask; }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Frames.Add(JsonNode.Parse(Encoding.UTF8.GetString(buffer.AsSpan()))!.AsObject());
            return Task.CompletedTask;
        }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!queue.TryDequeue(out var message) || message is null)
            {
                state = WebSocketState.CloseReceived;
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            }
            var bytes = Encoding.UTF8.GetBytes(message);
            bytes.CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true));
        }
    }

    private static string Completed(string id, string output = "[]") =>
        "{\"type\":\"response.completed\",\"response\":{\"id\":\"" + id + "\",\"output\":" + output + "}}";

    private static JsonElement Item(string json) => JsonSerializer.Deserialize<JsonElement>(json);
    private static readonly JsonElement User = Item("""{"type":"message","role":"user","content":[{"type":"input_text","text":"hello"}]}""");
    private static readonly JsonElement Reasoning = Item("""{"type":"reasoning","encrypted_content":"opaque","summary":[]}""");
    private static readonly JsonElement Tool = Item("""{"type":"function_call_output","call_id":"call","output":"receipt"}""");

    private static async Task Read(CodexClient client, CodexResponseOptions settings, params JsonElement[] input)
    {
        await foreach (var _ in client.StreamResponseAsync(settings, input, TestContext.Current.CancellationToken)) { }
    }

    [Fact]
    public async Task ConnectOnlySendsNothingAndFirstIndependentRequestReusesTheHandshake()
    {
        var socket = new Socket(Completed("first"));
        var count = 0;
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
        {
            count++;
            return Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket));
        }) { IndependentRequests = true };
        using var client = new CodexClient(new Credentials());
        var ct = TestContext.Current.CancellationToken;
        Assert.True(await client.ConnectResponsesAsync(session, "model", ct));
        Assert.True(await client.ConnectResponsesAsync(session, "model", ct));
        Assert.Empty(socket.Frames);
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        var points = new List<CodexResponseDiagnostic>();
        await foreach (var _ in client.StreamResponseAsync(settings, [User], ct, points.Add)) { }
        Assert.Single(socket.Frames);
        Assert.Equal(1, count);
        Assert.Contains(points, p => p.Phase == "transport.reused");
        Assert.Contains(points, p => p.Phase == "request.body_ready");
        Assert.Contains(points, p => p.Phase == "request.credentials_ready");
    }

    [Fact]
    public async Task IndependentRequestsShareOnlyTheSocketAndKeepEachTurnIdentity()
    {
        var first = new Socket(Completed("one"), Completed("two"));
        var second = new Socket(Completed("three"));
        var third = new Socket(Completed("four"));
        var connections = new Queue<Socket>([first, second, third]);
        await using var session = new CodexResponsesWebSocketSession((request, _) =>
        {
            Assert.False(request.Headers.Contains("x-codex-turn-metadata"));
            Assert.False(request.Headers.Contains("thread-id"));
            Assert.NotNull(request.Headers.Authorization);
            return Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(connections.Dequeue(), ["old-state"]));
        }) { IndependentRequests = true };
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        using (var client = new CodexClient(new Credentials()))
            await Read(client, settings, User);
        var points = new List<CodexResponseDiagnostic>();
        using var next = new CodexClient(new Credentials());
        var changed = settings with { Identity = new("other", "another", "next") };
        await foreach (var _ in next.StreamResponseAsync(changed, [User], TestContext.Current.CancellationToken, points.Add)) { }
        Assert.Equal(2, first.Frames.Count);
        var frame = first.Frames[1];
        Assert.False(frame.ContainsKey("previous_response_id"));
        Assert.Equal("next", frame["client_metadata"]?["turn_id"]?.GetValue<string>());
        Assert.DoesNotContain("old-state", frame.ToJsonString());
        Assert.Contains(points, p => p.Phase == "transport.reused");
        Assert.True(points.FindIndex(p => p.Phase == "transport.sent") > points.FindIndex(p => p.Phase == "transport.websocket"));
        Assert.True(points.FindIndex(p => p.Phase == "transport.first_frame") > points.FindIndex(p => p.Phase == "transport.sent"));
        await Read(next, changed with { Model = "new-model" }, User);
        Assert.Equal(WebSocketState.Closed, first.State);
        using var rotated = new CodexClient(new RotatedCredentials());
        await Read(rotated, changed with { Model = "new-model" }, User);
        Assert.Equal(WebSocketState.Closed, second.State);
        Assert.Single(third.Frames);
    }

    private sealed class RotatedCredentials : ICodexCredentialProvider
    {
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(new CodexCredentials("rotated", "account"));
    }

    [Fact]
    public void ExplicitTurnHistoryUsesNativeContextDeltasWithoutDeveloperAuthority()
    {
        var history = new CodexUntrustedContext();
        var map = Item("""{"selection":{"kind":"untrusted","value":"abc"}}""");
        Assert.Equal(2, history.RenderTurn(User, map).Length);
        Assert.Single(history.RenderTurn(User));
        Assert.Throws<CodexThreadRpcException>(() => history.RenderTurn(User,
            Item("""{"selection":{"kind":"application","value":"abc"}}""")));
        Assert.Single(history.RenderTurn(User, map));
        Assert.Single(history.RenderTurn(User, Item("{}")));
        Assert.Equal(2, history.RenderTurn(User, map).Length);
    }

    [Fact]
    public async Task Rust0179MatchesEngineScopesAndReleasesBufferingWithoutRetry()
    {
        var socket = new Socket(
            """{"type":"response.created","response":{"id":"one"}}""",
            """{"type":"response.metadata","metadata":{"type":"safety_buffering","use_cases":["review"],"reasons":[]}}""",
            """{"type":"response.metadata","metadata":{"type":"safety_buffering_released"}}""",
            """{"type":"responsesapi.websocket_timing","timing_metrics":{"response_id":"one","critical_path":{"scope":"response","num_engine_calls":1,"engine_iapi_total_ms":18.5,"sampling_and_stream_total_ms":7},"pre_visible_inference":{"version":1,"complete":true,"boundary":"response_end","num_engine_calls":1,"engine_service_ttft_ms":9,"engine_service_sampling_ms":5}}}""",
            Completed("one"), Completed("two"));
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
            Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket, FasterModel: "fast")));
        using var client = new CodexClient(new Credentials(), handler: new Handler());
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        var events = new List<CodexResponseEvent>();
        await foreach (var item in client.StreamResponseAsync(settings, [User], TestContext.Current.CancellationToken))
            events.Add(item);
        Assert.Equal("fast", events[1].SafetyBuffering?.RetryModel);
        Assert.False(events[2].SafetyBuffering?.Active);
        Assert.Equal(11.5, events[^1].EngineTiming?.FirstTokenMs);
        Assert.Equal(7d, events[^1].EngineTiming?.GenerationMs);
        Assert.Equal(9d, events[^1].EngineTiming?.PreVisible?.FirstTokenMs);
        Assert.Single(socket.Frames);
        await foreach (var item in client.StreamResponseAsync(settings, [User, User], TestContext.Current.CancellationToken))
            Assert.Null(item.EngineTiming);
    }

    [Fact]
    public void Rust0179RejectsAmbiguousMeasurementsAndHonorsExplicitRetryNull()
    {
        var timing = Item("""{"timing_metrics":{"response_id":"one","critical_path":{"scope":"response","num_engine_calls":1,"engine_iapi_total_ms":12,"sampling_and_stream_total_ms":3}}}""");
        var tracker = new CodexEngineTimingTracker();
        tracker.Observe("responsesapi.websocket_timing", timing);
        Assert.Null(tracker.Match("one"));
        tracker.Observe("response.created", Item("{}"));
        Assert.Null(tracker.Match("other"));
        Assert.Equal(9d, tracker.Match("one")?.FirstTokenMs);
        tracker.Observe("responsesapi.websocket_timing", timing);
        Assert.Null(tracker.Match("one"));
        var buffering = CodexSafetyBuffering.Read("response.metadata",
            Item("""{"safety_buffering":{"use_cases":[],"reasons":[],"retry_model":null}}"""), "fast");
        Assert.NotNull(buffering);
        Assert.Null(buffering.RetryModel);
    }

    [Fact]
    public async Task Rust0172CountryTravelsOnContinuationButCacheTtlChangeRequiresFullInput()
    {
        var socket = new Socket(Completed("first"), Completed("second"), Completed("third"));
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
            Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket)));
        using var client = new CodexClient(new Credentials(), handler: new Handler());
        var settings = new CodexResponseOptions("model", "instructions")
        {
            Identity = Identity,
            WebSocketSession = session,
            PromptCacheTtl = CodexPromptCacheTtl.ThirtyMinutes,
            RequestCountry = "US",
        };

        await Read(client, settings, User);
        await Read(client, settings with { RequestCountry = "XX" }, User, User);
        await Read(client, settings with { RequestCountry = "CA", PromptCacheTtl = CodexPromptCacheTtl.TwelveHours }, User, User, User);

        Assert.Equal(3, socket.Frames.Count);
        Assert.Equal("US", socket.Frames[0]["request_country"]!.GetValue<string>());
        Assert.Equal("30m", socket.Frames[0]["prompt_cache_options"]!["ttl"]!.GetValue<string>());
        Assert.Equal("first", socket.Frames[1]["previous_response_id"]!.GetValue<string>());
        Assert.True(socket.Frames[1].ContainsKey("request_country"));
        Assert.Null(socket.Frames[1]["request_country"]);
        Assert.Single(socket.Frames[1]["input"]!.AsArray());
        Assert.False(socket.Frames[2].ContainsKey("previous_response_id"));
        Assert.Equal("CA", socket.Frames[2]["request_country"]!.GetValue<string>());
        Assert.Equal("12h", socket.Frames[2]["prompt_cache_options"]!["ttl"]!.GetValue<string>());
        Assert.Equal(3, socket.Frames[2]["input"]!.AsArray().Count);
    }

    [Fact]
    public async Task SparseCompletionPreservesRawReceiptAndUsesStreamedEncryptedItemsForContinuation()
    {
        var socket = new Socket(
            """{"type":"response.completed","response":{"id":"warm"}}""",
            """{"type":"response.output_item.done","item":{"type":"reasoning","encrypted_content":"opaque","summary":[]}}""",
            """{"type":"response.completed","response":{"id":"first","usage":{"output_tokens":2}}}""",
            """{"type":"response.completed","response":{"id":"second"}}""");
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
            Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket)));
        var observer = new Observer();
        using var client = new CodexClient(new Credentials(), handler: new Handler(), usageObserver: observer);
        var settings = new CodexResponseOptions("model", "instructions")
        { Identity = Identity, WebSocketSession = session, PrewarmWebSocket = true };
        CodexResponseEvent? terminal = null;
        await foreach (var item in client.StreamResponseAsync(settings, [User], TestContext.Current.CancellationToken))
            if (item.Type == "response.completed") terminal = item;
        Assert.NotNull(terminal);
        Assert.False(terminal.Payload.GetProperty("response").TryGetProperty("output", out _));
        Assert.True(JsonElement.DeepEquals(Reasoning, Assert.Single(terminal.CompletedOutput!)));
        await Read(client, settings, User, Reasoning, Tool);
        Assert.Equal(2, observer.Completed);
        Assert.Equal("first", socket.Frames[2]["previous_response_id"]!.GetValue<string>());
        Assert.Equal(Tool.GetRawText(), Assert.Single(socket.Frames[2]["input"]!.AsArray())!.ToJsonString());
    }

    [Theory]
    [InlineData("""{"type":"response.output_item.added","output_index":0,"item":{"id":"unfinished","type":"message","role":"assistant","content":[]}}""")]
    [InlineData("""{"type":"response.output_text.delta","item_id":"unfinished","delta":"partial"}""")]
    public async Task SparseTerminalCannotHideUnfinishedOutput(string preview)
    {
        var socket = new Socket(preview, """{"type":"response.completed","response":{"id":"first"}}""");
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
            Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket)));
        var observer = new Observer();
        using var client = new CodexClient(new Credentials(), handler: new Handler(), usageObserver: observer);
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        var exception = await Assert.ThrowsAsync<CodexProtocolException>(() => Read(client, settings, User));
        Assert.Contains("unfinished_streamed_output", exception.Message);
        Assert.Equal(1, observer.Completed); // Provider receipt was observed, but no validated output escaped.
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Fact]
    public async Task RustPrewarmAndTurnMetadataUseSequentialCutoffWithoutBreakingContinuation()
    {
        var socket = new Socket(Completed("warm"), Completed("first"), Completed("second"));
        await using var session = new CodexResponsesWebSocketSession((request, _) =>
        {
            using var metadata = JsonDocument.Parse(Assert.Single(request.Headers.GetValues("x-codex-turn-metadata")));
            Assert.Equal("prewarm", metadata.RootElement.GetProperty("request_kind").GetString());
            return Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket));
        });
        using var client = new CodexClient(new Credentials(), handler: new Handler());
        var settings = new CodexResponseOptions("model", "instructions")
        {
            Identity = Identity, WebSocketSession = session, PrewarmWebSocket = true,
            ReasoningSummary = "auto", ConcurrentReasoningSummaries = true,
        };
        await Read(client, settings, User);
        await Read(client, settings with { ConcurrentReasoningSummaries = false }, User, Tool);
        Assert.Equal(3, socket.Frames.Count);
        for (var i = 0; i < socket.Frames.Count; i++)
        {
            var frame = socket.Frames[i];
            using var metadata = JsonDocument.Parse(frame["client_metadata"]!["x-codex-turn-metadata"]!.GetValue<string>());
            Assert.Equal(i == 0 ? "prewarm" : "turn", metadata.RootElement.GetProperty("request_kind").GetString());
            Assert.Equal(Identity.TurnId, metadata.RootElement.GetProperty("turn_id").GetString());
            if (i < 2) Assert.Equal("sequential_cutoff", frame["stream_options"]!["reasoning_summary_delivery"]!.GetValue<string>());
            else Assert.Null(frame["stream_options"]);
        }
        Assert.False(socket.Frames[0]["generate"]!.GetValue<bool>());
        Assert.Equal("warm", socket.Frames[1]["previous_response_id"]!.GetValue<string>());
        Assert.Empty(socket.Frames[1]["input"]!.AsArray());
        Assert.Equal("first", socket.Frames[2]["previous_response_id"]!.GetValue<string>());
        Assert.Single(socket.Frames[2]["input"]!.AsArray());
    }

    [Fact]
    public async Task PrewarmAndContinuationUseExactPrefixAndKeepEncryptedOutput()
    {
        var socket = new Socket(Completed("warm"), Completed("first", "[" + Reasoning.GetRawText() + "]"), Completed("second"));
        var calls = 0;
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
        {
            calls++;
            return Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket, ["sticky"]));
        });
        var observer = new Observer();
        var handler = new Handler();
        using var client = new CodexClient(new Credentials(), usageObserver: observer, handler: handler);
        var settings = new CodexResponseOptions("model", "instructions")
        { Identity = Identity, WebSocketSession = session, PrewarmWebSocket = true };
        await Read(client, settings, User);
        await Read(client, settings, User, Reasoning, Tool);
        Assert.Equal(1, calls);
        Assert.Equal(0, handler.Calls);
        Assert.Equal(2, observer.Completed);
        Assert.Equal(0, observer.Incomplete);
        Assert.Equal(3, socket.Frames.Count);
        Assert.False(socket.Frames[0]["generate"]!.GetValue<bool>());
        Assert.Equal("response.create", socket.Frames[0]["type"]!.GetValue<string>());
        Assert.Single(socket.Frames[0]["input"]!.AsArray());
        Assert.Equal("warm", socket.Frames[1]["previous_response_id"]!.GetValue<string>());
        Assert.Empty(socket.Frames[1]["input"]!.AsArray());
        Assert.Equal("first", socket.Frames[2]["previous_response_id"]!.GetValue<string>());
        Assert.Equal(Tool.GetRawText(), socket.Frames[2]["input"]!.AsArray()[0]!.ToJsonString());
        Assert.All(socket.Frames, frame => Assert.Equal("sticky", frame["client_metadata"]!["x-codex-turn-state"]!.GetValue<string>()));
    }

    [Fact]
    public async Task PrewarmMetadataCapturesStickyStateForSubsequentRequests()
    {
        var socket = new Socket(
            """{"type":"response.metadata","response_id":"warm","headers":{"X-Codex-Turn-State":["sticky-from-stream"]}}""",
            Completed("warm"),
            """{"type":"response.metadata","response_id":"first","headers":{"x-codex-turn-state":"ignored-replacement"}}""",
            Completed("first"), Completed("second"));
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
            Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket)));
        using var client = new CodexClient(new Credentials(), handler: new Handler());
        var settings = new CodexResponseOptions("model", "instructions")
        { Identity = Identity, WebSocketSession = session, PrewarmWebSocket = true };
        await Read(client, settings, User);
        await Read(client, settings, User, Tool);
        Assert.Null(socket.Frames[0]["client_metadata"]!["x-codex-turn-state"]);
        Assert.Equal("sticky-from-stream", socket.Frames[1]["client_metadata"]!["x-codex-turn-state"]!.GetValue<string>());
        Assert.Equal("sticky-from-stream", socket.Frames[2]["client_metadata"]!["x-codex-turn-state"]!.GetValue<string>());
    }

    [Fact]
    public async Task PriorTerminalCannotSettleAnotherReservationOnReusedSocket()
    {
        var socket = new Socket(Completed("first"), Completed("first"), Completed("second"));
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
            Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket)));
        var observer = new Observer();
        var handler = new Handler();
        using var client = new CodexClient(new Credentials(), usageObserver: observer, handler: handler);
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        await Read(client, settings, User);
        var failure = await Assert.ThrowsAsync<CodexProtocolException>(() => Read(client, settings, User, Tool));
        Assert.Contains("retired_response_id", failure.Message);
        Assert.Equal(1, observer.Completed);
        Assert.Equal(1, observer.Incomplete);
        Assert.Equal(0, handler.Calls);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Fact]
    public async Task ConflictingResponseIdAndMissingTerminalIdNeverAuthorizeOutput()
    {
        foreach (var terminal in new[] { Completed("different"), """{"type":"response.completed","response":{"output":[]}}""" })
        {
            var socket = new Socket("""{"type":"response.created","response":{"id":"expected"}}""", terminal);
            await using var session = new CodexResponsesWebSocketSession((_, _) =>
                Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket)));
            var observer = new Observer();
            var handler = new Handler();
            using var client = new CodexClient(new Credentials(), usageObserver: observer, handler: handler);
            var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
            await Assert.ThrowsAsync<CodexProtocolException>(() => Read(client, settings, User));
            Assert.Equal(0, observer.Completed);
            Assert.Equal(1, observer.Incomplete);
            Assert.Equal(0, handler.Calls);
        }
    }

    [Fact]
    public async Task ChangedPropertiesOrTurnDoNotUsePriorResponseId()
    {
        var first = new Socket(Completed("first"), Completed("second"));
        var second = new Socket(Completed("third"));
        var calls = 0;
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
            Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(++calls == 1 ? first : second)));
        using var client = new CodexClient(new Credentials(), handler: new Handler());
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        await Read(client, settings, User);
        await Read(client, settings with { ReasoningEffort = "high" }, User, Tool);
        Assert.Null(first.Frames[1]["previous_response_id"]);
        Assert.Equal(2, first.Frames[1]["input"]!.AsArray().Count);
        await Read(client, settings with { Identity = Identity with { TurnId = "new-turn" } }, User);
        Assert.Equal(2, calls);
        Assert.Null(second.Frames[0]["previous_response_id"]);
        Assert.Equal(WebSocketState.Closed, first.State);
    }

    private sealed class TestClock : TimeProvider
    {
        internal TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(2, 5)]
    [InlineData(8, 8)]
    public async Task TransientHandshakeCooldownExpiresWithoutReplayingRequests(int advice, int minutes)
    {
        var clock = new TestClock();
        var socket = new Socket(Completed("recovered"));
        var calls = 0;
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
        {
            if (++calls == 1) throw new CodexResponsesWebSocketSession.HandshakeFallback(false, TimeSpan.FromMinutes(advice));
            return Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket));
        }, clock);
        var handler = new Handler();
        using var client = new CodexClient(new Credentials(), handler: handler);
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        await Read(client, settings, User);
        clock.Elapsed = TimeSpan.FromMinutes(minutes) - TimeSpan.FromTicks(1);
        await Read(client, settings, User);
        Assert.Equal(1, calls);
        clock.Elapsed = TimeSpan.FromMinutes(minutes);
        await Read(client, settings, User);
        Assert.Equal(2, calls);
        Assert.Equal(2, handler.Calls);
        Assert.Single(socket.Frames);
    }

    [Fact]
    public async Task UpgradeRejectionLastsForTheSession()
    {
        var clock = new TestClock();
        var calls = 0;
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
        {
            calls++;
            throw new CodexResponsesWebSocketSession.HandshakeFallback(true);
        }, clock);
        var handler = new Handler();
        using var client = new CodexClient(new Credentials(), handler: handler);
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        await Read(client, settings, User);
        clock.Elapsed = TimeSpan.FromHours(1);
        await Read(client, settings with { Identity = Identity with { TurnId = "next" } }, User);
        Assert.Equal(1, calls);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public void ProviderRequestIdPreferenceIsIndependentOfHeaderOrder()
    {
        var headers = new Dictionary<string, IEnumerable<string>>
        {
            ["X-MS-Request-Id"] = ["ms"],
            ["x-openai-request-id"] = ["openai"],
            ["X-OAI-Request-ID"] = ["oai"],
            ["x-request-id"] = ["invalid header"],
        };
        Assert.Equal("oai", CodexResponseDiagnostics.PreferredRequestId(headers));
        headers["x-request-id"] = ["first"];
        Assert.Equal("first", CodexResponseDiagnostics.PreferredRequestId(headers));
        Assert.Null(CodexResponseDiagnostics.PreferredRequestId(null));
    }

    [Fact]
    public async Task FailedHandshakeFallsBackBeforeGenerationOnly()
    {
        var calls = 0;
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
        {
            calls++;
            return Task.FromResult<CodexResponsesWebSocketSession.Connection?>(null);
        });
        var handler = new Handler();
        var observer = new Observer();
        using var client = new CodexClient(new Credentials(), usageObserver: observer, handler: handler);
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        await Read(client, settings, User);
        await Read(client, settings, User);
        Assert.Equal(1, calls);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(2, observer.Completed);
    }

    [Fact]
    public async Task PartialGenerationDisconnectRequiresExplicitFreshRequest()
    {
        var broken = new Socket(Completed("prior"),
            """{"type":"response.created","response":{"id":"ongoing"}}""",
            """{"type":"response.output_text.delta","item_id":"message","delta":"partial"}""", null);
        var fresh = new Socket(Completed("next"));
        var connections = 0;
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
            Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(++connections == 1 ? broken : fresh)));
        var handler = new Handler();
        var observer = new Observer();
        using var client = new CodexClient(new Credentials(), usageObserver: observer, handler: handler);
        var settings = new CodexResponseOptions("model", "instructions") { Identity = Identity, WebSocketSession = session };
        await Read(client, settings, User);
        var seen = new List<string>();
        await Assert.ThrowsAsync<CodexProtocolException>(async () =>
        {
            await foreach (var item in client.StreamResponseAsync(settings, [User, User], TestContext.Current.CancellationToken))
                seen.Add(item.Type);
        });
        Assert.Single(seen, type => type == "response.output_text.delta");
        Assert.Equal(1, connections);
        Assert.Equal(2, broken.Frames.Count);
        Assert.Equal(WebSocketState.Closed, broken.State);
        Assert.Equal(1, observer.Incomplete);
        Assert.Equal(1, observer.Completed);
        await Read(client, settings, User, User);
        Assert.Equal(2, connections);
        Assert.Equal(0, handler.Calls);
        Assert.Equal(2, observer.Completed);
        var frame = Assert.Single(fresh.Frames);
        Assert.False(frame.ContainsKey("previous_response_id"));
        Assert.Equal(2, frame["input"]?.AsArray().Count);
        Assert.DoesNotContain("partial", frame.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAfterDispatchNeverFallsBack(bool prewarm)
    {
        var socket = new Socket((string?)null);
        await using var session = new CodexResponsesWebSocketSession((_, _) =>
            Task.FromResult<CodexResponsesWebSocketSession.Connection?>(new(socket)));
        var handler = new Handler();
        var observer = new Observer();
        using var client = new CodexClient(new Credentials(), usageObserver: observer, handler: handler);
        var settings = new CodexResponseOptions("model", "instructions")
        { Identity = Identity, WebSocketSession = session, PrewarmWebSocket = prewarm };
        await Assert.ThrowsAsync<CodexProtocolException>(() => Read(client, settings, User));
        Assert.Equal(0, handler.Calls);
        Assert.Equal(0, observer.Completed);
        Assert.Equal(1, observer.Incomplete);
        Assert.Single(socket.Frames);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }
}
