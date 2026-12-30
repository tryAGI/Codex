using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex.Tests;

// A bounded synthetic Responses source. Rust uses HTTP on isolated loopback;
// managed Codex uses an injected handler with the identical event generator.
// Neither path receives real credentials or reaches a real provider.
internal enum RustSyntheticTurnMode { Text, Interrupt, Tool }

internal sealed class RustSyntheticTurnProvider : IAsyncDisposable
{
    internal const string FirstPrompt = "Synthetic parity prompt one.";
    internal const string SecondPrompt = "Synthetic parity prompt two.";
    internal const string FirstAnswer = "Synthetic parity answer one.";
    internal const string SecondAnswer = "Synthetic parity answer two.";
    internal const string ToolName = "parity_lookup";
    internal const string ToolCallId = "synthetic-tool-call";
    internal const string ToolResultText = "synthetic-tool-result";
    internal const string ToolArguments = """{"key":"synthetic"}""";
    private const string ToolSchema = """{"type":"object","properties":{"key":{"type":"string"}},"required":["key"],"additionalProperties":false}""";
    internal RustSyntheticTurnMode Mode { get; }
    internal TaskCompletionSource NativeBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource RustBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource NativeCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReleaseRust { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal ConcurrentQueue<CodexToolCall> NativeToolCalls { get; } = new();
    internal ConcurrentQueue<JsonElement> RustToolCalls { get; } = new();
    internal IReadOnlyList<JsonElement> NativeTools => Mode == RustSyntheticTurnMode.Tool
        ? [RustThreadModelDifferentialFixture.Json($$"""{"type":"function","name":"{{ToolName}}","description":"Synthetic read-only tool","parameters":{{ToolSchema}},"strict":false}""")]
        : [];
    internal JsonArray RustTools => new(new JsonObject
    {
        ["name"] = ToolName, ["description"] = "Synthetic read-only tool",
        ["inputSchema"] = JsonNode.Parse(ToolSchema),
    });

    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task serving;
    private int rustCount;
    private int nativeCount;
    internal ConcurrentQueue<JsonElement> RustRequests { get; } = new();
    internal ConcurrentQueue<JsonElement> NativeRequests { get; } = new();
    internal ConcurrentQueue<string> Rejections { get; } = new();
    internal string BaseUrl { get; }

    internal RustSyntheticTurnProvider(RustSyntheticTurnMode mode = RustSyntheticTurnMode.Text)
    {
        Mode = mode;
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        BaseUrl = $"http://127.0.0.1:{port}/v1";
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        serving = ServeAsync();
    }

    internal (string Name, string Arguments)? MemoryTool { get; set; }

    internal string? AssistantText { get; set; }

    private string Events(int index)
    {
        var id = $"synthetic-response-{index}";
        var item = new JsonObject
        {
            ["type"] = "message", ["role"] = "assistant", ["id"] = $"synthetic-message-{index}",
            ["status"] = "completed",
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "output_text", ["text"] = AssistantText ?? (index == 1 ? FirstAnswer : SecondAnswer),
            }),
        };
        if (Mode == RustSyntheticTurnMode.Tool && index == 1)
            item = new JsonObject
            {
                ["type"] = "function_call", ["id"] = "synthetic-tool-item",
                ["call_id"] = ToolCallId, ["name"] = ToolName, ["arguments"] = ToolArguments,
                ["status"] = "completed",
            };
        if (MemoryTool is { } memory && index == 1)
            item = new JsonObject
            {
                ["type"] = "function_call", ["id"] = "memory-tool-item", ["namespace"] = "memories",
                ["call_id"] = ToolCallId, ["name"] = memory.Name, ["arguments"] = memory.Arguments,
                ["status"] = "completed",
            };
        var events = new[]
        {
            new JsonObject { ["type"] = "response.created", ["response"] = new JsonObject { ["id"] = id } },
            new JsonObject { ["type"] = "response.output_item.done", ["output_index"] = 0, ["item"] = item.DeepClone() },
            new JsonObject
            {
                ["type"] = "response.completed",
                ["response"] = new JsonObject
                {
                    ["id"] = id, ["model"] = RustThreadModelDifferentialFixture.Recommended,
                    ["status"] = "completed", ["output"] = new JsonArray(item.DeepClone()),
                    ["usage"] = new JsonObject
                    {
                        ["input_tokens"] = 5, ["input_tokens_details"] = null,
                        ["output_tokens"] = 3, ["output_tokens_details"] = null, ["total_tokens"] = 8,
                    },
                },
            },
        };
        return string.Concat(events.Select(e => "data: " + e.ToJsonString() + "\n\n"));
    }

    private async Task ServeAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync().WaitAsync(lifetime.Token);
                try
                {
                    if (context.Request.HttpMethod != "POST" || context.Request.Url?.AbsolutePath != "/v1/responses")
                    {
                        Rejections.Enqueue("Unexpected Rust request");
                        context.Response.StatusCode = 404;
                        continue;
                    }

                    // The fixture accepts only the exact local endpoint and two
                    // response requests. Capture synthetic request bodies, not headers.
                    var index = Interlocked.Increment(ref rustCount);
                    if (index > 2)
                    {
                        Rejections.Enqueue("Rust response budget exceeded");
                        context.Response.StatusCode = 429;
                        continue;
                    }
                    var encoding = context.Request.Headers["Content-Encoding"];
                    if (encoding is not (null or "" or "gzip"))
                    {
                        Rejections.Enqueue("Unsupported Rust request encoding");
                        context.Response.StatusCode = 415;
                        continue;
                    }
                    using var gzip = encoding == "gzip"
                        ? new GZipStream(context.Request.InputStream, CompressionMode.Decompress, leaveOpen: true) : null;
                    using var reader = new StreamReader(gzip ?? context.Request.InputStream, Encoding.UTF8, leaveOpen: true);
                    var request = await reader.ReadToEndAsync(lifetime.Token);
                    if (request.Length > 2_000_000)
                        throw new InvalidDataException("Unexpected synthetic request size.");
                    RustRequests.Enqueue(RustThreadModelDifferentialFixture.Json(request));
                    if (Mode == RustSyntheticTurnMode.Interrupt && index == 1)
                    {
                        context.Response.StatusCode = 200;
                        context.Response.ContentType = "text/event-stream";
                        context.Response.SendChunked = true;
                        var prefix = Encoding.UTF8.GetBytes(
                            "data: {\"type\":\"response.created\",\"response\":{\"id\":\"synthetic-interrupt\"}}\n\n");
                        await context.Response.OutputStream.WriteAsync(prefix, lifetime.Token);
                        await context.Response.OutputStream.FlushAsync(lifetime.Token);
                        RustBlocked.TrySetResult();
                        await ReleaseRust.Task.WaitAsync(lifetime.Token);
                        continue;
                    }
                    var bytes = Encoding.UTF8.GetBytes(Events(index));
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "text/event-stream";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes, lifetime.Token);
                }
                finally { context.Response.Close(); }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (HttpListenerException) when (lifetime.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (lifetime.IsCancellationRequested) { }
    }

    private sealed class NativeHandler(RustSyntheticTurnProvider owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/responses", request.RequestUri?.AbsolutePath);
            var index = Interlocked.Increment(ref owner.nativeCount);
            Assert.InRange(index, 1, 2);
            var content = request.Content ?? throw new InvalidDataException("Missing synthetic request body.");
            owner.NativeRequests.Enqueue(RustThreadModelDifferentialFixture.Json(await content.ReadAsStringAsync(ct)));
            if (owner.Mode == RustSyntheticTurnMode.Interrupt && index == 1)
            {
                owner.NativeBlocked.TrySetResult();
                try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    owner.NativeCancelled.TrySetResult();
                    throw;
                }
                throw new InvalidOperationException("The blocked provider must be interrupted.");
            }
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(owner.Events(index), Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private sealed class Credentials : ICodexCredentialProvider
    {
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new CodexCredentials("synthetic-never-transmitted", "synthetic-account"));
        }
    }

    private sealed class Budget : ICodexUsageObserver
    {
        private int count;
        public Task ReserveAsync(string id, string model, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.InRange(Interlocked.Increment(ref count), 1, 2);
            Assert.Equal(RustThreadModelDifferentialFixture.Recommended, model);
            return Task.CompletedTask;
        }
        public Task CompleteAsync(string id, string model, JsonElement response, CancellationToken ct) => Task.CompletedTask;
        public Task IncompleteAsync(string id, string model, CancellationToken ct) => Task.CompletedTask;
    }

    internal CodexMemoryTurnBinding? MemoryBinding { get; set; }
    private readonly Budget budget = new();
    internal async Task<CodexThreadDocument> RunNativeAsync(CodexThreadStore store, CodexThreadRun run,
        Func<CodexThreadDocument, Task> started, CancellationToken ct)
    {
        var agent = new CodexThreadAgent(store, new Credentials(), budget,
            clientFactory: (credentials, observer) => new CodexClient(credentials,
                handler: new NativeHandler(this), usageObserver: observer));
        if (MemoryBinding is { } binding)
            return (await binding.RunWithMemoryAsync(agent, run.Thread, run.TurnId, run.OwnerId, run.Options,
                run.Input, (_, _) => throw new InvalidOperationException("Unexpected memory tool call."),
                maximumRequests: 1, turnStarted: (document, _) => started(document),
                cancellationToken: ct, control: run.Control, validatedItem: run.ValidatedItem,
                observeAsync: run.ObserveProvider)).Thread;
        return (await agent.RunAsync(run.Thread.Id, run.Thread.Revision, run.TurnId, run.OwnerId,
            run.Options, run.Input,
            (call, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (Mode != RustSyntheticTurnMode.Tool || call.Kind != CodexToolCallKind.Function ||
                    call.Name != ToolName || call.Id != ToolCallId ||
                    !JsonElement.DeepEquals(RustThreadModelDifferentialFixture.Json(call.Input),
                        RustThreadModelDifferentialFixture.Json(ToolArguments)))
                    throw new InvalidOperationException("Unexpected synthetic tool invocation.");
                NativeToolCalls.Enqueue(call);
                Assert.Single(NativeToolCalls);
                return Task.FromResult(new CodexToolOutput(ToolResultText));
            },
            maximumRequests: Mode == RustSyntheticTurnMode.Tool ? 2 : 1, turnStarted: (document, _) => started(document),
            cancellationToken: ct, control: run.Control, validatedItem: run.ValidatedItem,
            observeAsync: run.ObserveProvider)).Thread;
    }

    internal ValueTask<JsonElement> HandleRustToolAsync(CodexAppServerRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Mode != RustSyntheticTurnMode.Tool || request.Method != "item/tool/call" ||
            request.Params is not { } p)
            throw new InvalidOperationException("Unexpected Rust server request.");
        Assert.Equal(ToolCallId, p.GetProperty("callId").GetString());
        Assert.Equal(ToolName, p.GetProperty("tool").GetString());
        Assert.True(JsonElement.DeepEquals(RustThreadModelDifferentialFixture.Json(ToolArguments), p.GetProperty("arguments")));
        RustToolCalls.Enqueue(p.Clone());
        Assert.Single(RustToolCalls);
        return ValueTask.FromResult(RustThreadModelDifferentialFixture.Json(
            new JsonObject { ["success"] = true, ["contentItems"] = new JsonArray(
                new JsonObject { ["type"] = "inputText", ["text"] = ToolResultText }) }.ToJsonString()));
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        listener.Close();
        try { await serving; }
        finally { lifetime.Dispose(); }
    }
}

