using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace tryAGI.Codex.Tests;

public sealed class CodexAppServerClientTests
{
    [Fact]
    public async Task ConnectPerformsInitializeHandshakeAndRequestsRoundTrip()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() switch
        {
            "initialize" => """{"userAgent":"codex/0.165.0"}""",
            "thread/start" => """{"thread":{"id":"t1"}}""",
            _ => null,
        };

        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions { ClientVersion = "1.2.3" }, server, ct);

        Assert.Equal("codex/0.165.0", client.InitializeResult.GetProperty("userAgent").GetString());
        var init = server.Sent[0];
        Assert.Equal("initialize", init.GetProperty("method").GetString());
        Assert.Equal("1.2.3", init.GetProperty("params").GetProperty("clientInfo").GetProperty("version").GetString());
        Assert.True(init.GetProperty("params").GetProperty("capabilities").GetProperty("experimentalApi").GetBoolean());
        Assert.Equal("initialized", server.Sent[1].GetProperty("method").GetString());
        Assert.False(server.Sent[1].TryGetProperty("id", out _));

        var result = await client.RequestAsync("thread/start", Json("""{"cwd":"/tmp"}"""), ct);
        Assert.Equal("t1", result.GetProperty("thread").GetProperty("id").GetString());
        Assert.Equal("/tmp", server.Sent[2].GetProperty("params").GetProperty("cwd").GetString());
    }

    [Fact]
    public async Task JsonNodeParametersAreSentAsWritten()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() == "turn/start" ? """{"turn":{"id":"u1"}}""" : "{}";
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);

        var result = await client.RequestAsync("turn/start", new JsonObject
        {
            ["threadId"] = "t1",
            ["input"] = CodexUserInput.ToJsonArray([new CodexTextInput("hi"), CodexImageInput.FromFileId("file_1")]),
        }, ct);
        await client.NotifyAsync("custom/ping", (JsonNode?)null, ct);

        Assert.Equal("u1", result.GetProperty("turn").GetProperty("id").GetString());
        var parameters = server.Sent[2].GetProperty("params");
        Assert.Equal("t1", parameters.GetProperty("threadId").GetString());
        Assert.Equal("""[{"type":"text","text":"hi"},{"type":"image","fileId":"file_1"}]""", parameters.GetProperty("input").GetRawText());
        var notification = server.Sent[3];
        Assert.Equal("custom/ping", notification.GetProperty("method").GetString());
        Assert.False(notification.TryGetProperty("params", out _));
        Assert.False(notification.TryGetProperty("id", out _));
    }

    [Fact]
    public async Task ThreadMetadataListPreservesScopeAndEmptyPagesWithContinuation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() switch
        {
            "initialize" => """{"userAgent":"codex/0.178.0"}""",
            "thread/metadata/list" when !request.GetProperty("params").TryGetProperty("cursor", out _) =>
                """{"data":[],"unavailableTurnIds":["u0"],"nextCursor":"opaque","future":true}""",
            "thread/metadata/list" =>
                """{"data":[{"turnId":"u0","firstSeenOrdinal":9007199254740993,"record":{"type":"futureRecord","payload":{"tag":"present"}}}],"unavailableTurnIds":[]}""",
            _ => null,
        };
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);
        var scope = new CodexAppServerThreadMetadataListParams("t0", TurnId: "u0", Limit: 8);

        var first = await client.RequestAsync(CodexAppServerMethods.ThreadMetadataList, scope, ct);
        Assert.Empty(first.Data);
        Assert.Equal(new[] { "u0" }, first.UnavailableTurnIds);
        Assert.Equal("opaque", first.NextCursor);
        Assert.True(first.AdditionalProperties!["future"].GetBoolean());

        var second = await client.RequestAsync(CodexAppServerMethods.ThreadMetadataList, scope with { Cursor = first.NextCursor }, ct);
        Assert.Null(second.NextCursor);
        var entry = Assert.Single(second.Data);
        Assert.Equal(9007199254740993L, entry.FirstSeenOrdinal);
        Assert.Null(entry.SourceItemId);
        Assert.Equal("futureRecord", entry.Record.GetProperty("type").GetString());
        Assert.Equal("present", entry.Record.GetProperty("payload").GetProperty("tag").GetString());
        var firstParams = server.Sent[2].GetProperty("params");
        Assert.False(firstParams.TryGetProperty("cursor", out _));
        var secondParams = server.Sent[3].GetProperty("params");
        Assert.Equal("t0", secondParams.GetProperty("threadId").GetString());
        Assert.Equal("u0", secondParams.GetProperty("turnId").GetString());
        Assert.Equal("opaque", secondParams.GetProperty("cursor").GetString());
        Assert.Equal(8u, secondParams.GetProperty("limit").GetUInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThreadImageReadPreservesTheTwoUntaggedResponseShapes(bool generated)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() switch
        {
            "initialize" => """{"userAgent":"codex/0.178.0"}""",
            "thread/images/read" => generated
                ? """{"result":"mock-inline-result","future":true}"""
                : """{"url":"data:image/png;base64,AA==","future":true}""",
            _ => null,
        };
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);

        var response = await client.RequestAsync(CodexAppServerMethods.ThreadImageRead,
            new CodexAppServerThreadImageReadParams("t0", "u0", "i0", generated ? 0u : 2u, "expected-key"), ct);
        Assert.Equal(generated ? "mock-inline-result" : null, response.Result);
        Assert.Equal(generated ? null : "data:image/png;base64,AA==", response.Url);
        Assert.True(response.AdditionalProperties!["future"].GetBoolean());
        Assert.DoesNotContain("mock-inline-result", response.ToString());
        Assert.DoesNotContain("base64", response.ToString());
        var p = server.Sent[2].GetProperty("params");
        Assert.Equal("t0", p.GetProperty("threadId").GetString());
        Assert.Equal("u0", p.GetProperty("turnId").GetString());
        Assert.Equal("i0", p.GetProperty("itemId").GetString());
        Assert.Equal(generated ? 0u : 2u, p.GetProperty("index").GetUInt32());
        Assert.Equal("expected-key", p.GetProperty("sourceKey").GetString());
    }

    [Fact]
    public async Task TypedMethodsRoundTripAndKeepUndeclaredMembers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() switch
        {
            "turn/start" => """{"turn":{"id":"u1","status":"inProgress","items":[],"itemsView":"full"},"futureField":7}""",
            "turn/interrupt" => "{}",
            _ => "{}",
        };
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);

        var started = await client.RequestAsync(CodexAppServerMethods.TurnStart,
            CodexAppServerTurnStartParams.Create("t1", [new CodexTextInput("hi")]) with { Effort = "low" }, ct);
        await client.RequestAsync(CodexAppServerMethods.TurnInterrupt, new CodexAppServerTurnInterruptParams("t1", "u1"), ct);

        Assert.Equal("u1", started.Turn.Id);
        Assert.Equal(CodexAppServerTurnStatus.InProgress, started.Turn.Status);
        Assert.Equal("full", started.Turn.AdditionalProperties?["itemsView"].GetString());
        Assert.Equal(7, started.AdditionalProperties?["futureField"].GetInt32());
        Assert.Equal("""{"threadId":"t1","input":[{"type":"text","text":"hi"}],"effort":"low"}""", server.Sent[2].GetProperty("params").GetRawText());
        Assert.Equal("""{"threadId":"t1","turnId":"u1"}""", server.Sent[3].GetProperty("params").GetRawText());
    }

    [Fact]
    public async Task ResultsThatDoNotMatchTheirModelFailAsAppServerErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() == "turn/start" ? """{"turn":"not an object"}""" : "{}";
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);

        await Assert.ThrowsAsync<CodexAppServerException>(() =>
            client.RequestAsync(CodexAppServerMethods.TurnStart, new CodexAppServerTurnStartParams("t1", []), ct));
    }

    [Fact]
    public void TypedNotificationsReadOnlyTheirOwnMethod()
    {
        static CodexAppServerNotification Notification(string method, string json) => new(method, Json(json));
        var completed = Notification("turn/completed", """
            {"threadId":"t1","turn":{"id":"u1","status":"failed","items":[],"error":{"message":"limit","codexErrorInfo":"usageLimitExceeded"}}}
            """);

        Assert.True(CodexAppServerNotifications.TurnCompleted.TryRead(completed, out var turn));
        Assert.Equal(CodexAppServerTurnStatus.Failed, turn.Turn.Status);
        Assert.True(turn.Turn.Error?.IsUsageLimit);
        Assert.False(CodexAppServerNotifications.TurnStarted.TryRead(completed, out _));
        Assert.True(CodexAppServerNotifications.AgentMessageDelta.TryRead(
            Notification("item/agentMessage/delta", """{"threadId":"t1","turnId":"u1","itemId":"i1","delta":"Hel"}"""), out var delta));
        Assert.Equal("Hel", delta.Delta);
        Assert.True(CodexAppServerNotifications.Error.TryRead(
            Notification("error", """{"threadId":"t1","turnId":"u1","willRetry":true,"error":{"message":"overloaded","codexErrorInfo":"serverOverloaded"}}"""), out var error));
        Assert.True(error.WillRetry);
        Assert.False(error.Error.IsUsageLimit);
    }

    [Fact]
    public async Task ErrorResponsesSurfaceCodeAndMessage()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() == "initialize" ? "{}" : null;
        server.RespondError = _ => """{"code":-32602,"message":"bad params","data":{"field":"cwd"}}""";
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);

        var ex = await Assert.ThrowsAsync<CodexAppServerException>(() => client.RequestAsync("thread/start", null, ct));
        Assert.Equal(-32602, ex.Code);
        Assert.Equal("bad params", ex.Message);
        Assert.Equal("cwd", ex.ErrorData?.GetProperty("field").GetString());
    }

    [Fact]
    public async Task OverloadedRequestsAreRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        var attempts = 0;
        server.Respond = request => request.GetProperty("method").GetString() == "initialize" || ++attempts > 1 ? "{}" : null;
        server.RespondError = _ => """{"code":-32001,"message":"overloaded"}""";
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);

        await client.RequestAsync("model/list", null, ct);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task NotificationsAreStreamedInOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = _ => "{}";
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);

        server.Push("""{"method":"turn/started","params":{"turnId":"u1"}}""");
        server.Push("not json");
        server.Push("""{"method":"turn/completed","params":{"turnId":"u1"}}""");

        var first = await client.Notifications.ReadAsync(ct);
        var second = await client.Notifications.ReadAsync(ct);
        Assert.Equal("turn/started", first.Method);
        Assert.Equal("turn/completed", second.Method);
        Assert.Equal("u1", second.Params?.GetProperty("turnId").GetString());
    }

    [Fact]
    public async Task ServerRequestsAreAnsweredByHandlerOrMethodNotFound()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = _ => "{}";
        var options = new CodexAppServerOptions
        {
            ServerRequestHandler = (request, _) => request.Method == "item/commandExecution/requestApproval"
                ? ValueTask.FromResult(Json("""{"decision":"decline"}"""))
                : throw new CodexAppServerException(CodexAppServerException.MethodNotFoundCode, "unsupported"),
        };
        await using var client = await CodexAppServerClient.ConnectAsync(options, server, ct);

        server.Push("""{"id":7,"method":"item/commandExecution/requestApproval","params":{}}""");
        var approval = await server.NextSentAsync(ct);
        Assert.Equal(7, approval.GetProperty("id").GetInt32());
        Assert.Equal("decline", approval.GetProperty("result").GetProperty("decision").GetString());

        server.Push("""{"id":"x","method":"item/tool/requestUserInput","params":{}}""");
        var rejected = await server.NextSentAsync(ct);
        Assert.Equal("x", rejected.GetProperty("id").GetString());
        Assert.Equal(-32601, rejected.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task TransportEndFailsPendingRequestsAndCompletesNotifications()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() == "initialize" ? "{}" : null;
        server.RespondError = _ => null;
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);

        var request = client.RequestAsync("turn/start", null, ct);
        await server.NextSentAsync(ct);
        server.End();

        await Assert.ThrowsAsync<CodexAppServerException>(() => request);
        await client.Completion;
        Assert.False(await client.Notifications.WaitToReadAsync(ct));
    }

    [Fact]
    public void EndpointsAreValidatedAndProcessArgumentsBuilt()
    {
        Assert.Equal(["app-server", "--disable", "hooks", "--listen", "stdio://"],
            ProcessAppServerTransport.BuildArguments(new CodexAppServerOptions { DisabledFeatures = ["hooks"] }));
        Assert.Equal(["app-server", "proxy", "--sock", "/run/codex.sock"],
            ProcessAppServerTransport.BuildArguments(new CodexAppServerOptions { Endpoint = "unix:///run/codex.sock" }));
        Assert.Equal(CodexAppServerTransportKind.WebSocket, new CodexAppServerOptions { Endpoint = "ws://127.0.0.1:4500" }.ResolveKind());
        Assert.Equal(CodexAppServerTransportKind.WebSocket, new CodexAppServerOptions { Endpoint = "wss://codex.example/rpc" }.ResolveKind());
        Assert.Throws<ArgumentException>(() => new CodexAppServerOptions { Endpoint = "ws://codex.example:4500" }.ResolveKind());
        Assert.Throws<ArgumentException>(() => new CodexAppServerOptions { Endpoint = "http://localhost" }.ResolveKind());

        var start = ProcessAppServerTransport.BuildStartInfo(new CodexAppServerOptions { ExecutablePath = "/opt/codex", CodexHome = "/tmp/home" }, isWindows: false);
        Assert.Equal("/opt/codex", start.FileName);
        Assert.Equal("/tmp/home", start.Environment["CODEX_HOME"]);
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class FakeServer : ICodexAppServerTransport
    {
        private readonly Channel<string> inbound = Channel.CreateUnbounded<string>();
        private readonly Channel<JsonElement> sent = Channel.CreateUnbounded<JsonElement>();

        public List<JsonElement> Sent { get; } = [];
        public Func<JsonElement, string?> Respond { get; set; } = _ => "{}";
        public Func<JsonElement, string?> RespondError { get; set; } = _ => """{"code":-32601,"message":"unknown"}""";

        public void Push(string line) => inbound.Writer.TryWrite(line);

        public void End() => inbound.Writer.TryComplete();

        public async Task<JsonElement> NextSentAsync(CancellationToken ct) => await sent.Reader.ReadAsync(ct);

        public Task SendAsync(string message, CancellationToken cancellationToken)
        {
            var element = Json(message);
            lock (Sent) Sent.Add(element);
            if (element.TryGetProperty("id", out var id) && element.TryGetProperty("method", out _))
            {
                var idJson = id.GetRawText();
                if (Respond(element) is { } result) Push($$"""{"id":{{idJson}},"result":{{result}}}""");
                else if (RespondError(element) is { } error) Push($$"""{"id":{{idJson}},"error":{{error}}}""");
            }

            if (Sent.Count > 2) sent.Writer.TryWrite(element);
            return Task.CompletedTask;
        }

        public IAsyncEnumerable<string> ReadMessagesAsync(CancellationToken cancellationToken) => inbound.Reader.ReadAllAsync(cancellationToken);

        public ValueTask DisposeAsync()
        {
            End();
            return ValueTask.CompletedTask;
        }
    }
}
