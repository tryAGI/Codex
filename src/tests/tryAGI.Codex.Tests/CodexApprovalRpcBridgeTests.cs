using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class CodexApprovalRpcBridgeTests
{
    private const string Command = "item/commandExecution/requestApproval";
    private const string File = "item/fileChange/requestApproval";
    private const string Permissions = "item/permissions/requestApproval";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
    private static JsonElement Request(string extra = "") =>
        Json("""{"threadId":"thread","turnId":"turn","itemId":"item","startedAtMs":1""" + extra + "}");
    private static CodexApprovalAction Action(CodexApprovalKind kind = CodexApprovalKind.Command, string owner = "connection") =>
        new(kind, owner, "attempt", CodexApprovalAction.Fingerprint("exact resolved action"u8), "thread", "turn", "item");

    [Fact]
    public async Task NumericAndStringIdsDoNotAliasAndExactDuplicateAdmitsOnce()
    {
        var f = new Fixture();
        var action = Action();
        var numeric = await f.Admit(Json("7"), Command, Request(), action);
        Assert.True(numeric.Created);
        var duplicate = await f.NewBridge().AdmitAsync(Json("7"), Command, Request(), action, f.Expires, Ct);
        Assert.False(duplicate.Created);
        Assert.Equal(numeric.Record, duplicate.Record);
        var text = await f.Admit(Json("\"7\""), Command, Request(), action with { ActionId = "other-attempt" });
        Assert.True(text.Created);
        Assert.NotEqual(numeric.Record.Id, text.Record.Id);
        Assert.True(numeric.Record.RpcBinding!.RequestId.IsNumeric);
        Assert.False(text.Record.RpcBinding!.RequestId.IsNumeric);
    }

    [Fact]
    public async Task ChangedPayloadMethodDeadlineAndActionCannotRebindTransportIdentity()
    {
        var f = new Fixture();
        var id = Json("3");
        var action = Action();
        await f.Admit(id, Command, Request(",\"command\":\"first\""), action);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Admit(id, Command, Request(",\"command\":\"second\""), action));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Admit(id, File, Request(), Action(CodexApprovalKind.FileChange)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.NewBridge().AdmitAsync(id, Command, Request(",\"command\":\"first\""), action, f.Expires.AddSeconds(1), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Admit(id, Command, Request(",\"command\":\"first\""), action with { ActionId = "changed" }));
    }

    [Fact]
    public async Task ExactReviewerResponseCommitsButOnlyStoreConsumptionAdmitsDispatch()
    {
        var f = new Fixture();
        var id = Json("9");
        var action = Action();
        var admission = await f.Admit(id, Command, Request(",\"availableDecisions\":[\"accept\",\"decline\"]"), action);
        Assert.Null(await f.Store.TryConsumeAsync(admission.Record.Id, action, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Bridge.RespondAsync(id, Command, action, 1,
            "model", Json("""{"decision":"accept"}"""), Ct));
        var accepted = await f.NewBridge().RespondAsync(id, Command, action, 1, "reviewer",
            Json("""{"decision":"accept"}"""), Ct);
        Assert.Equal(CodexApprovalRpcDisposition.Applied, accepted.Disposition);
        Assert.Equal(CodexApprovalState.Approved, accepted.Record.State);
        Assert.Equal(2, accepted.Record.Revision);
        var duplicate = await f.NewBridge().RespondAsync(id, Command, action, 1, "reviewer",
            Json("""{"decision":"accept"}"""), Ct);
        Assert.Equal(CodexApprovalRpcDisposition.AlreadyDecided, duplicate.Disposition);
        Assert.Equal(2, duplicate.Record.Revision);
        var consumed = await f.Store.TryConsumeAsync(accepted.Record.Id, action, Ct);
        Assert.Equal(CodexApprovalState.Consumed, consumed!.State);
        Assert.Null(await f.Store.TryConsumeAsync(accepted.Record.Id, action, Ct));
    }

    [Fact]
    public async Task CrossConnectionAccountAndChangedActionCannotAnswer()
    {
        var f = new Fixture();
        var id = Json("1");
        var action = Action();
        var request = await f.Admit(id, Command, Request(), action);
        var response = Json("""{"decision":"accept"}""");
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.NewBridge("foreign").RespondAsync(id, Command,
            action with { ConnectionId = "foreign" }, 1, "reviewer", response, Ct));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.NewBridge(account: "other-account").RespondAsync(id,
            Command, action, 1, "reviewer", response, Ct));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.Bridge.RespondAsync(id, Command,
            action with { ActionSha256 = CodexApprovalAction.Fingerprint("different"u8) }, 1, "reviewer", response, Ct));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.Bridge.RespondAsync(id, Command, action, 2,
            "reviewer", response, Ct));
        Assert.Equal(CodexApprovalState.Pending, (await f.Store.ReadAsync(request.Record.Id, Ct))!.State);
    }

    [Theory]
    [InlineData("acceptForSession")]
    [InlineData("acceptWithExecpolicyAmendment")]
    [InlineData("applyNetworkPolicyAmendment")]
    public async Task BroaderCommandDecisionsAreNotTranslatedIntoAccept(string variant)
    {
        var f = new Fixture();
        var id = Json("1");
        var action = Action();
        var request = await f.Admit(id, Command, Request(), action);
        var response = variant == "acceptForSession" ? Json("""{"decision":"acceptForSession"}""") :
            Json("{\"decision\":{\"" + variant + "\":{}}}");
        var result = await f.Bridge.RespondAsync(id, Command, action, 1, "reviewer", response, Ct);
        Assert.Equal(CodexApprovalRpcDisposition.Unsupported, result.Disposition);
        Assert.Equal(response.GetRawText(), result.Response.GetRawText());
        Assert.Equal(CodexApprovalState.Pending, result.Record.State);
        Assert.Null(await f.Store.TryConsumeAsync(request.Record.Id, action, Ct));
    }

    [Fact]
    public async Task OfferedChoicesAreEnforcedAndUnknownDecisionsFailClosed()
    {
        var f = new Fixture();
        var id = Json("1");
        var action = Action();
        var request = await f.Admit(id, Command, Request(",\"availableDecisions\":[\"decline\"]"), action);
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.Bridge.RespondAsync(id, Command, action, 1,
            "reviewer", Json("""{"decision":"accept"}"""), Ct));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.Bridge.RespondAsync(id, Command, action, 1,
            "reviewer", Json("""{"decision":"unknown"}"""), Ct));
        var denied = await f.Bridge.RespondAsync(id, Command, action, 1, "reviewer",
            Json("""{"decision":"decline"}"""), Ct);
        Assert.Equal(CodexApprovalState.Denied, denied.Record.State);
        Assert.Null(await f.Store.TryConsumeAsync(request.Record.Id, action, Ct));
    }

    [Fact]
    public async Task FileApprovalCancellationDoesNotGrantWrites()
    {
        var f = new Fixture();
        var id = Json("1");
        var action = Action(CodexApprovalKind.FileChange);
        var request = await f.Admit(id, File, Request(",\"grantRoot\":\"/somewhere\""), action);
        var result = await f.Bridge.RespondAsync(id, File, action, 1, "reviewer", Json("""{"decision":"cancel"}"""), Ct);
        Assert.Equal(CodexApprovalState.Cancelled, result.Record.State);
        Assert.Null(await f.Store.TryConsumeAsync(request.Record.Id, action, Ct));
    }

    [Fact]
    public async Task PermissionGrantNeedsSeparateEnforcementAndEmptyTurnGrantDenies()
    {
        var f = new Fixture();
        var id = Json("1");
        var action = Action(CodexApprovalKind.Permissions);
        var request = await f.Admit(id, Permissions, Request(",\"permissions\":{\"network\":{\"enabled\":true}}"), action);
        var broader = await f.Bridge.RespondAsync(id, Permissions, action, 1, "reviewer",
            Json("""{"permissions":{"network":{"enabled":true}},"scope":"session"}"""), Ct);
        Assert.Equal(CodexApprovalRpcDisposition.Unsupported, broader.Disposition);
        Assert.Equal(CodexApprovalState.Pending, broader.Record.State);
        Assert.Null(await f.Store.TryConsumeAsync(request.Record.Id, action, Ct));
        var denial = await f.Bridge.RespondAsync(id, Permissions, action, 1, "reviewer",
            Json("""{"permissions":{},"scope":"turn"}"""), Ct);
        Assert.Equal(CodexApprovalState.Denied, denial.Record.State);
    }

    [Fact]
    public async Task DisconnectCancellationAndExpiredRequestsCannotBeRevived()
    {
        var f = new Fixture();
        var id = Json("1");
        var action = Action();
        await f.Admit(id, Command, Request(), action);
        var cancelled = await f.NewBridge().CancelAsync(id, Command, action, 1, "reviewer", Ct);
        Assert.Equal(CodexApprovalState.Cancelled, cancelled.State);
        var duplicate = await f.NewBridge().RespondAsync(id, Command, action, 1, "reviewer",
            Json("""{"decision":"accept"}"""), Ct);
        Assert.Equal(CodexApprovalRpcDisposition.AlreadyDecided, duplicate.Disposition);

        var second = Json("2");
        var next = action with { ActionId = "next" };
        var request = await f.Admit(second, Command, Request(), next);
        f.Clock.Now = f.Expires;
        var expired = await f.NewBridge().RespondAsync(second, Command, next, 1, "reviewer",
            Json("""{"decision":"accept"}"""), Ct);
        Assert.Equal(CodexApprovalState.Expired, expired.Record.State);
        Assert.Null(await f.Store.TryConsumeAsync(request.Record.Id, next, Ct));
    }

    [Fact]
    public async Task AmbiguousRegistrationDoesNotAuthorizeRepublishing()
    {
        var f = new Fixture();
        var id = Json("1");
        var action = Action();
        f.Storage.ThrowAfterCommit = true;
        await Assert.ThrowsAsync<IOException>(() => f.Admit(id, Command, Request(), action));
        var recovered = await f.NewBridge().AdmitAsync(id, Command, Request(), action, f.Expires, Ct);
        Assert.False(recovered.Created);
        Assert.Equal(CodexApprovalState.Pending, recovered.Record.State);
        Assert.Null(await f.Store.TryConsumeAsync(recovered.Record.Id, action, Ct));
    }

    [Fact]
    public async Task InvalidRequestCorrelationIsRejectedBeforeStorage()
    {
        var f = new Fixture();
        var id = Json("1");
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.Admit(id, Command, Request(), Action(owner: "foreign")));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.Admit(id, Command, Request(), Action() with { ItemId = "other" }));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.Admit(id, Command, Request(",\"kind\":\"future\""), Action()));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.Admit(id, Command, Request(",\"environmentId\":\"foreign\""), Action()));
        Assert.Empty(f.Storage.Records);
    }

    private const string LegacyExec = "execCommandApproval";
    private const string LegacyFile = "applyPatchApproval";
    private const string ExecBody = """{"conversationId":"thread","callId":"item","approvalId":"approval","command":["echo","one"],"cwd":"/fixture","parsedCmd":[]}""";
    private const string PatchBody = """{"conversationId":"thread","callId":"item","fileChanges":{"a":{"type":"add","content":"text"}}}""";

    [Fact]
    public async Task RustSerializeServerRequestBindsCommandAndRejectsChangedPayload()
    {
        // codex-rs/app-server-protocol/src/protocol/common.rs, serialize_server_request
        var request = Json("""
            {"method":"execCommandApproval","id":7,"params":{
                "conversationId":"67e55044-10b1-426f-9247-bb680e5fe0c8","callId":"call-42",
                "approvalId":"approval-42","command":["echo","hello"],"cwd":"/tmp",
                "reason":"because tests","parsedCmd":[{"type":"unknown","cmd":"echo hello"}]}}
            """);
        var f = new Fixture();
        var action = Action() with { ThreadId = "67e55044-10b1-426f-9247-bb680e5fe0c8", ItemId = "call-42" };
        var id = request.GetProperty("id");
        var parameters = request.GetProperty("params");
        var method = Assert.IsType<string>(request.GetProperty("method").GetString());
        Assert.True((await f.Admit(id, method, parameters, action)).Created);
        var changed = Json(parameters.GetRawText().Replace("hello", "changed", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Admit(id, method, changed, action));
        Assert.Equal(CodexApprovalState.Pending, Assert.Single(f.Storage.Records).Value.State);
    }

    [Theory]
    [InlineData(LegacyExec, ExecBody, CodexApprovalKind.Command)]
    [InlineData(LegacyFile, PatchBody, CodexApprovalKind.FileChange)]
    public async Task LegacyApprovalRequiresExactHostActionAndOneUse(string method, string body, CodexApprovalKind kind)
    {
        var f = new Fixture();
        var id = Json("91");
        var action = Action(kind) with { EnvironmentId = "local" };
        var decision = Json("""{"decision":"approved"}""");
        Assert.True(CodexApprovalRpcBridge.Handles(method));
        var admission = await f.Admit(id, method, Json(body), action);
        Assert.True(admission.Created);
        var bridge = f.NewBridge();
        Assert.False((await bridge.AdmitAsync(id, method, Json(body), action, f.Expires, Ct)).Created);
        foreach (var other in new[] { action with { EnvironmentId = "other" }, action with { TurnId = "other" },
                     action with { ActionSha256 = CodexApprovalAction.Fingerprint("other"u8) } })
            await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
                bridge.RespondAsync(id, method, other, 1, "reviewer", decision, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bridge.RespondAsync(id, method, action, 1, "model", decision, Ct));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
            bridge.RespondAsync(id, method, action, 1, "reviewer", Json("""{"decision":"accept"}"""), Ct));
        var result = await bridge.RespondAsync(id, method, action, 1, "reviewer", decision, Ct);
        Assert.Equal(CodexApprovalState.Approved, result.Record.State);
        Assert.NotNull(await f.Store.TryConsumeAsync(admission.Record.Id, action, Ct));
        Assert.Equal(CodexApprovalRpcDisposition.AlreadyDecided,
            (await bridge.RespondAsync(id, method, action, 1, "reviewer", decision, Ct)).Disposition);
        Assert.Null(await f.Store.TryConsumeAsync(admission.Record.Id, action, Ct));
    }

    [Theory]
    [InlineData("""{"decision":"approved_for_session"}""", CodexApprovalState.Pending)]
    [InlineData("""{"decision":"approved_mcp_policy_amendment"}""", CodexApprovalState.Pending)]
    [InlineData("""{"decision":{"approved_execpolicy_amendment":{"proposed_execpolicy_amendment":["echo"]}}}""", CodexApprovalState.Pending)]
    [InlineData("""{"decision":{"network_policy_amendment":{"network_policy_amendment":{}}}}""", CodexApprovalState.Pending)]
    [InlineData("""{"decision":{"denied":{"rejection":"stop"}}}""", CodexApprovalState.Denied)]
    [InlineData("""{"decision":"abort"}""", CodexApprovalState.Cancelled)]
    [InlineData("""{"decision":"timed_out"}""", CodexApprovalState.Cancelled)]
    public async Task LegacyNonAcceptResponsesNeverGrantAnAction(string body, CodexApprovalState state)
    {
        var f = new Fixture();
        var action = Action();
        var id = Json("92");
        var admission = await f.Admit(id, LegacyExec, Json(ExecBody), action);
        var result = await f.Bridge.RespondAsync(id, LegacyExec, action, 1, "reviewer", Json(body), Ct);
        Assert.Equal(state, result.Record.State);
        Assert.Equal(body, result.Response.GetRawText());
        Assert.Equal(state == CodexApprovalState.Pending ? CodexApprovalRpcDisposition.Unsupported :
            CodexApprovalRpcDisposition.Applied, result.Disposition);
        Assert.Null(await f.Store.TryConsumeAsync(admission.Record.Id, action, Ct));
    }

    [Fact]
    public async Task LegacyRequestsRejectMissingCorrelationAndMixedProtocolFields()
    {
        var f = new Fixture();
        var id = Json("93");
        foreach (var body in new[] { ExecBody.Replace("thread", "other"), ExecBody.Replace("item", "other"),
                     ExecBody.Replace("parsedCmd", "turnId"), ExecBody.Replace("[\"echo\",\"one\"]", "[]") })
            await Assert.ThrowsAsync<CodexThreadRpcException>(() => f.Admit(id, LegacyExec, Json(body), Action()));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
            f.Admit(id, LegacyFile, Json(PatchBody.Replace("add", "future")), Action(CodexApprovalKind.FileChange)));
        Assert.Empty(f.Storage.Records);
    }

    private const string Network = """{"network":{"enabled":true}}""";
    private static string DirectoryPath => Path.GetFullPath(Path.GetTempPath());
    private static JsonElement ProfileRequest(string permissions) =>
        Request(",\"cwd\":" + JsonSerializer.Serialize(DirectoryPath) + ",\"permissions\":" + permissions);
    private static JsonElement GrantResponse(string permissions, string scope = "turn") =>
        Json("{\"permissions\":" + permissions + ",\"scope\":\"" + scope + "\",\"strictAutoReview\":true}");

    private static CodexScopedPermissions Session(Fixture f, Func<CodexPermissionCheck, bool>? policy = null)
    {
        var session = f.Bridge.OpenPermissionSession("thread", null, DirectoryPath,
            (check, _) => ValueTask.FromResult(policy?.Invoke(check) ?? true));
        session.BeginTurn("turn");
        return session;
    }

    private static async Task<Guid> Issue(Fixture f, CodexScopedPermissions session, string permissions = Network,
        string scope = "turn", string actor = "reviewer")
    {
        var action = Action(CodexApprovalKind.Permissions);
        var parameters = ProfileRequest(permissions);
        var request = await f.Admit(Json("1"), Permissions, parameters, action);
        return await session.GrantAsync(Json("1"), action, request.Record.Revision, actor,
            parameters, GrantResponse(permissions, scope), Ct);
    }

    [Theory]
    [InlineData("turn")]
    [InlineData("session")]
    public async Task PermissionScopeCannotEscapeItsConnectionOrReviveAfterTurnEnd(string scope)
    {
        var f = new Fixture();
        using var session = Session(f);
        var id = await Issue(f, session, scope: scope);
        var grant = await session.ResolveAsync(id, "turn", Ct);
        Assert.Equal(CodexApprovalState.Consumed, grant.Request.State);
        Assert.True(grant.StrictAutoReview);
        Assert.Equal(scope == "session", grant.SessionScope);
        Assert.Null(await f.Store.TryConsumeAsync(id, grant.Request.Action, Ct));
        using var other = Session(f);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => other.ResolveAsync(id, "turn", Ct).AsTask());
        session.BeginTurn("next");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ResolveAsync(id, "turn", Ct).AsTask());
        if (scope == "session")
            Assert.Equal("next", (await session.ResolveAsync(id, "next", Ct)).CurrentTurnId);
        else
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ResolveAsync(id, "next", Ct).AsTask());
        session.BeginTurn("turn");
        if (scope == "turn")
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ResolveAsync(id, "turn", Ct).AsTask());
        session.Dispose();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ResolveAsync(id, "turn", Ct).AsTask());
    }

    [Fact]
    public async Task PermissionChecksRetainDenySpecialPathsDepthAndReviewRequirement()
    {
        const string profile = """
            {"fileSystem":{"globScanMaxDepth":3,"entries":[
              {"access":"read","path":{"type":"special","value":{"kind":"project_roots","subpath":"src"}}},
              {"access":"deny","path":{"type":"glob_pattern","pattern":"**/.env"}}]}}
            """;
        var f = new Fixture();
        var checks = 0;
        using var session = Session(f, check =>
        {
            checks++;
            Assert.True(check.StrictAutoReview);
            Assert.Equal(DirectoryPath, check.WorkingDirectory);
            Assert.True(JsonElement.DeepEquals(Json(profile), check.Permissions));
            Assert.DoesNotContain(".env", check.ToString());
            return true;
        });
        var id = await Issue(f, session, profile);
        await session.ResolveAsync(id, "turn", Ct);
        Assert.Equal(3, checks);
    }

    [Theory]
    [InlineData("""{"network":{"enabled":true,"domain":"host"}}""")]
    [InlineData("""{"network":{"enabled":false}}""")]
    [InlineData("""{"fileSystem":{"read":["relative"]}}""")]
    [InlineData("""{"fileSystem":{"entries":[{"access":"execute","path":{"type":"special","value":{"kind":"root"}}}]}}""")]
    [InlineData("""{"fileSystem":{"entries":[{"access":"write","path":{"type":"special","value":{"kind":"project_roots","subpath":"../other"}}}]}}""")]
    [InlineData("""{"fileSystem":{"entries":[{"access":"read","path":{"type":"special","value":{"kind":"unknown"}}}]}}""")]
    [InlineData("""{"fileSystem":{"entries":[{"access":"write","path":{"type":"glob_pattern","pattern":"*"}}]}}""")]
    [InlineData("""{"fileSystem":{"globScanMaxDepth":0,"entries":[]}}""")]
    [InlineData("""{"futureAccess":true}""")]
    public async Task UnknownPermissionConstraintsCannotReachHostPolicy(string profile)
    {
        var f = new Fixture();
        using var session = Session(f, _ => throw new InvalidOperationException("Unexpected host evaluation."));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Issue(f, session, profile));
        Assert.Equal(CodexApprovalState.Pending, Assert.Single(f.Storage.Records).Value.State);
    }

    [Fact]
    public async Task RebindingAndExpansionCannotConsumePendingPermissions()
    {
        var f = new Fixture();
        using var session = Session(f);
        var parameters = ProfileRequest(Network);
        var action = Action(CodexApprovalKind.Permissions);
        var request = await f.Admit(Json("1"), Permissions, parameters, action);
        var revision = request.Record.Revision;
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => session.GrantAsync(Json("1"), action, revision,
            "reviewer", ProfileRequest("{}"), GrantResponse(Network), Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.GrantAsync(Json("1"), action, revision,
            "reviewer", parameters, GrantResponse("""{"fileSystem":{"entries":[{"access":"read","path":{"type":"special","value":{"kind":"root"}}}]}}"""), Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.GrantAsync(Json("1"), action, revision,
            "intruder", parameters, GrantResponse(Network), Ct));
        Assert.Equal(CodexApprovalState.Pending, Assert.Single(f.Storage.Records).Value.State);
    }

    [Fact]
    public async Task RevocationDuringHostCheckFencesThePendingResolution()
    {
        var f = new Fixture();
        var revoke = false;
        System.Action? callback = null;
        using var session = Session(f, _ =>
        {
            if (revoke) callback?.Invoke();
            return true;
        });
        var id = await Issue(f, session);
        callback = () => session.Revoke(id);
        revoke = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ResolveAsync(id, "turn", Ct).AsTask());
        Assert.False(session.Revoke(id));
    }

    [Fact]
    public async Task PolicyChangeAfterDecisionAndExpiryFailClosed()
    {
        var f = new Fixture();
        using var denied = Session(f, check => check.Request.State == CodexApprovalState.Pending);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Issue(f, denied));
        Assert.Equal(CodexApprovalState.Consumed, Assert.Single(f.Storage.Records).Value.State);
        var another = new Fixture();
        using var session = Session(another);
        var id = await Issue(another, session);
        another.Clock.Now = another.Expires;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ResolveAsync(id, "turn", Ct).AsTask());
    }

    [Fact]
    public async Task LostPermissionCommitCannotCreateAnActiveOrReplayableGrant()
    {
        var f = new Fixture();
        using var session = Session(f);
        var action = Action(CodexApprovalKind.Permissions);
        var parameters = ProfileRequest(Network);
        var pending = await f.Admit(Json("1"), Permissions, parameters, action);
        f.Storage.ThrowAfterCommit = true;
        Task<Guid> Decide() => session.GrantAsync(Json("1"), action, pending.Record.Revision,
            "reviewer", parameters, GrantResponse(Network), Ct);
        await Assert.ThrowsAsync<IOException>(Decide);
        await Assert.ThrowsAsync<CodexThreadRpcException>(Decide);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ResolveAsync(pending.Record.Id, "turn", Ct).AsTask());
        Assert.Equal(CodexApprovalState.Consumed, Assert.Single(f.Storage.Records).Value.State);
    }

    private sealed class Fixture
    {
        internal Clock Clock { get; } = new();
        internal Storage Storage { get; } = new();
        internal CodexApprovalStore Store { get; }
        internal CodexApprovalRpcBridge Bridge { get; }
        internal DateTimeOffset Expires { get; }

        internal Fixture()
        {
            Expires = Clock.Now.AddMinutes(5);
            Store = NewStore("account");
            Bridge = new(Store, "connection");
        }

        private CodexApprovalStore NewStore(string account) => new(Storage, account, (authorization, _) =>
        {
            if (authorization.ActorId != "reviewer") throw new UnauthorizedAccessException();
            return ValueTask.CompletedTask;
        }, Clock);

        internal CodexApprovalRpcBridge NewBridge(string connection = "connection", string account = "account") =>
            new(NewStore(account), connection);

        internal Task<CodexApprovalRpcAdmission> Admit(JsonElement id, string method, JsonElement parameters, CodexApprovalAction action) =>
            Bridge.AdmitAsync(id, method, parameters, action, Expires, Ct);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Storage : ICodexApprovalStorage
    {
        internal Dictionary<(string, Guid), CodexApprovalRecord> Records { get; } = new();
        internal bool ThrowAfterCommit { get; set; }
        private readonly object gate = new();

        public Task<CodexApprovalRecord?> ReadAsync(string accountId, Guid requestId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate) return Task.FromResult(Records.GetValueOrDefault((accountId, requestId)));
        }

        public Task<bool> CompareExchangeAsync(string accountId, Guid requestId, long? expectedRevision,
            CodexApprovalRecord record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                var key = (accountId, requestId);
                if (Records.GetValueOrDefault(key)?.Revision != expectedRevision) return Task.FromResult(false);
                Records[key] = record;
                if (ThrowAfterCommit)
                {
                    ThrowAfterCommit = false;
                    throw new IOException("Synthetic uncertain commit.");
                }
                return Task.FromResult(true);
            }
        }
    }

    [Fact]
    public async Task FileChangeRejectsConflictingEnvironmentEvenInExtensionField()
    {
        var f = new Fixture();
        var action = Action(CodexApprovalKind.FileChange) with { EnvironmentId = "local" };
        await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
            f.Admit(Json("70"), File, Request(",\"environmentId\":\"remote\""), action));
        Assert.True((await f.Admit(Json("70"), File, Request(), action)).Created);
    }
}