[Trait("Category", "RustDifferential")]
public sealed class RustTurnLifecycleDifferentialTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static JsonObject Input(string threadId, string prompt) => new()
    {
        ["threadId"] = threadId,
        ["input"] = new JsonArray(new JsonObject
        {
            ["type"] = "text", ["text"] = prompt, ["text_elements"] = new JsonArray(),
        }),
    };

    internal static string TurnId(JsonElement result) =>
        result.GetProperty("turn").GetProperty("id").GetString()
        ?? throw new InvalidDataException("Missing turn identity.");

    private static bool IsThread(JsonElement payload, string threadId) =>
        payload.TryGetProperty("threadId", out var id) && id.GetString() == threadId;

    internal static bool IsTerminal(string method, JsonElement payload, string threadId, string turnId) =>
        method == "turn/completed" && IsThread(payload, threadId) && TurnId(payload) == turnId;

    private static void AssertLifecycle(IReadOnlyList<(string Method, JsonElement Payload)> events,
        string threadId, string turnId, string answer, Action<JsonElement>? checkMessage)
    {
        var relevant = events.Where(e => IsThread(e.Payload, threadId)).ToArray();
        var started = Assert.Single(relevant, e => e.Method == "turn/started" && TurnId(e.Payload) == turnId);
        var terminal = Assert.Single(relevant, e => IsTerminal(e.Method, e.Payload, threadId, turnId));
        Assert.Equal("completed", terminal.Payload.GetProperty("turn").GetProperty("status").GetString());
        var message = Assert.Single(relevant, e => e.Method == "item/completed"
            && e.Payload.TryGetProperty("turnId", out var id) && id.GetString() == turnId
            && e.Payload.GetProperty("item").GetProperty("type").GetString() == "agentMessage");
        Assert.Equal(answer, message.Payload.GetProperty("item").GetProperty("text").GetString());
        checkMessage?.Invoke(message.Payload.GetProperty("item"));
        var itemId = message.Payload.GetProperty("item").GetProperty("id").GetString();
        Assert.False(string.IsNullOrEmpty(itemId));
        var messageStarted = Assert.Single(relevant, e => e.Method == "item/started"
            && e.Payload.TryGetProperty("turnId", out var id) && id.GetString() == turnId
            && e.Payload.GetProperty("item").GetProperty("id").GetString() == itemId);
        Assert.True(Array.IndexOf(relevant, started) < Array.IndexOf(relevant, messageStarted));
        Assert.True(Array.IndexOf(relevant, messageStarted) < Array.IndexOf(relevant, message));
        Assert.True(Array.IndexOf(relevant, message) < Array.IndexOf(relevant, terminal));
    }

    internal static async Task RunPairAsync(RustThreadModelDifferentialFixture f, (string Native, string Rust) ids,
        string prompt, string answer, Action<JsonElement>? checkMessage = null)
    {
        var native = await f.CallNative("turn/start", Input(ids.Native, prompt)).WaitAsync(TimeSpan.FromSeconds(25), Ct);
        var rust = await f.CallRust("turn/start", Input(ids.Rust, prompt));
        var nativeTurn = TurnId(native);
        var rustTurn = TurnId(rust);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        var rustEvents = new List<(string Method, JsonElement Payload)>();
        var terminal = false;
        while (!terminal && await f.Rust.Notifications.WaitToReadAsync(deadline.Token))
        {
            while (f.Rust.Notifications.TryRead(out var n))
            {
                if (n.Params is not { } payload || !IsThread(payload, ids.Rust)) continue;
                rustEvents.Add((n.Method, payload));
                if (IsTerminal(n.Method, payload, ids.Rust, rustTurn))
                {
                    terminal = true;
                    break;
                }
            }
        }
        Assert.True(terminal, "Rust terminal notification missing.");
        while (!f.NativeNotifications.Any(e => IsTerminal(e.Method, e.Payload, ids.Native, nativeTurn)))
            await Task.Delay(20, deadline.Token);
        AssertLifecycle(f.NativeNotifications.ToArray(), ids.Native, nativeTurn, answer, checkMessage);
        AssertLifecycle(rustEvents, ids.Rust, rustTurn, answer, checkMessage);
    }

    private static string[] PublicHistory(JsonElement result)
    {
        var history = new List<string>();
        foreach (var turn in result.GetProperty("thread").GetProperty("turns").EnumerateArray())
        {
            Assert.Equal("completed", turn.GetProperty("status").GetString());
            foreach (var item in turn.GetProperty("items").EnumerateArray())
            {
                var type = item.GetProperty("type").GetString();
                if (type == "userMessage")
                    history.Add("user:" + string.Concat(item.GetProperty("content").EnumerateArray()
                        .Where(c => c.GetProperty("type").GetString() == "text")
                        .Select(c => c.GetProperty("text").GetString())));
                else if (type == "agentMessage")
                    history.Add("assistant:" + item.GetProperty("text").GetString());
            }
        }
        return history.ToArray();
    }

    private static void AssertRequestHistory(JsonElement request, params string[] expected)
    {
        Assert.Equal(RustThreadModelDifferentialFixture.Recommended, request.GetProperty("model").GetString());
        var messages = request.GetProperty("input").EnumerateArray()
            .Where(item => item.TryGetProperty("role", out var role) && role.GetString() is "user" or "assistant")
            .Select(item => item.GetProperty("role").GetString() + ":" +
                string.Concat(item.GetProperty("content").EnumerateArray()
                    .Where(c => c.TryGetProperty("text", out _)).Select(c => c.GetProperty("text").GetString())))
            .Where(text => text.StartsWith("user:Synthetic parity prompt", StringComparison.Ordinal)
                        || text.StartsWith("assistant:Synthetic parity answer", StringComparison.Ordinal)).ToArray();
        Assert.Equal(expected, messages);
    }

    [Fact]
    public async Task TwoCompletedTurnsRetainOrderedHistoryAcrossRestart()
    {
        await using var f = await RustThreadModelDifferentialFixture.CreateAsync(enableSyntheticTurns: true);
        var ids = await f.StartAsync();
        await RunPairAsync(f, ids, RustSyntheticTurnProvider.FirstPrompt, RustSyntheticTurnProvider.FirstAnswer);
        await f.RestartAsync();
        await f.CallNative("thread/resume", new JsonObject { ["threadId"] = ids.Native, ["excludeTurns"] = true });
        await f.CallRust("thread/resume", new JsonObject { ["threadId"] = ids.Rust, ["excludeTurns"] = true });
        await RunPairAsync(f, ids, RustSyntheticTurnProvider.SecondPrompt, RustSyntheticTurnProvider.SecondAnswer);

        var nativeHistory = PublicHistory(await f.CallNative("thread/read", new JsonObject
            { ["threadId"] = ids.Native, ["includeTurns"] = true }));
        var rustHistory = PublicHistory(await f.CallRust("thread/read", new JsonObject
            { ["threadId"] = ids.Rust, ["includeTurns"] = true }));
        var expected = new[]
        {
            "user:" + RustSyntheticTurnProvider.FirstPrompt, "assistant:" + RustSyntheticTurnProvider.FirstAnswer,
            "user:" + RustSyntheticTurnProvider.SecondPrompt, "assistant:" + RustSyntheticTurnProvider.SecondAnswer,
        };
        Assert.Equal(expected, nativeHistory);
        Assert.Equal(expected, rustHistory);
        var provider = f.SyntheticTurns ?? throw new InvalidOperationException("Missing synthetic provider.");
        Assert.Empty(provider.Rejections);
        foreach (var requests in new[] { provider.NativeRequests.ToArray(), provider.RustRequests.ToArray() })
        {
            Assert.Equal(2, requests.Length);
            AssertRequestHistory(requests[0], expected[0]);
            AssertRequestHistory(requests[1], expected[0], expected[1], expected[2]);
        }
    }
}

