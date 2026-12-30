using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex.Tests;

public sealed class CodexMemoryBackendTests
{
    private static readonly Guid Thread = Guid.Parse("1a99a409-a3a8-4e2a-a793-a1f4fa58f847");
    private static readonly CodexMemoryScope Scope = new("account", CodexMemoryVersion.V2);

    private static CodexMemoryBackend Create(Storage storage, Func<CodexMemoryPolicy>? policy = null,
        Func<CodexMemoryAccess, CancellationToken, ValueTask>? authorize = null,
        CodexMemoryScope? scope = null) =>
        new(storage, scope ?? Scope, Thread,
            policy ?? (() => new(true, true, true, CodexMemoryVersion.V2)),
            authorize ?? ((_, _) => ValueTask.CompletedTask));

    [Fact]
    public async Task ListUsesMetadataAndRevisionBoundKeyset()
    {
        var storage = new Storage();
        storage.Put("a.md", "first");
        storage.Put("b.md", "second");
        storage.Put("nested/c.md", "third");
        var backend = Create(storage);

        var first = await backend.ListAsync(maxResults: 1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("a.md", Assert.Single(first.Entries).Path);
        Assert.True(first.Truncated);
        Assert.Equal(0, storage.ContentReads);
        var second = await backend.ListAsync(cursor: first.NextCursor, maxResults: 1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("a.md", storage.LastListKey);
        Assert.Equal("b.md", Assert.Single(second.Entries).Path);
        Assert.Equal(0, storage.ContentReads);
        var third = await backend.ListAsync(cursor: second.NextCursor, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(third.Entries).IsDirectory);
        Assert.False(third.Truncated);

        storage.Put("d.md", "changed");
        await Assert.ThrowsAsync<ArgumentException>(() => backend.ListAsync(cursor: first.NextCursor, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadPreservesNewlinesAndChecksOneBasedBounds()
    {
        var storage = new Storage();
        storage.Put("a.md", "one\r\ntwo\nthree\n");
        var backend = Create(storage);
        var result = await backend.ReadAsync("a.md", 2, 1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("two\n", result.Content);
        Assert.Equal(2, result.StartLineNumber);
        Assert.True(result.Truncated);
        Assert.Equal(1, storage.ContentReads);
        var tail = await backend.ReadAsync("a.md", 4, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(tail.Content);
        Assert.False(tail.Truncated);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => backend.ReadAsync("a.md", 5, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => backend.ReadAsync("a.md", 0, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadTruncationKeepsUtf8Boundaries()
    {
        var storage = new Storage();
        storage.Put("a.md", "🙂abcdefgh🙂");
        var result = await Create(storage).ReadAsync("a.md", maxTokens: 2, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("🙂…2 tokens truncated…🙂", result.Content);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task SearchMinimalWindowsAndNormalizationMatchRust()
    {
        var storage = new Storage();
        storage.Put("a.md", "alpha\nALPHA\nBeta\nalpha beta\nother\n");
        var backend = Create(storage);
        var request = new CodexMemorySearchRequest(["alpha", "beta"], CodexMemoryMatchMode.AllWithinLines,
            LineCount: 3, CaseSensitive: false, ContextLines: 1);
        var result = await backend.SearchAsync(request, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 2, 4 }, result.Matches.Select(x => x.MatchLineNumber).ToArray());
        Assert.Equal("alpha\nALPHA\nBeta\nalpha beta", result.Matches[0].Content);
        Assert.Equal(new[] { "alpha", "beta" }, result.Matches[0].MatchedQueries);

        storage.Put("b.md", "Open-AI\nnot a match\n");
        var normalized = await backend.SearchAsync(new(["open ai"], Path: "b.md",
            CaseSensitive: false, Normalized: true), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Open-AI", Assert.Single(normalized.Matches).Content);
        var sameLine = await backend.SearchAsync(request with { MatchMode = CodexMemoryMatchMode.AllOnSameLine }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(4, Assert.Single(sameLine.Matches).MatchLineNumber);
    }

    [Fact]
    public async Task SearchPagesDoNotReloadPrecedingFilesAndBindQueryScope()
    {
        var storage = new Storage();
        storage.Put("a.md", "needle\nneedle");
        storage.Put("b.md", "needle");
        storage.Put("c.md", "needle");
        var backend = Create(storage);
        var request = new CodexMemorySearchRequest(["needle"], MaxResults: 2);
        var first = await backend.SearchAsync(request, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, first.Matches.Count);
        Assert.True(first.Truncated);
        var second = await backend.SearchAsync(request with { Cursor = first.NextCursor }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("a.md", storage.LastSearchKey);
        Assert.Equal(new[] { "b.md", "c.md" }, second.Matches.Select(x => x.Path).ToArray());
        Assert.False(second.Truncated);
        await Assert.ThrowsAsync<ArgumentException>(() => backend.SearchAsync(
            request with { Cursor = first.NextCursor, Queries = ["other"] }, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => Create(storage, scope: new("other", CodexMemoryVersion.V2))
            .SearchAsync(request with { Cursor = first.NextCursor }, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("../secret")]
    [InlineData("/secret")]
    [InlineData("nested/.hidden")]
    [InlineData("C:/secret")]
    [InlineData("a\\b")]
    [InlineData("a//b")]
    public async Task RejectsUnsafePathsBeforeAccess(string path)
    {
        var storage = new Storage();
        var backend = Create(storage);
        await Assert.ThrowsAsync<ArgumentException>(() => backend.ReadAsync(path, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, storage.OpenCount);
    }

    [Fact]
    public async Task DisabledOrDeniedPolicyNeverTouchesStorage()
    {
        var storage = new Storage();
        var disabled = Create(storage, () => new(false, true, true, CodexMemoryVersion.V2));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => disabled.ListAsync(cancellationToken: TestContext.Current.CancellationToken));
        var denied = Create(storage, authorize: (_, _) => throw new UnauthorizedAccessException());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denied.ReadAsync("a.md", cancellationToken: TestContext.Current.CancellationToken));
        var wrongVersion = Create(storage, () => new(true, true, true, CodexMemoryVersion.V1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wrongVersion.ListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, storage.OpenCount);
        Assert.Equal(0, storage.NoteWrites);
    }

    [Fact]
    public async Task NoteCreateIsAtomicAndAccountVersionScoped()
    {
        var storage = new Storage();
        var authorized = new List<CodexMemoryAccess>();
        var backend = Create(storage, authorize: (access, _) =>
        {
            authorized.Add(access);
            return ValueTask.CompletedTask;
        });
        const string filename = "2026-11-27T13-00-00-preference.md";
        await backend.AddAdHocNoteAsync(filename, "original", cancellationToken: TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.AddAdHocNoteAsync(filename, "replacement", cancellationToken: TestContext.Current.CancellationToken));
        var path = "extensions/ad_hoc/notes/" + filename;
        Assert.Equal("original", (await backend.ReadAsync(path, cancellationToken: TestContext.Current.CancellationToken)).Content);
        Assert.Equal(new CodexMemoryAccess(Scope, Thread, "add_ad_hoc_note", path), authorized[0]);
        var other = Create(storage, scope: new("other", CodexMemoryVersion.V2));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => other.ReadAsync(path, cancellationToken: TestContext.Current.CancellationToken));
        await other.AddAdHocNoteAsync(filename, "independent", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("original", (await backend.ReadAsync(path, cancellationToken: TestContext.Current.CancellationToken)).Content);
        Assert.Equal("independent", (await other.ReadAsync(path, cancellationToken: TestContext.Current.CancellationToken)).Content);
    }

    [Theory]
    [InlineData("../note.md")]
    [InlineData("2026-11-27T13-00-00-UPPER.md")]
    [InlineData("2026-11-27T13-00-00-.md")]
    [InlineData("2026-11-27T13-00-00-a/b.md")]
    public async Task InvalidNoteNamesNeverWrite(string filename)
    {
        var storage = new Storage();
        await Assert.ThrowsAsync<ArgumentException>(() => Create(storage).AddAdHocNoteAsync(filename, "note", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, storage.NoteWrites);
    }

    [Fact]
    public async Task StorageCannotReturnAnUnrequestedPath()
    {
        var storage = new Storage { WrongFile = true };
        storage.Put("a.md", "sensitive");
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(storage).ReadAsync("a.md", cancellationToken: TestContext.Current.CancellationToken));
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static CodexThreadDocument Document(string settings = "{}") =>
        new(1, Thread, Scope.AccountId, 1, Json(settings), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, []);

    private static CodexToolCall MemoryCall(string name, string input) =>
        new("memory-call", name, input, CodexToolCallKind.Function) { Namespace = "memories" };

    [Fact]
    public async Task SummaryDoesNotRequireDedicatedToolsAndNeverReadsWhenDisabled()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        storage.Put("memory_summary.md", "  original \"quoted\" summary  ");
        var policy = new CodexMemoryPolicy(false, true, false, CodexMemoryVersion.V2);
        var accesses = new List<CodexMemoryAccess>();
        var backend = Create(storage, () => policy, (access, _) =>
        {
            accesses.Add(access);
            return ValueTask.CompletedTask;
        });
        var binding = new CodexMemoryTurnBinding(backend);
        var original = new CodexResponseOptions("test", "trusted");
        Assert.Same(original, await binding.PrepareAsync(Document(), original, ct));
        Assert.Empty(accesses);
        Assert.Equal(0, storage.OpenCount);

        policy = policy.WithConfiguration(true, true, false);
        var composed = await binding.PrepareAsync(Document(), original, ct);
        Assert.Empty(composed.Tools);
        Assert.Equal("trusted", original.Instructions);
        var data = composed.Instructions.Split("MEMORY_SUMMARY_JSON = ", StringSplitOptions.None)[1];
        Assert.Equal("original \"quoted\" summary", Json(data).GetString());
        Assert.Equal("summary", Assert.Single(accesses).Operation);
        Assert.Equal(1, storage.ContentReads);
    }

    [Fact]
    public async Task MissingSummaryAllowsReadToolsButOptOutAndEphemeralRemainReadFree()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        var policy = new CodexMemoryPolicy(true, true, true, CodexMemoryVersion.V2);
        var binding = new CodexMemoryTurnBinding(Create(storage, () => policy));
        var original = new CodexResponseOptions("test", "trusted");
        var composed = await binding.PrepareAsync(Document(), original, ct);
        Assert.Equal("trusted", composed.Instructions);
        var ns = Assert.Single(composed.Tools);
        Assert.Equal("memories", ns.GetProperty("name").GetString());
        Assert.Equal(new[] { "list", "read", "search" },
            ns.GetProperty("tools").EnumerateArray().Select(x => x.GetProperty("name").GetString()).ToArray());
        var reads = storage.OpenCount;
        Assert.Same(original, await binding.PrepareAsync(Document("{\"ephemeral\":true}"), original, ct));
        Assert.Equal(reads, storage.OpenCount);
        policy = policy.WithConfiguration(true, false, true);
        Assert.Same(original, await binding.PrepareAsync(Document(), original, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => binding.ExecuteAsync(MemoryCall("list", "{}"), ct));
        Assert.Equal(reads, storage.OpenCount);
    }

    [Fact]
    public async Task ForeignThreadOrNamespaceCollisionCannotReadSummary()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        var binding = new CodexMemoryTurnBinding(Create(storage));
        var options = new CodexResponseOptions("test", "trusted");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => binding.PrepareAsync(
            Document() with { AccountId = "foreign" }, options, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => binding.PrepareAsync(
            Document() with { Id = Guid.NewGuid() }, options, ct));
        var host = Json("""{"type":"namespace","name":"memories","description":"host","tools":[{"type":"function","name":"list","parameters":{"type":"object"}}]}""");
        await Assert.ThrowsAsync<ArgumentException>(() => binding.PrepareAsync(Document(), options with { Tools = [host] }, ct));
        Assert.Equal(0, storage.OpenCount);
    }

    [Fact]
    public async Task NativeToolsValidateRustShapesAndRequireExactNoteAuthorization()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        storage.Put("a.md", "alpha\nbeta\n");
        var backend = Create(storage);
        var readOnly = new CodexMemoryTurnBinding(backend);
        var read = Json((await readOnly.ExecuteAsync(MemoryCall("read", """{"path":"a.md","line_offset":2}"""), ct)).Text);
        Assert.Equal("beta\n", read.GetProperty("content").GetString());
        Assert.Equal(2, read.GetProperty("start_line_number").GetInt32());
        var search = Json((await readOnly.ExecuteAsync(MemoryCall("search",
            """{"queries":["alpha","beta"],"match_mode":{"type":"all_within_lines","line_count":2}}"""), ct)).Text);
        Assert.Equal("all_within_lines", search.GetProperty("match_mode").GetProperty("type").GetString());
        Assert.Equal("alpha\nbeta", search.GetProperty("matches")[0].GetProperty("content").GetString());
        await Assert.ThrowsAsync<ArgumentException>(() => readOnly.ExecuteAsync(MemoryCall("read",
            """{"path":"a.md","path":"b.md"}"""), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => readOnly.ExecuteAsync(MemoryCall("search",
            """{"query":"alpha"}"""), ct));
        var note = MemoryCall("add_ad_hoc_note", """{"filename":"2026-11-27T13-00-00-note.md","note":"approved"}""");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => readOnly.ExecuteAsync(note, ct));
        var denied = new CodexMemoryTurnBinding(backend, (_, _) => throw new UnauthorizedAccessException());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denied.ExecuteAsync(note, ct));
        Assert.Equal(0, storage.NoteWrites);
        var authorizations = new List<CodexToolCall>();
        var writable = new CodexMemoryTurnBinding(backend, (call, _) =>
        {
            authorizations.Add(call);
            return ValueTask.CompletedTask;
        });
        var composed = await writable.PrepareAsync(Document(), new("test", "trusted"), ct);
        Assert.Equal(4, Assert.Single(composed.Tools).GetProperty("tools").GetArrayLength());
        Assert.Equal("{}", (await writable.ExecuteAsync(note, ct)).Text);
        Assert.Same(note, Assert.Single(authorizations));
        Assert.Equal(1, storage.NoteWrites);
    }

    [Fact]
    public async Task NativeThreadUsesMemoryToolsThroughExistingDurableAdmission()
    {
        var ct = TestContext.Current.CancellationToken;
        var memory = new Storage();
        memory.Put("memory_summary.md", "Prior project context");
        memory.Put("a.md", "Historical evidence");
        var binding = new CodexMemoryTurnBinding(Create(memory));
        var journal = new CodexThreadStore(new ThreadStorage(), Scope.AccountId);
        var thread = await journal.CreateAsync(Thread, Json("{}"), ct);
        var turn = Guid.NewGuid();
        var server = new MemoryServer();
        var agent = new CodexThreadAgent(journal, new Credentials(), new Budget(),
            clientFactory: (credentials, observer) => new(credentials, handler: server, usageObserver: observer));
        var original = new CodexResponseOptions("test", "trusted") { Identity = new("session", Thread.ToString(), turn.ToString()) };
        var run = await binding.RunWithMemoryAsync(agent, thread, turn, "owner", original,
            [Json("""{"role":"user","content":"Find prior evidence"}""")],
            (_, _) => throw new InvalidOperationException("Native memory must not escape to the host fallback."),
            cancellationToken: ct);
        Assert.Equal(2, server.Requests.Count);
        Assert.Contains("Prior project context", server.Requests[0].GetProperty("instructions").GetString());
        Assert.Equal("memories", server.Requests[0].GetProperty("tools")[0].GetProperty("name").GetString());
        Assert.Contains("Historical evidence", server.Requests[1].GetProperty("input").GetRawText());
        Assert.Equal("trusted", original.Instructions);
        Assert.Equal(2, memory.ContentReads);
        var stored = Assert.Single(run.Thread.Turns);
        Assert.Equal("completed", stored.Status);
        Assert.Contains(stored.Dispatches, d => d.Kind == "tool" && d.CallId == "memory-call");
    }

    private const string V2Summary = "v1\n## User Profile\n## User preferences\n## General Tips\n## What's in Memory\n";

    [Fact]
    public async Task MemoryReadRpcReturnsOriginalSummaryFromLoadedThreadOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        var summary = "  " + new string('x', 12_000) + "\n";
        storage.Put("memory_summary.md", summary);
        var policy = new CodexMemoryPolicy(true, true, false, CodexMemoryVersion.V2);
        var backend = Create(storage, () => policy);
        var rpc = new CodexMemoryRpc(Scope.AccountId,
            (id, _) => ValueTask.FromResult<CodexMemoryBackend?>(id == Thread ? backend : null),
            (_, _) => ValueTask.CompletedTask);
        var result = await rpc.InvokeAsync("thread/memory/read", Json("{\"threadId\":\"" + Thread + "\"}"), cancellationToken: ct);
        Assert.Equal(summary, result.GetProperty("summary").GetString());
        Assert.Equal(1, storage.ContentReads);
        policy = policy.WithConfiguration(true, false, false);
        Assert.Null((await rpc.ReadThreadAsync(Thread, ct)).Summary);
        Assert.Equal(1, storage.ContentReads);
        var absent = await Assert.ThrowsAsync<CodexThreadRpcException>(() => rpc.ReadThreadAsync(Guid.NewGuid(), ct));
        Assert.Equal(-32602, absent.Code);
        Assert.False(rpc.Handles("memory/reset"));
    }

    [Fact]
    public async Task ReadRpcChecksAuthorizationAndAccountBeforeStorage()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        var backend = Create(storage);
        var denied = new CodexMemoryRpc(Scope.AccountId, (_, _) => throw new InvalidOperationException("Must not resolve"),
            (_, _) => throw new UnauthorizedAccessException());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denied.ReadThreadAsync(Thread, ct));
        var foreign = new CodexMemoryRpc("foreign", (_, _) => ValueTask.FromResult<CodexMemoryBackend?>(backend),
            (_, _) => ValueTask.CompletedTask);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => foreign.ReadThreadAsync(Thread, ct));
        Assert.Equal(0, storage.OpenCount);
    }

    [Theory]
    [InlineData("memory/status", "{\"minConsolidatedThreads\":0}")]
    [InlineData("memory/status", "{\"minConsolidatedThreads\":4097}")]
    [InlineData("memory/status", "{\"minConsolidatedThreads\":2,\"minConsolidatedThreads\":3}")]
    [InlineData("memory/reset", "{\"operationId\":\"untrusted\"}")]
    public async Task MemoryRpcRejectsMalformedWireBeforeAuthorization(string method, string arguments)
    {
        var ct = TestContext.Current.CancellationToken;
        var lifecycle = new LifecycleStorage();
        var rpc = new CodexMemoryRpc(Scope.AccountId, (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException("Must not authorize"), lifecycle);
        var error = await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
            rpc.InvokeAsync(method, Json(arguments), Guid.NewGuid(), ct));
        Assert.Equal(-32602, error.Code);
        Assert.Equal(0, lifecycle.Reads);
        Assert.Equal(0, lifecycle.Writes);
    }

    [Fact]
    public async Task ReadinessRequiresSuccessfulConsolidationAndValidArtifactWhenV1Exists()
    {
        var ct = TestContext.Current.CancellationToken;
        var lifecycle = new LifecycleStorage { Observation = new(0, false, false) };
        var rpc = new CodexMemoryRpc(Scope.AccountId, (_, _) => throw new InvalidOperationException(),
            (_, _) => ValueTask.CompletedTask, lifecycle);
        Assert.True((await rpc.StatusAsync(cancellationToken: ct)).V2Ready);
        lifecycle.Observation = new(2, true, false);
        Assert.False((await rpc.StatusAsync(2, ct)).V2Ready);
        lifecycle.Observation = new(2, true, true);
        var result = await rpc.InvokeAsync("memory/status", Json("{\"minConsolidatedThreads\":2}"), cancellationToken: ct);
        Assert.Equal(2u, result.GetProperty("v2ConsolidatedThreads").GetUInt32());
        Assert.True(result.GetProperty("v2Ready").GetBoolean());
        Assert.Equal(2, result.EnumerateObject().Count());
        Assert.False((await rpc.StatusAsync(cancellationToken: ct)).V2Ready);
        Assert.Equal(4, lifecycle.Reads);
    }

    [Fact]
    public void V2ReadinessFormatMatchesPinnedRustWorkspaceRules()
    {
        Assert.True(CodexMemoryReadiness.IsValidV2Summary(V2Summary));
        Assert.True(CodexMemoryReadiness.IsValidV2Summary(V2Summary.Replace("\n", "\r\n")));
        Assert.False(CodexMemoryReadiness.IsValidV2Summary("v2" + V2Summary[2..]));
        Assert.False(CodexMemoryReadiness.IsValidV2Summary(V2Summary.Replace("## General Tips", "### General Tips")));
        Assert.False(CodexMemoryReadiness.IsValidV2Summary(V2Summary + new string('é', 5000)));
    }

    [Fact]
    public async Task LifecycleMutationRequiresStableHostIdAndExactReceipt()
    {
        var ct = TestContext.Current.CancellationToken;
        var lifecycle = new LifecycleStorage();
        var authorized = new List<CodexMemoryRpcAccess>();
        var rpc = new CodexMemoryRpc(Scope.AccountId, (_, _) => throw new InvalidOperationException(),
            (access, _) => { authorized.Add(access); return ValueTask.CompletedTask; }, lifecycle);
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => rpc.ResetAsync(Guid.Empty, ct));
        Assert.Empty(authorized);
        Assert.Equal(0, lifecycle.Writes);
        var modeId = Guid.NewGuid();
        var result = await rpc.InvokeAsync("thread/memoryMode/set",
            Json("{\"threadId\":\"" + Thread + "\",\"mode\":\"disabled\"}"), modeId, ct);
        Assert.Equal("{}", result.GetRawText());
        Assert.Equal(new(Scope.AccountId, "thread/memoryMode/set", Thread, CodexThreadMemoryMode.Disabled, modeId), Assert.Single(authorized));
        var resetId = Guid.NewGuid();
        await rpc.ResetAsync(resetId, ct);
        await rpc.ResetAsync(resetId, ct);
        Assert.Equal(2, lifecycle.Writes);
        lifecycle.ForeignReceipt = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => rpc.ResetAsync(Guid.NewGuid(), ct));
    }

    [Fact]
    public async Task DispatcherExposesOnlyAuthorizedMemoryCapabilities()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        storage.Put("memory_summary.md", "retained");
        var policy = new CodexMemoryPolicy(true, true, false, CodexMemoryVersion.V2);
        var backend = Create(storage, () => policy);
        ValueTask<CodexMemoryBackend?> Resolve(Guid id, CancellationToken _) =>
            ValueTask.FromResult<CodexMemoryBackend?>(id == Thread ? backend : null);
        var read = new CodexMemoryRpc(Scope.AccountId, Resolve, (_, _) => ValueTask.CompletedTask);
        Assert.Equal("thread/memory/read", Assert.Single(read.CreateRoutes(Guid.NewGuid)).Method);
        var lifecycle = new LifecycleStorage { Observation = new(20, true, true) };
        var rpc = new CodexMemoryRpc(Scope.AccountId, Resolve, (_, _) => ValueTask.CompletedTask, lifecycle);
        var dispatcher = new CodexNativeRpcDispatcher(additionalRoutes: rpc.CreateRoutes());
        Assert.False(dispatcher.Handles("memory/reset"));
        Assert.False(dispatcher.Handles("thread/memoryMode/set"));
        var request = Json("{\"id\":1,\"method\":\"thread/memory/read\",\"params\":{\"threadId\":\"" + Thread + "\"}}");
        var response = await dispatcher.DispatchAsync(request, ct);
        Assert.Equal("retained", response.GetProperty("result").GetProperty("summary").GetString());
        policy = policy.WithConfiguration(true, false, false);
        response = await dispatcher.DispatchAsync(request, ct);
        Assert.Equal(JsonValueKind.Null, response.GetProperty("result").GetProperty("summary").ValueKind);
        Assert.Equal(1, storage.ContentReads);
        var status = await dispatcher.DispatchAsync(Json("{\"id\":2,\"method\":\"memory/status\"}"), ct);
        Assert.True(status.GetProperty("result").GetProperty("v2Ready").GetBoolean());
        Assert.Equal(20, status.GetProperty("result").GetProperty("v2ConsolidatedThreads").GetInt32());
    }

    [Fact]
    public async Task DispatcherReplaysMemoryMutationsOnlyByHostIdentity()
    {
        var ct = TestContext.Current.CancellationToken;
        var lifecycle = new LifecycleStorage();
        var allowed = true;
        var rpc = new CodexMemoryRpc(Scope.AccountId, (_, _) => throw new InvalidOperationException(),
            (_, _) => allowed ? ValueTask.CompletedTask : throw new UnauthorizedAccessException(), lifecycle);
        var operation = Guid.Empty;
        var dispatcher = new CodexNativeRpcDispatcher(additionalRoutes: rpc.CreateRoutes(() => operation));
        var reset = Json("{\"id\":1,\"method\":\"memory/reset\"}");
        Assert.True((await dispatcher.DispatchAsync(reset, ct)).TryGetProperty("error", out _));
        operation = Guid.NewGuid();
        var forged = Json("{\"id\":1,\"method\":\"memory/reset\",\"params\":{\"operationId\":\"" + operation + "\"}}");
        Assert.Equal(-32602, (await dispatcher.DispatchAsync(forged, ct)).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, lifecycle.Writes);
        Assert.Equal("{}", (await dispatcher.DispatchAsync(reset, ct)).GetProperty("result").GetRawText());
        var retry = Json("{\"id\":\"retry\",\"method\":\"memory/reset\"}");
        Assert.Equal("{}", (await dispatcher.DispatchAsync(retry, ct)).GetProperty("result").GetRawText());
        Assert.Equal(1, lifecycle.Writes);
        operation = Guid.NewGuid();
        var mode = Json("{\"id\":1,\"method\":\"thread/memoryMode/set\",\"params\":{\"threadId\":\"" + Thread + "\",\"mode\":\"disabled\"}}");
        Assert.Equal("{}", (await dispatcher.DispatchAsync(mode, ct)).GetProperty("result").GetRawText());
        allowed = false;
        operation = Guid.NewGuid();
        Assert.True((await dispatcher.DispatchAsync(reset, ct)).TryGetProperty("error", out _));
        Assert.Equal(2, lifecycle.Writes);
    }

    private sealed class LifecycleStorage : ICodexMemoryLifecycleStorage
    {
        private readonly Dictionary<Guid, CodexMemoryLifecycleReceipt> receipts = [];
        public CodexMemoryReadinessObservation Observation { get; set; } = new(0, true, false);
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public bool ForeignReceipt { get; set; }
        public ValueTask<CodexMemoryReadinessObservation> ReadReadinessAsync(string accountId, CancellationToken cancellationToken)
        {
            Reads++;
            return ValueTask.FromResult(Observation);
        }
        public ValueTask<CodexMemoryLifecycleReceipt> ApplyAsync(CodexMemoryRpcAccess access, CancellationToken cancellationToken)
        {
            var id = access.OperationId!.Value;
            if (receipts.TryGetValue(id, out var prior))
            {
                if (prior.Access != access) throw new InvalidOperationException("Operation contents changed.");
                return ValueTask.FromResult(prior);
            }
            Writes++;
            var result = new CodexMemoryLifecycleReceipt(ForeignReceipt ? access with { AccountId = "foreign" } : access,
                CodexMemoryLifecycleSettlement.Applied);
            receipts.Add(id, result);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ThreadStorage : ICodexThreadStorage
    {
        private JsonElement? row;
        public Task<JsonElement?> ReadAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(row?.Clone());
        public Task<bool> CompareExchangeAsync(Guid id, long? revision, JsonElement body, CancellationToken cancellationToken)
        {
            if (row?.GetProperty("revision").GetInt64() != revision) return Task.FromResult(false);
            row = body.Clone();
            return Task.FromResult(true);
        }
    }

    private sealed class Credentials : ICodexCredentialProvider
    {
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(new CodexCredentials("test", Scope.AccountId));
    }

    private sealed class Budget : ICodexUsageObserver
    {
        public Task ReserveAsync(string id, string model, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteAsync(string id, string model, JsonElement response, CancellationToken ct) => Task.CompletedTask;
        public Task IncompleteAsync(string id, string model, CancellationToken ct) => Task.CompletedTask;
        public Task NotDispatchedAsync(string id, string model, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class MemoryServer : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Requests.Add(doc.RootElement.Clone());
            var item = Requests.Count == 1
                ? JsonNode.Parse("""{"type":"function_call","name":"read","namespace":"memories","call_id":"memory-call","arguments":"{\"path\":\"a.md\"}"}""")
                : JsonNode.Parse("""{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Done"}]}""");
            var completed = new JsonObject
            {
                ["type"] = "response.completed",
                ["response"] = new JsonObject
                {
                    ["id"] = "resp_" + Requests.Count, ["status"] = "completed", ["model"] = "test",
                    ["output"] = new JsonArray(item), ["usage"] = new JsonObject { ["input_tokens"] = 1, ["output_tokens"] = 1 },
                },
            };
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + completed.ToJsonString() + "\n\n", Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    [Theory]
    [InlineData(null, false, CodexMemoryVersion.V2)]
    [InlineData(null, true, CodexMemoryVersion.V1)]
    [InlineData(CodexMemoryVersion.V1, false, CodexMemoryVersion.V1)]
    [InlineData(CodexMemoryVersion.V2, true, CodexMemoryVersion.V2)]
    public void ThreadStartSelectsNamespaceOnce(CodexMemoryVersion? configured, bool legacy, CodexMemoryVersion expected)
    {
        var policy = CodexMemoryPolicy.ForThreadStart(true, true, true, configured, legacy);
        Assert.Equal(expected, policy.Version);
        Assert.Equal(expected, policy.WithConfiguration(false, false, false).Version);
    }

    internal sealed class Storage : ICodexMemoryStorage
    {
        private readonly Dictionary<CodexMemoryScope, SortedDictionary<string, string>> namespaces = [];
        private int revision;
        public int OpenCount { get; private set; }
        public int ContentReads { get; private set; }
        public int NoteWrites { get; private set; }
        public string? LastListKey { get; private set; }
        public string? LastSearchKey { get; private set; }
        public bool WrongFile { get; init; }

        private SortedDictionary<string, string> Files(CodexMemoryScope scope)
        {
            if (!namespaces.TryGetValue(scope, out var result))
                namespaces.Add(scope, result = new(StringComparer.Ordinal));
            return result;
        }

        public void Put(string path, string content)
        {
            Put(Scope, path, content);
        }

        internal void Put(CodexMemoryScope scope, string path, string? content)
        {
            if (content is null) Files(scope).Remove(path);
            else Files(scope)[path] = content;
            revision++;
        }

        public ValueTask<ICodexMemorySnapshot> OpenReadAsync(CodexMemoryAccess access, CancellationToken cancellationToken)
        {
            OpenCount++;
            return ValueTask.FromResult<ICodexMemorySnapshot>(
                new Snapshot(this, new(Files(access.Scope), StringComparer.Ordinal), revision));
        }

        public ValueTask<bool> CreateNoteAsync(CodexMemoryAccess access, string content, CancellationToken cancellationToken)
        {
            NoteWrites++;
            if (!Files(access.Scope).TryAdd(access.Path, content)) return ValueTask.FromResult(false);
            revision++;
            return ValueTask.FromResult(true);
        }

        private sealed class Snapshot(Storage owner, SortedDictionary<string, string> files, int revision) : ICodexMemorySnapshot
        {
            public string Revision => revision.ToString(System.Globalization.CultureInfo.InvariantCulture);

            public ValueTask<IReadOnlyList<CodexMemoryEntry>> ListAsync(string path, string? afterPath,
                int limit, CancellationToken cancellationToken)
            {
                owner.LastListKey = afterPath;
                var prefix = path.Length == 0 ? "" : path + "/";
                var entries = new SortedDictionary<string, bool>(StringComparer.Ordinal);
                if (files.ContainsKey(path)) entries.Add(path, false);
                else
                {
                    foreach (var file in files.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
                    {
                        var nextSlash = file.IndexOf('/', prefix.Length);
                        entries[file[..(nextSlash < 0 ? file.Length : nextSlash)]] = nextSlash >= 0;
                    }
                }
                IReadOnlyList<CodexMemoryEntry> result = entries.Where(x => afterPath is null ||
                    string.CompareOrdinal(x.Key, afterPath) > 0).Take(limit)
                    .Select(x => new CodexMemoryEntry(x.Key, x.Value)).ToArray();
                return ValueTask.FromResult(result);
            }

            public ValueTask<CodexMemoryFile> ReadAsync(string path, int maxBytes, CancellationToken cancellationToken)
            {
                owner.ContentReads++;
                return ValueTask.FromResult(new CodexMemoryFile(owner.WrongFile ? "other.md" : path, files[path]));
            }

            public async IAsyncEnumerable<CodexMemoryFile> EnumerateFilesAsync(string path, string? atOrAfterPath,
                int maxBytes, [EnumeratorCancellation] CancellationToken cancellationToken)
            {
                owner.LastSearchKey = atOrAfterPath;
                foreach (var (key, content) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((path.Length == 0 || key == path || key.StartsWith(path + "/", StringComparison.Ordinal)) &&
                        (atOrAfterPath is null || string.CompareOrdinal(key, atOrAfterPath) >= 0))
                    {
                        owner.ContentReads++;
                        yield return new(key, content);
                    }
                }
                await Task.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task CancelledNoteAdmissionCannotWriteThroughIgnoringStorage()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var storage = new Storage();
        var backend = Create(storage, authorize: (_, _) => { cts.Cancel(); return ValueTask.CompletedTask; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.AddAdHocNoteAsync(
            "2026-11-27T13-00-00-preference.md", "note", cts.Token));
        Assert.Equal(0, storage.NoteWrites);
    }

    [Theory]
    [InlineData("memory/reset")]
    [InlineData("memory/status")]
    [InlineData("thread/memoryMode/set")]
    public async Task CancelDuringPolicyCheckCannotReachLifecycleAdapter(string method)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var lifecycle = new LifecycleStorage();
        var rpc = new CodexMemoryRpc(Scope.AccountId, (_, _) => throw new InvalidOperationException(),
            (_, _) => { cts.Cancel(); return ValueTask.CompletedTask; }, lifecycle);
        var parameters = method == "thread/memoryMode/set"
            ? Json($$"""{"threadId":"{{Thread}}","mode":"disabled"}""") : Json("{}");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            rpc.InvokeAsync(method, parameters, Guid.NewGuid(), cts.Token));
        Assert.Equal(0, lifecycle.Reads);
        Assert.Equal(0, lifecycle.Writes);
    }

    [Theory]
    [InlineData(CodexMemoryVersion.V1, CodexMemoryVersion.V2)]
    [InlineData(CodexMemoryVersion.V2, CodexMemoryVersion.V1)]
    public async Task LiveMemoryConfigurationRetainsInitialThreadNamespace(CodexMemoryVersion initial,
        CodexMemoryVersion replacement)
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        var scopes = new List<CodexMemoryScope>();
        using var session = new CodexMemoryThreadSession(Document(), new(false, true, true, initial), 1,
            storage, (access, _) => { scopes.Add(access.Scope); return ValueTask.CompletedTask; });
        var original = new CodexResponseOptions("test", "trusted");
        Assert.Same(original, await session.Binding.PrepareAsync(Document(), original, ct));
        Assert.Equal(0, storage.OpenCount);
        Assert.True(session.TryUpdateConfiguration(2, new(true, true, true, replacement)));
        Assert.Equal(initial, session.Version);
        var prepared = await session.Binding.PrepareAsync(Document(), original, ct);
        Assert.Single(prepared.Tools);
        await session.Binding.ExecuteAsync(MemoryCall("list", "{}"), ct);
        Assert.NotEmpty(scopes);
        Assert.All(scopes, scope => Assert.Equal(initial, scope.Version));
        Assert.True(session.TryUpdateConfiguration(3, new(true, false, true, replacement)));
        Assert.False(session.TryUpdateConfiguration(2, new(true, true, true, replacement)));
        Assert.False(session.TryUpdateConfiguration(3, new(true, true, true, replacement)));
        var count = storage.OpenCount;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.Binding.ExecuteAsync(MemoryCall("list", "{}"), ct));
        Assert.Same(original, await session.Binding.PrepareAsync(Document(), original, ct));
        Assert.Equal(count, storage.OpenCount);
    }

    [Fact]
    public async Task SessionCloseDisablesPreviouslyIssuedRpcAndToolBindings()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        storage.Put("memory_summary.md", "saved");
        using var session = new CodexMemoryThreadSession(Document(), new(true, true, false, Scope.Version), 0,
            storage, (_, _) => ValueTask.CompletedTask);
        var rpc = session.CreateRpc((_, _) => ValueTask.CompletedTask);
        Assert.Equal("saved", (await rpc.ReadThreadAsync(Thread, ct)).Summary);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rpc.ReadThreadAsync(Guid.NewGuid(), ct));
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.TryUpdateConfiguration(1, new(true, true, true)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => rpc.ReadThreadAsync(Thread, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.Binding.ExecuteAsync(MemoryCall("list", "{}"), ct));
        Assert.Equal(1, storage.OpenCount);
    }

    [Fact]
    public async Task EphemeralThreadCannotEnableReadsByChangingLiveConfiguration()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        using var session = new CodexMemoryThreadSession(Document("""{"ephemeral":true}"""),
            new(true, true, true, Scope.Version), 0, storage, (_, _) => throw new UnauthorizedAccessException());
        Assert.True(session.TryUpdateConfiguration(1, new(true, true, true)));
        var rpc = session.CreateRpc((_, _) => ValueTask.CompletedTask);
        Assert.Null((await rpc.ReadThreadAsync(Thread, ct)).Summary);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.Binding.ExecuteAsync(MemoryCall("list", "{}"), ct));
        Assert.Equal(0, storage.OpenCount);
    }

    [Fact]
    public async Task EphemeralSummaryAuthorizationCannotGrantToolsOrLifecycle()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = new Storage();
        storage.Put("memory_summary.md", "authorized-summary");
        var thread = Document("""{"ephemeral":true}""");
        var policy = new CodexMemoryPolicy(true, true, true, Scope.Version);
        var allow = true;
        using var session = CodexMemoryThreadSession.CreateEphemeralSummaryReader(thread, policy, 0,
            storage, (_, _) => allow ? ValueTask.CompletedTask : throw new UnauthorizedAccessException());
        var original = new CodexResponseOptions("test", "trusted");
        var prepared = await session.Binding.PrepareAsync(thread, original, ct);
        Assert.Contains("authorized-summary", prepared.Instructions);
        Assert.Empty(prepared.Tools);
        Assert.Throws<ArgumentException>(() => session.CreateRpc((_, _) => ValueTask.CompletedTask, new LifecycleStorage()));
        var rpc = session.CreateRpc((_, _) => ValueTask.CompletedTask);
        Assert.Equal("authorized-summary", (await rpc.ReadThreadAsync(Thread, ct)).Summary);
        Assert.True(session.TryUpdateConfiguration(1, policy.WithConfiguration(true, false, true)));
        var before = storage.OpenCount;
        Assert.Same(original, await session.Binding.PrepareAsync(thread, original, ct));
        Assert.Null((await rpc.ReadThreadAsync(Thread, ct)).Summary);
        Assert.True(session.TryUpdateConfiguration(2, policy));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.Binding.ExecuteAsync(MemoryCall("list", "{}"), ct));
        allow = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rpc.ReadThreadAsync(Thread, ct));
        Assert.Equal(before, storage.OpenCount);
    }

    [Fact]
    public void SummaryReaderRequiresExplicitEphemeralIdentity()
    {
        Assert.Throws<ArgumentException>(() => CodexMemoryThreadSession.CreateEphemeralSummaryReader(
            Document(), new(true, true, false), 0, new Storage(), (_, _) => ValueTask.CompletedTask));
    }
}
