using System.Net;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class NamedAgentRuntimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static Guid Root => Id(1);
    private static Guid Child => Id(2);
    private static Guid Sibling => Id(3);
    private static Guid ParentTurn => Id(10);
    private static Guid RootTurn => Id(11);
    private static Guid Turn => Id(30);
    private static Guid Claim => Id(31);
    private const string Owner = "parent";
    private const string ChildOwner = "child";
    private const string Success = """{"type":"response.completed","response":{"id":"child-response","model":"child","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}}""";
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private static void RequireMac() => Assert.SkipUnless(OperatingSystem.IsMacOS(), "Actual runtime storage requires macOS.");

    private sealed class Fixture : IDisposable
    {
        private string DirectoryPath { get; } = CodexFileSystem.Canonical(Directory.CreateTempSubdirectory("codex-agent-runtime-").FullName);
        internal Task<CodexMacOsSqliteAgentStorage> OpenAsync(bool create = false)
            => CodexMacOsSqliteAgentStorage.OpenAsync(Path.Combine(DirectoryPath, "agents.sqlite"), "account", create, Ct);
        public void Dispose() => Directory.Delete(DirectoryPath, true);
    }

    private sealed class Credentials : ICodexCredentialProvider
    {
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken ct = default)
            => ValueTask.FromResult(new CodexCredentials("test", "account"));
    }

    private sealed class Budget : ICodexUsageObserver
    {
        public Task ReserveAsync(string id, string model, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteAsync(string id, string model, JsonElement response, CancellationToken ct) => Task.CompletedTask;
        public Task IncompleteAsync(string id, string model, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Provider(string response = Success, string? continuation = null) : HttpMessageHandler
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var index = Interlocked.Increment(ref Requests);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + (index == 1 ? response : continuation ?? response) + "\n\n", Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private static CodexThreadStore Store(CodexMacOsSqliteAgentStorage db) => new(db, "account");
    private static CodexThreadAgent Agent(CodexThreadStore store, Provider provider) => new(store, new Credentials(),
        new Budget(), clientFactory: (credentials, usage) => new CodexClient(credentials, handler: provider, usageObserver: usage));

    private static Task<CodexToolOutput> NoTools(CodexToolCall call, CancellationToken ct)
        => throw new InvalidOperationException("No tools are expected.");

    private static CodexNamedAgentWakeRequest Request(Guid child, Guid turn, Guid claim)
        => new(child, 1, 1, claim, turn, ChildOwner, new CodexResponseOptions("child", "instructions")
        {
            Identity = new("session", child.ToString(), turn.ToString())
            {
                ParentThreadId = Root.ToString(), ParentTurnId = ParentTurn.ToString(), RootTurnId = RootTurn.ToString(),
            },
        });

    private static async Task PrepareAsync(CodexThreadStore store, bool sibling = false)
    {
        var parent = await store.CreateAsync(Root, Json("""{"model":"parent"}"""), Ct);
        parent = await store.StartTurnAsync(Root, parent.Revision, ParentTurn, Owner,
            [Json("""{"role":"user","content":"delegate"}""")], RootTurn, Ct);
        async Task Spawn(Guid child, string name, string dispatch, Guid message)
        {
            parent = (await store.AdmitAsync(Root, parent.Revision, ParentTurn, Owner, dispatch, "tool",
                Json("""{"message":"do work"}"""), Ct)).Thread;
            var graph = await store.ReadAgentIdentitiesAsync(Root, Ct);
            await store.SpawnNamedAgentAsync(new(Root, Root, parent.Revision, graph.Graph.Revision, ParentTurn,
                Owner, dispatch, child, name, Json("""{"model":"child"}"""),
                new(message, Root, CodexAgentMailMode.Followup, "work"), 3), Ct);
        }
        await Spawn(Child, "worker", "spawn-one", Id(20));
        if (sibling) await Spawn(Sibling, "other", "spawn-two", Id(21));
    }

    private sealed class Revisions : ICodexAgentRevisionSource
    {
        internal TaskCompletionSource<long?> Next { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<long?> WaitForCommitAsync(Guid rootThreadId, Guid threadId, long afterRevision, CancellationToken ct)
        {
            Assert.Equal(Root, rootThreadId);
            Assert.Equal(Child, threadId);
            Assert.True(afterRevision > 1);
            return Next.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task IndependentConnectionsSharePendingGrantsUntilExplicitFencing()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var first = await fixture.OpenAsync(create: true);
        await PrepareAsync(Store(first), sibling: true);
        await using var second = await fixture.OpenAsync();
        var attempts = await Task.WhenAll(
            first.TryReserveWakeAsync(Root, Child, Claim, Turn, ChildOwner, 1, Ct),
            second.TryReserveWakeAsync(Root, Sibling, Id(41), Id(40), ChildOwner, 1, Ct));
        Assert.Single(attempts, accepted => accepted);
        var winner = attempts[0] ? Request(Child, Turn, Claim) : Request(Sibling, Id(40), Id(41));
        var loser = attempts[0] ? Request(Sibling, Id(40), Id(41)) : Request(Child, Turn, Claim);
        Assert.True(await second.FenceUnadmittedWakeAsync(Root, winner.ThreadId, winner.ClaimId, winner.TurnId,
            ChildOwner, Ct));
        Assert.True(await first.TryReserveWakeAsync(Root, loser.ThreadId, loser.ClaimId, loser.TurnId, ChildOwner, 1, Ct));
    }

    [Theory]
    [InlineData("send_message", "/root", false, true)]
    [InlineData("followup_task", "/root/other", false, true)]
    [InlineData("followup_task", "/root", false, false)]
    [InlineData("send_message", "/root/other", true, false)]
    [InlineData("send_message", "/root/missing", false, false)]
    [InlineData("send_message", "/root", false, false, " ")]
    [InlineData("send_message", "/root", false, false, "work", true)]
    public async Task MessageToolsUseOnlyTheExactAdmittedSender(string tool, string path, bool closed,
        bool accepted, string message = "work", bool extra = false)
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var db = await fixture.OpenAsync(create: true);
        var store = Store(db);
        await PrepareAsync(store, sibling: true);
        if (closed)
        {
            var graph = await store.ReadSpawnGraphAsync(Root, Ct);
            await store.SetSpawnEdgeStatusAsync(Root, graph.Revision, Sibling, CodexThreadSpawnEdgeStatus.Closed, Ct);
        }
        var runtime = new CodexNamedAgentRuntime(store, Root, 1);
        var tools = new CodexAgentMessageToolsV2(store, Root, Child);
        var args = new System.Text.Json.Nodes.JsonObject { ["target"] = path, ["message"] = message };
        if (extra) args["sender"] = Root.ToString();
        var payload = Json("""{"type":"response.completed","response":{"id":"tools","model":"child","output":[{"type":"function_call","id":"item","call_id":"msg"}]}}""");
        var wire = System.Text.Json.Nodes.JsonNode.Parse(payload.GetRawText())?.AsObject()
            ?? throw new InvalidDataException();
        var item = wire["response"]?["output"]?[0]?.AsObject() ?? throw new InvalidDataException();
        item["name"] = tool;
        item["arguments"] = args.ToJsonString();
        using var provider = new Provider(wire.ToJsonString(), Success);
        provider.Release.TrySetResult();
        var request = Request(Child, Turn, Claim);
        request = request with { Options = request.Options with { Tools = tools.Tools } };
        var count = 0;
        var result = await runtime.RunWakeAsync(request, Agent(store, provider), async (call, ct) =>
        {
            count++;
            Assert.True(tools.Handles(call));
            Assert.False(tools.Handles(call with { Namespace = "foreign" }));
            Assert.False(tools.Handles(call with { Name = "send_input" }));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                tools.ExecuteAsync(call with { Input = "{}" }, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new CodexAgentMessageToolsV2(store, Root, Sibling).ExecuteAsync(call, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new CodexAgentMessageToolsV2(Store(db), Root, Child).ExecuteAsync(call, ct));
            var output = await tools.ExecuteAsync(call, ct);
            Assert.Equal(accepted ? CodexToolOutcome.CompletedSuccess : CodexToolOutcome.CompletedUnsuccessful, output.Outcome);
            Assert.Equal(accepted, output.Text.Length == 0);
            await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync(call, ct));
            return output;
        }, Ct);
        Assert.NotNull(result);
        Assert.Equal(1, count);
        Assert.Equal(2, provider.Requests);
        var artifacts = Assert.Single(result.Thread.Turns).NativeBackingArtifacts ?? [];
        var rootBox = await store.ReadAgentMailboxAsync(Root, Root, Ct);
        var siblingBox = await store.ReadAgentMailboxAsync(Root, Sibling, Ct);
        Assert.False(rootBox.HasWakeRequest);
        if (!accepted)
        {
            Assert.Empty(artifacts);
            Assert.Empty(rootBox.Pending);
            Assert.Single(siblingBox.Pending);
            return;
        }
        var activity = Assert.Single(artifacts);
        Assert.Equal("interacted", activity.Item.GetProperty("kind").GetString());
        Assert.Equal(path, activity.Item.GetProperty("agentPath").GetString());
        Assert.Equal("msg", activity.SourceDispatchId);
        Assert.Equal("msg", activity.ItemId);
        var mail = tool == "send_message" ? Assert.Single(rootBox.Pending) : siblingBox.Pending[1];
        Assert.Equal(CodexAgentMessageToolsV2.DeliveryId(Child, Turn, "msg"), mail.Id);
        Assert.Equal(Child, mail.SenderThreadId);
        Assert.Equal(message, mail.Content);
        Assert.Equal(tool == "send_message" ? CodexAgentMailMode.QueueOnly : CodexAgentMailMode.Followup, mail.Mode);
        Assert.Equal(tool == "followup_task" ? Turn : (Guid?)null, mail.FollowupOrigin?.TurnId);
    }

    [Theory]
    [InlineData("list_agents", "{}", true, true, 2)]
    [InlineData("list_agents", "{}", false, true, 1)]
    [InlineData("list_agents", "{\"path_prefix\":\"/root/oth\"}", true, true, 0)]
    [InlineData("list_agents", "{\"path_prefix\":\"/root/other\"}", true, true, 1)]
    [InlineData("list_agents", "{\"foreign\":true}", true, false, 0)]
    [InlineData("interrupt_agent", "{\"target\":\"/root/other\"}", true, true, 0)]
    [InlineData("interrupt_agent", "{\"target\":\"/root/other\"}", false, true, 0)]
    [InlineData("interrupt_agent", "{\"target\":\"/root/worker\"}", true, false, 0)]
    [InlineData("interrupt_agent", "{\"target\":\"/root\"}", true, false, 0)]
    [InlineData("interrupt_agent", "{\"target\":\"/root/unknown\"}", true, false, 0)]
    public async Task LiveAgentToolsResolveOnlyRegisteredTargets(string name, string input, bool active,
        bool accepted, int expectedCount)
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var db = await fixture.OpenAsync(create: true);
        var store = Store(db);
        await PrepareAsync(store, sibling: true);
        var runtime = new CodexNamedAgentRuntime(store, Root, 2);
        var tools = new CodexAgentToolsV2(runtime, Child, directMessages: false);
        Assert.Equal(2, tools.Tools.Count);
        var scoped = new CodexAgentToolsV2(runtime, Child, directMessages: true, toolNamespace: "team");
        var definition = Assert.Single(scoped.Tools);
        Assert.Equal("team", definition.GetProperty("name").GetString());
        Assert.Equal(4, definition.GetProperty("tools").GetArrayLength());
        using var other = new Provider();
        var sibling = active ? runtime.RunWakeAsync(Request(Sibling, Id(40), Id(41)), Agent(store, other), NoTools, Ct) : null;
        try
        {
            if (sibling is not null) await other.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            var wire = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"response.completed","response":{"id":"tools","model":"child","output":[{"type":"function_call","id":"item","call_id":"control"}]}}""");
            var item = wire?["response"]?["output"]?[0]?.AsObject() ?? throw new InvalidDataException();
            item["name"] = name;
            item["arguments"] = input;
            using var provider = new Provider(wire?.ToJsonString() ?? throw new InvalidDataException(), Success);
            provider.Release.TrySetResult();
            var request = Request(Child, Turn, Claim);
            request = request with { Options = request.Options with { Tools = tools.Tools } };
            CodexToolOutput? output = null;
            var result = await runtime.RunWakeAsync(request, Agent(store, provider), async (call, ct) =>
            {
                Assert.True(tools.Handles(call));
                Assert.False(scoped.Handles(call));
                Assert.True(scoped.Handles(call with { Namespace = "team" }));
                Assert.False(tools.Handles(call with { Name = "send_message" }));
                await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync(call with { Input = " " }, ct));
                output = await tools.ExecuteAsync(call, ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync(call, ct));
                return output;
            }, Ct);
            Assert.NotNull(result);
            Assert.NotNull(output);
            Assert.Equal(accepted ? CodexToolOutcome.CompletedSuccess : CodexToolOutcome.CompletedUnsuccessful, output.Outcome);
            var artifacts = Assert.Single(result.Thread.Turns).NativeBackingArtifacts ?? [];
            if (accepted && name == "interrupt_agent")
            {
                Assert.Equal(active ? "running" : "not_found", Json(output.Text).GetProperty("previous_status").GetString());
                var activity = Assert.Single(artifacts);
                Assert.Equal("control", activity.SourceDispatchId);
                Assert.Equal("interrupted", activity.Item.GetProperty("kind").GetString());
                Assert.Equal(Sibling.ToString(), activity.Item.GetProperty("agentThreadId").GetString());
                if (sibling is not null)
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sibling.WaitAsync(TimeSpan.FromSeconds(15), Ct));
                    Assert.Equal("interrupted", Assert.Single((await store.ReadAsync(Sibling, Ct)).Turns).Status);
                }
                else Assert.Empty((await store.ReadAsync(Sibling, Ct)).Turns);
            }
            else
            {
                Assert.Empty(artifacts);
                if (sibling is not null) Assert.False(sibling.IsCompleted);
                if (!accepted) return;
                var agents = Json(output.Text).GetProperty("agents").EnumerateArray().ToArray();
                Assert.Equal(expectedCount, agents.Length);
                Assert.All(agents, entry => Assert.Equal("running", entry.GetProperty("agent_status").GetString()));
                if (agents.Length > 0)
                    Assert.Equal(active ? "/root/other" : "/root/worker", agents[0].GetProperty("agent_name").GetString());
            }
        }
        finally
        {
            other.Release.TrySetResult();
            if (sibling is not null && !sibling.IsCanceled) await sibling.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        }
    }

    [Fact]
    public async Task UnloadedParentReceivesResultsInAcceptanceOrderAcrossRestart()
    {
        RequireMac();
        using var fixture = new Fixture();
        using var first = new Provider();
        using var second = new Provider();
        var later = Id(40);
        await using (var db = await fixture.OpenAsync(create: true))
        {
            var store = Store(db);
            await PrepareAsync(store, sibling: true);
            var runtime = new CodexNamedAgentRuntime(store, Root, 2);
            first.Release.TrySetResult();
            second.Release.TrySetResult();
            Assert.NotNull(await runtime.RunWakeAsync(Request(Child, Turn, Claim), Agent(store, first), NoTools, Ct));
            Assert.NotNull(await runtime.RunWakeAsync(Request(Sibling, later, Id(41)), Agent(store, second), NoTools, Ct));
            Assert.Equal(0, runtime.ActiveExecutions);
        }
        await using (var db = await fixture.OpenAsync())
        {
            var store = Store(db);
            var runtime = new CodexNamedAgentRuntime(store, Root, 2);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runtime.WaitAndDeliverV2Async(Child, Sibling, later, Ct));
            Assert.Empty((await store.ReadAgentMailboxAsync(Root, Root, Ct)).Pending);
            var sibling = await runtime.WaitAndDeliverV2Async(Root, Sibling, later, Ct);
            Assert.Equal(Root, sibling.ActivityThreadId);
            Assert.Equal(1L, sibling.ParentMailboxRevision);
            var child = await runtime.WaitAndDeliverV2Async(Root, Child, Turn, Ct);
            Assert.Equal(2L, child.ParentMailboxRevision);
        }
        await using (var db = await fixture.OpenAsync())
        {
            var store = Store(db);
            var runtime = new CodexNamedAgentRuntime(store, Root, 2);
            var retry = await runtime.WaitAndDeliverV2Async(Root, Sibling, later, Ct);
            Assert.Equal(2L, retry.ParentMailboxRevision);
            var box = await store.ReadAgentMailboxAsync(Root, Root, Ct);
            Assert.False(box.HasWakeRequest);
            Assert.Equal(new[] { Sibling, Child }, box.Pending.Select(item => item.SenderThreadId));
            var parent = Assert.Single((await store.ReadAsync(Root, Ct)).Turns);
            Assert.Equal(new[] { "spawn-two", "spawn-one" },
                (parent.NativeBackingArtifacts ?? []).Select(item => item.SourceDispatchId));
            Assert.Equal(0, runtime.ActiveExecutions);
        }
        Assert.Equal(1, first.Requests);
        Assert.Equal(1, second.Requests);
    }

    [Fact]
    public async Task WaitAndWatchObserveExactLocalTurnWithoutPollingOrCancellingItsRun()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var db = await fixture.OpenAsync(create: true);
        var store = Store(db);
        await PrepareAsync(store, sibling: true);
        var runtime = new CodexNamedAgentRuntime(store, Root, 1);
        using var provider = new Provider();
        var agent = Agent(store, provider);
        var request = Request(Child, Turn, Claim);
        var run = runtime.RunWakeAsync(request, agent, NoTools, Ct);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.Equal(1, runtime.ActiveExecutions);
            await using var watch = runtime.WatchAsync(Root, Child, Turn, Ct).GetAsyncEnumerator(Ct);
            Assert.True(await watch.MoveNextAsync());
            Assert.Equal(CodexNamedAgentExecutionStatus.Running, watch.Current.Status);
            Assert.True(watch.Current.IsLocal);
            var wait = runtime.WaitAsync(Root, Child, Turn, Ct);
            Assert.False(wait.IsCompleted);
            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                var abandoned = runtime.WaitAsync(Root, Child, Turn, cancel.Token);
                var delivery = runtime.WaitAndDeliverV2Async(Root, Child, Turn, cancel.Token);
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery);
                Assert.Empty((await store.ReadAgentMailboxAsync(Root, Root, Ct)).Pending);
            }
            Assert.Equal(1, runtime.ActiveExecutions);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunWakeAsync(request, agent, NoTools, Ct));
            var sibling = Request(Sibling, Id(40), Id(41));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunWakeAsync(sibling, agent, NoTools, Ct));
            Assert.Null(await db.ReadWakeAuthorizationAsync(Root, Sibling, sibling.ClaimId, sibling.TurnId, ChildOwner, Ct));

            await using var other = await fixture.OpenAsync();
            Assert.False(await other.TryReserveWakeAsync(Root, Sibling, sibling.ClaimId, sibling.TurnId, ChildOwner, 1, Ct));
            var feed = new Revisions();
            var remote = new CodexNamedAgentRuntime(Store(other), Root, 1) { RemoteRevisions = feed };
            await using var stream = remote.WatchAsync(Root, Child, Turn, Ct).GetAsyncEnumerator(Ct);
            Assert.True(await stream.MoveNextAsync());
            Assert.False(stream.Current.IsLocal);
            Assert.Equal(CodexNamedAgentExecutionStatus.Running, stream.Current.Status);
            var lost = new Revisions();
            lost.Next.SetResult(null);
            var disconnected = new CodexNamedAgentRuntime(Store(other), Root, 1) { RemoteRevisions = lost };
            Assert.Equal(CodexNamedAgentExecutionStatus.Unconfirmed, (await disconnected.WaitAsync(Root, Child, Turn, Ct)).Status);
            provider.Release.TrySetResult();
            Assert.IsType<CodexThreadAgentResult>(await run);
            var finished = await wait.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.Equal(CodexNamedAgentExecutionStatus.Completed, finished.Status);
            Assert.False(finished.IsLocal);
            Assert.Equal(Turn, finished.TurnId);
            Assert.True(await watch.MoveNextAsync());
            Assert.Equal(finished, watch.Current);
            feed.Next.SetResult(finished.ThreadRevision);
            Assert.True(await stream.MoveNextAsync());
            Assert.Equal(finished, stream.Current);
            Assert.False(await stream.MoveNextAsync());
            Assert.True(await other.TryReserveWakeAsync(Root, Sibling, sibling.ClaimId, sibling.TurnId, ChildOwner, 1, Ct));
            Assert.False(await watch.MoveNextAsync());
            Assert.Equal(0, runtime.ActiveExecutions);
            Assert.Equal(1, provider.Requests);
        }
        finally { provider.Release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SteeringSettlesOnlyJournaledMailAndSurvivesReopen(bool interrupt)
    {
        RequireMac();
        using var fixture = new Fixture();
        await using (var db = await fixture.OpenAsync(create: true))
        {
            var store = Store(db);
            await PrepareAsync(store);
            var runtime = new CodexNamedAgentRuntime(store, Root, 1);
            using var provider = new Provider();
            var run = runtime.RunWakeAsync(Request(Child, Turn, Claim), Agent(store, provider), NoTools, Ct);
            try
            {
                await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
                var box = await store.ReadAgentMailboxAsync(Root, Child, Ct);
                box = await store.EnqueueAgentMailAsync(Root, Child, box.Revision,
                    new(Id(70), Root, CodexAgentMailMode.QueueOnly, "opaque", true), Ct);
                box = await store.EnqueueAgentMailAsync(Root, Child, box.Revision,
                    new(Id(71), Root, CodexAgentMailMode.Followup, "updated task"), Ct);
                box = await store.EnqueueAgentMailAsync(Root, Child, box.Revision,
                    new(Id(72), Root, CodexAgentMailMode.QueueOnly, "later"), Ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    runtime.SteerMailboxAsync(Child, Id(99), Id(73), box.Revision, Ct));
                var held = await runtime.SteerMailboxAsync(Child, Turn, Id(73), box.Revision, Ct);
                Assert.Equal(2, held.Claim?.MessageCount);
                Assert.Equal(3, held.Pending.Count);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    runtime.SteerMailboxAsync(Child, Turn, Id(74), held.Revision, Ct));
                if (interrupt)
                {
                    Assert.True((await runtime.InterruptAsync(Root, Child, Turn, Ct)).Requested);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                    Assert.Equal(1, provider.Requests);
                }
                else
                {
                    provider.Release.TrySetResult();
                    Assert.IsType<CodexThreadAgentResult>(await run);
                    Assert.Equal(2, provider.Requests);
                }
            }
            finally { provider.Release.TrySetResult(); }
        }
        await using var reopened = await fixture.OpenAsync();
        var cold = Store(reopened);
        var after = await cold.ReadAgentMailboxAsync(Root, Child, Ct);
        Assert.Null(after.Claim);
        var admitted = after.Receipts.Where(r => r.Steering is not null).ToArray();
        if (interrupt)
        {
            Assert.Empty(admitted);
            Assert.Equal(new[] { Id(70), Id(71), Id(72) }, after.Pending.Select(m => m.Id));
            return;
        }
        Assert.Equal(Id(72), Assert.Single(after.Pending).Id);
        Assert.Equal(new[] { Id(70), Id(71) }, admitted.Select(r => r.Id));
        var turn = Assert.Single((await cold.ReadAsync(Child, Ct)).Turns);
        foreach (var receipt in admitted)
        {
            var evidence = Assert.IsType<CodexAgentSteeringReceipt>(receipt.Steering);
            Assert.Equal(Turn, evidence.TurnId);
            Assert.Equal(ChildOwner, evidence.OwnerId);
            Assert.Equal(Id(73), evidence.ClaimId);
            Assert.Equal(Root, evidence.SenderThreadId);
            var item = turn.Output[evidence.OutputIndex];
            Assert.Equal("amsg_" + receipt.Id.ToString("D"), item.GetProperty("id").GetString());
            Assert.Equal(receipt.Id == Id(70), evidence.IsEncrypted);
            if (evidence.IsEncrypted)
                Assert.Equal("opaque", item.GetProperty("content")[1].GetProperty("encrypted_content").GetString());
        }
    }

    [Fact]
    public async Task InterruptTargetsOnlyExactLocalInvocationAndReportsDurableInterruption()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var first = await fixture.OpenAsync(create: true);
        await using var second = await fixture.OpenAsync();
        var store = Store(first);
        await PrepareAsync(store);
        var runtime = new CodexNamedAgentRuntime(store, Root, 1);
        var external = new CodexNamedAgentRuntime(Store(second), Root, 1);
        using var provider = new Provider();
        var run = runtime.RunWakeAsync(Request(Child, Turn, Claim), Agent(store, provider), NoTools, Ct);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            var observed = await external.WaitAsync(Root, Child, Turn, Ct);
            Assert.Equal(CodexNamedAgentExecutionStatus.Running, observed.Status);
            Assert.False(observed.IsLocal);
            Assert.False((await external.InterruptAsync(Root, Child, Turn, Ct)).Requested);
            Assert.False((await runtime.InterruptAsync(Root, Child, Id(99), Ct)).Requested);
            await Assert.ThrowsAsync<ArgumentException>(() => runtime.InterruptAsync(Child, Child, Turn, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => runtime.InterruptAsync(Child, Root, ParentTurn, Ct));
            var waiting = runtime.WaitAsync(Root, Child, Turn, Ct);
            var interrupted = await runtime.InterruptAsync(Root, Child, Turn, Ct);
            Assert.True(interrupted.Requested);
            Assert.Equal(CodexNamedAgentExecutionStatus.Running, interrupted.Before.Status);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            var settled = await waiting.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.Equal(CodexNamedAgentExecutionStatus.Interrupted, settled.Status);
            Assert.False(settled.IsLocal);
            Assert.Equal(0, runtime.ActiveExecutions);
            Assert.Equal("interrupted", Assert.Single((await store.ReadAsync(Child, Ct)).Turns).Status);
            Assert.Equal(1, provider.Requests);
            Assert.False((await runtime.InterruptAsync(Root, Child, Turn, Ct)).Requested);
        }
        finally { provider.Release.TrySetResult(); }
    }

    [Fact]
    public async Task InterruptWaitsForAdmittedToolToSettleWithoutStartingAnotherRequest()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var db = await fixture.OpenAsync(create: true);
        var store = Store(db);
        await PrepareAsync(store);
        var runtime = new CodexNamedAgentRuntime(store, Root, 1);
        const string toolResponse = """{"type":"response.completed","response":{"id":"tool-response","model":"child","output":[{"type":"function_call","name":"read","call_id":"call-read","arguments":"{}"}]}}""";
        using var provider = new Provider(toolResponse);
        provider.Release.TrySetResult();
        var request = Request(Child, Turn, Claim);
        request = request with { Options = request.Options with
        {
            Tools = [Json("""{"type":"function","name":"read","parameters":{"type":"object","properties":{},"additionalProperties":false}}""")],
        } };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken toolToken = default;
        var run = runtime.RunWakeAsync(request, Agent(store, provider), async (_, ct) =>
        {
            toolToken = ct;
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new CodexToolOutput("observed result");
        }, Ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            var wait = runtime.WaitAsync(Root, Child, Turn, Ct);
            Assert.True((await runtime.InterruptAsync(Root, Child, Turn, Ct)).Requested);
            Assert.False(toolToken.IsCancellationRequested);
            Assert.False(run.IsCompleted);
            Assert.Equal(1, runtime.ActiveExecutions);
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.Equal(CodexNamedAgentExecutionStatus.Interrupted, (await wait).Status);
            var turn = Assert.Single((await store.ReadAsync(Child, Ct)).Turns);
            var receipt = Assert.Single(turn.Dispatches, item => item.CallId == "call-read");
            Assert.Equal("succeeded", receipt.State);
            Assert.Contains("observed result", receipt.Result!.Value.GetRawText());
            Assert.Equal(1, provider.Requests);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task KnownPreAdmissionFailureFencesItsOwnGrantAndAllowsFreshWake()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var db = await fixture.OpenAsync(create: true);
        var store = Store(db);
        await PrepareAsync(store);
        var runtime = new CodexNamedAgentRuntime(store, Root, 1);
        var request = Request(Child, Turn, Claim);
        using var provider = new Provider();
        provider.Release.TrySetResult();
        var agent = Agent(store, provider);
        await Assert.ThrowsAsync<ArgumentException>(() => runtime.RunWakeAsync(request with
        {
            Options = request.Options with { Identity = request.Options.Identity! with { ParentThreadId = Id(99).ToString() } },
        }, agent, NoTools, Ct));
        Assert.Equal(CodexAgentWakeGrantState.Fenced,
            await db.ReadWakeAuthorizationAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
        Assert.Equal(CodexAgentWakeGrantState.Fenced, await runtime.ReconcileStoppedWakeAsync(request, Ct));
        Assert.Null((await store.ReadAgentMailboxAsync(Root, Child, Ct)).Claim);
        Assert.Empty((await store.ReadAsync(Child, Ct)).Turns);
        Assert.Equal(0, provider.Requests);
        Assert.IsType<CodexThreadAgentResult>(await runtime.RunWakeAsync(Request(Child, Id(40), Id(41)), agent, NoTools, Ct));
        Assert.Equal(1, provider.Requests);
    }

    [Fact]
    public async Task SettledSubtreeCloseIsAtomicAndPreservesMailAndHistoricalIdentities()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using (var first = await fixture.OpenAsync(create: true))
        {
            var store = Store(first);
            await PrepareAsync(store);
            var directory = await store.ReadAgentIdentitiesAsync(Root, Ct);
            var grandchild = Id(4);
            await store.UpsertSpawnEdgeAsync(Root, directory.Graph.Revision, new(Child, grandchild,
                CodexThreadSpawnEdgeStatus.Open), Ct);
            var graph = await store.ReadSpawnGraphAsync(Root, Ct);
            var runtime = new CodexNamedAgentRuntime(store, Root, 1);
            await Assert.ThrowsAsync<ArgumentException>(() => runtime.CloseSettledSubtreeAsync(Child, Child, graph.Revision, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => runtime.CloseSettledSubtreeAsync(Child, Root, graph.Revision, Ct));
            Assert.True(await first.AuthorizeWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            await Assert.ThrowsAsync<CodexThreadConflictException>(() => runtime.CloseSettledSubtreeAsync(Root, Child, graph.Revision, Ct));
            var unchanged = await store.ReadSpawnGraphAsync(Root, Ct);
            Assert.Equal(graph.Revision, unchanged.Revision);
            Assert.All(unchanged.Edges, edge => Assert.Equal(CodexThreadSpawnEdgeStatus.Open, edge.Status));
            Assert.True(await first.FenceUnadmittedWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            await runtime.CloseSettledSubtreeAsync(Root, Child, graph.Revision, Ct);
            Assert.All((await store.ReadSpawnGraphAsync(Root, Ct)).Edges, edge => Assert.Equal(CodexThreadSpawnEdgeStatus.Closed, edge.Status));
            Assert.False(await first.AuthorizeWakeAsync(Root, Child, Id(33), Id(32), ChildOwner, Ct));
        }
        await using var reopened = await fixture.OpenAsync();
        var after = Store(reopened);
        var recorded = await after.ReadAgentIdentitiesAsync(Root, Ct);
        Assert.Empty(recorded.RestorableDescendants);
        Assert.Equal("/root/worker", recorded.GetRecorded(Child).Path);
        Assert.Equal(2, recorded.Graph.Edges.Count);
        Assert.All(recorded.Graph.Edges, edge => Assert.Equal(CodexThreadSpawnEdgeStatus.Closed, edge.Status));
        Assert.Equal(Id(20), Assert.Single((await after.ReadAgentMailboxAsync(Root, Child, Ct)).Pending).Id);
        Assert.Empty((await after.ReadAsync(Child, Ct)).Turns);
    }

    [Fact]
    public async Task OpenRealtimeOwnershipPreventsClosingASettledNamedAgent()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var db = await fixture.OpenAsync(create: true);
        var store = Store(db);
        await PrepareAsync(store);
        var child = await store.ReadAsync(Child, Ct);
        child = await store.CreateRealtimeSessionAsync(Child, child.Revision, "voice", "rtc_test", "v3", "voice-owner", Ct);
        var graph = await store.ReadSpawnGraphAsync(Root, Ct);
        var runtime = new CodexNamedAgentRuntime(store, Root, 1);
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => runtime.CloseSettledSubtreeAsync(Root, Child, graph.Revision, Ct));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => store.SetSpawnEdgeStatusAsync(Root,
            graph.Revision, Child, CodexThreadSpawnEdgeStatus.Closed, Ct));
        Assert.Equal(graph.Revision, (await store.ReadSpawnGraphAsync(Root, Ct)).Revision);
    }
}
