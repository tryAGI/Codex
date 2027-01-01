using System.Net;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class SqliteAgentStorageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static Guid Root => Id(1);
    private static Guid Child => Id(2);
    private static Guid ParentTurn => Id(10);
    private static Guid RootTurn => Id(11);
    private static Guid Claim => Id(31);
    private static Guid Turn => Id(30);
    private const string Owner = "parent-owner";
    private const string ChildOwner = "child-owner";
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private static void RequireMac() => Assert.SkipUnless(OperatingSystem.IsMacOS(), "Actual agent SQLite adapter requires macOS.");
    private const string Success = """{"type":"response.completed","response":{"id":"child-response","model":"child","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}}""";

    private sealed class Fixture : IDisposable
    {
        internal string DirectoryPath { get; } = CodexFileSystem.Canonical(Directory.CreateTempSubdirectory("codex-agent-sqlite-").FullName);
        internal string Path => System.IO.Path.Combine(DirectoryPath, "agents.sqlite");
        internal Task<CodexMacOsSqliteAgentStorage> Open(bool create = false, string account = "account")
            => CodexMacOsSqliteAgentStorage.OpenAsync(Path, account, create, Ct);
        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }

    private static CodexThreadStore Store(CodexMacOsSqliteAgentStorage db) => new(db, "account");

    private static async Task<CodexNamedAgentSpawnRequest> Prepare(CodexThreadStore store)
    {
        var parent = await store.CreateAsync(Root, Json("""{"model":"parent"}"""), Ct);
        parent = await store.StartTurnAsync(Root, parent.Revision, ParentTurn, Owner,
            [Json("""{"role":"user","content":"delegate"}""")], RootTurn, Ct);
        var admitted = await store.AdmitAsync(Root, parent.Revision, ParentTurn, Owner, "spawn-call", "tool",
            Json("""{"task_name":"worker","message":"do work"}"""), Ct);
        var graph = await store.ReadAgentIdentitiesAsync(Root, Ct);
        return new(Root, Root, admitted.Thread.Revision, graph.Graph.Revision, ParentTurn, Owner, "spawn-call",
            Child, "worker", Json("""{"model":"child","sandbox":"read-only"}"""),
            new(Id(20), Root, CodexAgentMailMode.Followup, "do work"), 2);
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

    private sealed class Handler(List<JsonElement> requests) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            requests.Add(Json(await request.Content!.ReadAsStringAsync(ct)));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + Success + "\n\n", Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private static Task<CodexThreadAgentResult?> Wake(CodexThreadStore store, List<JsonElement> requests, string owner = ChildOwner)
        => store.RunAgentMailboxWakeAsync(new CodexThreadAgent(store, new Credentials(), new Budget(),
                clientFactory: (credentials, usage) => new CodexClient(credentials, handler: new Handler(requests), usageObserver: usage)),
            Root, Child, 1, 1, Claim, Turn, owner,
            new CodexResponseOptions("child", "instructions")
            {
                Identity = new("session", Child.ToString(), Turn.ToString())
                {
                    ParentThreadId = Root.ToString(), ParentTurnId = ParentTurn.ToString(), RootTurnId = RootTurn.ToString(),
                },
            }, (_, _) => throw new InvalidOperationException("No tools."), cancellationToken: Ct);

    private static async Task<(CodexAgentMailbox Box, JsonElement[] Input)> Reserve(CodexMacOsSqliteAgentStorage db,
        Guid claimId, Guid turnId, long mailboxRevision = 1)
    {
        var store = Store(db);
        var directory = await store.ReadAgentIdentitiesAsync(Root, Ct);
        var box = await store.ReadAgentMailboxAsync(Root, Child, Ct);
        Assert.Equal(mailboxRevision, box.Revision);
        var input = new[] { CodexAgentMailWakeAdmission.Project(directory.GetRecorded(Root), directory.GetActive(Child), Assert.Single(box.Pending)) };
        var reservation = new CodexAgentMailClaim(claimId, ChildOwner, turnId, 1, true)
        {
            WakeAdmission = new(directory.Graph.Revision, CodexAgentMailWakeAdmission.Fingerprint(input)),
        };
        var next = box with { Revision = box.Revision + 1, Claim = reservation };
        Assert.True(await db.CompareExchangeAgentMailboxAsync(box.Revision, next, CodexAgentMailboxOperation.Claim, Ct));
        return (next, input);
    }

    [Fact]
    public async Task NamedSpawnWakeAndTerminalResultSurviveRealDatabaseReopen()
    {
        RequireMac();
        using var fixture = new Fixture();
        CodexNamedAgentSpawnRequest request;
        await using (var db = await fixture.Open(create: true))
        {
            var store = Store(db);
            request = await Prepare(store);
            var child = await store.SpawnNamedAgentAsync(request, Ct);
            Assert.Equal(Child, child.ThreadId);
        }
        CodexThreadDocument finished;
        await using (var db = await fixture.Open())
        {
            var store = Store(db);
            var identity = await store.InspectNamedAgentSpawnAsync(request, Ct);
            Assert.NotNull(identity);
            Assert.Equal("/root/worker", identity.Path);
            var mailbox = await store.ReadAgentMailboxAsync(Root, Child, Ct);
            Assert.Equal(request.InitialMessage, Assert.Single(mailbox.Pending));
            Assert.Equal(1L, (await store.ReadAsync(Child, Ct)).Revision);
            var requests = new List<JsonElement>();
            // No grant means no accepted claim, no journal turn, and no provider request.
            await Assert.ThrowsAsync<CodexThreadConflictException>(() => Wake(store, requests));
            Assert.True(await db.AuthorizeWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            Assert.Equal(CodexAgentWakeGrantState.Granted, await db.ReadWakeAuthorizationAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            Assert.Null(await db.ReadWakeAuthorizationAsync(Root, Child, Claim, Turn, "wrong-owner", Ct));
            await Assert.ThrowsAsync<CodexThreadConflictException>(() => Wake(store, requests, "wrong-owner"));
            Assert.Empty(requests);
            var run = Assert.IsType<CodexThreadAgentResult>(await Wake(store, requests));
            finished = run.Thread;
            Assert.Equal("completed", Assert.Single(finished.Turns).Status);
            Assert.Single(requests);
            var settled = await store.ReadAgentMailboxAsync(Root, Child, Ct);
            Assert.Equal(request.InitialMessage.Id, Assert.Single(settled.Receipts).Id);
            Assert.Empty(settled.Pending);
            Assert.Null(settled.Claim);
            Assert.False(await db.FenceUnadmittedWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            var delivered = await store.DeliverNamedAgentCompletedResultAsync(Root, Child, Turn, finished.Revision, 0, Ct);
            Assert.Equal("done", Assert.Single(delivered.Pending).Content);
            Assert.False(delivered.HasWakeRequest);
        }
        await using (var db = await fixture.Open())
        {
            var store = Store(db);
            var result = await store.ReadAgentMailboxAsync(Root, Root, Ct);
            Assert.Equal(CodexAgentCompletedResult.DeliveryId(Child, Turn), Assert.Single(result.Pending).Id);
            Assert.Equal(CodexAgentWakeGrantState.Consumed, await db.ReadWakeAuthorizationAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            var retry = await store.DeliverNamedAgentCompletedResultAsync(Root, Child, Turn, finished.Revision, result.Revision, Ct);
            Assert.Equal(result.Revision, retry.Revision);
            Assert.Single(retry.Pending);
            Assert.Equal("completed", Assert.Single((await store.ReadAsync(Child, Ct)).Turns).Status);
        }
    }

    [Fact]
    public async Task LaterTaskReportsActivityToSiblingAndQueuesResultOnlyForParentAfterRestart()
    {
        RequireMac();
        using var fixture = new Fixture();
        var target = Id(80);
        var followup = Id(81);
        var requests = new List<JsonElement>();
        long targetRevision;
        long issuerRevision;
        await using (var db = await fixture.Open(create: true))
        {
            var store = Store(db);
            var first = await Prepare(store);
            await store.SpawnNamedAgentAsync(first, Ct);
            var source = await store.AdmitAsync(Root, first.ExpectedParentRevision, ParentTurn, Owner,
                "spawn-second", "tool", Json("{}"), Ct);
            await store.SpawnNamedAgentAsync(first with
            {
                ChildThreadId = target, TaskName = "second", SourceDispatchId = "spawn-second",
                ExpectedGraphRevision = (await store.ReadSpawnGraphAsync(Root, Ct)).Revision,
                ExpectedParentRevision = source.Thread.Revision, InitialMessage = first.InitialMessage with { Id = Id(82) },
            }, Ct);
            Assert.True(await db.AuthorizeWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            var (pending, input) = await Reserve(db, Claim, Turn);
            var active = await store.StartTurnAsync(Child, 1, Turn, ChildOwner, input, RootTurn, Ct,
                turnTrigger: CodexAgentMailWakeAdmission.TurnTrigger(Claim));
            Assert.True(await store.ReconcileAgentMailboxWakeAsync(Root, Child, pending.Revision, Claim, ChildOwner, Ct));
            var dispatch = await store.AdmitAsync(Child, active.Revision, Turn, ChildOwner, "send-task",
                "tool", Json("""{"target":"second"}"""), Ct);
            issuerRevision = dispatch.Thread.Revision;
            var runner = new CodexThreadAgent(store, new Credentials(), new Budget(),
                clientFactory: (credentials, usage) => new CodexClient(credentials, handler: new Handler(requests),
                    usageObserver: usage));
            Task<CodexThreadAgentResult?> Run(Guid claim, Guid turn, Guid parentTurn, long mailbox, long revision)
                => store.RunAgentMailboxWakeAsync(runner, Root, target, mailbox, revision, claim, turn, ChildOwner,
                    new CodexResponseOptions("child", "instructions")
                    {
                        Identity = new("session", target.ToString(), turn.ToString())
                        {
                            ParentThreadId = Root.ToString(), ParentTurnId = parentTurn.ToString(),
                            RootTurnId = RootTurn.ToString(),
                        },
                    }, (_, _) => throw new InvalidOperationException("No tools."), cancellationToken: Ct);
            Assert.True(await db.AuthorizeWakeAsync(Root, target, Id(83), Id(84), ChildOwner, Ct));
            var previous = Assert.IsType<CodexThreadAgentResult>(await Run(Id(83), Id(84), ParentTurn, 1, 1));
            var mailbox = await store.ReadAgentMailboxAsync(Root, target, Ct);
            var task = new CodexAgentMail(Id(85), Child, CodexAgentMailMode.Followup, "later");
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnqueueNamedAgentFollowupAsync(
                Root, target, mailbox.Revision, task, Turn, ChildOwner, "wrong", Ct));
            mailbox = await store.EnqueueNamedAgentFollowupAsync(Root, target, mailbox.Revision, task,
                Turn, ChildOwner, "send-task", Ct);
            Assert.True(await db.AuthorizeWakeAsync(Root, target, Id(86), followup, ChildOwner, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                Run(Id(86), followup, ParentTurn, mailbox.Revision, previous.Thread.Revision));
            var result = Assert.IsType<CodexThreadAgentResult>(await Run(Id(86), followup, Turn,
                mailbox.Revision, previous.Thread.Revision));
            targetRevision = result.Thread.Revision;
            var delivery = await store.DeliverNamedAgentCompletedResultAsync(Root, target, followup,
                targetRevision, 0, Ct);
            Assert.False(delivery.HasWakeRequest);
            Assert.Equal(target, Assert.Single(delivery.Pending).SenderThreadId);
        }
        await using var reopened = await fixture.Open();
        var cold = Store(reopened);
        var activity = await cold.ObserveNamedAgentFollowupCompletionAsync(Root, target, followup,
            targetRevision, issuerRevision, Ct);
        Assert.Equal(Child, activity.Thread.Id);
        var artifact = Assert.Single(Assert.Single(activity.Thread.Turns).NativeBackingArtifacts ?? []);
        Assert.Equal("send-task", artifact.SourceDispatchId);
        Assert.Equal("subagent-completed-" + followup.ToString("D"), artifact.ItemId);
        var duplicate = await cold.ObserveNamedAgentFollowupCompletionAsync(Root, target, followup,
            targetRevision, activity.Thread.Revision, Ct);
        Assert.False(duplicate.Admitted);
        var recovered = await new CodexNamedAgentRuntime(cold, Root, 1)
            .WaitAndDeliverV2Async(Root, target, followup, Ct);
        Assert.Equal(Child, recovered.ActivityThreadId);
        Assert.Equal(1L, recovered.ParentMailboxRevision);
        Assert.Empty((await cold.ReadAgentMailboxAsync(Root, Child, Ct)).Pending);
        Assert.Single((await cold.ReadAgentMailboxAsync(Root, Root, Ct)).Pending);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task IndependentConnectionsRaceForExactlyOneSpawnAndWakeGrant()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var first = await fixture.Open(create: true);
        await using var second = await fixture.Open();
        var left = Store(first);
        var right = Store(second);
        var request = await Prepare(left);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Spawn(CodexThreadStore store, CodexNamedAgentSpawnRequest candidate)
        {
            await start.Task;
            try { await store.SpawnNamedAgentAsync(candidate, Ct); return true; }
            catch (CodexThreadConflictException) { return false; }
        }
        var one = Spawn(left, request);
        var two = Spawn(right, request with { ChildThreadId = Id(3), TaskName = "other" });
        start.SetResult();
        var winners = await Task.WhenAll(one, two);
        Assert.Single(winners, won => won);
        var directory = await right.ReadAgentIdentitiesAsync(Root, Ct);
        var child = Assert.Single(directory.RestorableDescendants).ThreadId;
        var losingChild = child == Child ? Id(3) : Child;
        await Assert.ThrowsAsync<KeyNotFoundException>(() => left.ReadAsync(losingChild, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => right.ReadAgentMailboxAsync(Root, losingChild, Ct));
        var grants = await Task.WhenAll(
            first.AuthorizeWakeAsync(Root, child, Id(31), Id(30), ChildOwner, Ct),
            second.AuthorizeWakeAsync(Root, child, Id(33), Id(32), "other-owner", Ct));
        Assert.Single(grants, won => won);
    }

    [Fact]
    public void DirectResultRequiresConfirmedDispatchAndFinalInference()
    {
        var seed = new CodexStoredTurn(Turn, RootTurn, ChildOwner, "completed", DateTimeOffset.UnixEpoch,
            [], [], [], DateTimeOffset.UnixEpoch);
        var response = Json("""{"id":"response","output":[{"type":"function_call","call_id":"action"}]}""");
        var call = response.GetProperty("output")[0];
        var inference = new CodexStoredDispatch("request", "inference", new string('a', 64), "succeeded", response)
            { InferenceCompletion = CodexInferenceRecovery.Capture(seed, "response", response, [call]) };
        var result = Json("""{"type":"function_call_output","call_id":"action","output":"private"}""");
        var tool = new CodexStoredDispatch("action", "tool", new string('b', 64), "succeeded", result);
        var terminal = seed with { Output = [call, result], Dispatches = [inference, tool], DirectToolCallId = "action" };
        var mail = CodexAgentCompletedResult.FromCompletedTurn(Child, terminal);
        Assert.Equal("action", mail.CompletedResult?.DirectToolCallId);
        Assert.Empty(mail.Content);
        Assert.Throws<InvalidOperationException>(() =>
            CodexAgentCompletedResult.FromCompletedTurn(Child, terminal with { DirectToolCallId = null }));
        Assert.Throws<InvalidDataException>(() => CodexAgentCompletedResult.FromCompletedTurn(Child,
            terminal with { Dispatches = [inference, tool with { State = "unknown" }] }));
        Assert.Throws<InvalidDataException>(() => CodexAgentCompletedResult.FromCompletedTurn(Child,
            terminal with { Dispatches = [inference, tool with { Result = Json("{}") }] }));
        var narration = Json("""{"role":"assistant","content":"confirmed"}""");
        Assert.Equal("confirmed", CodexAgentCompletedResult.FromCompletedTurn(Child,
            terminal with { Output = [call, result, narration] }).Content);
    }

    [Theory]
    [InlineData(CodexAgentStopKind.Failed, "Agent errored: ")]
    [InlineData(CodexAgentStopKind.GuardianDenied, "Agent interrupted by Guardian: ")]
    [InlineData(CodexAgentStopKind.Shutdown, "Agent shut down.")]
    [InlineData(CodexAgentStopKind.Interrupted, null)]
    public async Task StoppedTurnUsesOnlyDurableOwnerEvidence(CodexAgentStopKind kind, string? prefix)
    {
        RequireMac();
        using var fixture = new Fixture();
        long revision;
        await using (var db = await fixture.Open(create: true))
        {
            var store = Store(db);
            await store.SpawnNamedAgentAsync(await Prepare(store), Ct);
            Assert.True(await db.AuthorizeWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            var (box, input) = await Reserve(db, Claim, Turn);
            var active = await store.StartTurnAsync(Child, 1, Turn, ChildOwner, input, RootTurn, Ct,
                turnTrigger: CodexAgentMailWakeAdmission.TurnTrigger(Claim));
            Assert.True(await store.ReconcileAgentMailboxWakeAsync(Root, Child, box.Revision, Claim, ChildOwner, Ct));
            var stop = new CodexAgentStop(kind, kind is CodexAgentStopKind.Failed or CodexAgentStopKind.GuardianDenied
                ? new string('x', 3604) : null);
            revision = (await store.StopNamedAgentTurnAsync(Child, active.Revision, Turn, ChildOwner, stop, Ct)).Revision;
        }
        await using (var db = await fixture.Open())
        {
            var store = Store(db);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.DeliverNamedAgentCompletedResultAsync(Root, Child, Turn, revision, 0, Ct));
            if (prefix is not null)
            {
                var turn = Assert.Single((await store.ReadAsync(Child, Ct)).Turns);
                Assert.Equal(kind is CodexAgentStopKind.Failed or CodexAgentStopKind.GuardianDenied
                    ? "failed" : "interrupted", turn.Status);
                var original = CodexAgentStop.FromStoppedTurn(Child, turn);
                Assert.NotNull(original);
                await Assert.ThrowsAsync<CodexThreadConflictException>(() =>
                    store.EnqueueAgentMailAsync(Root, Root, 0, original with { Content = "forged" }, Ct));
            }
            var observed = await new CodexNamedAgentRuntime(store, Root, 1)
                .WaitAndDeliverV2Async(Root, Child, Turn, Ct);
            Assert.Null(observed.ActivityThreadId);
            Assert.Equal(prefix is null ? (long?)null : 1L, observed.ParentMailboxRevision);
            var result = await store.DeliverNamedAgentStopAsync(Root, Child, Turn, revision, observed.ParentMailboxRevision ?? 0, Ct);
            if (prefix is null)
            {
                Assert.Null(result);
                Assert.Empty((await store.ReadAgentMailboxAsync(Root, Root, Ct)).Pending);
                return;
            }
            Assert.NotNull(result);
            var notice = Assert.Single(result.Pending);
            Assert.Equal(kind, notice.StopResult?.Kind);
            Assert.Null(notice.CompletedResult);
            Assert.StartsWith(prefix, notice.Content, StringComparison.Ordinal);
            if (kind != CodexAgentStopKind.Shutdown)
                Assert.Contains("…1 tokens truncated…", notice.Content, StringComparison.Ordinal);
        }
        await using (var db = await fixture.Open())
        {
            var store = Store(db);
            var box = await store.ReadAgentMailboxAsync(Root, Root, Ct);
            var retry = await store.DeliverNamedAgentStopAsync(Root, Child, Turn, revision, box.Revision, Ct);
            Assert.NotNull(retry);
            Assert.Equal(box.Revision, retry.Revision);
            Assert.Single(retry.Pending);
        }
    }

    [Fact]
    public async Task ReopenAfterJournalAdmissionSettlesExistingClaimWithoutDispatch()
    {
        RequireMac();
        using var fixture = new Fixture();
        long revision;
        await using (var db = await fixture.Open(create: true))
        {
            var store = Store(db);
            await store.SpawnNamedAgentAsync(await Prepare(store), Ct);
            Assert.True(await db.AuthorizeWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            var (box, input) = await Reserve(db, Claim, Turn);
            revision = box.Revision;
            await Assert.ThrowsAsync<CodexThreadConflictException>(() => store.StartTurnAsync(Child, 1, Turn,
                ChildOwner, [Json("""{"type":"message","role":"user","content":"forged"}""")], RootTurn, Ct,
                turnTrigger: CodexAgentMailWakeAdmission.TurnTrigger(Claim)));
            var admitted = await store.StartTurnAsync(Child, 1, Turn, ChildOwner, input, RootTurn, Ct,
                turnTrigger: CodexAgentMailWakeAdmission.TurnTrigger(Claim));
            Assert.Equal(Turn, Assert.Single(admitted.Turns).Id);
            Assert.Equal(Claim, (await store.ReadAgentMailboxAsync(Root, Child, Ct)).Claim?.Id);
        }
        await using (var db = await fixture.Open())
        {
            var store = Store(db);
            Assert.False(await db.FenceUnadmittedWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            Assert.True(await store.ReconcileAgentMailboxWakeAsync(Root, Child, revision, Claim, ChildOwner, Ct));
            var settled = await store.ReadAgentMailboxAsync(Root, Child, Ct);
            Assert.Empty(settled.Pending);
            Assert.Single(settled.Receipts);
            Assert.Null(settled.Claim);
            Assert.Empty(Assert.Single((await store.ReadAsync(Child, Ct)).Turns).Dispatches);
            Assert.False(await db.AuthorizeWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
        }
    }

    [Fact]
    public async Task RevokedClaimCannotAdmitAndGraphCloseFencesNewMail()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var first = await fixture.Open(create: true);
        await using var second = await fixture.Open();
        var store = Store(first);
        await store.SpawnNamedAgentAsync(await Prepare(store), Ct);
        Assert.True(await first.AuthorizeWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
        var (box, input) = await Reserve(first, Claim, Turn);
        var other = Store(second);
        var graph = await other.ReadSpawnGraphAsync(Root, Ct);
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => other.SetSpawnEdgeStatusAsync(Root,
            graph.Revision, Child, CodexThreadSpawnEdgeStatus.Closed, Ct));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => other.ReleaseAgentMailAsync(Root, Child,
            box.Revision, Claim, ChildOwner, Ct));
        Assert.True(await second.FenceUnadmittedWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
        Assert.Equal(CodexAgentWakeGrantState.Fenced, await first.ReadWakeAuthorizationAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => store.StartTurnAsync(Child, 1, Turn, ChildOwner,
            input, RootTurn, Ct, turnTrigger: CodexAgentMailWakeAdmission.TurnTrigger(Claim)));
        var released = await other.ReleaseAgentMailAsync(Root, Child, box.Revision, Claim, ChildOwner, Ct);
        Assert.Null(released.Claim);
        Assert.Single(released.Pending);
        Assert.False(await first.AuthorizeWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
        await other.SetSpawnEdgeStatusAsync(Root, graph.Revision, Child, CodexThreadSpawnEdgeStatus.Closed, Ct);
        Assert.Empty((await store.ReadAgentIdentitiesAsync(Root, Ct)).RestorableDescendants);
        Assert.False(await first.AuthorizeWakeAsync(Root, Child, Id(33), Id(32), ChildOwner, Ct));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => store.EnqueueAgentMailAsync(Root, Child,
            released.Revision, new(Id(21), Root, CodexAgentMailMode.Followup, "not allowed"), Ct));
        Assert.Empty((await other.ReadAsync(Child, Ct)).Turns);
    }

    [Fact]
    public async Task DeletionIsOptInAndRejectsExternalForksAndStaleGraphPlans()
    {
        RequireMac();
        using var legacy = new Fixture();
        await using (var old = await legacy.Open(create: true))
            Assert.False(Store(old).SupportsDeletion);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CodexMacOsSqliteAgentStorage.OpenWithDeletionAsync(legacy.Path, "account", false, Ct));
        using var fixture = new Fixture();
        await using var db = await CodexMacOsSqliteAgentStorage.OpenWithDeletionAsync(fixture.Path, "account", true, Ct);
        await using var other = await CodexMacOsSqliteAgentStorage.OpenWithDeletionAsync(fixture.Path, "account", false, Ct);
        var store = Store(db);
        var root = await store.CreateAsync(Root, Json("{}"), Ct);
        var first = await db.ReadDeletionPlanAsync("account", Root, Ct);
        var graph = await store.ReadSpawnGraphAsync(Root, Ct);
        await store.UpsertSpawnEdgeAsync(Root, graph.Revision, new(Root, Child, CodexThreadSpawnEdgeStatus.Open), Ct);
        Assert.False(await other.CompareDeleteAsync(first, Ct));
        var current = await db.ReadDeletionPlanAsync("account", Root, Ct);
        Assert.Equal(Child, current.Targets[0].ThreadId);
        Assert.Null(current.Targets[0].Revision);
        Assert.Equal(Root, current.Targets[1].ThreadId);
        await store.ForkAsync(Root, root.Revision, Id(66), cancellationToken: Ct);
        Assert.False(await other.CompareDeleteAsync(current, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.ReadDeletionPlanAsync("account", Root, Ct));
        var fork = await store.ReadDeletionSnapshotAsync(Id(66), Ct);
        await store.CommitDeletionAsync(fork, Ct);
        var snapshot = await store.ReadDeletionSnapshotAsync(Root, Ct);
        await store.CommitDeletionAsync(snapshot, Ct);
        Assert.Null(await other.ReadAsync(Root, Ct));
        Assert.False(await other.CompareDeleteAsync(current, Ct));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => Store(other).CreateAsync(Child, Json("{}"), Ct));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => Store(other).CreateAsync(Root, Json("{}"), Ct));
    }

    [Fact]
    public async Task DeleteNamedLeafFencesGrantsAndSurvivesReopenWithoutReplayingDispatch()
    {
        RequireMac();
        using var fixture = new Fixture();
        CodexNamedAgentSpawnRequest request;
        await using (var db = await CodexMacOsSqliteAgentStorage.OpenWithDeletionAsync(fixture.Path, "account", true, Ct))
        {
            var store = Store(db);
            request = await Prepare(store);
            var child = await store.SpawnNamedAgentAsync(request, Ct);
            var plan = await db.ReadDeletionPlanAsync("account", Child, Ct);
            Assert.True(await db.AuthorizeWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            Assert.False(await db.CompareDeleteAsync(plan, Ct));
            var graph = await store.ReadSpawnGraphAsync(Root, Ct);
            Assert.False(await db.CompareClosePendingSpawnAsync("account", child, graph.Revision, Ct));
            Assert.True(await db.FenceUnadmittedWakeAsync(Root, Child, Claim, Turn, ChildOwner, Ct));
            Assert.True(await db.CompareClosePendingSpawnAsync("account", child, graph.Revision, Ct));
            Assert.False(await db.CompareDeleteAsync(plan, Ct));
            var pending = await db.ReadDeletionPlanAsync("account", Child, Ct);
            Assert.True(await db.CompareDeleteAsync(pending, Ct));
        }
        await using var reopened = await CodexMacOsSqliteAgentStorage.OpenWithDeletionAsync(fixture.Path, "account", false, Ct);
        var recovered = Store(reopened);
        Assert.Null(await reopened.ReadAsync(Child, Ct));
        var updated = await recovered.ReadSpawnGraphAsync(Root, Ct);
        Assert.Empty(updated.Edges);
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => recovered.SpawnNamedAgentAsync(request with
        {
            ExpectedGraphRevision = updated.Revision, ChildThreadId = Id(55), TaskName = "other",
        }, Ct));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => recovered.UpsertSpawnEdgeAsync(Root,
            updated.Revision, new(Root, Child, CodexThreadSpawnEdgeStatus.Open), Ct));
        Assert.Equal(request.ExpectedParentRevision, (await recovered.ReadAsync(Root, Ct)).Revision);
    }

    [Fact]
    public async Task GraphOnlyReservationSurvivesReopenAndCrossTreeReparentIsRefused()
    {
        RequireMac();
        using var fixture = new Fixture();
        var otherRoot = Id(40);
        await using (var db = await fixture.Open(create: true))
        {
            var store = Store(db);
            await store.CreateAsync(Root, Json("{}"), Ct);
            await store.CreateAsync(otherRoot, Json("{}"), Ct);
            var graph = await store.ReadSpawnGraphAsync(Root, Ct);
            await store.UpsertSpawnEdgeAsync(Root, graph.Revision, new(Root, Child, CodexThreadSpawnEdgeStatus.Open), Ct);
        }
        await using (var db = await fixture.Open())
        {
            var store = Store(db);
            Assert.Equal(Child, Assert.Single(await store.ListSpawnChildrenAsync(Root, cancellationToken: Ct)));
            Assert.Empty((await store.ReadAgentIdentitiesAsync(Root, Ct)).RestorableDescendants);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => store.ReadAsync(Child, Ct));
            var graph = await store.ReadSpawnGraphAsync(otherRoot, Ct);
            await Assert.ThrowsAsync<CodexThreadConflictException>(() => store.UpsertSpawnEdgeAsync(otherRoot,
                graph.Revision, new(otherRoot, Child, CodexThreadSpawnEdgeStatus.Open), Ct));
            await store.CreateAsync(Child, Json("{}"), Ct);
            Assert.Equal(0L, (await store.ReadAgentMailboxAsync(Root, Child, Ct)).Revision);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => store.ReadAgentMailboxAsync(otherRoot, Child, Ct));
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Open(account: "foreign"));
        await Assert.ThrowsAsync<IOException>(() => fixture.Open(create: true));
    }

    private sealed class BoardStorage : ICodexAgentIdentityStorage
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

    private static CodexThreadStore FamilyStore() => new(new BoardStorage
    {
        Snapshot = new(new("account", Root, "revision", [new(Root, Child, CodexThreadSpawnEdgeStatus.Open)]),
            [new(Child, Root, Root, "/root/left")])
    }, "account");

    [Fact]
    public async Task SilentWritesKeepDispatchModeAcrossRestore()
    {
        using var board = WorkingBoard();
        var post = await board.AppendAsync(Root, "a", "room", "🧭", createChannel: true, cancellationToken: Ct);
        var reply = await board.AppendAsync(Root, "b", "room", "ok", post.ThreadId, cancellationToken: Ct);
        var snapshot = BoardSnapshot.Decode(board.Capture().Encode(), Root);
        Assert.Empty(snapshot.Subscriptions);
        using var restored = WorkingBoard();
        restored.Restore(snapshot);
        Assert.Equal(reply, await restored.AppendAsync(Root, "b", "room", "ok", post.ThreadId, cancellationToken: Ct));
        Assert.Equal("🧭", (await restored.ReadPostAsync(Root, post.MessageId, 0, 1, Ct)).Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            restored.PostAsync(Root, "b", "room", "ok", post.ThreadId, cancellationToken: Ct));
        Assert.Equal(2, restored.Capture().Posts.Length);
        using var invalid = WorkingBoard();
        var row = snapshot.Posts[0] with { Notify = ["/root"] };
        Assert.Throws<InvalidDataException>(() => invalid.Restore(snapshot with { Posts = [row] }));
    }

    [Fact]
    public async Task BoardChecksScopeAndDelegatedSubscriptions()
    {
        var store = FamilyStore();
        using var foreign = new CodexInMemoryAgentBoard(store, Child, (_, _) => new(true, true, true, true));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            foreign.AppendAsync(Child, "a", "room", "x", createChannel: true, cancellationToken: Ct));
        var readable = false;
        using var board = new CodexInMemoryAgentBoard(store, Root,
            (actor, _) => new(actor.ThreadId == Root || readable, false, false, true, actor.ThreadId == Root));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            board.CreateChannelAsync(Child, "room", subscribe: true, cancellationToken: Ct));
        await board.CreateChannelAsync(Root, "room", cancellationToken: Ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            board.SetSubscriptionAsync(Root, "room", null, true, Child, Ct));
        readable = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            board.SetSubscriptionAsync(Child, "room", null, true, Root, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            board.AppendAsync(Child, "a", "room", "x", cancellationToken: Ct));
        await board.SetSubscriptionAsync(Root, "room", null, true, Child, Ct);
        Assert.Equal(Child, Assert.Single(board.Capture().Subscriptions).Recipient);
    }

    [Fact]
    public async Task BoardWatchOrdersDiscussionAndExcludesReplayAndSilentWrites()
    {
        using var board = new CodexInMemoryAgentBoard(FamilyStore(), Root, (_, _) => new(true, true, true, true));
        await board.CreateChannelAsync(Root, "room", cancellationToken: Ct);
        await board.SetSubscriptionAsync(Child, "room", null, true, cancellationToken: Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        foreach (var turn in new[] { "first", "second" })
        {
            await using var watch = board.WatchAsync(Child, turn, timeout.Token).GetAsyncEnumerator(timeout.Token);
            var pending = watch.MoveNextAsync().AsTask();
            await using var other = board.WatchAsync(Child, "duplicate", timeout.Token).GetAsyncEnumerator(timeout.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.MoveNextAsync().AsTask());
            await board.AppendAsync(Root, turn + "log", "room", "log", cancellationToken: Ct);
            var first = await board.PostAsync(Root, turn, "room", "one", notify: ["/root/left"], cancellationToken: Ct);
            Assert.True(await pending);
            Assert.Equal(first, watch.Current.Content.Post);
            Assert.Equal(turn, watch.Current.TurnId);
            Assert.Equal(Child, watch.Current.Recipient);
            await board.PostAsync(Root, turn, "room", "one", notify: ["/root/left"], cancellationToken: Ct);
            var second = await board.PostAsync(Root, turn + "2", "room", "two", cancellationToken: Ct);
            Assert.True(await watch.MoveNextAsync());
            Assert.Equal(second, watch.Current.Content.Post);
        }
    }

    [Fact]
    public async Task PersistentSilentAppendSurvivesReopen()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var db = await CodexMacOsSqliteAgentStorage.OpenWithBoardsAsync(fixture.Path, "account", true, Ct);
        await Store(db).CreateAsync(Root, Json("{}"), Ct);
        var board = db.OpenBoard(Root, Root, (_, _) => new(true, true, true, true));
        var post = await board.AppendAsync("d", "room", "x", createChannel: true, cancellationToken: Ct);
        await using var other = await CodexMacOsSqliteAgentStorage.OpenWithBoardsAsync(fixture.Path, "account", false, Ct);
        var reopened = other.OpenBoard(Root, Root, (_, _) => new(true, true, true, true));
        Assert.Equal(post, await reopened.AppendAsync("d", "room", "x", createChannel: true, cancellationToken: Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.PostAsync("d", "room", "x", createChannel: true, cancellationToken: Ct));
    }

    private sealed class BoardHandler(HttpContent response) : HttpMessageHandler
    {
        public int Sends { get; private set; }
        public string? Path { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Sends++;
            Path = request.RequestUri?.AbsolutePath;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = response });
        }
    }

    private static CodexRemoteAgentBoard RemoteBoard(BoardHandler handler, bool allow = true) =>
        new(new Uri("https://board.invalid"), FamilyStore(), Root, Child, new CodexBoardCredential(new string('x', 32)),
            (_, _) => ValueTask.FromResult(allow), handler);

    [Fact]
    public async Task RemoteBoardRejectsUnsupportedAndUnauthorizedCallsBeforeSendAndBoundsBothDirections()
    {
        using var response = new ByteArrayContent(new byte[1024 * 1024 + 1]);
        using var handler = new BoardHandler(response);
        using var denied = RemoteBoard(handler, false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            denied.CallAsync(CodexBoardOperation.ListChannels, Json("{}"), cancellationToken: Ct));
        using var board = RemoteBoard(handler);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => board.DeleteAsync(Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            board.CallAsync(CodexBoardOperation.Append, Json("{}"), cancellationToken: Ct));
        var large = Json("{\"text\":\"" + new string('a', 512 * 1024) + "\"}");
        await Assert.ThrowsAsync<CodexProtocolException>(() =>
            board.CallAsync(CodexBoardOperation.Post, large, dispatchId: "d", cancellationToken: Ct));
        Assert.Equal(0, handler.Sends);
        await Assert.ThrowsAsync<CodexProtocolException>(() =>
            board.CallAsync(CodexBoardOperation.ListChannels, Json("{}"), cancellationToken: Ct));
        Assert.Equal(1, handler.Sends);
        Assert.Equal($"/v1/boards/{Root:D}/call", handler.Path);
    }

    [Fact]
    public async Task RemoteBoardDeliversOnlyValidCurrentTurnNoticesAfterReady()
    {
        static string Frame(Guid recipient, string turn, Guid message, string channel) =>
            "event: notification\ndata: " + $$$"""
            {"recipient":"{{{recipient}}}","turn_id":"{{{turn}}}","post":{"message_id":"{{{message}}}","thread_id":"{{{Root}}}","channel_name":"{{{channel}}}","author":"/root","created_at":"2026-01-01T00:00:00Z","n_chars":1,"truncated":false,"text_preview":"x"}}
            """ + "\n\n";
        using var response = new StringContent("event: ready\ndata: {}\n\n" +
            Frame(Root, "t", Id(3), "room") + Frame(Child, "old", Id(4), "room") +
            Frame(Child, "t", Guid.Empty, "room") + Frame(Child, "t", Id(5), " ") +
            Frame(Child, "t", Id(6), "room") + Frame(Child, "t", Id(7), "room"));
        using var handler = new BoardHandler(response);
        using var board = RemoteBoard(handler);
        var received = new List<Guid>();
        await board.WatchAsync("t", (notice, _) =>
        {
            received.Add(notice.Post.GetProperty("message_id").GetGuid());
            return ValueTask.CompletedTask;
        }, Ct);
        Assert.Equal(new[] { Id(6), Id(7) }, received);
        Assert.Equal($"/v1/boards/{Root:D}/notifications", handler.Path);
    }

    private static BoardSnapshot SampleBoard() => new(Root, new(StringComparer.Ordinal) { ["room"] = null },
        [new(new(Id(111), Id(111), "room", "/root/left", DateTimeOffset.UnixEpoch), Child,
            "dispatch", "hello 😀", ["/root"], true)],
        [new("room", null, Child, true), new("room", Id(111), Root, false)]);

    private static CodexInMemoryAgentBoard WorkingBoard() => new(new CodexThreadStore(new BoardStorage(), "account"),
        Root, (_, _) => new(true, true, true, true));

    [Fact]
    public void BoardPreservesDiscussionWhenRemovingDispatchAndSubscriptionAuthority()
    {
        var sample = SampleBoard();
        var copy = BoardSnapshot.Decode(sample.Encode(), Root).RemoveMembers([Child]);
        using var board = WorkingBoard();
        board.Restore(copy);
        var restored = board.Capture();
        var row = Assert.Single(restored.Posts);
        Assert.Equal(sample.Posts[0].Metadata, row.Metadata);
        Assert.Equal("hello 😀", row.Text);
        Assert.Null(row.Caller);
        Assert.Null(row.Dispatch);
        Assert.Empty(row.Notify);
        Assert.Equal(sample.Subscriptions[1], Assert.Single(restored.Subscriptions));
        Assert.Equal(Child, sample.Posts[0].Caller);
    }

    [Fact]
    public async Task RestoredBoardChecksDispatchAndUnicodeOffsets()
    {
        using var first = WorkingBoard();
        var post = await first.PostAsync(Root, "d", "room", "a😀b", createChannel: true, cancellationToken: Ct);
        await first.SetSubscriptionAsync(Root, "room", post.ThreadId, false, cancellationToken: Ct);
        using var second = WorkingBoard();
        second.Restore(BoardSnapshot.Decode(first.Capture().Encode(), Root));
        Assert.Equal(post, await second.PostAsync(Root, "d", "room", "a😀b", createChannel: true, cancellationToken: Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            second.PostAsync(Root, "d", "room", "other", createChannel: true, cancellationToken: Ct));
        Assert.Equal("😀", (await second.ReadPostAsync(Root, post.MessageId, 1, 1, Ct)).Text);
        Assert.Single(second.Capture().Posts);
        Assert.Contains(second.Capture().Subscriptions, s => s.Thread == post.ThreadId && !s.Enabled);
    }

    [Fact]
    public void BoardRefusesWrongRootAndDanglingSubscription()
    {
        var sample = SampleBoard();
        Assert.Throws<InvalidDataException>(() => BoardSnapshot.Decode(sample.Encode(), Child));
        using var board = WorkingBoard();
        Assert.Throws<KeyNotFoundException>(() => board.Restore(sample with { Posts = [] }));
    }

    [Fact]
    public async Task BoardRevisionFencesDeletionAndConcurrentWrites()
    {
        RequireMac();
        using var fixture = new Fixture();
        await using var db = await CodexMacOsSqliteAgentStorage.OpenWithBoardsAsync(fixture.Path, "account", true, Ct);
        await Store(db).CreateAsync(Root, Json("{}"), Ct);
        var first = await db.ReadDeletionPlanAsync("account", Root, Ct);
        var stale = await db.ReadBoardAsync(Root, Root, Ct);
        var board = db.OpenBoard(Root, Root, (_, _) => new(true, true, true, true));
        var post = await board.PostAsync("d", "room", "x", createChannel: true, cancellationToken: Ct);
        Assert.False(await db.CompareDeleteAsync(first, Ct));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() =>
            db.CommitBoardAsync(Root, stale.Graph, stale.Version, SampleBoard().Encode(), Ct));
        await using var other = await CodexMacOsSqliteAgentStorage.OpenWithBoardsAsync(fixture.Path, "account", false, Ct);
        var current = await other.ReadDeletionPlanAsync("account", Root, Ct);
        var reopened = other.OpenBoard(Root, Root, (_, _) => new(true, true, true, true));
        Assert.Equal(post, await reopened.PostAsync("d", "room", "x", createChannel: true, cancellationToken: Ct));
        Assert.True(await other.CompareDeleteAsync(current, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => board.ReadPostAsync(post.MessageId, 0, 1, Ct));
    }

    [Fact]
    public async Task BoardFormatRequiresExplicitOptIn()
    {
        RequireMac();
        using var legacy = new Fixture();
        await using var db = await CodexMacOsSqliteAgentStorage.OpenWithDeletionAsync(legacy.Path, "account", true, Ct);
        Assert.Throws<InvalidOperationException>(() => db.OpenBoard(Root, Root, (_, _) => new()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CodexMacOsSqliteAgentStorage.OpenWithBoardsAsync(legacy.Path, "account", false, Ct));
        using var fixture = new Fixture();
        await using var current = await CodexMacOsSqliteAgentStorage.OpenWithBoardsAsync(fixture.Path, "account", true, Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CodexMacOsSqliteAgentStorage.OpenWithDeletionAsync(fixture.Path, "account", false, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CodexMacOsSqliteAgentStorage.OpenWithBoardsAsync(fixture.Path, "other", false, Ct));
    }

    [Fact]
    public async Task BoardQueriesApplyVisibilityBeforePagination()
    {
        var hide = false;
        using var board = new CodexInMemoryAgentBoard(new CodexThreadStore(new BoardStorage(), "account"), Root,
            (_, name) => new(!hide || name != "private", true, true, true));
        var first = await board.PostAsync(Root, "a", "visible", "One", createChannel: true, cancellationToken: Ct);
        var secret = await board.PostAsync(Root, "b", "private", "One", createChannel: true, cancellationToken: Ct);
        var last = await board.PostAsync(Root, "c", "visible", "ONE more", cancellationToken: Ct);
        hide = true;
        var channel = Assert.Single((await board.ListChannelsAsync(Root, "VIS", cancellationToken: Ct)).Results);
        Assert.Equal("/root", channel.CreatedBy);
        Assert.Equal(2, channel.MessageCount);
        Assert.Equal(last.MessageId, channel.LastMessageId);
        var page = await board.SearchPostsAsync(Root, "one", limit: 1, cancellationToken: Ct);
        Assert.Equal("AAAAAQ", page.NextCursor);
        Assert.Equal(last, Assert.Single(page.Results).Post);
        var next = await board.SearchPostsAsync(Root, "one", cursor: page.NextCursor, limit: 1, cancellationToken: Ct);
        Assert.Equal(first, Assert.Single(next.Results).Post);
        Assert.Null(next.NextCursor);
        var recent = await board.SearchPostsAsync(Root, author: "/root", after: first.MessageId, cancellationToken: Ct);
        Assert.Equal(last, Assert.Single(recent.Results).Post);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            board.SearchPostsAsync(Root, after: secret.MessageId, cancellationToken: Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => board.ListThreadsAsync(Root, "private", cancellationToken: Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => board.ReadThreadAsync(Root, secret.ThreadId, cancellationToken: Ct));
    }

    [Fact]
    public async Task DiscussionRestoresCreationMetadataAndBoundsPreviews()
    {
        using var board = WorkingBoard();
        await board.CreateChannelAsync(Root, "room", "description", cancellationToken: Ct);
        var content = new string('a', 20001);
        var first = await board.PostAsync(Root, "1", "room", content, cancellationToken: Ct);
        var reply = await board.PostAsync(Root, "2", "room", content, first.ThreadId, cancellationToken: Ct);
        using var restored = WorkingBoard();
        restored.Restore(BoardSnapshot.Decode(board.Capture().Encode(), Root));
        var channel = Assert.Single((await restored.ListChannelsAsync(Root, cancellationToken: Ct)).Results);
        Assert.NotNull(channel.CreatedAt);
        Assert.Equal("description", channel.Description);
        var summary = Assert.Single((await restored.ListThreadsAsync(Root, "room", maxChars: 30000, cancellationToken: Ct)).Results);
        Assert.Equal(1, summary.ReplyCount);
        Assert.Equal(reply, summary.LatestReply?.Post);
        Assert.Equal(10000, summary.RootPost.NextOffset);
        var thread = await restored.ReadThreadAsync(Root, first.ThreadId, maxChars: 30000, cancellationToken: Ct);
        Assert.Equal(10000, thread.RootPost.NextOffset);
        Assert.Equal(10000, Assert.Single(thread.Replies.Results).NextOffset);
        Assert.Equal(20000, (await restored.ReadPostAsync(Root, first.MessageId, 0, 30000, Ct)).NextOffset);
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            restored.ReadThreadAsync(Root, reply.MessageId, cancellationToken: Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("AAAAAQ==")]
    [InlineData("!AAAAA")]
    [InlineData("AAAAAB")]
    public async Task RejectsInvalidBoardCursor(string cursor)
    {
        using var board = WorkingBoard();
        await Assert.ThrowsAsync<ArgumentException>(() => board.ListChannelsAsync(Root, cursor: cursor, cancellationToken: Ct));
    }
}