public sealed class RustMemoryDifferentialTests
{
    [Fact]
    public Task ExplicitLegacy() => CompareAsync(CodexMemoryVersion.V1, true, true, CodexMemoryVersion.V1);

    [Fact]
    public Task ExplicitCurrent() => CompareAsync(CodexMemoryVersion.V2, true, true, CodexMemoryVersion.V2);

    [Fact]
    public Task ImplicitLegacy() => CompareAsync(null, true, true, CodexMemoryVersion.V1);

    [Fact]
    public Task ImplicitCurrent() => CompareAsync(null, false, true, CodexMemoryVersion.V2);

    [Fact]
    public Task DisabledCurrent() => CompareAsync(CodexMemoryVersion.V2, true, false, CodexMemoryVersion.V2);

    private static async Task CompareAsync(CodexMemoryVersion? configured, bool legacy, bool enabled,
        CodexMemoryVersion expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await RustThreadModelDifferentialFixture.CreateAsync(enableSyntheticTurns: true, memory: true);
        var provider = f.SyntheticTurns ?? throw new InvalidOperationException();
        var storage = new CodexMemoryBackendTests.Storage();
        const string file = "memory_summary.md";
        static string Marker(CodexMemoryVersion version) =>
            version == CodexMemoryVersion.V1 ? "legacy-only-marker" : "v2-only-marker";
        static string Summary(CodexMemoryVersion version) => $"v1\n{Marker(version)}\n";
        string PathFor(CodexMemoryVersion version) => Path.Combine(f.MemoryHome,
            version == CodexMemoryVersion.V1 ? "memories" : "memories_v2", file);
        foreach (var version in new[] { CodexMemoryVersion.V1, CodexMemoryVersion.V2 })
        {
            if (!legacy && version == CodexMemoryVersion.V1) continue;
            var path = PathFor(version);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException());
            await File.WriteAllTextAsync(path, Summary(version), ct);
            storage.Put(new("synthetic-account", version), file, Summary(version));
        }
        var config = new JsonObject
        {
            ["memories.generate_memories"] = false,
            ["memories.use_memories"] = enabled,
        };
        if (configured is { } selected) config["memories.version"] = selected == CodexMemoryVersion.V1 ? "v1" : "v2";
        var ids = await f.StartAsync(config);
        var thread = await f.NativeStore.ReadAsync(Guid.Parse(ids.Native), ct);
        using var session = CodexMemoryThreadSession.CreateEphemeralSummaryReader(thread,
            CodexMemoryPolicy.ForThreadStart(true, enabled, false, configured, legacy), 1,
            storage, (_, _) => ValueTask.CompletedTask);
        Assert.Equal(expected, session.Version);
        provider.MemoryBinding = session.Binding;
        var rpc = session.CreateRpc((_, _) => ValueTask.CompletedTask);
        var dispatcher = new CodexNativeRpcDispatcher(additionalRoutes: rpc.CreateRoutes());
        async Task CheckReadAsync(string? summary)
        {
            const string method = "thread/memory/read";
            var native = await dispatcher.InvokeAsync(method,
                RustThreadModelDifferentialFixture.Json(RustThreadModelDifferentialFixture.Params(ids.Native).ToJsonString()), ct);
            var rust = await f.CallRust(method, RustThreadModelDifferentialFixture.Params(ids.Rust));
            Assert.Equal(summary, native.GetProperty("summary").GetString());
            Assert.Equal(summary, rust.GetProperty("summary").GetString());
        }
        await CheckReadAsync(enabled ? Summary(expected) : null);
        await RustTurnLifecycleDifferentialTests.RunPairAsync(f, ids,
            RustSyntheticTurnProvider.FirstPrompt, RustSyntheticTurnProvider.FirstAnswer);
        foreach (var request in new[] { Assert.Single(provider.NativeRequests), Assert.Single(provider.RustRequests) })
        {
            var body = request.GetRawText();
            Assert.Equal(enabled, body.Contains(Marker(expected), StringComparison.Ordinal));
            Assert.DoesNotContain(Marker(expected == CodexMemoryVersion.V1 ? CodexMemoryVersion.V2 : CodexMemoryVersion.V1), body);
        }
        File.Delete(PathFor(expected));
        storage.Put(new("synthetic-account", expected), file, null);
        await CheckReadAsync(null);
        if (!enabled) Assert.Equal(0, storage.OpenCount);
    }
}

