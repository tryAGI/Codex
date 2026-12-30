using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace tryAGI.Codex.Tests;

public sealed class CodexAppServerClientTests
{
    // Rust 0.180.0 app-server-protocol/src/protocol/v2/remote_control{,_tests}.rs
    // and app-server/src/request_processors/remote_control_processor.rs.
    [Fact]
    public async Task RemoteControlRoundTripsExperimentalContractsWithoutEnablingOnRead()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        const string status = """{"status":"connected","serverName":"fixture","installationId":"i","environmentId":null,"future":42}""";
        server.Respond = request => request.GetProperty("method").GetString() switch
        {
            "initialize" or "remoteControl/client/revoke" => "{}",
            "remoteControl/status/read" or "remoteControl/enable" or "remoteControl/disable" => status,
            "remoteControl/pairing/start" => """{"pairingCode":"fixture-code","manualPairingCode":"fixture-manual","environmentId":"env-123","expiresAt":5000000000}""",
            "remoteControl/pairing/status" => """{"claimed":true}""",
            "remoteControl/client/list" => """{"data":[{"clientId":"device","lastSeenAt":5000000000,"future":true}],"nextCursor":"next"}""",
            _ => null,
        };
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);
        var current = await client.ReadRemoteControlStatusAsync(ct);
        Assert.Equal(3, server.Sent.Count);
        Assert.False(server.Sent[2].TryGetProperty("params", out _));
        Assert.Equal(42, current.AdditionalProperties?["future"].GetInt32());
        server.Push($$"""{"method":"remoteControl/status/changed","params":{{status}}}""");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var notification = await client.Notifications.ReadAsync(timeout.Token);
        Assert.True(CodexAppServerNotifications.RemoteControlStatusChanged.TryRead(notification, out var changed));
        Assert.Equal("connected", changed.Status);
        Assert.Null(changed.EnvironmentId);

        await client.RequestAsync(CodexAppServerMethods.RemoteControlEnable, new CodexRemoteControlPreference(true), ct);
        Assert.True(server.Sent[^1].GetProperty("params").GetProperty("ephemeral").GetBoolean());
        await client.RequestAsync(CodexAppServerMethods.RemoteControlDisable, new CodexRemoteControlPreference(), ct);
        Assert.Empty(server.Sent[^1].GetProperty("params").EnumerateObject());

        var pair = await client.RequestAsync(CodexAppServerMethods.RemoteControlPairingStart,
            new CodexRemoteControlPairingStartParams(true), ct);
        Assert.True(server.Sent[^1].GetProperty("params").GetProperty("manualCode").GetBoolean());
        Assert.Equal(5000000000L, pair.ExpiresAt);
        Assert.DoesNotContain("fixture", pair.ToString());
        var check = new CodexRemoteControlPairingStatusParams(ManualPairingCode: pair.ManualPairingCode);
        Assert.DoesNotContain("fixture", check.ToString());
        var answer = await client.RequestAsync(CodexAppServerMethods.RemoteControlPairingStatus, check, ct);
        Assert.True(answer.Claimed);
        Assert.Equal("fixture-manual", server.Sent[^1].GetProperty("params").GetProperty("manualPairingCode").GetString());

        var page = await client.RequestAsync(CodexAppServerMethods.RemoteControlClientsList,
            new CodexRemoteControlClientsListParams(pair.EnvironmentId), ct);
        var parameters = server.Sent[^1].GetProperty("params");
        Assert.Equal("env-123", parameters.GetProperty("environmentId").GetString());
        foreach (var key in new[] { "cursor", "limit", "order" })
            Assert.Equal(JsonValueKind.Null, parameters.GetProperty(key).ValueKind);
        var device = Assert.Single(page.Data);
        Assert.Equal("next", page.NextCursor);
        Assert.Equal(5000000000L, device.LastSeenAt);
        Assert.True(device.AdditionalProperties?["future"].GetBoolean());
        await client.RequestAsync(CodexAppServerMethods.RemoteControlClientsRevoke,
            new CodexRemoteControlClientsRevokeParams(pair.EnvironmentId, device.ClientId), ct);
        Assert.Equal("device", server.Sent[^1].GetProperty("params").GetProperty("clientId").GetString());
        Assert.Equal("env-123", server.Sent[^1].GetProperty("params").GetProperty("environmentId").GetString());
    }

    [Fact]
    public void RemoteControlRejectsAmbiguousCodesAndMalformedPages()
    {
        var pairing = CodexAppServerMethods.RemoteControlPairingStatus.ParamsType;
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new CodexRemoteControlPairingStatusParams(), pairing));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new CodexRemoteControlPairingStatusParams("a", "b"), pairing));
        var extra = new CodexRemoteControlPairingStatusParams("a")
        {
            AdditionalProperties = new() { ["manualPairingCode"] = Json("1") },
        };
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(extra, pairing));
        var list = CodexAppServerMethods.RemoteControlClientsList.ParamsType;
        foreach (var invalid in new[]
        {
            """{"environmentId":"env","limit":-1}""", """{"environmentId":"env","limit":4294967296}""",
            """{"environmentId":"env","limit":"2"}""", """{"environmentId":"env","order":"ASC"}""",
            """{"environmentId":null}""", "{}",
        })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(invalid, list));
        var page = JsonSerializer.Deserialize("""{"environmentId":"env","cursor":"after","limit":42,"order":"desc"}""", list);
        Assert.Equal(new CodexRemoteControlClientsListParams("env", "after", 42, "desc"), page);
    }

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

    [Theory]
    [InlineData("\"-32001\"")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("1.5")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("2147483648")]
    [InlineData("-2147483649")]
    public async Task MalformedErrorCodeFailsOnlyTheCorrelatedRequest(string code)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() == "thread/start" ? null : "{}";
        server.RespondError = _ => $$$"""{"code":{{{code}}},"message":"bad code","data":{"retry":false}}""";
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);

        var error = await Assert.ThrowsAsync<CodexAppServerException>(() => client.RequestAsync("thread/start", null, ct));
        Assert.Equal(CodexAppServerException.ServerErrorCode, error.Code);
        Assert.Equal("bad code", error.Message);
        Assert.False(error.ErrorData?.GetProperty("retry").GetBoolean());
        var next = await client.RequestAsync("thread/list", null, ct);
        Assert.Equal(JsonValueKind.Object, next.ValueKind);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"code":-32602,"data":"private-details"}""")]
    [InlineData("""{"message":42,"data":"private-details"}""")]
    public async Task MalformedErrorsDoNotExposeDataAsMessage(string payload)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        server.Respond = request => request.GetProperty("method").GetString() == "initialize" ? "{}" : null;
        server.RespondError = _ => payload;
        await using var client = await CodexAppServerClient.ConnectAsync(new CodexAppServerOptions(), server, ct);
        var error = await Assert.ThrowsAsync<CodexAppServerException>(() => client.RequestAsync("thread/start", null, ct));
        Assert.Equal("Invalid App Server error response.", error.Message);
    }

    [Fact]
    public async Task UnexpectedHandlerFailuresArePrivateAndExplicitRpcErrorsArePreserved()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new FakeServer();
        var options = new CodexAppServerOptions
        {
            ServerRequestHandler = (request, _) =>
            {
                if (request.Method == "explicit")
                    throw new CodexAppServerException(-32602, "invalid params", Json("""{"field":"id"}"""));
                throw new InvalidOperationException("private-details");
            },
        };
        await using var client = await CodexAppServerClient.ConnectAsync(options, server, ct);
        server.Push("""{"id":"a","method":"unexpected"}""");
        var failure = await server.NextSentAsync(ct);
        Assert.Equal("a", failure.GetProperty("id").GetString());
        Assert.DoesNotContain("private-details", failure.GetRawText());
        Assert.Equal(CodexAppServerException.ServerErrorCode, failure.GetProperty("error").GetProperty("code").GetInt32());

        server.Push("""{"id":12,"method":"explicit"}""");
        var response = await server.NextSentAsync(ct);
        Assert.Equal(12, response.GetProperty("id").GetInt32());
        var error = response.GetProperty("error");
        Assert.Equal(-32602, error.GetProperty("code").GetInt32());
        Assert.Equal("invalid params", error.GetProperty("message").GetString());
        Assert.Equal("id", error.GetProperty("data").GetProperty("field").GetString());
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
