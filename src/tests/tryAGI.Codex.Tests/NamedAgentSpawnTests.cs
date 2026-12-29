using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class NamedAgentSpawnTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static Guid Root => Id(1);
    private static Guid ParentTurn => Id(10);
    private static Guid RootTurn => Id(11);
    private const string Owner = "parent-owner";
    private const string ChildOwner = "child-owner";
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private const string Success = """{"type":"response.completed","response":{"id":"child-response","model":"model","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}}""";

    // Models the embedding host's required transaction using the existing thread journal.
    // A shared lock covers the graph, metadata, mailbox and document CAS together.
    private sealed class Storage : ICodexAgentFollowupStorage, ICodexPendingSpawnStorage, ICodexNamedAgentLifecycleStorage
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, JsonElement> documents = [];
        private readonly Dictionary<Guid, CodexThreadSpawnEdge> edges = [];
        private readonly Dictionary<Guid, CodexNamedAgentIdentity> identities = [];
        private readonly Dictionary<Guid, CodexAgentMailbox> mailboxes = [];
        private long graphRevision;
        internal bool LoseNextSpawnReply { get; set; }
        internal bool LoseNextResultReply { get; set; }
        internal int ResultCommits { get; private set; }
        internal bool FailNextSpawn { get; set; }
        internal Action? BeforeSpawn { get; set; }
        internal int SpawnCommits { get; private set; }
        internal int WakeAdmissions { get; private set; }
        private string Revision => graphRevision.ToString(CultureInfo.InvariantCulture);
        private CodexThreadDocument Decode(JsonElement body) => new CodexThreadStore(this, "account").ValidateSnapshot(body);
        private CodexThreadSpawnGraph Graph => new("account", Root, Revision, edges.Values.ToArray());
        private static void CheckTree(string account, Guid root)
        {
            if (account != "account" || root != Root) throw new UnauthorizedAccessException();
        }

        public Task<JsonElement?> ReadAsync(Guid threadId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate) return Task.FromResult(documents.TryGetValue(threadId, out var value) ? (JsonElement?)value : null);
        }

        public Task<bool> CompareExchangeAsync(Guid threadId, long? expectedRevision, JsonElement document,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                var old = documents.TryGetValue(threadId, out var existing) ? Decode(existing) : null;
                if (old?.Revision != expectedRevision) return Task.FromResult(false);
                var next = Decode(document);
                if (next.Id != threadId || next.AccountId != "account") return Task.FromResult(false);
                var last = next.Turns.LastOrDefault();
                if (last is not null && next.Turns.Length > (old?.Turns.Length ?? 0) &&
                    last.TurnTrigger?.StartsWith("native:agent-mail:", StringComparison.Ordinal) == true)
                {
                    if (!edges.TryGetValue(threadId, out var edge) || edge.Status != CodexThreadSpawnEdgeStatus.Open ||
                        !mailboxes.TryGetValue(threadId, out var box) ||
                        box.Claim is not { WakeAdmission: { } binding } claim ||
                        binding.GraphRevision != Revision || !binding.Matches(claim, last))
                        return Task.FromResult(false);
                    if (identities[threadId].SpawnOrigin is { } origin &&
                        box.Pending.Take(claim.MessageCount).Any(mail => mail.Id == origin.InitialMessageId) &&
                        last.RootTurnId != origin.RootTurnId) return Task.FromResult(false);
                    WakeAdmissions++;
                }
                documents[threadId] = document.Clone();
                if (threadId == Root && old is null)
                    mailboxes.Add(Root, new("account", Root, Root, 0, [], []));
                return Task.FromResult(true);
            }
        }

        public Task<CodexThreadSpawnGraph> ReadSpawnGraphAsync(string accountId, Guid rootThreadId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckTree(accountId, rootThreadId);
            lock (gate) return Task.FromResult(Graph);
        }

        public Task<bool> CompareExchangeSpawnEdgeAsync(string accountId, Guid rootThreadId, string expectedGraphRevision,
            CodexThreadSpawnEdge edge, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckTree(accountId, rootThreadId);
            lock (gate)
            {
                if (!edges.TryGetValue(edge.ChildThreadId, out var previous))
                    throw new InvalidOperationException("Spawn must use the atomic creation transaction.");
                if (Revision != expectedGraphRevision || previous.Status != CodexThreadSpawnEdgeStatus.Closed ||
                    edge != (previous with { Status = CodexThreadSpawnEdgeStatus.Open }))
                    return Task.FromResult(false);
                edges[edge.ChildThreadId] = edge;
                graphRevision++;
                return Task.FromResult(true);
            }
        }

        public Task<CodexAgentIdentitySnapshot> ReadAgentIdentitySnapshotAsync(string accountId, Guid rootThreadId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckTree(accountId, rootThreadId);
            lock (gate) return Task.FromResult(new CodexAgentIdentitySnapshot(Graph, identities.Values.ToArray()));
        }

        public Task<CodexAgentMailbox> ReadAgentMailboxAsync(string accountId, Guid rootThreadId, Guid recipientThreadId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckTree(accountId, rootThreadId);
            lock (gate) return Task.FromResult(mailboxes[recipientThreadId]);
        }

        public Task<bool> CompareExchangeAgentMailboxAsync(long expectedRevision, CodexAgentMailbox next,
            CodexAgentMailboxOperation operation, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckTree(next.AccountId, next.RootThreadId);
            lock (gate)
            {
                if (!mailboxes.TryGetValue(next.RecipientThreadId, out var previous) ||
                    previous.Revision != expectedRevision || next.Revision != expectedRevision + 1 ||
                    next.RecipientThreadId != Root && edges[next.RecipientThreadId].Status != CodexThreadSpawnEdgeStatus.Open)
                    return Task.FromResult(false);
                var thread = Decode(documents[next.RecipientThreadId]);
                if (operation == CodexAgentMailboxOperation.Claim &&
                    (next.Claim is not { WakeAdmission: { } binding } claim || binding.GraphRevision != Revision ||
                     claim.OwnerId != ChildOwner || thread.Turns.Any(turn => turn.Id == claim.TurnId || turn.Status == "inProgress")))
                    return Task.FromResult(false);
                if (operation == CodexAgentMailboxOperation.Acknowledge &&
                    (previous.Claim is not { WakeAdmission: { } admission } reserved ||
                     thread.Turns.SingleOrDefault(turn => turn.Id == reserved.TurnId) is not { } turn ||
                     !admission.Matches(reserved, turn)))
                    return Task.FromResult(false);
                if (operation == CodexAgentMailboxOperation.Enqueue)
                {
                    var mail = next.Pending[^1];
                    if (mail.FollowupOrigin is { } origin)
                    {
                        if (mail.Mode != CodexAgentMailMode.Followup || mail.SenderThreadId != origin.ThreadId ||
                            !documents.TryGetValue(mail.SenderThreadId, out var issuer) ||
                            Decode(issuer).Turns.LastOrDefault() is not { } initiating ||
                            !origin.Matches(initiating, requirePending: true))
                            return Task.FromResult(false);
                        mailboxes[next.RecipientThreadId] = next;
                        return Task.FromResult(true);
                    }
                    if (mail.CompletedResult is not { } result || !identities.TryGetValue(mail.SenderThreadId, out var sender) ||
                        sender.ParentThreadId != next.RecipientThreadId ||
                        !documents.TryGetValue(mail.SenderThreadId, out var body) ||
                        Decode(body).Turns.SingleOrDefault(turn => turn.Id == result.TurnId) is not { } completed ||
                        !CodexAgentCompletedResult.Matches(mail, completed))
                        return Task.FromResult(false);
                }
                else if (operation is not (CodexAgentMailboxOperation.Claim or CodexAgentMailboxOperation.Acknowledge))
                    throw new InvalidOperationException("Unexpected mailbox mutation.");
                mailboxes[next.RecipientThreadId] = next;
                if (operation == CodexAgentMailboxOperation.Enqueue)
                {
                    ResultCommits++;
                    if (LoseNextResultReply)
                    {
                        LoseNextResultReply = false;
                        throw new IOException("Result acknowledgement lost after commit.");
                    }
                }
                return Task.FromResult(true);
            }
        }

        public Task<bool> CompareCreateNamedAgentAsync(CodexNamedAgentSpawnPlan plan, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckTree(plan.AccountId, plan.Identity.RootThreadId);
            lock (gate)
            {
                BeforeSpawn?.Invoke();
                if (FailNextSpawn)
                {
                    FailNextSpawn = false;
                    return Task.FromResult(false);
                }
                var identity = plan.Identity;
                if (identity.SpawnOrigin is not { } origin || origin.GraphRevision != Revision ||
                    identity.ParentThreadId is not { } parentId || !documents.TryGetValue(parentId, out var parentBody) ||
                    documents.ContainsKey(identity.ThreadId) || edges.ContainsKey(identity.ThreadId) ||
                    identities.Values.Any(item => item.ParentThreadId == parentId &&
                        item.SpawnOrigin?.ParentTurnId == origin.ParentTurnId &&
                        item.SpawnOrigin.SourceDispatchId == origin.SourceDispatchId) ||
                    identities.Values.Any(item => item.Path == identity.Path &&
                        edges[item.ThreadId].Status == CodexThreadSpawnEdgeStatus.Open))
                    return Task.FromResult(false);
                var parent = Decode(parentBody);
                if (parent.Revision != origin.ParentRevision || parent.ArchivedAt is not null ||
                    parent.Turns.LastOrDefault() is not { Status: "inProgress" } turn ||
                    turn.Id != origin.ParentTurnId || turn.OwnerId != origin.ParentOwnerId || turn.RootTurnId != origin.RootTurnId ||
                    !turn.Dispatches.Any(dispatch => dispatch.CallId == origin.SourceDispatchId &&
                        dispatch.Kind == "tool" && dispatch.State == "dispatching" && dispatch.RequestSha256 == origin.SourceDispatchSha256))
                    return Task.FromResult(false);
                if (parentId != Root && (!edges.TryGetValue(parentId, out var incoming) ||
                    incoming.Status != CodexThreadSpawnEdgeStatus.Open)) return Task.FromResult(false);
                var parentPath = parentId == Root ? CodexAgentPath.Root : identities[parentId].Path;
                var child = Decode(plan.Document);
                if (identity.Path != CodexAgentPath.Join(parentPath, CodexAgentPath.Name(identity.Path)) ||
                    identity.Path.Count(c => c == '/') - 1 > plan.MaximumDepth || child.Id != identity.ThreadId ||
                    child.AccountId != plan.AccountId || child.Revision != 1 || child.Turns.Length != 0 ||
                    child.ForkedFromId is not null || child.Goal is not null || child.RealtimeSessions is not null ||
                    child.QueuedSubmissions is not null ||
                    CodexRetainedJournalMetadata.ItemHash(child.Settings) != origin.InitialSettingsSha256 ||
                    plan.Mailbox.AccountId != plan.AccountId || plan.Mailbox.RootThreadId != Root ||
                    plan.Mailbox.RecipientThreadId != identity.ThreadId || plan.Mailbox.Revision != 1 ||
                    plan.Mailbox.Claim is not null || plan.Mailbox.Receipts.Count != 0 ||
                    plan.Mailbox.Pending.Count != 1 || plan.Mailbox.Pending[0].Id != origin.InitialMessageId ||
                    plan.Mailbox.Pending[0].SenderThreadId != parentId ||
                    plan.Mailbox.Pending[0].Mode != CodexAgentMailMode.Followup)
                    return Task.FromResult(false);

                documents.Add(child.Id, plan.Document.Clone());
                edges.Add(child.Id, new(parentId, child.Id, CodexThreadSpawnEdgeStatus.Open));
                identities.Add(child.Id, identity);
                mailboxes.Add(child.Id, plan.Mailbox);
                graphRevision++;
                SpawnCommits++;
                if (LoseNextSpawnReply)
                {
                    LoseNextSpawnReply = false;
                    throw new IOException("Spawn acknowledgement lost after commit.");
                }
                return Task.FromResult(true);
            }
        }

        public Task<bool> AuthorizeWakeAsync(Guid rootThreadId, Guid recipientThreadId, Guid claimId, Guid turnId,
            string ownerId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CodexAgentWakeGrantState?> ReadWakeAuthorizationAsync(Guid rootThreadId, Guid recipientThreadId,
            Guid claimId, Guid turnId, string ownerId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> FenceUnadmittedWakeAsync(Guid rootThreadId, Guid recipientThreadId, Guid claimId,
            Guid turnId, string ownerId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> CompareCloseNamedAgentSubtreeAsync(string accountId, Guid rootThreadId, Guid childThreadId,
            string expectedGraphRevision, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckTree(accountId, rootThreadId);
            lock (gate)
            {
                if (expectedGraphRevision != Revision || mailboxes[childThreadId].Claim is not null ||
                    edges.Values.Any(edge => edge.ParentThreadId == childThreadId) ||
                    Decode(documents[childThreadId]).Turns.Any(t => t.Status == "inProgress"))
                    return Task.FromResult(false);
                Close(childThreadId);
                return Task.FromResult(true);
            }
        }

        internal bool RejectCleanup { get; set; }

        public Task<bool> CompareClosePendingSpawnAsync(string accountId, CodexNamedAgentIdentity child,
            string expectedGraphRevision, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckTree(accountId, child.RootThreadId);
            lock (gate)
            {
                if (RejectCleanup || expectedGraphRevision != Revision || identities[child.ThreadId] != child ||
                    Decode(documents[child.ThreadId]).Revision != 1 || mailboxes[child.ThreadId].Revision != 1 ||
                    edges.Values.Any(edge => edge.ParentThreadId == child.ThreadId)) return Task.FromResult(false);
                Close(child.ThreadId);
                return Task.FromResult(true);
            }
        }

        internal void Close(Guid child)
        {
            lock (gate)
            {
                edges[child] = edges[child] with { Status = CodexThreadSpawnEdgeStatus.Closed };
                graphRevision++;
            }
        }

        internal void AdvanceGraph()
        {
            lock (gate) graphRevision++;
        }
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

    private sealed class Handler(List<JsonElement> requests, string? first = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            requests.Add(Json(await request.Content!.ReadAsStringAsync(ct)));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + (requests.Count == 1 ? first ?? Success : Success) + "\n\n", Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private sealed class Fixture
    {
        internal Storage Database { get; } = new();
        internal CodexThreadStore Store { get; }
        internal Fixture() => Store = new CodexThreadStore(Database, "account");

        internal async Task<CodexNamedAgentSpawnRequest> PrepareAsync(bool realtime = false)
        {
            var parent = await Store.CreateAsync(Root, Json("""{"model":"parent","threadSource":"user"}"""), Ct);
            if (realtime)
            {
                parent = await Store.CreateRealtimeSessionAsync(Root, parent.Revision, "session", "rtc_test", "v3", "voice-owner", Ct);
                parent = await Store.ConfigureRealtimeHistoryAsync(Root, parent.Revision, "session", "voice-owner",
                    CodexRealtimeHistoryMode.Canonical, Ct);
                parent = await Store.AttachRealtimeSessionAsync(Root, parent.Revision, "session", "voice-owner", Id(90), Ct);
            }
            parent = await Store.StartTurnAsync(Root, parent.Revision, ParentTurn, Owner,
                [Json("""{"role":"user","content":"delegate"}""")], RootTurn, Ct);
            var admitted = await Store.AdmitAsync(Root, parent.Revision, ParentTurn, Owner, "spawn-call", "tool",
                Json("""{"task_name":"worker","message":"do work"}"""), Ct);
            var graph = await Store.ReadAgentIdentitiesAsync(Root, Ct);
            return new(Root, Root, admitted.Thread.Revision, graph.Graph.Revision, ParentTurn, Owner, "spawn-call",
                Id(2), "worker", Json("""{"model":"child","sandbox":"read-only","source":"appServer","threadSource":"user"}"""),
                new(Id(20), Root, CodexAgentMailMode.Followup, "do work"), 2, "worker", "Ada");
        }

        internal CodexThreadAgent Agent(List<JsonElement> requests)
            => new(Store, new Credentials(), new Budget(), clientFactory: (credentials, usage) =>
                new CodexClient(credentials, handler: new Handler(requests), usageObserver: usage));

        internal Task<CodexThreadAgentResult?> WakeAsync(CodexNamedAgentIdentity child, List<JsonElement> requests)
            => Store.RunAgentMailboxWakeAsync(Agent(requests), Root, child.ThreadId, 1, 1, Id(31), Id(30),
                ChildOwner, new CodexResponseOptions("child", "instructions")
                {
                    Identity = new("session", child.ThreadId.ToString(), Id(30).ToString())
                    {
                        ParentThreadId = Root.ToString(), ParentTurnId = ParentTurn.ToString(), RootTurnId = RootTurn.ToString(),
                    },
                }, (_, _) => throw new InvalidOperationException("No tools"), cancellationToken: Ct);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("denied")]
    [InlineData("changed")]
    [InlineData("active")]
    [InlineData("unknown")]
    [InlineData("self")]
    [InlineData("invalid")]
    public async Task V1ResumeUsesExactDispatchAndApprovedRevision(string scenario)
    {
        var fixture = new Fixture();
        var store = fixture.Store;
        var spawn = await fixture.PrepareAsync();
        var child = await store.SpawnNamedAgentAsync(spawn, Ct);
        var settled = await store.SettleAsync(Root, spawn.ExpectedParentRevision, ParentTurn, Owner,
            "spawn-call", "succeeded", Json("{}"), Ct);
        var parent = await store.CompleteAsync(Root, settled.Revision, ParentTurn, Owner, "completed", [], Ct);
        await fixture.WakeAsync(child, []);
        if (scenario != "active") fixture.Database.Close(child.ThreadId);
        var authorized = 0;
        var tool = new CodexAgentResumeToolV1(store, Root, Root, (request, _) =>
        {
            Assert.Equal("account", request.AccountId);
            Assert.Equal(Root, request.RootThreadId);
            Assert.Equal(Root, request.CallerThreadId);
            Assert.Equal(1, request.TargetDepth);
            Assert.Equal(Id(55), request.TurnId);
            Assert.Equal("resume-call", request.CallId);
            Assert.Equal(child.ThreadId, request.TargetThreadId);
            authorized++;
            if (scenario == "changed") fixture.Database.AdvanceGraph();
            return ValueTask.FromResult(scenario != "denied");
        });
        var target = scenario switch
        {
            "invalid" => "bad",
            "self" => Root.ToString(),
            "unknown" => Id(99).ToString(),
            _ => child.ThreadId.ToString(),
        };
        var wire = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"response.completed","response":{"id":"closing","model":"parent","output":[{"type":"function_call","namespace":"multi_agent_v1","name":"resume_agent","id":"resume-item","call_id":"resume-call"}]}}""");
        var call = wire?["response"]?["output"]?[0]?.AsObject() ?? throw new InvalidDataException();
        call["arguments"] = new System.Text.Json.Nodes.JsonObject { ["id"] = target }.ToJsonString();
        var requests = new List<JsonElement>();
        var runner = new CodexThreadAgent(store, new Credentials(), new Budget(), clientFactory: (credentials, usage) =>
            new CodexClient(credentials, handler: new Handler(requests, wire?.ToJsonString()), usageObserver: usage));
        var options = new CodexResponseOptions("parent", "instructions")
        {
            Identity = new("session", Root.ToString(), Id(55).ToString()), Tools = tool.Tools,
        };
        CodexToolOutput? observed = null;
        var result = await runner.RunAsync(Root, parent.Revision, Id(55), Owner, options,
            [Json("""{"role":"user","content":"resume"}""")], async (invocation, ct) =>
            {
                Assert.False(tool.Handles(invocation with { Namespace = null }));
                var answer = await tool.ExecuteAsync(invocation, ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(invocation, ct));
                observed = answer;
                return answer;
            }, cancellationToken: Ct);
        Assert.NotNull(observed);
        Assert.Equal(scenario is "complete" or "active" or "denied" or "changed" ? 1 : 0, authorized);
        Assert.Equal(scenario is "complete" or "active" ? CodexToolOutcome.CompletedSuccess : CodexToolOutcome.CompletedUnsuccessful,
            observed.Outcome);
        var edge = Assert.Single((await store.ReadSpawnGraphAsync(Root, Ct)).Edges);
        Assert.Equal(scenario is "active" or "complete" ? CodexThreadSpawnEdgeStatus.Open : CodexThreadSpawnEdgeStatus.Closed,
            edge.Status);
        Assert.Equal(1, fixture.Database.SpawnCommits);
        Assert.Single((await store.ReadAsync(child.ThreadId, Ct)).Turns);
        var artifacts = result.Thread.Turns[^1].NativeBackingArtifacts ?? [];
        if (scenario is not ("complete" or "active" or "changed"))
        {
            Assert.Empty(artifacts);
            return;
        }
        var activity = Assert.Single(artifacts);
        Assert.NotNull(activity.StartedAtMs);
        Assert.NotNull(activity.CompletedAtMs);
        Assert.Equal("resumeAgent", activity.Item.GetProperty("tool").GetString());
        Assert.Equal(scenario is "complete" or "active" ? "completed" : "failed", activity.Item.GetProperty("status").GetString());
        if (scenario is "complete" or "active")
            Assert.Equal("done", Json(observed.Text).GetProperty("status").GetProperty("completed").GetString());
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("denied")]
    [InlineData("changed")]
    [InlineData("closed")]
    [InlineData("unknown")]
    [InlineData("self")]
    [InlineData("invalid")]
    public async Task V1CloseUsesExactDispatchAndApprovedRevision(string scenario)
    {
        var fixture = new Fixture();
        var store = fixture.Store;
        var spawn = await fixture.PrepareAsync();
        var child = await store.SpawnNamedAgentAsync(spawn, Ct);
        var settled = await store.SettleAsync(Root, spawn.ExpectedParentRevision, ParentTurn, Owner,
            "spawn-call", "succeeded", Json("{}"), Ct);
        var parent = await store.CompleteAsync(Root, settled.Revision, ParentTurn, Owner, "completed", [], Ct);
        await fixture.WakeAsync(child, []);
        if (scenario == "closed") fixture.Database.Close(child.ThreadId);
        var authorized = 0;
        var tool = new CodexAgentCloseToolV1(new CodexNamedAgentRuntime(store, Root, 1), Root, (request, _) =>
        {
            Assert.Equal("account", request.AccountId);
            Assert.Equal(Root, request.RootThreadId);
            Assert.Equal(Root, request.CallerThreadId);
            Assert.Equal(Id(55), request.TurnId);
            Assert.Equal("close-call", request.CallId);
            Assert.Equal(child.ThreadId, request.TargetThreadId);
            authorized++;
            if (scenario == "changed") fixture.Database.AdvanceGraph();
            return ValueTask.FromResult(scenario != "denied");
        });
        var target = scenario switch
        {
            "invalid" => "bad",
            "self" => Root.ToString(),
            "unknown" => Id(99).ToString(),
            _ => child.ThreadId.ToString(),
        };
        var wire = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"response.completed","response":{"id":"closing","model":"parent","output":[{"type":"function_call","namespace":"multi_agent_v1","name":"close_agent","id":"close-item","call_id":"close-call"}]}}""");
        var call = wire?["response"]?["output"]?[0]?.AsObject() ?? throw new InvalidDataException();
        call["arguments"] = new System.Text.Json.Nodes.JsonObject { ["target"] = target }.ToJsonString();
        var requests = new List<JsonElement>();
        var runner = new CodexThreadAgent(store, new Credentials(), new Budget(), clientFactory: (credentials, usage) =>
            new CodexClient(credentials, handler: new Handler(requests, wire?.ToJsonString()), usageObserver: usage));
        var options = new CodexResponseOptions("parent", "instructions")
        {
            Identity = new("session", Root.ToString(), Id(55).ToString()), Tools = tool.Tools,
        };
        CodexToolOutput? observed = null;
        var result = await runner.RunAsync(Root, parent.Revision, Id(55), Owner, options,
            [Json("""{"role":"user","content":"close"}""")], async (invocation, ct) =>
            {
                Assert.False(tool.Handles(invocation with { Namespace = null }));
                var answer = await tool.ExecuteAsync(invocation, ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(invocation, ct));
                observed = answer;
                return answer;
            }, cancellationToken: Ct);
        Assert.NotNull(observed);
        Assert.Equal(scenario is "complete" or "denied" or "changed" ? 1 : 0, authorized);
        Assert.Equal(scenario == "complete" ? CodexToolOutcome.CompletedSuccess : CodexToolOutcome.CompletedUnsuccessful,
            observed.Outcome);
        var edge = Assert.Single((await store.ReadSpawnGraphAsync(Root, Ct)).Edges);
        Assert.Equal(scenario is "closed" or "complete" ? CodexThreadSpawnEdgeStatus.Closed : CodexThreadSpawnEdgeStatus.Open,
            edge.Status);
        var artifacts = result.Thread.Turns[^1].NativeBackingArtifacts ?? [];
        if (scenario is not ("complete" or "changed"))
        {
            Assert.Empty(artifacts);
            return;
        }
        var activity = Assert.Single(artifacts);
        Assert.NotNull(activity.StartedAtMs);
        Assert.NotNull(activity.CompletedAtMs);
        Assert.Equal("closeAgent", activity.Item.GetProperty("tool").GetString());
        Assert.Equal(scenario == "complete" ? "completed" : "failed", activity.Item.GetProperty("status").GetString());
        if (scenario == "complete")
            Assert.Equal("done", Json(observed.Text).GetProperty("previous_status").GetProperty("completed").GetString());
    }

    [Theory]
    [InlineData("text")]
    [InlineData("interrupt")]
    [InlineData("unsupported")]
    [InlineData("items")]
    [InlineData("empty")]
    [InlineData("both")]
    [InlineData("closed")]
    [InlineData("denied")]
    [InlineData("changed")]
    [InlineData("wrongReceipt")]
    public async Task V1SendInputBindsSubmissionToOriginalTurn(string scenario)
    {
        var fixture = new Fixture();
        var store = fixture.Store;
        var spawn = await fixture.PrepareAsync();
        var child = await store.SpawnNamedAgentAsync(spawn, Ct);
        var settled = await store.SettleAsync(Root, spawn.ExpectedParentRevision, ParentTurn, Owner,
            "spawn-call", "succeeded", Json("{}"), Ct);
        var parent = await store.CompleteAsync(Root, settled.Revision, ParentTurn, Owner, "completed", [], Ct);
        await fixture.WakeAsync(child, []);
        if (scenario == "closed") fixture.Database.Close(child.ThreadId);
        var submitted = 0;
        var authorized = 0;
        var id = CodexAgentMessageToolsV2.DeliveryId(Root, Id(55), "send-call");
        Task<Guid> Submit(CodexAgentInputRequest request, CancellationToken token)
        {
            submitted++;
            Assert.Equal(id, request.SubmissionId);
            Assert.Equal(scenario == "interrupt", request.Interrupt);
            if (scenario == "items")
            {
                Assert.Null(request.Message);
                Assert.Equal("look", request.Items[0].GetProperty("text").GetString());
                Assert.Equal("local_image", request.Items[1].GetProperty("type").GetString());
            }
            return Task.FromResult(scenario == "wrongReceipt" ? Id(99) : id);
        }
        var tool = new CodexAgentSendInputToolV1(store, Root, Root, (request, _) =>
        {
            authorized++;
            Assert.Equal("account", request.AccountId);
            Assert.Equal(child.ThreadId, request.TargetThreadId);
            Assert.Equal(Id(55), request.TurnId);
            Assert.Equal(Root, request.SenderThreadId);
            if (scenario == "changed") fixture.Database.AdvanceGraph();
            return ValueTask.FromResult(scenario != "denied");
        }, scenario is "items" or "interrupt" or "wrongReceipt" ? Submit : null);
        var wire = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"response.completed","response":{"id":"sending","model":"parent","output":[{"type":"function_call","namespace":"multi_agent_v1","name":"send_input","id":"send-item","call_id":"send-call"}]}}""");
        var call = wire?["response"]?["output"]?[0]?.AsObject() ?? throw new InvalidDataException();
        var args = new System.Text.Json.Nodes.JsonObject { ["target"] = child.ThreadId.ToString() };
        if (scenario != "items") args["message"] = scenario == "empty" ? "  " : "continue";
        if (scenario is "items" or "both")
            args["items"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"type":"text","text":"look"},{"type":"local_image","path":"a.png"}]""");
        if (scenario is "interrupt" or "unsupported") args["interrupt"] = true;
        call["arguments"] = args.ToJsonString();
        var requests = new List<JsonElement>();
        var runner = new CodexThreadAgent(store, new Credentials(), new Budget(), clientFactory: (credentials, usage) =>
            new CodexClient(credentials, handler: new Handler(requests, wire?.ToJsonString()), usageObserver: usage));
        var options = new CodexResponseOptions("parent", "instructions")
        {
            Identity = new("session", Root.ToString(), Id(55).ToString()), Tools = tool.Tools,
        };
        CodexToolOutput? observed = null;
        var result = await runner.RunAsync(Root, parent.Revision, Id(55), Owner, options,
            [Json("""{"role":"user","content":"send"}""")], async (invocation, ct) =>
            {
                Assert.False(tool.Handles(invocation with { Namespace = null }));
                if (scenario == "wrongReceipt")
                {
                    await Assert.ThrowsAsync<CodexProtocolException>(() => tool.ExecuteAsync(invocation, ct));
                    await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(invocation, ct));
                    return new CodexToolOutput("unconfirmed") { Outcome = CodexToolOutcome.CompletedUnsuccessful };
                }
                var answer = await tool.ExecuteAsync(invocation, ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(invocation, ct));
                observed = answer;
                return answer;
            }, cancellationToken: Ct);
        Assert.Equal(scenario is "items" or "interrupt" or "wrongReceipt" ? 1 : 0, submitted);
        Assert.Equal(scenario is "closed" or "empty" or "both" or "unsupported" ? 0 : 1, authorized);
        var mailbox = await store.ReadAgentMailboxAsync(Root, child.ThreadId, Ct);
        if (scenario == "text")
        {
            var mail = Assert.Single(mailbox.Pending);
            Assert.Equal(id, mail.Id);
            Assert.Equal("continue", mail.Content);
            Assert.Equal("send-call", mail.FollowupOrigin?.DispatchId);
        }
        else Assert.Empty(mailbox.Pending);
        var artifacts = result.Thread.Turns[^1].NativeBackingArtifacts ?? [];
        if (scenario == "wrongReceipt")
        {
            Assert.Null(Assert.Single(artifacts).CompletedAtMs);
            return;
        }
        Assert.NotNull(observed);
        if (scenario is not ("text" or "items" or "interrupt"))
        {
            Assert.Equal(CodexToolOutcome.CompletedUnsuccessful, observed.Outcome);
            if (scenario == "changed") Assert.Equal("failed", Assert.Single(artifacts).Item.GetProperty("status").GetString());
            else Assert.Empty(artifacts);
            return;
        }
        Assert.Equal(id, Json(observed.Text).GetProperty("submission_id").GetGuid());
        var activity = Assert.Single(artifacts);
        Assert.NotNull(activity.StartedAtMs);
        Assert.NotNull(activity.CompletedAtMs);
        Assert.Equal("sendInput", activity.Item.GetProperty("tool").GetString());
        Assert.Equal("completed", activity.Item.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("incoming")]
    [InlineData("mixed")]
    [InlineData("invalid")]
    [InlineData("empty")]
    [InlineData("zero")]
    [InlineData("timeout")]
    public async Task V1WaitReportsFinalTargetsWithoutConsumingMail(string scenario)
    {
        var fixture = new Fixture();
        var store = fixture.Store;
        var spawn = await fixture.PrepareAsync();
        var child = await store.SpawnNamedAgentAsync(spawn, Ct);
        var settled = await store.SettleAsync(Root, spawn.ExpectedParentRevision, ParentTurn, Owner,
            "spawn-call", "succeeded", Json("{}"), Ct);
        var parent = await store.CompleteAsync(Root, settled.Revision, ParentTurn, Owner, "completed", [], Ct);
        if (scenario is "ready" or "mixed") await fixture.WakeAsync(child, []);
        var tool = new CodexAgentWaitToolV1(store, Root, Root);
        var wire = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"response.completed","response":{"id":"waiting","model":"parent","output":[{"type":"function_call","namespace":"multi_agent_v1","name":"wait_agent","id":"request-item","call_id":"wait-call"}]}}""");
        var call = wire?["response"]?["output"]?[0]?.AsObject() ?? throw new InvalidDataException();
        var targets = new System.Text.Json.Nodes.JsonArray();
        if (scenario != "empty") targets.Add(scenario == "invalid" ? "bad" : child.ThreadId.ToString());
        if (scenario == "mixed") targets.Add(Id(99).ToString());
        call["arguments"] = new System.Text.Json.Nodes.JsonObject
        {
            ["targets"] = targets, ["timeout_ms"] = scenario == "zero" ? 0 : scenario == "timeout" ? 1 : long.MaxValue,
        }.ToJsonString();
        var requests = new List<JsonElement>();
        var runner = new CodexThreadAgent(store, new Credentials(), new Budget(), clientFactory: (credentials, usage) =>
            new CodexClient(credentials, handler: new Handler(requests, wire?.ToJsonString()), usageObserver: usage));
        var options = new CodexResponseOptions("parent", "instructions")
        {
            Identity = new("session", Root.ToString(), Id(55).ToString()), Tools = tool.Tools,
        };
        CodexToolOutput? observed = null;
        var result = await runner.RunAsync(Root, parent.Revision, Id(55), Owner, options,
            [Json("""{"role":"user","content":"wait"}""")], async (invocation, ct) =>
            {
                Assert.False(tool.Handles(invocation with { Namespace = null }));
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var pending = tool.ExecuteAsync(invocation, ct);
                if (scenario == "incoming")
                {
                    Assert.False(pending.IsCompleted);
                    await fixture.WakeAsync(child, []);
                }
                var answer = await pending.WaitAsync(TimeSpan.FromSeconds(20), ct);
                if (scenario == "timeout") Assert.True(clock.ElapsedMilliseconds >= 9900);
                observed = answer;
                return answer;
            }, cancellationToken: Ct);
        Assert.NotNull(observed);
        Assert.Equal(2, requests.Count);
        var artifacts = result.Thread.Turns[^1].NativeBackingArtifacts ?? [];
        if (scenario is "invalid" or "empty" or "zero")
        {
            Assert.Equal(CodexToolOutcome.CompletedUnsuccessful, observed.Outcome);
            Assert.Empty(artifacts);
            return;
        }
        var activity = Assert.Single(artifacts);
        Assert.NotNull(activity.StartedAtMs);
        Assert.NotNull(activity.CompletedAtMs);
        Assert.Equal(scenario == "mixed" ? "failed" : "completed", activity.Item.GetProperty("status").GetString());
        var answerJson = Json(observed.Text);
        var status = answerJson.GetProperty("status");
        Assert.Equal(scenario == "timeout", answerJson.GetProperty("timed_out").GetBoolean());
        var receivers = activity.Item.GetProperty("receiverThreadIds").EnumerateArray();
        if (scenario == "timeout")
        {
            Assert.Empty(status.EnumerateObject());
            Assert.Empty(receivers);
            Assert.True((await store.ReadAgentMailboxAsync(Root, child.ThreadId, Ct)).HasWakeRequest);
            return;
        }
        Assert.Equal(child.ThreadId.ToString(), Assert.Single(receivers).GetString());
        Assert.Equal("done", status.GetProperty(child.Path).GetProperty("completed").GetString());
        var state = Assert.Single(activity.Item.GetProperty("agentsStates").EnumerateObject());
        Assert.Equal(child.ThreadId.ToString(), state.Name);
        Assert.Equal("done", state.Value.GetProperty("message").GetString());
        if (scenario == "mixed") Assert.Equal("not_found", status.GetProperty(Id(99).ToString()).GetString());
    }

    [Fact]
    public async Task NativeRpcProjectsOneSpawnActivityInOrderAndReadsWithoutDispatch()
    {
        var f = new Fixture();
        var store = f.Store;
        var settings = System.Text.Json.Nodes.JsonNode.Parse("""{"model":"parent","modelProvider":"openai","approvalPolicy":"never","sandbox":"read-only","approvalsReviewer":"user"}""")?.AsObject() ?? throw new InvalidDataException();
        settings["cwd"] = Path.GetFullPath(Path.GetTempPath());
        var defaults = Json(settings.ToJsonString());
        await store.CreateAsync(Root, defaults, Ct);
        var tool = new CodexAgentSpawnToolV2(store, Root, Root, new CodexAgentSpawnPolicy((_, _) =>
            Task.FromResult<CodexAgentSpawnGrant?>(new CodexAgentSpawnGrant(Id(2), defaults, 2, "worker", "Ada"))));
        const string first = """{"type":"response.completed","response":{"id":"spawn","model":"parent","output":[{"type":"function_call","name":"spawn_agent","id":"item","call_id":"spawn-call","arguments":"{\"task_name\":\"worker\",\"message\":\"do work\"}"}]}}""";
        var requests = new List<JsonElement>();
        var runner = new CodexThreadAgent(store, new Credentials(), new Budget(), clientFactory: (credentials, usage) =>
            new CodexClient(credentials, handler: new Handler(requests, first), usageObserver: usage));
        var events = new System.Collections.Concurrent.ConcurrentQueue<(string Method, JsonElement Value)>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new CodexThreadRpc(store, _ => throw new InvalidOperationException("Unexpected listing."), defaults,
            async (run, started, ct) => (await runner.RunAsync(run.Thread.Id, run.Thread.Revision, run.TurnId,
                run.OwnerId, run.Options, run.Input, tool.ExecuteAsync, turnStarted: (d, _) => started(d),
                control: run.Control, validatedItem: run.ValidatedItem, observeAsync: run.ObserveProvider, cancellationToken: ct)).Thread,
            (method, value) =>
            {
                events.Enqueue((method, value.Clone()));
                if (method == "turn/completed") completed.TrySetResult();
                return Task.CompletedTask;
            }, tools: tool.Tools);
        try
        {
            var parameters = new System.Text.Json.Nodes.JsonObject { ["threadId"] = Root.ToString() };
            Assert.False(CodexThreadRpc.Handles("agent/spawn_agent"));
            var error = await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
                host.InvokeAsync("agent/spawn_agent", Json(parameters.ToJsonString()), Ct));
            Assert.Equal(-32601, error.Code);
            Assert.Empty(requests);
            await host.InvokeAsync("thread/resume", Json(parameters.ToJsonString()), Ct);
            var input = parameters.DeepClone();
            input["input"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"type":"text","text":"delegate"}]""");
            await host.InvokeAsync("turn/start", Json(input.ToJsonString()), Ct);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var activity = events.Where(e => e.Method is "turn/started" or "turn/completed" ||
                e.Method is "item/started" or "item/completed" &&
                e.Value.GetProperty("item").GetProperty("type").GetString() == "subAgentActivity").ToArray();
            Assert.Equal(["turn/started", "item/started", "item/completed", "turn/completed"], activity.Select(e => e.Method).ToArray());
            var turnId = activity[0].Value.GetProperty("turn").GetProperty("id").GetString();
            foreach (var e in activity[1..3])
            {
                Assert.Equal(Root.ToString(), e.Value.GetProperty("threadId").GetString());
                Assert.Equal(turnId, e.Value.GetProperty("turnId").GetString());
                var item = e.Value.GetProperty("item");
                Assert.Equal("spawn-call", item.GetProperty("id").GetString());
                Assert.Equal("started", item.GetProperty("kind").GetString());
                Assert.Equal(Id(2).ToString(), item.GetProperty("agentThreadId").GetString());
                Assert.Equal("/root/worker", item.GetProperty("agentPath").GetString());
            }
            parameters["includeTurns"] = true;
            var before = events.Count;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var read = await host.InvokeAsync("thread/read", Json(parameters.ToJsonString()), Ct);
                var items = read.GetProperty("thread").GetProperty("turns")[0].GetProperty("items");
                var saved = Assert.Single(items.EnumerateArray(), x => x.GetProperty("type").GetString() == "subAgentActivity");
                Assert.Equal(activity[2].Value.GetProperty("item").GetRawText(), saved.GetRawText());
            }
            Assert.Equal(before, events.Count);
            Assert.Equal(0, host.NotificationFailures);
            Assert.Equal(1, f.Database.SpawnCommits);
            Assert.Equal(2, requests.Count);
        }
        finally { await host.StopAsync(Ct); }
    }

    [Theory]
    [InlineData("default", """{"message":"do work"}""", true)]
    [InlineData("lost", """{"message":"do work","fork_context":true}""", true)]
    [InlineData("hidden", """{"items":[{"type":"text","text":"do work"}]}""", true)]
    [InlineData("override", """{"message":"do work","agent_type":" research ","model":"requested","reasoning_effort":"ultra","service_tier":"fast"}""", true)]
    [InlineData("disabled", """{"message":"do work","model":"requested"}""", false)]
    [InlineData("deny", """{"message":"do work"}""", false)]
    [InlineData("v2", """{"message":"do work","task_name":"worker"}""", false)]
    [InlineData("mixed", """{"message":"do work","items":[]}""", false)]
    [InlineData("media", """{"items":[{"type":"local_image","path":"a.png"}]}""", false)]
    public async Task V1SpawnToolBindsOneAuthorizedChildToLiveDispatch(string scenario, string extra, bool accepted)
    {
        var f = new Fixture();
        var store = f.Store;
        var parent = await store.CreateAsync(Root, Json("""{"model":"parent"}"""), Ct);
        f.Database.LoseNextSpawnReply = scenario == "lost";
        var intents = new List<CodexAgentSpawnIntent>();
        var tool = new CodexAgentSpawnToolV1(store, Root, Root, new CodexAgentSpawnPolicy((intent, _) =>
        {
            intents.Add(intent);
            return Task.FromResult<CodexAgentSpawnGrant?>(scenario == "deny" ? null :
                new CodexAgentSpawnGrant(Id(2), Json("""{"model":"approved","sandbox":"read-only"}"""), 2, "worker", "Ada"));
        })
        {
            AgentTypes = true, ModelOverrides = scenario == "override", ServiceTier = true,
            EnvironmentIds = true, HideMetadata = scenario == "hidden",
        });
        var wire = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"response.completed","response":{"id":"spawn","model":"parent","output":[{"type":"function_call","namespace":"multi_agent_v1","name":"spawn_agent","id":"item","call_id":"spawn-call"}]}}""");
        var call = wire?["response"]?["output"]?[0]?.AsObject() ?? throw new InvalidDataException();
        call["arguments"] = extra;
        var requests = new List<JsonElement>();
        var runner = new CodexThreadAgent(store, new Credentials(), new Budget(), clientFactory: (credentials, usage) =>
            new CodexClient(credentials, handler: new Handler(requests, wire?.ToJsonString()), usageObserver: usage));
        var options = new CodexResponseOptions("parent", "instructions")
        {
            Identity = new("session", Root.ToString(), ParentTurn.ToString()), Tools = tool.Tools,
        };
        CodexToolOutput? observed = null;
        var result = await runner.RunAsync(Root, parent.Revision, ParentTurn, Owner, options,
            [Json("""{"role":"user","content":"delegate"}""")], async (invocation, ct) =>
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(invocation with { Input = "{}" }, ct));
                var answer = await tool.ExecuteAsync(invocation, ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(invocation, ct));
                observed = answer;
                return answer;
            }, cancellationToken: Ct);
        Assert.NotNull(observed);
        Assert.Equal(2, requests.Count);
        Assert.Equal(accepted ? 1 : 0, f.Database.SpawnCommits);
        var artifacts = result.Thread.Turns[^1].NativeBackingArtifacts ?? [];
        if (!accepted)
        {
            Assert.Equal(scenario == "deny" ? 1 : 0, intents.Count);
            Assert.Empty(artifacts);
            Assert.Equal(CodexToolOutcome.CompletedUnsuccessful, observed.Outcome);
            return;
        }
        var intent = Assert.Single(intents);
        Assert.Equal(ParentTurn, intent.ParentTurnId);
        Assert.Equal("account", intent.AccountId);
        if (scenario == "override")
        {
            Assert.Equal("requested", intent.Model);
            Assert.Equal("ultra", intent.ReasoningEffort);
            Assert.Equal("research", intent.AgentType);
            Assert.Equal("fast", intent.ServiceTier);
        }
        Assert.Null(intent.EnvironmentIds);
        Assert.Equal(CodexToolOutcome.CompletedSuccess, observed.Outcome);
        var answerJson = Json(observed.Text);
        Assert.Equal(Id(2), answerJson.GetProperty("agent_id").GetGuid());
        Assert.False(answerJson.TryGetProperty("task_name", out _));
        Assert.Equal(scenario == "hidden" ? null : "Ada", answerJson.GetProperty("nickname").GetString());
        var child = (await store.ReadAgentIdentitiesAsync(Root, Ct)).GetRecorded(Id(2));
        Assert.Equal("spawn-call", child.SpawnOrigin?.SourceDispatchId);
        Assert.Equal(scenario == "lost", child.SpawnOrigin?.FullHistory);
        var document = await store.ReadAsync(Id(2), Ct);
        Assert.Empty(document.Turns);
        Assert.Equal("approved", document.Settings.GetProperty("model").GetString());
        var mailbox = await store.ReadAgentMailboxAsync(Root, Id(2), Ct);
        Assert.True(mailbox.HasWakeRequest);
        Assert.Equal("do work", Assert.Single(mailbox.Pending).Content);
        Assert.Equal("spawn-call", Assert.Single(artifacts).ItemId);
        Assert.False((await store.ObserveNamedAgentStartedAsync(Root, Id(2), result.Thread.Revision, Ct)).Admitted);
    }

    [Theory]
    [InlineData("default", "", true)]
    [InlineData("lost", ""","fork_turns":"3" """, true)]
    [InlineData("hidden", ""","fork_turns":"none","environment_ids":[] """, true)]
    [InlineData("override", ""","model":"requested","agent_type":"research","reasoning_effort":"ultra","service_tier":"fast" """, true)]
    [InlineData("deny", "", false)]
    [InlineData("disabled", ""","model":"requested" """, false)]
    [InlineData("legacy", ""","fork_context":false """, false)]
    [InlineData("invalid", ""","environment_ids":null """, false)]
    [InlineData("zero", ""","fork_turns":"0" """, false)]
    public async Task SpawnToolBindsOneAuthorizedChildToLiveDispatch(string scenario, string extra, bool accepted)
    {
        var f = new Fixture();
        var store = f.Store;
        var parent = await store.CreateAsync(Root, Json("""{"model":"parent"}"""), Ct);
        f.Database.LoseNextSpawnReply = scenario == "lost";
        var intents = new List<CodexAgentSpawnIntent>();
        var tool = new CodexAgentSpawnToolV2(store, Root, Root, new CodexAgentSpawnPolicy((intent, _) =>
        {
            intents.Add(intent);
            return Task.FromResult<CodexAgentSpawnGrant?>(scenario == "deny" ? null :
                new CodexAgentSpawnGrant(Id(2), Json("""{"model":"approved","sandbox":"read-only"}"""), 2, "worker", "Ada"));
        })
        {
            AgentTypes = true, ModelOverrides = scenario == "override", ServiceTier = true,
            EnvironmentIds = true, HideMetadata = scenario == "hidden",
        });
        var wire = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"response.completed","response":{"id":"spawn","model":"parent","output":[{"type":"function_call","name":"spawn_agent","id":"item","call_id":"spawn-call"}]}}""");
        var call = wire?["response"]?["output"]?[0]?.AsObject() ?? throw new InvalidDataException();
        call["arguments"] = """{"task_name":"worker","message":"do work" """ + extra + "}";
        var requests = new List<JsonElement>();
        var runner = new CodexThreadAgent(store, new Credentials(), new Budget(), clientFactory: (credentials, usage) =>
            new CodexClient(credentials, handler: new Handler(requests, wire?.ToJsonString()), usageObserver: usage));
        var options = new CodexResponseOptions("parent", "instructions")
        {
            Identity = new("session", Root.ToString(), ParentTurn.ToString()), Tools = tool.Tools,
        };
        CodexToolOutput? observed = null;
        var result = await runner.RunAsync(Root, parent.Revision, ParentTurn, Owner, options,
            [Json("""{"role":"user","content":"delegate"}""")], async (invocation, ct) =>
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(invocation with { Input = "{}" }, ct));
                var answer = await tool.ExecuteAsync(invocation, ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync(invocation, ct));
                observed = answer;
                return answer;
            }, cancellationToken: Ct);
        Assert.NotNull(observed);
        Assert.Equal(2, requests.Count);
        Assert.Equal(accepted ? 1 : 0, f.Database.SpawnCommits);
        var artifacts = result.Thread.Turns[^1].NativeBackingArtifacts ?? [];
        if (!accepted)
        {
            Assert.Equal(scenario == "deny" ? 1 : 0, intents.Count);
            Assert.Empty(artifacts);
            Assert.Equal(CodexToolOutcome.CompletedUnsuccessful, observed.Outcome);
            return;
        }
        var intent = Assert.Single(intents);
        Assert.Equal(ParentTurn, intent.ParentTurnId);
        Assert.Equal("account", intent.AccountId);
        if (scenario == "override")
        {
            Assert.Equal("requested", intent.Model);
            Assert.Equal("ultra", intent.ReasoningEffort);
            Assert.Equal("research", intent.AgentType);
            Assert.Equal("fast", intent.ServiceTier);
        }
        if (scenario == "hidden") Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(intent.EnvironmentIds));
        else Assert.Null(intent.EnvironmentIds);
        Assert.Equal(CodexToolOutcome.CompletedSuccess, observed.Outcome);
        var answerJson = Json(observed.Text);
        Assert.Equal("/root/worker", answerJson.GetProperty("task_name").GetString());
        Assert.Equal(scenario != "hidden", answerJson.TryGetProperty("nickname", out var nickname));
        if (scenario != "hidden") Assert.Equal("Ada", nickname.GetString());
        var child = (await store.ReadAgentIdentitiesAsync(Root, Ct)).GetRecorded(Id(2));
        Assert.Equal("spawn-call", child.SpawnOrigin?.SourceDispatchId);
        Assert.Equal(scenario != "hidden", child.SpawnOrigin?.FullHistory);
        var document = await store.ReadAsync(Id(2), Ct);
        Assert.Empty(document.Turns);
        Assert.Equal("approved", document.Settings.GetProperty("model").GetString());
        var mailbox = await store.ReadAgentMailboxAsync(Root, Id(2), Ct);
        Assert.True(mailbox.HasWakeRequest);
        Assert.Equal("do work", Assert.Single(mailbox.Pending).Content);
        Assert.Equal("spawn-call", Assert.Single(artifacts).ItemId);
        Assert.False((await store.ObserveNamedAgentStartedAsync(Root, Id(2), result.Thread.Revision, Ct)).Admitted);
    }

    [Theory]
    [InlineData("pending", "{}", "Wait completed.")]
    [InlineData("incoming", "{}", "Wait completed.")]
    [InlineData("steer", "{}", "Wait interrupted by new input.")]
    [InlineData("timeout", "{\"timeout_ms\":-1}", "Wait timed out.\n\nRequested timeout of -1ms was clamped to the minimum of 20ms.")]
    [InlineData("maximum", "{\"timeout_ms\":30001}", "timeout_ms must be at most 30000")]
    [InlineData("invalid", "{\"targets\":[]}", "Expected an optional integer timeout_ms.")]
    [InlineData("interrupt", "{}", "")]
    public async Task WaitToolObservesWithoutConsumingInputOrReplaying(string scenario, string args, string expected)
    {
        var fixture = new Fixture();
        var store = fixture.Store;
        var spawn = await fixture.PrepareAsync();
        var child = await store.SpawnNamedAgentAsync(spawn, Ct);
        var settled = await store.SettleAsync(Root, spawn.ExpectedParentRevision, ParentTurn, Owner,
            "spawn-call", "succeeded", Json("{}"), Ct);
        var parent = await store.CompleteAsync(Root, settled.Revision, ParentTurn, Owner, "completed", [], Ct);
        var finished = Assert.IsType<CodexThreadAgentResult>(await fixture.WakeAsync(child, []));
        Task<CodexAgentMailbox> Deliver() => store.DeliverNamedAgentCompletedResultAsync(Root, child.ThreadId,
            Id(30), finished.Thread.Revision, 0, Ct);
        if (scenario == "pending") await Deliver();
        var tool = new CodexAgentWaitToolV2(store, Root, Root, new(20, 30000, 30000));
        var wire = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"response.completed","response":{"id":"waiting","model":"parent","output":[{"type":"function_call","name":"wait_agent","id":"request-item","call_id":"wait-call"}]}}""");
        var call = wire?["response"]?["output"]?[0]?.AsObject() ?? throw new InvalidDataException();
        call["arguments"] = args;
        var requests = new List<JsonElement>();
        var runner = new CodexThreadAgent(store, new Credentials(), new Budget(), clientFactory: (credentials, usage) =>
            new CodexClient(credentials, handler: new Handler(requests, wire?.ToJsonString()), usageObserver: usage));
        using var control = new CodexAgentControl();
        var options = new CodexResponseOptions("parent", "instructions")
        {
            Identity = new("session", Root.ToString(), Id(55).ToString()), Tools = tool.Tools,
        };
        CodexToolOutput? observed = null;
        var run = runner.RunAsync(Root, parent.Revision, Id(55), Owner, options,
            [Json("""{"role":"user","content":"wait"}""")], async (invocation, ct) =>
            {
                var wait = tool.ExecuteAsync(invocation, ct);
                if (scenario is "incoming" or "steer" or "interrupt") Assert.False(wait.IsCompleted);
                if (scenario == "incoming") await Deliver();
                if (scenario == "steer") control.Steer([Json("""{"role":"user","content":"new input"}""")]);
                if (scenario == "interrupt") control.Interrupt();
                var answer = await wait.WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (scenario is "pending" or "incoming")
                {
                    var queued = await store.ReadAgentMailboxAsync(Root, Root, ct);
                    Assert.Single(queued.Pending);
                    Assert.Empty(queued.Receipts);
                    Assert.Null(queued.Claim);
                }
                observed = answer;
                return answer;
            }, control: control, cancellationToken: Ct);
        if (scenario == "interrupt")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.Single(requests);
            Assert.Equal("interrupted", (await store.ReadAsync(Root, Ct)).Turns[^1].Status);
            return;
        }
        var result = await run;
        Assert.NotNull(observed);
        Assert.Equal(2, requests.Count);
        var artifacts = result.Thread.Turns[^1].NativeBackingArtifacts ?? [];
        if (scenario is "invalid" or "maximum")
        {
            Assert.Empty(artifacts);
            Assert.Equal(CodexToolOutcome.CompletedUnsuccessful, observed.Outcome);
            Assert.Equal(expected, observed.Text);
            return;
        }
        var output = Json(observed.Text);
        Assert.Equal(expected, output.GetProperty("message").GetString());
        Assert.Equal(scenario == "timeout", output.GetProperty("timed_out").GetBoolean());
        var activity = Assert.Single(artifacts);
        Assert.Equal("wait-call", activity.ItemId);
        Assert.NotNull(activity.StartedAtMs);
        Assert.NotNull(activity.CompletedAtMs);
        Assert.Equal("completed", activity.Item.GetProperty("status").GetString());
        if (scenario == "steer") Assert.Contains("new input", requests[1].GetRawText(), StringComparison.Ordinal);
        if (scenario is "pending" or "incoming")
        {
            var box = await store.ReadAgentMailboxAsync(Root, Root, Ct);
            Assert.Equal(1, fixture.Database.ResultCommits);
            Assert.Equal(1, box.Pending.Count + box.Receipts.Count);
        }
    }

    [Fact]
    public async Task FreshSpawnCommitsNamedGraphJournalAndInitialMailThenRunsExistingAgent()
    {
        var f = new Fixture();
        var request = await f.PrepareAsync();
        Assert.True(f.Store.SupportsNamedAgentSpawn);
        var child = await f.Store.SpawnNamedAgentAsync(request, Ct);
        Assert.Equal(request.ChildThreadId, child.ThreadId);
        Assert.Equal("/root/worker", child.Path);
        Assert.Equal("worker", child.Role);
        Assert.Equal("Ada", child.Nickname);
        Assert.Equal(ParentTurn, child.SpawnOrigin?.ParentTurnId);
        Assert.Equal(RootTurn, child.SpawnOrigin?.RootTurnId);
        Assert.Equal(child, (await f.Store.ReadAgentIdentitiesAsync(Root, Ct)).Resolve(Root, "worker"));
        var document = await f.Store.ReadAsync(child.ThreadId, Ct);
        Assert.Equal(1L, document.Revision);
        Assert.Empty(document.Turns);
        Assert.Null(document.ForkedFromId);
        Assert.Null(document.InheritedAgentHistory);
        Assert.Equal("subagent", document.Settings.GetProperty("threadSource").GetString());
        Assert.Equal("child", document.Settings.GetProperty("model").GetString());
        Assert.False(CodexThreadStore.ReadStateEligible(document));
        var mailbox = await f.Store.ReadAgentMailboxAsync(Root, child.ThreadId, Ct);
        Assert.True(mailbox.HasWakeRequest);
        Assert.Equal(request.InitialMessage, Assert.Single(mailbox.Pending));
        Assert.Equal(request.ExpectedParentRevision, (await f.Store.ReadAsync(Root, Ct)).Revision);

        var requests = new List<JsonElement>();
        var agent = f.Agent(requests);
        var turnId = Id(30);
        var claimId = Id(31);
        var options = new CodexResponseOptions("child", "instructions")
        {
            Identity = new("session", child.ThreadId.ToString(), turnId.ToString())
            {
                ParentThreadId = Root.ToString(), ParentTurnId = ParentTurn.ToString(), RootTurnId = RootTurn.ToString(),
            },
        };
        Task<CodexThreadAgentResult?> Wake(CodexResponseOptions effective)
            => f.Store.RunAgentMailboxWakeAsync(agent, Root, child.ThreadId, mailbox.Revision, document.Revision,
                claimId, turnId, ChildOwner, effective, (_, _) => throw new InvalidOperationException("No tools"), cancellationToken: Ct);
        await Assert.ThrowsAsync<ArgumentException>(() => Wake(options with
        {
            Identity = options.Identity! with { ParentTurnId = Id(999).ToString() },
        }));
        Assert.Null((await f.Store.ReadAgentMailboxAsync(Root, child.ThreadId, Ct)).Claim);
        var result = Assert.IsType<CodexThreadAgentResult>(await Wake(options));
        var turn = Assert.Single(result.Thread.Turns);
        Assert.Equal(turnId, turn.Id);
        Assert.Equal(RootTurn, turn.RootTurnId);
        Assert.Equal("completed", turn.Status);
        Assert.Equal("Message Type: NEW_TASK\nTask name: /root/worker\nSender: /root\nPayload:\ndo work",
            Assert.Single(turn.Input).GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Single(requests);
        Assert.Equal(1, f.Database.WakeAdmissions);
        Assert.Equal(1, f.Database.SpawnCommits);
        var settled = await f.Store.ReadAgentMailboxAsync(Root, child.ThreadId, Ct);
        Assert.Empty(settled.Pending);
        Assert.Equal(request.InitialMessage.Id, Assert.Single(settled.Receipts).Id);
        Assert.Equal(child, await f.Store.InspectNamedAgentSpawnAsync(request, Ct));
    }

    [Fact]
    public async Task CompletedChildDeliversOneBoundResultAfterLostReplyAndProjectsRealActivity()
    {
        var f = new Fixture();
        var request = await f.PrepareAsync(realtime: true);
        var child = await f.Store.SpawnNamedAgentAsync(request, Ct);
        var started = await f.Store.ObserveNamedAgentStartedAsync(Root, child.ThreadId, request.ExpectedParentRevision, Ct);
        var item = Assert.Single(Assert.Single(started.Thread.Turns).NativeBackingArtifacts!);
        Assert.Equal("started", item.Item.GetProperty("kind").GetString());
        Assert.Equal("child", item.Item.GetProperty("model").GetString());
        Assert.Equal("spawn-call", item.SourceDispatchId);
        Assert.Equal("subagent-started-" + child.ThreadId.ToString("D"),
            Assert.Single(CodexThreadStore.ProjectRealtimeItems(started.Thread),
                entry => (string?)entry["type"] == "bemItemPromoted")["item_id"]!.GetValue<string>());
        var replayStarted = await f.Store.ObserveNamedAgentStartedAsync(Root, child.ThreadId, started.Thread.Revision, Ct);
        Assert.False(replayStarted.Admitted);

        var requests = new List<JsonElement>();
        var result = Assert.IsType<CodexThreadAgentResult>(await f.WakeAsync(child, requests));
        var childTurn = Assert.Single(result.Thread.Turns);
        f.Database.LoseNextResultReply = true;
        await Assert.ThrowsAsync<IOException>(() => f.Store.DeliverNamedAgentCompletedResultAsync(Root, child.ThreadId,
            childTurn.Id, result.Thread.Revision, 0, Ct));
        var reopened = new CodexThreadStore(f.Database, "account");
        var observed = await reopened.ReadAgentMailboxAsync(Root, Root, Ct);
        var delivered = Assert.Single(observed.Pending);
        Assert.Equal(CodexAgentMailMode.Result, delivered.Mode);
        Assert.Equal(child.ThreadId, delivered.SenderThreadId);
        Assert.Equal("done", delivered.Content);
        Assert.Equal(childTurn.Id, delivered.CompletedResult?.TurnId);
        Assert.Equal(CodexAgentCompletedResult.DeliveryId(child.ThreadId, childTurn.Id), delivered.Id);
        Assert.False(observed.HasWakeRequest);
        var retry = await reopened.DeliverNamedAgentCompletedResultAsync(Root, child.ThreadId, childTurn.Id,
            result.Thread.Revision, observed.Revision, Ct);
        Assert.Equal(observed.Revision, retry.Revision);
        Assert.Equal(delivered, Assert.Single(retry.Pending));
        Assert.Equal(1, f.Database.ResultCommits);

        var completed = await reopened.ObserveNamedAgentInitialCompletionAsync(Root, child.ThreadId, childTurn.Id,
            result.Thread.Revision, started.Thread.Revision, Ct);
        var artifacts = Assert.Single(completed.Thread.Turns).NativeBackingArtifacts!;
        Assert.Equal(2, artifacts.Length);
        Assert.Equal("completed", artifacts[1].Item.GetProperty("kind").GetString());
        Assert.Equal("subagent-completed-" + childTurn.Id.ToString("D"), artifacts[1].ItemId);
        Assert.Equal(item.SourceDispatchId, artifacts[1].SourceDispatchId);
        Assert.Single(CodexThreadStore.ProjectRealtimeItems(completed.Thread),
            entry => (string?)entry["type"] == "bemItemPromoted");
        var replayCompleted = await reopened.ObserveNamedAgentInitialCompletionAsync(Root, child.ThreadId, childTurn.Id,
            result.Thread.Revision, completed.Thread.Revision, Ct);
        Assert.False(replayCompleted.Admitted);
        Assert.Single(requests);
    }

    [Fact]
    public async Task UnobservedOrWrongTerminalCannotPublishResultOrActivity()
    {
        var f = new Fixture();
        var request = await f.PrepareAsync();
        var child = await f.Store.SpawnNamedAgentAsync(request, Ct);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => f.Store.DeliverNamedAgentCompletedResultAsync(Root,
            child.ThreadId, Id(30), 1, 0, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.ObserveNamedAgentInitialCompletionAsync(Root,
            child.ThreadId, Id(30), 1, request.ExpectedParentRevision, Ct));
        var result = Assert.IsType<CodexThreadAgentResult>(await f.WakeAsync(child, []));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.ObserveNamedAgentInitialCompletionAsync(Root,
            child.ThreadId, Id(999), result.Thread.Revision, request.ExpectedParentRevision, Ct));
        var turn = Assert.Single(result.Thread.Turns);
        var mail = CodexAgentCompletedResult.FromCompletedTurn(child.ThreadId, turn);
        Assert.True(CodexAgentCompletedResult.Matches(mail, turn));
        Assert.False(CodexAgentCompletedResult.Matches(mail with { Content = "forged" }, turn));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => f.Store.EnqueueAgentMailAsync(Root, Root, 0,
            mail with { Content = "forged" }, Ct));
        Assert.Empty((await f.Store.ReadAgentMailboxAsync(Root, Root, Ct)).Pending);
        Assert.Equal(0, f.Database.ResultCommits);
    }

    [Fact]
    public async Task SpawnBoundaryOnlyMatchesTheCurrentTurnAndKeepsSettledHistory()
    {
        var f = new Fixture();
        var request = (await f.PrepareAsync()) with { FullHistory = true };
        var child = await f.Store.SpawnNamedAgentAsync(request, Ct);
        var parent = await f.Store.ReadAsync(Root, Ct);
        var active = Assert.Single(parent.Turns);
        var spawn = Json("""{"type":"function_call","call_id":"spawn-call","name":"spawn_agent","arguments":"{}"}""");
        var result = Json("""{"type":"function_call_output","call_id":"spawn-call","output":"settled"}""");
        var old = active with { Id = Id(98), Status = "completed", Input = [], Output = [spawn, result], Dispatches = [] };
        var current = active with { Output = [
            Json("""{"role":"developer","content":"parent-only"}"""),
            Json("""{"type":"function_call","call_id":"unsettled"}"""),
            spawn, Json("""{"role":"assistant","content":"after boundary"}""")] };
        var history = CodexThreadStore.PrepareAgentHistory(parent with { Turns = [old, current] },
            Assert.IsType<CodexAgentSpawnOrigin>(child.SpawnOrigin));
        Assert.Equal(4, history.Length);
        Assert.True(JsonElement.DeepEquals(spawn, history[0]));
        Assert.True(JsonElement.DeepEquals(result, history[1]));
        Assert.True(JsonElement.DeepEquals(active.Input[0], history[2]));
        Assert.Contains("parent", history[3].GetProperty("content").GetString());
    }

    [Fact]
    public async Task FullHistorySurvivesReopenWithoutInheritingParentTurnOrDispatch()
    {
        var f = new Fixture();
        var request = (await f.PrepareAsync()) with { FullHistory = true };
        var child = await f.Store.SpawnNamedAgentAsync(request, Ct);
        var reopened = new CodexThreadStore(f.Database, "account");
        var accepted = await reopened.InspectNamedAgentSpawnAsync(request, Ct);
        Assert.Equal(child, accepted);
        Assert.True(child.SpawnOrigin?.FullHistory);
        Assert.Equal(ParentTurn, child.SpawnOrigin?.ParentTurnId);
        Assert.Equal(RootTurn, child.SpawnOrigin?.RootTurnId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.InspectNamedAgentSpawnAsync(request with { FullHistory = false }, Ct));
        var document = await reopened.ReadAsync(child.ThreadId, Ct);
        Assert.Empty(document.Turns);
        Assert.Null(document.RealtimeSessions);
        Assert.Null(document.QueuedSubmissions);
        var history = Assert.IsType<JsonElement[]>(document.InheritedAgentHistory);
        Assert.Equal("delegate", history[0].GetProperty("content").GetString());
        var requests = new List<JsonElement>();
        await f.WakeAsync(child, requests);
        var input = Assert.Single(requests).GetProperty("input").EnumerateArray().ToArray();
        Assert.Single(input, item => JsonElement.DeepEquals(item, history[0]));
        Assert.DoesNotContain(input, item => item.GetRawText().Contains("spawn-call", StringComparison.Ordinal));
        var parent = await reopened.ReadAsync(Root, Ct);
        Assert.Equal("dispatching", Assert.Single(Assert.Single(parent.Turns).Dispatches).State);
    }

    [Fact]
    public async Task LostCommitReplyIsInspectedByOriginalIdAndCannotSpawnAgain()
    {
        var f = new Fixture();
        var request = await f.PrepareAsync();
        f.Database.LoseNextSpawnReply = true;
        await Assert.ThrowsAsync<IOException>(() => f.Store.SpawnNamedAgentAsync(request, Ct));
        var reopened = new CodexThreadStore(f.Database, "account");
        var accepted = Assert.IsType<CodexNamedAgentIdentity>(await reopened.InspectNamedAgentSpawnAsync(request, Ct));
        Assert.Equal(request.ChildThreadId, accepted.ThreadId);
        Assert.Equal(1, f.Database.SpawnCommits);
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => reopened.SpawnNamedAgentAsync(request, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.InspectNamedAgentSpawnAsync(request with
        {
            InitialMessage = request.InitialMessage with { Content = "changed" },
        }, Ct));
        f.Database.Close(accepted.ThreadId);
        Assert.Equal(accepted, await reopened.InspectNamedAgentSpawnAsync(request, Ct));
        var freshGraph = await reopened.ReadAgentIdentitiesAsync(Root, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SpawnNamedAgentAsync(request with
        {
            ExpectedGraphRevision = freshGraph.Graph.Revision, ChildThreadId = Id(3), TaskName = "another",
        }, Ct));
        Assert.Equal(1, f.Database.SpawnCommits);
    }

    [Fact]
    public async Task GraphConflictAndRejectedTransactionPublishNothing()
    {
        var f = new Fixture();
        var request = await f.PrepareAsync();
        f.Database.FailNextSpawn = true;
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => f.Store.SpawnNamedAgentAsync(request, Ct));
        Assert.Null(await f.Store.InspectNamedAgentSpawnAsync(request, Ct));
        Assert.Empty((await f.Store.ReadAgentIdentitiesAsync(Root, Ct)).Graph.Edges);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => f.Store.ReadAsync(request.ChildThreadId, Ct));
        f.Database.BeforeSpawn = f.Database.AdvanceGraph;
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => f.Store.SpawnNamedAgentAsync(request, Ct));
        Assert.Null(await f.Store.InspectNamedAgentSpawnAsync(request, Ct));
        Assert.Equal(0, f.Database.SpawnCommits);
    }

    [Fact]
    public async Task AuthorityIdentityAndInitialInputAreValidatedBeforePublication()
    {
        var f = new Fixture();
        var request = await f.PrepareAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.SpawnNamedAgentAsync(request with
        {
            ParentOwnerId = "foreign-owner",
        }, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.SpawnNamedAgentAsync(request with
        {
            SourceDispatchId = "not-admitted",
        }, Ct));
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => f.Store.SpawnNamedAgentAsync(request with
        {
            ExpectedParentRevision = request.ExpectedParentRevision - 1,
        }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.SpawnNamedAgentAsync(request with
        {
            EffectiveSettings = Json("""{"ephemeral":true}"""),
        }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.SpawnNamedAgentAsync(request with
        {
            InitialMessage = request.InitialMessage with { Mode = CodexAgentMailMode.QueueOnly },
        }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.SpawnNamedAgentAsync(request with
        {
            TaskName = "../foreign",
        }, Ct));
        Assert.Empty((await f.Store.ReadAgentIdentitiesAsync(Root, Ct)).Graph.Edges);
        Assert.Equal(0, f.Database.SpawnCommits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringPublicationSettlesOnlyTheExactPendingChild(bool rejectCleanup)
    {
        var f = new Fixture();
        var request = await f.PrepareAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        f.Database.BeforeSpawn = cancellation.Cancel;
        f.Database.RejectCleanup = rejectCleanup;
        if (rejectCleanup)
            await Assert.ThrowsAsync<IOException>(() => f.Store.SpawnNamedAgentAsync(request, cancellation.Token));
        else
            await Assert.ThrowsAsync<OperationCanceledException>(() => f.Store.SpawnNamedAgentAsync(request, cancellation.Token));
        var reopened = new CodexThreadStore(f.Database, "account");
        var recorded = Assert.IsType<CodexNamedAgentIdentity>(await reopened.InspectNamedAgentSpawnAsync(request, Ct));
        var directory = await reopened.ReadAgentIdentitiesAsync(Root, Ct);
        Assert.Equal(recorded, directory.GetRecorded(request.ChildThreadId));
        Assert.Equal(rejectCleanup ? CodexThreadSpawnEdgeStatus.Open : CodexThreadSpawnEdgeStatus.Closed,
            Assert.Single(directory.Graph.Edges).Status);
        Assert.Empty((await reopened.ReadAsync(request.ChildThreadId, Ct)).Turns);
        Assert.Equal(1, f.Database.SpawnCommits);
        Assert.Equal(0, f.Database.WakeAdmissions);
    }

    [Fact]
    public async Task ConcurrentSpawnRequestsForSameDispatchCannotPublishTwoChildren()
    {
        var f = new Fixture();
        var request = await f.PrepareAsync();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Attempt(CodexNamedAgentSpawnRequest candidate)
        {
            await start.Task;
            try { await f.Store.SpawnNamedAgentAsync(candidate, Ct); return true; }
            catch (CodexThreadConflictException) { return false; }
        }
        var first = Attempt(request);
        var second = Attempt(request with { ChildThreadId = Id(3), TaskName = "other" });
        start.SetResult();
        Assert.Single(await Task.WhenAll(first, second), accepted => accepted);
        Assert.Equal(1, f.Database.SpawnCommits);
        Assert.Single((await f.Store.ReadAgentIdentitiesAsync(Root, Ct)).RestorableDescendants);
    }
}