// Compare the native tool boundary directly with the tool output returned to the
// synthetic provider by upstream. Neither client reads production memory.
public sealed class RustMemoryToolDifferentialTests
{
    private const string Lines = "alpha only\nneedle only\nalpha needle\n";
    private const string Filename = "2026-05-26T13-42-08-remember-review-style.md";
    private const string Note = "Remember to keep PR review comments concise.";

    [Fact]
    public Task ListSkipsExternalLinks() => CompareAsync("list", """{"path":"sample"}""");

    [Fact]
    public Task ReadLineSlice() => CompareAsync("read",
        """{"path":"sample/MEMORY.md","line_offset":2,"max_lines":1}""", "first line\nsecond needle line\nthird line\n");

    [Fact]
    public Task ReadUnicodeFinalLine() => CompareAsync("read",
        """{"path":"sample/MEMORY.md","line_offset":2}""", "first\nпример 🪐");

    [Fact]
    public Task SearchMultipleQueries() => CompareAsync("search",
        """{"path":"sample","queries":["alpha","needle"],"case_sensitive":false}""");

    [Fact]
    public Task SearchSameLine() => CompareAsync("search",
        """{"path":"sample","queries":["alpha","needle"],"match_mode":{"type":"all_on_same_line"}}""");

    [Fact]
    public Task SearchMinimalWindows() => CompareAsync("search",
        """{"path":"sample","queries":["alpha","needle"],"match_mode":{"type":"all_within_lines","line_count":3}}""",
        "alpha\nalpha\nneedle\nmiddle\nalpha\n");

