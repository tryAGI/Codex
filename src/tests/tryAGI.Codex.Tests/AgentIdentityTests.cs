using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class AgentIdentityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private sealed class Storage : ICodexAgentIdentityStorage
    {
        internal CodexAgentIdentitySnapshot Snapshot { get; set; } = new(
            new("account", Id(1), "revision", []), []);
        internal int Reads { get; private set; }

        public Task<JsonElement?> ReadAsync(Guid threadId, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Identity restoration must not read history.");

        public Task<bool> CompareExchangeAsync(Guid threadId, long? expectedRevision, JsonElement document,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected write.");

        public Task<CodexThreadSpawnGraph> ReadSpawnGraphAsync(string accountId, Guid rootThreadId,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Snapshot must contain graph and metadata together.");

        public Task<bool> CompareExchangeSpawnEdgeAsync(string accountId, Guid rootThreadId, string expectedGraphRevision,
            CodexThreadSpawnEdge edge, CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected write.");

        public Task<CodexAgentIdentitySnapshot> ReadAgentIdentitySnapshotAsync(string accountId, Guid rootThreadId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            return Task.FromResult(Snapshot);
        }
    }

    private static CodexThreadSpawnEdge Edge(int parent, int child, bool closed = false)
        => new(Id(parent), Id(child), closed ? CodexThreadSpawnEdgeStatus.Closed : CodexThreadSpawnEdgeStatus.Open);

    private static CodexNamedAgentIdentity Child(int parent, int child, string path, string? role = null)
        => new(Id(child), Id(parent), Id(1), path, role);

    [Fact]
    public void AgentPathMatchesRustAbsoluteAndRelativeGrammar()
    {
        Assert.Equal("/root", CodexAgentPath.Parse("/root"));
        Assert.Equal("root", CodexAgentPath.Name("/root"));
        Assert.Equal("/morpheus", CodexAgentPath.Parse("/morpheus"));
        Assert.Equal("/root/worker_2", CodexAgentPath.Join("/root", "worker_2"));
        Assert.Equal("/root/worker_2/child", CodexAgentPath.Resolve("/root/worker_2", "child"));
        Assert.Equal("/root/another/child", CodexAgentPath.Resolve("/root/worker_2", "/root/another/child"));
        Assert.Equal("/root", CodexAgentPath.Resolve("/root/worker_2", "/root"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/root/")]
    [InlineData("/root/root")]
    [InlineData("/root/../child")]
    [InlineData("/root/Worker")]
    [InlineData("/root/a-b")]
    [InlineData("/root//child")]
    [InlineData("/morpheus/child")]
    [InlineData("/root/é")]
    public void InvalidAbsolutePathsFailClosed(string path)
        => Assert.Throws<ArgumentException>(() => CodexAgentPath.Parse(path));

    [Theory]
    [InlineData("")]
    [InlineData("../sibling")]
    [InlineData("child/")]
    [InlineData("root")]
    [InlineData("child//grandchild")]
    public void InvalidRelativeReferencesFailClosed(string reference)
        => Assert.Throws<ArgumentException>(() => CodexAgentPath.Resolve("/root/worker", reference));

    [Fact]
    public async Task RestoreUsesOneSnapshotAndAncestorFirstOrderWithoutHistoryReads()
    {
        var storage = new Storage
        {
            Snapshot = new(new("account", Id(1), "one", [Edge(4, 3), Edge(1, 4), Edge(1, 2), Edge(2, 5), Edge(1, 6)]),
                [Child(4, 3, "/root/right/child"), Child(1, 4, "/root/right", "worker"),
                 Child(2, 5, "/root/left/child"), Child(1, 2, "/root/left")])
        };
        var store = new CodexThreadStore(storage, "account");
        var directory = await store.ReadAgentIdentitiesAsync(Id(1), Ct);
        Assert.True(store.SupportsAgentIdentities);
        Assert.Equal(1, storage.Reads);
        Assert.Equal(new[] { Id(2), Id(4), Id(3), Id(5) }, directory.RestorableDescendants.Select(i => i.ThreadId));
        Assert.Equal(new[] { Id(4), Id(3) }, directory.RestoreChain(Id(3)).Select(i => i.ThreadId));
        Assert.Equal(Id(5), directory.Resolve(Id(2), "child").ThreadId);
        Assert.Equal(Id(3), directory.Resolve(Id(2), "/root/right/child").ThreadId);
        Assert.Equal("worker", directory.GetActive(Id(4)).Role);
        Assert.Throws<KeyNotFoundException>(() => directory.GetActive(Id(6)));
        Assert.Throws<KeyNotFoundException>(() => directory.GetRecorded(Id(6)));
    }

    [Fact]
    public async Task ClosedBranchesAreNotRestorableAndHistoricalNamesCanBeReused()
    {
        var storage = new Storage
        {
            Snapshot = new(new("account", Id(1), "one", [Edge(1, 2, true), Edge(2, 3), Edge(1, 4)]),
                [Child(1, 2, "/root/worker"), Child(2, 3, "/root/worker/child"), Child(1, 4, "/root/worker")])
        };
        var directory = await new CodexThreadStore(storage, "account").ReadAgentIdentitiesAsync(Id(1), Ct);
        Assert.Equal(Id(4), Assert.Single(directory.RestorableDescendants).ThreadId);
        Assert.Equal(Id(4), directory.Resolve(Id(1), "worker").ThreadId);
        Assert.Equal(Id(2), directory.GetRecorded(Id(2)).ThreadId);
        Assert.Throws<KeyNotFoundException>(() => directory.GetActive(Id(3)));
        Assert.Throws<KeyNotFoundException>(() => directory.Resolve(Id(2), "child"));
    }

    [Fact]
    public async Task RejectsForeignGraphInconsistentParentMissingAncestorAndActiveCollision()
    {
        var graph = new CodexThreadSpawnGraph("account", Id(1), "one", [Edge(1, 2), Edge(2, 3), Edge(1, 4)]);
        var storage = new Storage();
        var store = new CodexThreadStore(storage, "account");
        storage.Snapshot = new(graph with { AccountId = "foreign" }, []);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAgentIdentitiesAsync(Id(1), Ct));
        storage.Snapshot = new(graph, [Child(4, 3, "/root/other/child")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAgentIdentitiesAsync(Id(1), Ct));
        storage.Snapshot = new(graph, [Child(2, 3, "/root/worker/child")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAgentIdentitiesAsync(Id(1), Ct));
        storage.Snapshot = new(graph, [Child(1, 2, "/root/worker"), Child(2, 3, "/root/wrong/child")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAgentIdentitiesAsync(Id(1), Ct));
        storage.Snapshot = new(graph, [Child(1, 2, "/root/worker"), Child(1, 4, "/root/worker")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAgentIdentitiesAsync(Id(1), Ct));
    }

    private sealed class BoardTransport(Func<HttpRequestMessage, JsonElement, HttpResponseMessage> reply)
        : HttpMessageHandler
    {
        internal int Sent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Sent++;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(new string('t', 32), request.Headers.Authorization?.Parameter);
            if (request.Content is null) return reply(request, default);
            using var body = JsonDocument.Parse(await request.Content.ReadAsByteArrayAsync(token));
            return reply(request, body.RootElement);
        }
    }

    private static CodexRemoteAgentBoard Board(BoardTransport transport, int actor = 1, bool allowed = true)
        => new(new Uri("https://board.invalid/prefix/"), new CodexThreadStore(new Storage(), "account"),
            Id(1), Id(actor), new CodexBoardCredential(new string('t', 32)), (scope, _) =>
            {
                Assert.Equal(Id(1), scope.Root);
                Assert.Equal("account", scope.AccountId);
                Assert.Equal("/root", scope.Path);
                return ValueTask.FromResult(allowed);
            }, transport);

    private static HttpResponseMessage Reply(string body) => new(System.Net.HttpStatusCode.OK)
        { Content = new StringContent(body) };

    private static JsonElement Args(string body = "{}")
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData(CodexBoardOperation.CreateChannel, "create_channel")]
    [InlineData(CodexBoardOperation.ListChannels, "list_channels")]
    [InlineData(CodexBoardOperation.Post, "post")]
    [InlineData(CodexBoardOperation.ListThreads, "list_threads")]
    [InlineData(CodexBoardOperation.SearchPosts, "search_posts")]
    [InlineData(CodexBoardOperation.ReadThread, "read_thread")]
    [InlineData(CodexBoardOperation.ReadPost, "read_post")]
    [InlineData(CodexBoardOperation.SetSubscription, "set_subscription")]
    public async Task RemoteBoardUsesPinnedServiceEnvelope(CodexBoardOperation operation, string name)
    {
        var transport = new BoardTransport((request, body) =>
        {
            Assert.Equal($"/prefix/v1/boards/{Id(1):D}/call", request.RequestUri?.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Id(1), body.GetProperty("caller").GetGuid());
            Assert.Equal(name, body.GetProperty("method").GetString());
            var parameters = body.GetProperty("params");
            Assert.True(parameters.GetProperty("extension").GetBoolean());
            if (operation == CodexBoardOperation.Post)
                Assert.Equal("host-dispatch", parameters.GetProperty("request_id").GetString());
            else Assert.False(parameters.TryGetProperty("request_id", out _));
            Assert.Equal(operation is CodexBoardOperation.Post or CodexBoardOperation.CreateChannel,
                body.GetProperty("timestamp").ValueKind == JsonValueKind.String);
            return Reply("""{"future":42}""");
        });
        using var board = Board(transport);
        var result = await board.CallAsync(operation, Args("""{"extension":true}"""), DateTimeOffset.UnixEpoch,
            operation == CodexBoardOperation.Post ? "host-dispatch" : null, Ct);
        Assert.Equal(42, result.GetProperty("future").GetInt32());
        Assert.Equal(1, transport.Sent);
    }

    [Fact]
    public async Task RemoteBoardRejectsUnknownCallerAndForeignMemberBeforeTransport()
    {
        var transport = new BoardTransport((_, _) => throw new InvalidOperationException());
        using var board = Board(transport, actor: 2);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => board.CallAsync(CodexBoardOperation.ReadPost, Args(), cancellationToken: Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => board.DeleteAsync(Ct));
        using var root = Board(new BoardTransport((_, _) => throw new InvalidOperationException()));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => root.RegisterAsync([Id(2)], Ct));
        Assert.Equal(0, transport.Sent);
    }

    [Fact]
    public async Task RemoteBoardNeverSubstitutesMailboxForHostOrRemoteDenial()
    {
        using var denied = Board(new BoardTransport((_, _) => throw new InvalidOperationException()), allowed: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denied.CreateAsync(Ct));
        var transport = new BoardTransport((_, _) => new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            { Content = new StringContent("""{"code":"permission_denied","message":"private"}""") });
        using var board = Board(transport);
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            board.CallAsync(CodexBoardOperation.ListThreads, Args(), cancellationToken: Ct));
        Assert.DoesNotContain("private", error.Message);
        Assert.Equal(1, transport.Sent);
    }

    [Fact]
    public async Task BoardRegistrationUsesActiveDirectoryAndSeparateRedactedCredential()
    {
        var transport = new BoardTransport((request, body) =>
        {
            if (request.Method == HttpMethod.Put) return Reply($"\"{Id(1):D}\"");
            if (request.Method == HttpMethod.Delete) return Reply("");
            Assert.EndsWith("/members", request.RequestUri?.AbsolutePath);
            Assert.Equal("/root", body.GetProperty("members").GetProperty(Id(1).ToString("D")).GetString());
            return Reply("\"" + new string('m', 32) + "\"");
        });
        using var board = Board(transport);
        await board.CreateAsync(Ct);
        var member = await board.RegisterAsync([Id(1)], Ct);
        Assert.DoesNotContain(new string('m', 32), member.ToString());
        await board.DeleteAsync(Ct);
        Assert.Equal(3, transport.Sent);
    }

    [Fact]
    public async Task BoardBoundsBodiesAndRejectsInjectedRequestIdentity()
    {
        var transport = new BoardTransport((_, _) => Reply(new string('x', 1024 * 1024 + 1)));
        using var board = Board(transport);
        await Assert.ThrowsAsync<ArgumentException>(() => board.CallAsync(CodexBoardOperation.Post,
            Args("""{"request_id":"forged"}"""), dispatchId: "dispatch", cancellationToken: Ct));
        await Assert.ThrowsAsync<CodexProtocolException>(() => board.CallAsync(CodexBoardOperation.Post,
            Args("{\"text\":\"" + new string('x', 512 * 1024) + "\"}"), dispatchId: "dispatch", cancellationToken: Ct));
        await Assert.ThrowsAsync<CodexProtocolException>(() => board.CallAsync(CodexBoardOperation.ReadThread, Args(), cancellationToken: Ct));
        Assert.Equal(1, transport.Sent);
    }

    [Theory]
    [InlineData(31, 't')]
    [InlineData(4097, 't')]
    [InlineData(32, ' ')]
    [InlineData(32, 'é')]
    public void BoardCredentialRejectsInvalidBytes(int count, char value)
        => Assert.Throws<ArgumentException>(() => new CodexBoardCredential(new string(value, count)));

    private static string Frame(int recipient, string turn, string text) =>
        "event: notification\r\ndata: " + $$$"""
        {"recipient":"{{{Id(recipient)}}}","turn_id":"{{{turn}}}","post":{"message_id":"{{{Id(3)}}}","thread_id":"{{{Id(4)}}}","author":"/root","channel_name":"general","created_at":"2026-01-01T00:00:00Z","text_preview":"{{{text}}}","n_chars":1,"truncated":false}}
        """ + "\r\n\r\n";

    [Fact]
    public async Task BoardNoticesStayOrderedAndBoundToLiveTurn()
    {
        var events = "event: ready\ndata: {}\n\n" + Frame(1, "turn", "first") + Frame(2, "turn", "foreign") +
            Frame(1, "old", "late") + Frame(1, "turn", new string('a', 151)) +
            "event: notification\ndata: invalid\n\n" + Frame(1, "turn", "second");
        using var board = Board(new BoardTransport((request, body) =>
        {
            Assert.EndsWith("/notifications", request.RequestUri?.AbsolutePath);
            Assert.Equal("turn", body.GetProperty("turn_id").GetString());
            return Reply(events);
        }));
        var seen = new List<string?>();
        await board.WatchAsync("turn", (notice, _) =>
        {
            seen.Add(notice.Post.GetProperty("text_preview").GetString());
            return ValueTask.CompletedTask;
        }, Ct);
        Assert.Equal(["first", "second"], seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoardWatchRequiresReadyAndBoundsEachFrame(bool oversized)
    {
        using var board = Board(new BoardTransport((_, _) =>
            Reply(oversized ? new string('x', 512 * 1024 + 1) : Frame(1, "turn", "early"))));
        await Assert.ThrowsAsync<CodexProtocolException>(() =>
            board.WatchAsync("turn", (_, _) => throw new InvalidOperationException(), Ct));
    }
}
