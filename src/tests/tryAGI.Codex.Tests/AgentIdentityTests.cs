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

    private static CodexInMemoryAgentBoard LocalBoard(Func<CodexNamedAgentIdentity, string, CodexBoardRights>? policy = null)
    {
        var storage = new Storage
        {
            Snapshot = new(new("account", Id(1), "one", [Edge(1, 2), Edge(1, 3, true)]),
                [Child(1, 2, "/root/left"), Child(1, 3, "/root/closed")])
        };
        return new(new CodexThreadStore(storage, "account"), Id(1),
            policy ?? ((_, _) => new CodexBoardRights(true, true, true, true)));
    }

    [Fact]
    public async Task LocalBoardRacingDispatchesCommitOnceAndNeverAliasOtherCallers()
    {
        using var board = LocalBoard();
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
            board.PostAsync(Id(1), "d", "notes", "hello", createChannel: true, cancellationToken: Ct), Ct)));
        Assert.Single(results.Distinct());
        var other = await board.PostAsync(Id(2), "d", "notes", "hello", cancellationToken: Ct);
        Assert.NotEqual(results[0].MessageId, other.MessageId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            board.PostAsync(Id(1), "d", "notes", "changed", createChannel: true, cancellationToken: Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            board.PostAsync(Id(1), "d", "notes", "hello", cancellationToken: Ct));
    }

    [Fact]
    public async Task LocalBoardLimitsReplayToExactRecipientsAndSupportsScalarSlices()
    {
        using var board = LocalBoard();
        var post = await board.PostAsync(Id(1), "one", "room", "a😀z", createChannel: true,
            notify: ["/root/left"], cancellationToken: Ct);
        var content = await board.ReadPostAsync(Id(2), post.MessageId, 1, 1, Ct);
        Assert.Equal("😀", content.Text);
        Assert.Equal(2, content.NextOffset);
        Assert.Equal(3, content.Characters);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            board.PostAsync(Id(1), "one", "room", "a😀z", createChannel: true, notify: [], cancellationToken: Ct));
        using var other = LocalBoard();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => other.ReadPostAsync(Id(1), post.MessageId, 0, 3, Ct));
    }

    [Fact]
    public async Task LocalBoardSeparatesPostReplyReadAndSubscriptionGrants()
    {
        using var board = LocalBoard((actor, _) => actor.ThreadId == Id(1)
            ? new(true, true, true, true) : new(Reply: true));
        var root = await board.PostAsync(Id(1), "one", "room", "text", createChannel: true, cancellationToken: Ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            board.PostAsync(Id(2), "two", "room", "topic", cancellationToken: Ct));
        var reply = await board.PostAsync(Id(2), "two", "room", "reply", root.MessageId, cancellationToken: Ct);
        Assert.Equal(root.ThreadId, reply.ThreadId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => board.ReadPostAsync(Id(2), root.MessageId, 0, 1, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            board.SetSubscriptionAsync(Id(1), "room", null, true, Id(2), Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            board.PostAsync(Id(1), "three", "room", "nested", reply.MessageId, cancellationToken: Ct));
    }

    [Theory]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("")]
    [InlineData("line\nbreak")]
    public async Task LocalBoardRejectsMalformedChannels(string name)
    {
        using var board = LocalBoard();
        await Assert.ThrowsAsync<ArgumentException>(() => board.CreateChannelAsync(Id(1), name, cancellationToken: Ct));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task LocalBoardExcludesClosedOrUnknownAgent(int caller)
    {
        using var board = LocalBoard();
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            board.PostAsync(Id(caller), "one", "room", "text", createChannel: true, cancellationToken: Ct));
    }

    [Fact]
    public async Task LocalBoardRejectsInvalidRecipientsAndLimitsBeforeChannelCreation()
    {
        using var board = LocalBoard();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => board.PostAsync(Id(1), "one", "room", "text",
            createChannel: true, notify: ["/root/closed"], cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => board.PostAsync(Id(1), "one", "room", new string('é', 32769),
            createChannel: true, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => board.CreateChannelAsync(Id(1), new string('é', 257), cancellationToken: Ct));
        await board.CreateChannelAsync(Id(1), "room", cancellationToken: Ct);
    }

    [Fact]
    public async Task LocalBoardWatchesPreserveOrderExcludeSelfAndDeduplicateReplay()
    {
        using var board = LocalBoard();
        await board.CreateChannelAsync(Id(1), "room", cancellationToken: Ct);
        await board.SetSubscriptionAsync(Id(2), "room", null, true, cancellationToken: Ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await using var watch = board.WatchAsync(Id(2), "turn", deadline.Token).GetAsyncEnumerator(deadline.Token);
        var next = watch.MoveNextAsync().AsTask();
        await board.PostAsync(Id(2), "self", "room", "self", cancellationToken: Ct);
        var text = new string('x', 151);
        for (var i = 0; i < 2; i++)
            await board.PostAsync(Id(1), "first", "room", text, notify: ["/root/left", "/root/left"], cancellationToken: Ct);
        Assert.True(await next);
        Assert.Equal(150, watch.Current.Content.Text.Length);
        Assert.Equal(151, watch.Current.Content.Characters);
        Assert.Equal("turn", watch.Current.TurnId);
        await board.PostAsync(Id(1), "reply", "room", "thread only", watch.Current.Content.Post.ThreadId, cancellationToken: Ct);
        await board.PostAsync(Id(1), "last", "room", "last", cancellationToken: Ct);
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal("last", watch.Current.Content.Text);
    }

    [Fact]
    public async Task LocalBoardExplicitThreadOptOutSurvivesPostingAndNewWatch()
    {
        using var board = LocalBoard();
        var root = await board.PostAsync(Id(1), "root", "room", "text", createChannel: true, cancellationToken: Ct);
        await board.SetSubscriptionAsync(Id(2), "room", root.ThreadId, false, cancellationToken: Ct);
        await board.PostAsync(Id(2), "mine", "room", "reply", root.ThreadId, cancellationToken: Ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        foreach (var turn in new[] { "a", "b" })
        {
            await using var watch = board.WatchAsync(Id(2), turn, deadline.Token).GetAsyncEnumerator(deadline.Token);
            var next = watch.MoveNextAsync().AsTask();
            await board.PostAsync(Id(1), turn + "silent", "room", "silent", root.ThreadId, cancellationToken: Ct);
            await board.PostAsync(Id(1), turn + "direct", "room", "direct", root.ThreadId,
                notify: ["/root/left"], cancellationToken: Ct);
            Assert.True(await next);
            Assert.Equal(turn, watch.Current.TurnId);
            Assert.Equal("direct", watch.Current.Content.Text);
        }
    }

    [Theory]
    [InlineData(false, false, false, false, false, false, false, CodexAgentBoardBackend.Disabled)]
    [InlineData(false, true, true, false, false, false, false, CodexAgentBoardBackend.Disabled)]
    [InlineData(false, false, true, true, false, false, true, CodexAgentBoardBackend.Connected)]
    [InlineData(true, false, true, true, false, false, false, CodexAgentBoardBackend.Mcp)]
    [InlineData(true, true, true, false, true, true, false, CodexAgentBoardBackend.Mcp)]
    [InlineData(true, true, false, true, true, true, false, CodexAgentBoardBackend.Remote)]
    [InlineData(true, true, false, true, true, false, false, CodexAgentBoardBackend.InMemory)]
    [InlineData(true, true, false, true, false, false, false, CodexAgentBoardBackend.Disabled)]
    [InlineData(true, true, false, false, false, false, false, CodexAgentBoardBackend.Local)]
    public void BoardFactoryMatchesHostPrecedence(bool v2, bool enabled, bool mcp, bool ephemeral,
        bool memory, bool remote, bool connected, CodexAgentBoardBackend expected)
        => Assert.Equal(expected, new CodexAgentBoardOptions(v2, enabled, mcp, ephemeral, memory, remote, connected).Select());

    private sealed class BoardWire : ICodexMcpTransport
    {
        private readonly System.Threading.Channels.Channel<JsonElement> replies =
            System.Threading.Channels.Channel.CreateUnbounded<JsonElement>();
        internal readonly List<JsonElement> Calls = [];
        internal int Starts;
        internal int Lists;
        internal bool DenyTransport;
        internal bool DenyActor;
        internal bool BadInventory;

        public ValueTask SendAsync(JsonElement message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!message.TryGetProperty("id", out var id)) return ValueTask.CompletedTask;
            string result;
            switch (message.GetProperty("method").GetString())
            {
                case "initialize":
                    Starts++;
                    result = """{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":true}},"serverInfo":{"name":"fake","version":"1"}}""";
                    break;
                case "tools/list":
                    Lists++;
                    result = BadInventory ? """{"tools":[{}]}""" :
                        """{"tools":[{"name":"post","inputSchema":{"type":"object"},"future":true},{"name":"append","inputSchema":{}}]}""";
                    break;
                case "tools/call":
                    Calls.Add(message.GetProperty("params").Clone());
                    result = """{"content":[],"future":42}""";
                    break;
                default: throw new InvalidOperationException();
            }
            return replies.Writer.WriteAsync(Args("{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() +
                ",\"result\":" + result + "}"), cancellationToken);
        }

        internal void Invalidate() => replies.Writer.TryWrite(Args("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}"""));

        public async ValueTask<JsonElement?> ReceiveAsync(CancellationToken cancellationToken)
            => await replies.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync()
        {
            replies.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private static CodexAgentBoardMcp Discussion(BoardWire wire)
    {
        var storage = new Storage
        {
            Snapshot = new(new("account", Id(1), "revision", [Edge(1, 2)]), [Child(1, 2, "/root/child")])
        };
        return new(new CodexThreadStore(storage, "account"), Id(1), wire,
            (request, _) => ValueTask.FromResult(!wire.DenyTransport || request.Method != "tools/call"),
            (request, _) => ValueTask.FromResult(!wire.DenyActor || request.Operation != "post"));
    }

    [Fact]
    public async Task BoardMcpOneSessionSeparateCallerMetadataAndIndependentStop()
    {
        var wire = new BoardWire();
        await using var session = Discussion(wire);
        await using var root = await session.BindAsync(Id(1), Ct);
        await using var child = await session.BindAsync(Id(2), Ct);
        Assert.Equal(1, wire.Starts);
        Assert.True(root.RefreshPending);
        var catalog = await root.CatalogForStepAsync(Ct);
        Assert.True(Assert.Single(catalog.Tools).GetProperty("future").GetBoolean());
        Assert.Same(catalog, await root.CatalogForStepAsync(Ct));
        Assert.False(root.RefreshPending);
        Assert.True(child.RefreshPending);
        await child.CatalogForStepAsync(Ct);
        Assert.Equal(2, wire.Lists);
        await child.CallAsync("post", Args(), Ct);
        await child.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => child.CallAsync("post", Args(), Ct));
        var result = await root.CallAsync("post", Args(), Ct);
        Assert.Equal(42, result.GetProperty("future").GetInt32());
        Assert.Equal([Id(2), Id(1)], wire.Calls.Select(p => p.GetProperty("_meta").GetProperty("threadId").GetGuid()));
        Assert.All(wire.Calls, p => Assert.Equal(Id(1), p.GetProperty("_meta").GetProperty("sessionId").GetGuid()));
        await using var rebound = await session.BindAsync(Id(2), Ct);
        Assert.True(rebound.RefreshPending);
    }

    [Theory]
    [InlineData("append", "{}")]
    [InlineData("read_post", "{}")]
    [InlineData("post", "{\"threadId\":\"other\"}")]
    [InlineData("post", "{\"sessionId\":\"other\"}")]
    [InlineData("post", "{\"_meta\":{}}")]
    [InlineData("post", "[]")]
    public async Task BoardMcpRejectsUnadvertisedAndForgedCalls(string name, string arguments)
    {
        var wire = new BoardWire();
        await using var session = Discussion(wire);
        await using var member = await session.BindAsync(Id(1), Ct);
        await member.CatalogForStepAsync(Ct);
        await Assert.ThrowsAsync<CodexProtocolException>(() => member.CallAsync(name, Args(arguments), Ct));
        Assert.Empty(wire.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoardMcpBothHostPoliciesRemainMandatory(bool transport)
    {
        var wire = new BoardWire();
        await using var session = Discussion(wire);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => session.BindAsync(Id(3), Ct));
        Assert.Equal(0, wire.Starts);
        await using var member = await session.BindAsync(Id(1), Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BindAsync(Id(1), Ct));
        await member.CatalogForStepAsync(Ct);
        wire.DenyTransport = transport;
        wire.DenyActor = !transport;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => member.CallAsync("post", Args(), Ct));
        Assert.Empty(wire.Calls);
    }

    [Fact]
    public async Task BoardMcpInvalidationRequiresSuccessfulStepRefresh()
    {
        var wire = new BoardWire { BadInventory = true };
        await using var session = Discussion(wire);
        await using var member = await session.BindAsync(Id(1), Ct);
        await Assert.ThrowsAsync<CodexProtocolException>(() => member.CatalogForStepAsync(Ct));
        Assert.True(member.RefreshPending);
        wire.BadInventory = false;
        await member.CatalogForStepAsync(Ct);
        wire.Invalidate();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!member.RefreshPending) await Task.Delay(5, timeout.Token);
        await Assert.ThrowsAsync<CodexProtocolException>(() => member.CallAsync("post", Args(), Ct));
        await member.CatalogForStepAsync(Ct);
        await member.CallAsync("post", Args(), Ct);
        Assert.Equal(3, wire.Lists);
        Assert.Single(wire.Calls);
    }
}