    [Fact]
    public Task SearchContextAndCase() => CompareAsync("search",
        """{"path":"sample","queries":["NEEDLE"],"context_lines":1,"case_sensitive":false}""");

    [Fact]
    public Task SearchNormalizedSeparators() => CompareAsync("search",
        """{"path":"sample","queries":["open ai"],"normalized":true,"case_sensitive":false}""", "Open-AI\nNot related\n");

    [Fact]
    public Task WriteAuthorizedNote() => CompareAsync("add_ad_hoc_note",
        new JsonObject { ["filename"] = Filename, ["note"] = Note }.ToJsonString());

    [Fact]
    public Task RejectPathAsNoteName() => CompareAsync("add_ad_hoc_note",
        new JsonObject { ["filename"] = "../" + Filename, ["note"] = Note }.ToJsonString(), reject: true);

    private static async Task CompareAsync(string name, string arguments, string content = Lines, bool reject = false)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await RustThreadModelDifferentialFixture.CreateAsync(enableSyntheticTurns: true, memory: true);
        var provider = f.SyntheticTurns ?? throw new InvalidOperationException();
        provider.MemoryTool = (name, arguments);
        var root = Path.Combine(f.MemoryHome, "memories_v2");
        var sample = Directory.CreateDirectory(Path.Combine(root, "sample")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sample, "MEMORY.md"), content, ct);
        var outside = Directory.CreateDirectory(Path.Combine(f.MemoryHome, "outside")).FullName;
        var secret = Path.Combine(outside, "external.md");
        await File.WriteAllTextAsync(secret, "external alpha needle Open-AI", ct);
        Directory.CreateSymbolicLink(Path.Combine(sample, "linked-directory"), outside);
        File.CreateSymbolicLink(Path.Combine(sample, "linked-file.md"), secret);
        var ids = await f.StartAsync(new JsonObject
        {
            ["memories.version"] = "v2", ["memories.generate_memories"] = false,
            ["memories.use_memories"] = true, ["memories.dedicated_tools"] = true,
        });
        var run = await f.CallRust("turn/start", RustTurnLifecycleDifferentialTests.Input(ids.Rust,
            name == "add_ad_hoc_note" ? Note : RustSyntheticTurnProvider.FirstPrompt));
        var done = await f.WaitRustNotificationAsync("turn/completed", ids.Rust);
        Assert.Equal(RustTurnLifecycleDifferentialTests.TurnId(run), RustTurnLifecycleDifferentialTests.TurnId(done));
        Assert.Equal("completed", done.GetProperty("turn").GetProperty("status").GetString());
        Assert.Empty(provider.Rejections);
        var requests = provider.RustRequests.ToArray();
        Assert.Equal(2, requests.Length);
        var output = Assert.Single(requests[1].GetProperty("input").EnumerateArray(), item =>
            item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output");
        Assert.Equal(RustSyntheticTurnProvider.ToolCallId, output.GetProperty("call_id").GetString());
        var payload = output.GetProperty("output");
        var text = payload.ValueKind == JsonValueKind.String ? payload.GetString() ?? "" :
            string.Concat(payload.EnumerateArray().Select(item => item.GetProperty("text").GetString()));
        var storage = new CodexMemoryBackendTests.Storage();
        var scope = new CodexMemoryScope("synthetic-account", CodexMemoryVersion.V2);
        storage.Put(scope, "sample/MEMORY.md", content);
        var backend = new CodexMemoryBackend(storage, scope, Guid.Parse(ids.Native),
            () => new(true, true, true, scope.Version), (_, _) => ValueTask.CompletedTask);
        var call = new CodexToolCall(RustSyntheticTurnProvider.ToolCallId, name, arguments, CodexToolCallKind.Function)
            { Namespace = "memories" };
        var binding = new CodexMemoryTurnBinding(backend, (candidate, _) =>
        {
            Assert.Equal(call, candidate);
            return ValueTask.CompletedTask;
        });
        if (reject)
        {
            Assert.Contains("filename", text);
            Assert.Contains("YYYY-MM-DDTHH-MM-SS", text);
            await Assert.ThrowsAsync<ArgumentException>(() => binding.ExecuteAsync(call, ct));
            Assert.Equal(0, storage.NoteWrites);
            Assert.Empty(Directory.EnumerateFiles(root, Filename, SearchOption.AllDirectories));
            return;
        }
        var native = await binding.ExecuteAsync(call, ct);
        Assert.StartsWith("{", text.TrimStart());
        Assert.True(JsonElement.DeepEquals(RustThreadModelDifferentialFixture.Json(native.Text),
            RustThreadModelDifferentialFixture.Json(text)), $"Native {native.Text}, Rust {text}");
        if (name == "add_ad_hoc_note")
        {
            Assert.Equal(1, storage.NoteWrites);
            var path = "extensions/ad_hoc/notes/" + Filename;
            Assert.Equal(Note, (await backend.ReadAsync(path, cancellationToken: ct)).Content);
            Assert.Equal(Note, await File.ReadAllTextAsync(Path.Combine(root, path), ct));
        }
    }
}

