using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex.Tests;

public sealed class CodexMcpModernTests
{
    private static readonly Uri Endpoint = new("https://mcp.example.test/mcp");
    private const string Modern = CodexMcpClient.ModernProtocolVersion;
    private const string Legacy = CodexMcpClient.LegacyProtocolVersion;
    private const string Discovery = """
        {"resultType":"complete","supportedVersions":["2026-07-28"],"capabilities":{"tools":{},"resources":{}},
        "_meta":{"io.modelcontextprotocol/serverInfo":{"name":"modern-test","version":"1"}},"ttlMs":0,"cacheScope":"private"}
        """;
    private const string LegacyInfo = """
        {"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"legacy","version":"1"}}
        """;

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static HttpResponseMessage Reply(JsonElement request, string value, bool error = false,
        HttpStatusCode status = HttpStatusCode.OK, bool sse = false, bool unrelated = false)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = unrelated ? -999 : request.GetProperty("id").GetInt64(),
            [error ? "error" : "result"] = JsonNode.Parse(value),
        }.ToJsonString();
        return new(status)
        {
            Content = new StringContent(sse ? "event: message\ndata: " + body + "\n\n" : body,
                Encoding.UTF8, sse ? "text/event-stream" : "application/json"),
        };
    }

    private static ValueTask<bool> Allow(CodexMcpRequest request, CancellationToken ct) => ValueTask.FromResult(true);

    private static CodexMcpClient Client(CodexMcpHttpTransport transport) =>
        new(transport, Allow, null, new CodexMcpProtocolOptions(CodexMcpProtocolMode.V20260728));

    [Fact]
    public async Task ExpiredLegacySessionRequiresNewGenerationAndNeverReplaysTool()
    {
        var ct = TestContext.Current.CancellationToken;
        var scope = new CodexMcpConnectionScope("account", "connection", "fixture");
        var registration = new CodexMcpRegistration(scope, 1, new string('a', 64));
        var calls = new List<string>();
        var opens = 0;
        await using var pool = new CodexMcpConnectionPool(async (registered, token) =>
        {
            opens++;
            var transport = new CodexMcpHttpTransport(Endpoint, async (http, cancel) =>
            {
                var body = Json(await (http.Content ?? throw new InvalidOperationException()).ReadAsStringAsync(cancel));
                var method = body.GetProperty("method").GetString();
                if (registered.Revision == 2) Assert.False(http.Headers.Contains("Mcp-Session-Id"));
                switch (method)
                {
                    case "server/discover":
                        return registered.Revision == 1
                            ? Reply(body, """{"code":-32601,"message":"legacy"}""", error: true)
                            : Reply(body, TaskDiscovery);
                    case "initialize":
                        var initialized = Reply(body, LegacyInfo);
                        initialized.Headers.Add("Mcp-Session-Id", "legacy-only");
                        return initialized;
                    case "notifications/initialized":
                        return new HttpResponseMessage(HttpStatusCode.Accepted);
                    case "tools/call":
                        calls.Add(body.GetProperty("params").GetProperty("name").GetString() ?? "");
                        if (registered.Revision == 2) return Reply(body, TaskSeed);
                        Assert.Equal("legacy-only", Assert.Single(http.Headers.GetValues("Mcp-Session-Id")));
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "tasks/get":
                        return Reply(body, """{"resultType":"complete","taskId":"research-7","status":"completed","result":{"content":[]}}""");
                    default:
                        throw new InvalidOperationException("Unexpected request after session expiry.");
                }
            });
            var client = Client(transport);
            try
            {
                await client.InitializeAsync("test", "1", token);
                return client;
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        });
        await pool.ConfigureAsync(registration, ct);
        var first = await pool.OpenAsync(scope, 1, ct);
        Assert.Equal(Legacy, first.ServerInfo?.ProtocolVersion);
        await Assert.ThrowsAnyAsync<IOException>(() => first.CallToolAsync("original", cancellationToken: ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.OpenAsync(scope, 1, ct));
        Assert.Equal(1, opens);
        await pool.ConfigureAsync(registration with { Revision = 2 }, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.OpenAsync(scope, 1, ct));
        var next = await pool.OpenAsync(scope, 2, ct);
        Assert.Equal(Modern, next.ServerInfo?.ProtocolVersion);
        Assert.Equal(new[] { "original" }, calls);
        var result = await next.CallToolWithTasksAsync("new_request", null, TimeSpan.FromSeconds(5), cancellationToken: ct);
        Assert.Empty(result.GetProperty("content").EnumerateArray());
        Assert.Equal(new[] { "original", "new_request" }, calls);
        Assert.Equal(2, opens);
    }

    [Fact]
    public async Task LegacyInitializationNeedsSeparateApprovalAfterHttpPrevalidation()
    {
        var ct = TestContext.Current.CancellationToken;
        var requests = 0;
        var approvals = new List<string>();
        await using var transport = new CodexMcpHttpTransport(Endpoint, (_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }) { AllowLegacyHttpDiscoveryFallback = true };
        await using var client = new CodexMcpClient(transport, (request, _) =>
        {
            approvals.Add(request.Method);
            return ValueTask.FromResult(request.Method == "server/discover");
        }, null, new CodexMcpProtocolOptions(CodexMcpProtocolMode.V20260728));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.InitializeAsync("test", "1", ct));
        Assert.Equal(new[] { "server/discover", "initialize" }, approvals);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task HttpPrevalidationOptInNeverReplaysFailedToolPosts()
    {
        var ct = TestContext.Current.CancellationToken;
        var methods = new List<string>();
        await using var transport = new CodexMcpHttpTransport(Endpoint, async (http, token) =>
        {
            var body = Json(await (http.Content ?? throw new InvalidOperationException()).ReadAsStringAsync(token));
            var method = body.GetProperty("method").GetString() ?? throw new InvalidOperationException();
            methods.Add(method);
            return method == "server/discover" ? Reply(body, Discovery) :
                new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("legacy MCP endpoint") };
        }) { AllowLegacyHttpDiscoveryFallback = true };
        await using var client = Client(transport);
        await client.InitializeAsync("test", "1", ct);
        await Assert.ThrowsAnyAsync<IOException>(() => client.CallToolAsync("echo", cancellationToken: ct));
        Assert.Equal(new[] { "server/discover", "tools/call" }, methods);
    }

    // Rust rmcp-client/tests/mcp_2026_discovery.rs, legacy HTTP prevalidation and plain 404/405.
    private const string TaskDiscovery = """
        {"resultType":"complete","supportedVersions":["2026-07-28"],
         "capabilities":{"tools":{},"extensions":{"io.modelcontextprotocol/tasks":{}}}}
        """;
    private const string TaskSeed = """{"resultType":"task","taskId":"research-7","status":"working","pollIntervalMs":1}""";

    [Fact]
    public async Task RemoteCancellationDismissesPendingTaskInputWithoutPostingAnAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        var prompted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dismissed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var polls = 0;
        await using var transport = new CodexMcpHttpTransport(Endpoint, async (http, token) =>
        {
            var body = Json(await (http.Content ?? throw new InvalidOperationException()).ReadAsStringAsync(token));
            var method = body.GetProperty("method").GetString();
            if (method == "server/discover") return Reply(body, TaskDiscovery);
            if (method == "tools/call") return Reply(body, TaskSeed);
            Assert.Equal("tasks/get", method);
            if (++polls == 1)
                return Reply(body, """
                    {"resultType":"complete","taskId":"research-7","status":"input_required",
                     "inputRequests":{"confirm":{"method":"elicitation/create","params":{"message":"Continue?","requestedSchema":{"type":"object"}}}}}
                    """);
            await prompted.Task.WaitAsync(token);
            return Reply(body, """{"resultType":"complete","taskId":"research-7","status":"cancelled"}""");
        });
        await using var client = new CodexMcpClient(transport, Allow, null,
            new CodexMcpProtocolOptions(CodexMcpProtocolMode.V20260728, EnableFormElicitation: true));
        await client.InitializeAsync("test", "1", ct);
        await Assert.ThrowsAsync<CodexProtocolException>(() => client.CallToolWithTasksAsync("research", null,
            TimeSpan.FromSeconds(5), async (_, token) =>
            {
                prompted.SetResult(true);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { dismissed.TrySetResult(true); }
                return null;
            }, cancellationToken: ct));
        Assert.True(await dismissed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(2, polls);
    }

    // Rust rmcp-client/tests/mcp_2026_mrtr_tasks.rs
    [Fact]
    public async Task NegotiatedTaskKeepsIdentityAndDoesNotRepeatAcknowledgedInputOrCall()
    {
        var ct = TestContext.Current.CancellationToken;
        var methods = new List<string>();
        var approvals = new List<string>();
        var prompts = 0;
        const string input = """
            {"resultType":"complete","taskId":"research-7","status":"input_required",
             "inputRequests":{"confirm":{"method":"elicitation/create","params":{"mode":"form","message":"Continue?","requestedSchema":{"type":"object"}}}}}
            """;
        await using var transport = new CodexMcpHttpTransport(Endpoint, async (http, token) =>
        {
            var body = Json(await (http.Content ?? throw new InvalidOperationException()).ReadAsStringAsync(token));
            var method = body.GetProperty("method").GetString() ?? throw new InvalidOperationException();
            methods.Add(method);
            if (method == "server/discover") return Reply(body, TaskDiscovery);
            var args = body.GetProperty("params");
            var meta = args.GetProperty("_meta");
            Assert.Equal("caller", meta.GetProperty("requestContext").GetString());
            Assert.Equal(JsonValueKind.Object, meta.GetProperty("io.modelcontextprotocol/clientCapabilities")
                .GetProperty("extensions").GetProperty("io.modelcontextprotocol/tasks").ValueKind);
            if (method == "tools/call") return Reply(body, TaskSeed);
            Assert.Equal("research-7", args.GetProperty("taskId").GetString());
            Assert.Equal("research-7", Assert.Single(http.Headers.GetValues("Mcp-Name")));
            if (method == "tasks/update")
            {
                Assert.Equal("decline", args.GetProperty("inputResponses").GetProperty("confirm").GetProperty("action").GetString());
                return Reply(body, """{"resultType":"complete"}""");
            }
            Assert.Equal("tasks/get", method);
            return Reply(body, methods.Count < 6 ? input :
                """{"resultType":"complete","taskId":"research-7","status":"completed","result":{"_meta":{"receipt":"issued"}}}""");
        });
        await using var client = new CodexMcpClient(transport, (request, _) =>
        {
            approvals.Add(request.Method);
            return ValueTask.FromResult(true);
        }, null, new CodexMcpProtocolOptions(CodexMcpProtocolMode.V20260728, EnableFormElicitation: true));
        await client.InitializeAsync("test", "1", ct);
        var result = await client.CallToolWithTasksAsync("research", null, TimeSpan.FromSeconds(5), (request, _) =>
        {
            prompts++;
            Assert.Equal("research-7", request.RequestState);
            return Task.FromResult<JsonElement?>(Json("""{"confirm":{"action":"decline"}}"""));
        }, Json("""{"requestContext":"caller"}"""), cancellationToken: ct);
        Assert.Equal(1, prompts);
        Assert.Empty(result.GetProperty("content").EnumerateArray());
        Assert.Equal("issued", result.GetProperty("_meta").GetProperty("receipt").GetString());
        Assert.Equal(new[] { "server/discover", "tools/call", "tasks/get", "tasks/update", "tasks/get", "tasks/get" }, methods);
        Assert.Equal(methods, approvals);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("timeout")]
    [InlineData("unnegotiated")]
    [InlineData("remote-cancel")]
    public async Task ToolTaskNeverReplaysOrAcceptsForeignResults(string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        var methods = new List<string>();
        await using var transport = new CodexMcpHttpTransport(Endpoint, async (http, token) =>
        {
            var body = Json(await (http.Content ?? throw new InvalidOperationException()).ReadAsStringAsync(token));
            var method = body.GetProperty("method").GetString() ?? throw new InvalidOperationException();
            methods.Add(method);
            if (method == "server/discover") return Reply(body, scenario == "unnegotiated" ? Discovery : TaskDiscovery);
            if (method == "tools/call") return Reply(body, scenario == "timeout"
                ? TaskSeed.Replace("Ms\":1", "Ms\":60000", StringComparison.Ordinal) : TaskSeed);
            Assert.Equal("research-7", body.GetProperty("params").GetProperty("taskId").GetString());
            if (method == "tasks/cancel") return Reply(body, """{"resultType":"complete"}""");
            return Reply(body, scenario == "remote-cancel"
                ? """{"resultType":"complete","taskId":"research-7","status":"cancelled"}"""
                : """{"resultType":"complete","taskId":"someone-else","status":"completed","result":{"content":[]}}""");
        });
        await using var client = Client(transport);
        await client.InitializeAsync("test", "1", ct);
        Task<JsonElement> Call() => client.CallToolWithTasksAsync("research", null,
            TimeSpan.FromSeconds(scenario == "timeout" ? 1 : 5), cancellationToken: ct);
        if (scenario == "unnegotiated")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(Call);
            Assert.Equal(new[] { "server/discover" }, methods);
            return;
        }
        if (scenario == "timeout") await Assert.ThrowsAsync<TimeoutException>(Call);
        else await Assert.ThrowsAsync<CodexProtocolException>(Call);
        Assert.Single(methods, method => method == "tools/call");
        Assert.Equal(scenario != "remote-cancel", methods.Contains("tasks/cancel"));
    }

    [Theory]
    [InlineData(400, "")]
    [InlineData(400, "Bad Request")]
    [InlineData(400, "[ERROR] Expected initialize")]
    [InlineData(404, "legacy MCP endpoint")]
    [InlineData(405, "legacy MCP endpoint")]
    [InlineData(406, "")]
    [InlineData(415, "Unsupported Media Type")]
    [InlineData(422, "Unexpected message, expect initialize request")]
    public async Task AdmittedPlainDiscoveryRejectionDiscardsSessionAndNegotiatesOnce(int status, string text)
    {
        var ct = TestContext.Current.CancellationToken;
        var methods = new List<string>();
        await using var transport = new CodexMcpHttpTransport(Endpoint, async (http, token) =>
        {
            var body = Json(await (http.Content ?? throw new InvalidOperationException()).ReadAsStringAsync(token));
            var method = body.GetProperty("method").GetString() ?? throw new InvalidOperationException();
            methods.Add(method);
            Assert.False(http.Headers.Contains("Mcp-Session-Id"));
            if (method == "server/discover")
            {
                var rejection = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text) };
                rejection.Headers.Add("Mcp-Session-Id", "discard");
                return rejection;
            }
            if (method == "initialize")
            {
                Assert.False(body.GetProperty("params").TryGetProperty("_meta", out _));
                return Reply(body, LegacyInfo);
            }
            Assert.Equal("notifications/initialized", method);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }) { AllowLegacyHttpDiscoveryFallback = true };
        await using var client = Client(transport);
        Assert.Equal(Legacy, (await client.InitializeAsync("test", "1", ct)).ProtocolVersion);
        Assert.Equal(new[] { "server/discover", "initialize", "notifications/initialized" }, methods);
    }

    [Theory]
    [InlineData(false, 404, "legacy MCP endpoint", null)]
    [InlineData(true, 404, "legacy MCP endpoint", "WWW-Authenticate")]
    [InlineData(true, 422, "Unexpected message, expect initialize request", "Proxy-Authenticate")]
    [InlineData(true, 400, "Bad Request", "WWW-Authenticate")]
    [InlineData(true, 403, "Bad Request", null)]
    [InlineData(true, 405, "unrelated failure", null)]
    [InlineData(true, 400, "{\"error\":{\"code\":-32022}}", null)]
    [InlineData(true, 415, "oversized", null)]
    public async Task PlainDiscoveryFallbackRequiresHostOptInAndExactUnchallengedEvidence(
        bool enabled, int status, string text, string? challenge)
    {
        var ct = TestContext.Current.CancellationToken;
        var count = 0;
        await using var transport = new CodexMcpHttpTransport(Endpoint, (_, _) =>
        {
            count++;
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(text == "oversized" ? "Unsupported Media Type" + new string(' ', 1024) : text),
            };
            if (challenge is not null) response.Headers.Add(challenge, "Bearer");
            return Task.FromResult(response);
        }) { AllowLegacyHttpDiscoveryFallback = enabled };
        await using var client = Client(transport);
        await Assert.ThrowsAsync<CodexMcpHttpException>(() => client.InitializeAsync("test", "1", ct));
        Assert.Equal(1, count);
        Assert.Equal(CodexMcpState.Faulted, client.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModernDiscoverUsesSelfContainedMetadataWithoutInitializeOrSession(bool sse)
    {
        var ct = TestContext.Current.CancellationToken;
        var methods = new List<string>();
        await using var transport = new CodexMcpHttpTransport(Endpoint, async (http, token) =>
        {
            var body = Json(await http.Content!.ReadAsStringAsync(token));
            var method = body.GetProperty("method").GetString()!;
            methods.Add(method);
            Assert.Equal(Modern, Assert.Single(http.Headers.GetValues("MCP-Protocol-Version")));
            Assert.Equal(method, Assert.Single(http.Headers.GetValues("Mcp-Method")));
            Assert.False(http.Headers.Contains("Mcp-Session-Id"));
            var meta = body.GetProperty("params").GetProperty("_meta");
            Assert.Equal(Modern, meta.GetProperty("io.modelcontextprotocol/protocolVersion").GetString());
            Assert.Equal("test", meta.GetProperty("io.modelcontextprotocol/clientInfo").GetProperty("name").GetString());
            Assert.Equal("1", meta.GetProperty("io.modelcontextprotocol/clientInfo").GetProperty("version").GetString());
            return method switch
            {
                "server/discover" => Reply(body, Discovery, sse: sse),
                "tools/list" => Reply(body, """{"resultType":"complete","tools":[]}""", sse: sse),
                "tools/call" => ToolCall(),
                _ => throw new InvalidOperationException("Unexpected lifecycle method."),
            };

            HttpResponseMessage ToolCall()
            {
                Assert.Equal("echo", Assert.Single(http.Headers.GetValues("Mcp-Name")));
                return Reply(body, """{"resultType":"complete","content":[{"type":"text","text":"ok"}]}""", sse: sse);
            }
        });
        await using var client = Client(transport);
        var server = await client.InitializeAsync("test", "1", ct);
        Assert.Equal(Modern, server.ProtocolVersion);
        Assert.Equal("modern-test", server.Raw.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo").GetProperty("name").GetString());
        Assert.Empty((await client.ListToolsAsync(cancellationToken: ct)).GetProperty("tools").EnumerateArray());
        var result = await client.CallToolAsync("echo", cancellationToken: ct);
        Assert.Equal("ok", result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(new[] { "server/discover", "tools/list", "tools/call" }, methods);
    }

    [Theory]
    [InlineData("method")]
    [InlineData("versions")]
    [InlineData("unsupported")]
    public async Task ExplicitLegacyEvidenceFallsBackOnceAndUsesNegotiatedHeaders(string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        var methods = new List<string>();
        await using var transport = new CodexMcpHttpTransport(Endpoint, async (http, token) =>
        {
            var body = Json(await http.Content!.ReadAsStringAsync(token));
            var method = body.GetProperty("method").GetString()!;
            methods.Add(method);
            switch (method)
            {
                case "server/discover":
                    return reason switch
                    {
                        "method" => Reply(body, """{"code":-32601,"message":"method not found"}""", error: true),
                        "versions" => Reply(body, """{"resultType":"complete","supportedVersions":["2025-11-25"],"capabilities":{}}"""),
                        _ => Reply(body, """{"code":-32022,"message":"unsupported","data":{"supported":["2025-06-18","2025-11-25"]}}""",
                            error: true, status: HttpStatusCode.BadRequest),
                    };
                case "initialize":
                    Assert.Equal(Legacy, body.GetProperty("params").GetProperty("protocolVersion").GetString());
                    Assert.False(body.GetProperty("params").TryGetProperty("_meta", out _));
                    return Reply(body, LegacyInfo.Replace(Legacy, "2025-11-25", StringComparison.Ordinal));
                case "notifications/initialized":
                    Assert.Equal("2025-11-25", Assert.Single(http.Headers.GetValues("MCP-Protocol-Version")));
                    Assert.False(http.Headers.Contains("Mcp-Method"));
                    return new(HttpStatusCode.Accepted);
                default: throw new InvalidOperationException("Unexpected lifecycle method.");
            }
        });
        await using var client = Client(transport);
        var server = await client.InitializeAsync("test", "1", ct);
        Assert.Equal("2025-11-25", server.ProtocolVersion);
        Assert.Equal(new[] { "server/discover", "initialize", "notifications/initialized" }, methods);
    }

    [Theory]
    [InlineData("""{"resultType":"complete","supportedVersions":[],"capabilities":{}}""", false, false)]
    [InlineData("""{"resultType":"complete","supportedVersions":["2025-06-18","2099-01-01"],"capabilities":{}}""", false, false)]
    [InlineData("""{"resultType":"complete","supportedVersions":["2025-06-18",42],"capabilities":{}}""", false, false)]
    [InlineData("""{"code":-32022,"message":"unsupported","data":{"supported":["2025-06-18",42]}}""", true, false)]
    [InlineData("""{"code":-32601,"message":"method not found"}""", true, true)]
    public async Task UnprovenOrUncorrelatedDowngradeDoesNotSendInitialize(string response, bool error, bool unrelated)
    {
        var ct = TestContext.Current.CancellationToken;
        var count = 0;
        await using var transport = new CodexMcpHttpTransport(Endpoint, async (http, token) =>
        {
            count++;
            var body = Json(await http.Content!.ReadAsStringAsync(token));
            Assert.Equal("server/discover", body.GetProperty("method").GetString());
            return Reply(body, response, error, unrelated: unrelated);
        });
        await using var client = Client(transport);
        await Assert.ThrowsAnyAsync<IOException>(() => client.InitializeAsync("test", "1", ct));
        Assert.Equal(1, count);
        Assert.Equal(CodexMcpState.Faulted, client.State);
    }

    [Fact]
    public async Task AuthenticationFailureCannotDowngradeOrRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        var count = 0;
        await using var transport = new CodexMcpHttpTransport(Endpoint, (_, _) =>
        {
            count++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });
        await using var client = Client(transport);
        var failure = await Assert.ThrowsAsync<CodexMcpHttpException>(() => client.InitializeAsync("test", "1", ct));
        Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
        Assert.Equal(1, count);
        Assert.Equal(CodexMcpState.Faulted, client.State);
    }

    [Fact]
    public async Task ModernInputRequiredDoesNotMasqueradeAsCompletedToolResult()
    {
        var ct = TestContext.Current.CancellationToken;
        var count = 0;
        await using var transport = new CodexMcpHttpTransport(Endpoint, async (http, token) =>
        {
            count++;
            var body = Json(await http.Content!.ReadAsStringAsync(token));
            return Reply(body, body.GetProperty("method").GetString() == "server/discover"
                ? Discovery : """{"resultType":"input_required","requestState":"opaque"}""");
        });
        await using var client = Client(transport);
        await client.InitializeAsync("test", "1", ct);
        await Assert.ThrowsAsync<CodexProtocolException>(() => client.CallToolAsync("echo", cancellationToken: ct));
        Assert.Equal(2, count);
        Assert.Equal(CodexMcpState.Ready, client.State);
    }

    [Fact]
    public void StdioRequiresExplicitModernMarkerAndOptIn()
    {
        Assert.Equal(CodexMcpProtocolMode.Legacy, CodexMcpClient.ResolveStdioMode(CodexMcpProtocolMode.V20260728, null));
        Assert.Equal(CodexMcpProtocolMode.Legacy, CodexMcpClient.ResolveStdioMode(CodexMcpProtocolMode.Legacy, Modern));
        Assert.Equal(CodexMcpProtocolMode.V20260728, CodexMcpClient.ResolveStdioMode(CodexMcpProtocolMode.V20260728, Modern));
        Assert.Throws<ArgumentException>(() => CodexMcpClient.ResolveStdioMode(CodexMcpProtocolMode.V20260728, "1999-01-01"));
    }
}