public sealed class RustMemoryCitationDifferentialTests
{
    [Fact]
    public async Task CitationMatchesInCompletedNotificationAndThreadRead()
    {
        await using var f = await RustThreadModelDifferentialFixture.CreateAsync(enableSyntheticTurns: true);
        var provider = f.SyntheticTurns ?? throw new InvalidOperationException();
        const string id = "1a99a409-a3a8-4e2a-a793-a1f4fa58f847";
        provider.AssistantText = "Answer<oai-mem-citation><citation_entries>\nMEMORY.md:1-2|note=[summary]\n" +
            "</citation_entries><rollout_ids>\n" + id + "\n" + id + "\n</rollout_ids></oai-mem-citation>";
        static void Check(JsonElement item)
        {
            Assert.Equal("Answer", item.GetProperty("text").GetString());
            var citation = item.GetProperty("memoryCitation");
            Assert.Equal(id, Assert.Single(citation.GetProperty("threadIds").EnumerateArray()).GetString());
            var entry = Assert.Single(citation.GetProperty("entries").EnumerateArray());
            Assert.Equal("MEMORY.md", entry.GetProperty("path").GetString());
            Assert.Equal("summary", entry.GetProperty("note").GetString());
            Assert.Equal(1u, entry.GetProperty("lineStart").GetUInt32());
            Assert.Equal(2u, entry.GetProperty("lineEnd").GetUInt32());
        }
        var ids = await f.StartAsync();
        await RustTurnLifecycleDifferentialTests.RunPairAsync(f, ids, RustSyntheticTurnProvider.FirstPrompt, "Answer", Check);
        var native = await f.CallNative("thread/read", new JsonObject { ["threadId"] = ids.Native, ["includeTurns"] = true });
        var rust = await f.CallRust("thread/read", new JsonObject { ["threadId"] = ids.Rust, ["includeTurns"] = true });
        foreach (var response in new[] { native, rust })
        {
            var turn = Assert.Single(response.GetProperty("thread").GetProperty("turns").EnumerateArray());
            Check(Assert.Single(turn.GetProperty("items").EnumerateArray(), i => i.GetProperty("type").GetString() == "agentMessage"));
        }
    }
}
