using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class CodexAccountRpcTests
{
    private static CodexAccountSelection Selection(string epoch = "selection-a", string auth = "chatgpt") =>
        new(epoch, CodexAccountKind.ChatGpt, auth, true, "account", "user", "user@example.test", "pro", "Workspace");
    private static CodexAccountObservation<T> Observe<T>(CodexAccountSelection selection, T value) =>
        new(selection.SelectionEpoch, selection.AccountId, selection.UserId, value);

    [Fact]
    public async Task RateRequestBindsProviderFlagsAndRechecksSelection()
    {
        var selection = Selection();
        var ct = TestContext.Current.CancellationToken;
        var change = false;
        var method = CodexAppServerMethods.GetAccountRateLimits;
        var request = JsonSerializer.SerializeToElement(new CodexAppServerGetAccountRateLimitsParams(
            "019FC8AB1FB270008000000000000123", true, true), method.ParamsType);
        var rpc = new CodexAccountRpc((_, _) => Task.FromResult(selection))
        {
            ScopedRateLimits = (owner, options, _) =>
            {
                Assert.Equal("019fc8ab-1fb2-7000-8000-000000000123", options.ThreadId);
                Assert.True(options.ExcludeResetCreditDetails);
                Assert.Equal(owner.AuthMode == "chatgpt", options.SupportsLunaReserve);
                if (change) selection = Selection("other");
                return Task.FromResult(Observe(owner, Rates()));
            }
        };
        var result = await rpc.InvokeAsync(method.Name, request, ct);
        var typed = Assert.IsType<CodexAppServerGetAccountRateLimitsResponse>(result.Deserialize(method.ResultType));
        Assert.False(typed.OrdinaryUsageAllowed);
        selection = Selection(auth: "chatgptAuthTokens");
        await rpc.InvokeAsync(method.Name, request, ct);
        change = true;
        await Assert.ThrowsAsync<CodexOAuthRefreshException>(() => rpc.InvokeAsync(method.Name, request, ct));

        var legacy = new CodexAccountRpc((_, _) => Task.FromResult(selection),
            (_, _) => throw new InvalidOperationException("Scoped provider must not fall back."));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => legacy.InvokeAsync(method.Name, request, ct));
    }

    [Theory]
    [InlineData("""{"threadId":"invalid"}""")]
    [InlineData("""{"supportsLunaReserve":null}""")]
    [InlineData("""{"excludeResetCreditDetails":1}""")]
    [InlineData("""{"threadId":null,"threadId":null}""")]
    public async Task InvalidRateOptionsFailBeforeSelection(string input)
    {
        var rpc = new CodexAccountRpc((_, _) => throw new InvalidOperationException("Unexpected selection."));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
            rpc.InvokeAsync("account/rateLimits/read", Json(input), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void AccountWireExtensionsRemainOpaqueAndDiagnosticsRedacted()
    {
        var account = Json("""{"requiresOpenaiAuth":true,"account":{"future":"secret"},"extra":"secret"}""")
            .Deserialize(CodexAppServerMethods.GetAccount.ResultType);
        Assert.NotNull(account);
        Assert.Equal("secret", account.Account?.GetProperty("future").GetString());
        Assert.Equal("secret", account.AdditionalProperties?["extra"].GetString());
        Assert.DoesNotContain("secret", account.ToString());
        var usage = Json("""{"summary":{"future":4},"extra":2}""").Deserialize(CodexAppServerMethods.GetAccountTokenUsage.ResultType);
        Assert.NotNull(usage);
        Assert.Equal(4, usage.Summary.GetProperty("future").GetInt32());
        Assert.Equal(2, usage.AdditionalProperties?["extra"].GetInt32());
        Assert.True(CodexAppServerNotifications.AccountUpdated.TryRead(
            new("account/updated", Json("""{"reason":"future","extra":1}""")), out var updated));
        Assert.Equal("future", updated.Reason);
        Assert.Equal(1, updated.AdditionalProperties?["extra"].GetInt32());
        Assert.True(CodexAppServerNotifications.AccountRateLimitsUpdated.TryRead(
            new("account/rateLimits/updated", Json("""{"rateLimits":{"unknown":true}}""")), out var limits));
        Assert.True(limits.RateLimits.GetProperty("unknown").GetBoolean());
    }

    [Fact]
    public async Task AccountReadPreservesWireShapeAndOnlyRefreshesManagedAuth()
    {
        var ct = TestContext.Current.CancellationToken;
        var selection = Selection();
        var calls = new List<bool>();
        var rpc = new CodexAccountRpc((refresh, _) =>
        {
            calls.Add(refresh);
            return Task.FromResult(selection);
        });
        var account = await rpc.InvokeAsync("account/read", Json("""{"refreshToken":true}"""), ct);
        Assert.Equal("chatgpt", account.GetProperty("account").GetProperty("type").GetString());
        Assert.Equal("pro", account.GetProperty("account").GetProperty("planType").GetString());
        Assert.Equal("user", account.GetProperty("userId").GetString());
        Assert.Equal("Workspace", account.GetProperty("account").GetProperty("workspaceName").GetString());
        Assert.True(account.GetProperty("requiresOpenaiAuth").GetBoolean());
        Assert.Equal(JsonValueKind.Null, account.GetProperty("workspaceRouting").ValueKind);
        Assert.DoesNotContain("selection-a", account.GetRawText());
        Assert.Equal(new[] { false, true }, calls);
        selection = Selection("selection-b", "chatgptAuthTokens");
        calls.Clear();
        await rpc.InvokeAsync("account/read", Json("""{"refreshToken":true}"""), ct);
        Assert.Equal(new[] { false }, calls);
        selection = new("logged-out", CodexAccountKind.None, null, true);
        var loggedOut = await rpc.InvokeAsync("account/read", cancellationToken: ct);
        Assert.Equal(JsonValueKind.Null, loggedOut.GetProperty("account").ValueKind);
        Assert.Equal(JsonValueKind.Null, loggedOut.GetProperty("userId").ValueKind);
    }

    [Theory]
    [InlineData("apiKey", CodexAccountKind.ApiKey)]
    [InlineData("amazonBedrock", CodexAccountKind.AmazonBedrock)]
    [InlineData("gcp", CodexAccountKind.Gcp)]
    public async Task AccountReadDoesNotDispatchUsageForNonSubscriptionAccounts(string type, CodexAccountKind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var rpc = new CodexAccountRpc((_, _) => Task.FromResult(new CodexAccountSelection("epoch", kind, null, false)),
            (_, _) => throw new InvalidOperationException("Unexpected rate request."),
            (_, _, _) => throw new InvalidOperationException("Unexpected token request."));
        var account = await rpc.InvokeAsync("account/read", cancellationToken: ct);
        Assert.Equal(type, account.GetProperty("account").GetProperty("type").GetString());
        await Assert.ThrowsAsync<CodexAuthorizationUnavailableException>(() => rpc.InvokeAsync("account/rateLimits/read", cancellationToken: ct));
        await Assert.ThrowsAsync<CodexAuthorizationUnavailableException>(() => rpc.InvokeAsync("account/usage/read", cancellationToken: ct));
    }

    [Fact]
    public async Task RateLimitsUseVerifiedIndependentBucketsAndKeepUnknownMetadataNull()
    {
        var ct = TestContext.Current.CancellationToken;
        var selection = Selection();
        var rates = Rates();
        var rpc = new CodexAccountRpc((_, _) => Task.FromResult(selection),
            (owner, _) => Task.FromResult(Observe(owner, rates)));
        var result = await rpc.InvokeAsync("account/rateLimits/read", cancellationToken: ct);
        Assert.False(result.GetProperty("ordinaryUsageAllowed").GetBoolean());
        Assert.Equal(100, result.GetProperty("rateLimits").GetProperty("primary").GetProperty("usedPercent").GetInt32());
        var other = result.GetProperty("rateLimitsByLimitId").GetProperty("other");
        Assert.Equal(20, other.GetProperty("primary").GetProperty("usedPercent").GetInt32());
        Assert.Null(other.GetProperty("spendControlReached").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("rateLimitResetCredits").ValueKind);
        Assert.Equal("account", result.GetProperty("accountId").GetString());
    }

    [Fact]
    public async Task RejectsStaleObservationAndSwitchDuringReadEvenIfUserAndAccountAreSame()
    {
        var ct = TestContext.Current.CancellationToken;
        var selection = Selection();
        var rpc = new CodexAccountRpc((_, _) => Task.FromResult(selection),
            (owner, _) =>
            {
                selection = selection with { SelectionEpoch = "switched-back" };
                return Task.FromResult(Observe(owner, Rates()));
            });
        var stale = await Assert.ThrowsAsync<CodexOAuthRefreshException>(() => rpc.InvokeAsync("account/rateLimits/read", cancellationToken: ct));
        Assert.Equal(CodexOAuthRefreshFailure.SessionChanged, stale.Failure);
        var wrong = new CodexAccountRpc((_, _) => Task.FromResult(selection),
            (owner, _) => Task.FromResult(Observe(owner, Rates()) with { UserId = "other" }));
        await Assert.ThrowsAsync<CodexProtocolException>(() => wrong.InvokeAsync("account/rateLimits/read", cancellationToken: ct));
        var wrongAccount = new CodexAccountRpc((_, _) => Task.FromResult(selection),
            (owner, _) => Task.FromResult(Observe(owner, Rates() with { AccountId = "other" })));
        await Assert.ThrowsAsync<CodexProtocolException>(() => wrongAccount.InvokeAsync("account/rateLimits/read", cancellationToken: ct));
    }

    [Fact]
    public async Task TokenUsagePreservesNativeDollarAndCreditAmountsWithoutInvention()
    {
        var ct = TestContext.Current.CancellationToken;
        var selection = Selection();
        var usage = new CodexAccountTokenUsage(new(100, null, null, 2, null),
            [new("2026-11-27", 50)], new("019fc8ab-1fb2-7000-8000-000000000123", 12, null, 5,
            [new("model", "medium", "default", 12, 3, 2, 5, 1, 6)]));
        var rpc = new CodexAccountRpc((_, _) => Task.FromResult(selection), readUsage: (owner, id, _) =>
        {
            Assert.Equal("019fc8ab-1fb2-7000-8000-000000000123", id);
            return Task.FromResult(Observe(owner, usage));
        });
        var result = await rpc.InvokeAsync("account/usage/read", Json("""{"threadId":"019FC8AB-1FB2-7000-8000-000000000123"}"""), ct);
        Assert.All(result.GetProperty("summary").EnumerateObject(), item => Assert.Equal(JsonValueKind.Null, item.Value.ValueKind));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("dailyUsageBuckets").ValueKind);
        var account = new CodexAccountRpc((_, _) => Task.FromResult(selection), readUsage: (owner, id, _) =>
        {
            Assert.Null(id);
            return Task.FromResult(Observe(owner, usage with { ThreadUsage = null }));
        });
        var profile = await account.InvokeAsync("account/usage/read", cancellationToken: ct);
        Assert.Equal(100L, profile.GetProperty("summary").GetProperty("lifetimeTokens").GetInt64());
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("summary").GetProperty("peakDailyTokens").ValueKind);
        Assert.Equal(50L, profile.GetProperty("dailyUsageBuckets")[0].GetProperty("tokens").GetInt64());
        var thread = result.GetProperty("threadUsage");
        Assert.Equal("019fc8ab-1fb2-7000-8000-000000000123", thread.GetProperty("threadId").GetString());
        Assert.Equal(5L, thread.GetProperty("nativeUsageUsdMicros").GetInt64());
        Assert.Equal(12L, thread.GetProperty("estimatedUsageCreditsMicros").GetInt64());
        Assert.Equal(JsonValueKind.Null, thread.GetProperty("estimatedUsageUsdMicros").ValueKind);
        Assert.Equal(2L, thread.GetProperty("groups")[0].GetProperty("cachedInputTokens").GetInt64());
        var bad = new CodexAccountRpc((_, _) => Task.FromResult(selection), readUsage: (owner, _, _) =>
            Task.FromResult(Observe(owner, usage)));
        await Assert.ThrowsAsync<CodexProtocolException>(() => bad.InvokeAsync("account/usage/read", Json("""{"threadId":"019fc8ab-1fb2-7000-8000-000000000456"}"""), ct));
    }

    [Theory]
    [InlineData("019fc8ab1fb270008000000000000123")]
    [InlineData("{019fc8ab-1fb2-7000-8000-000000000123}")]
    [InlineData("urn:uuid:019fc8ab-1fb2-7000-8000-000000000123")]
    public async Task AlternateThreadIdsAreCanonicalBeforeHostDispatch(string input)
    {
        var rpc = new CodexAccountRpc((_, _) => Task.FromResult(Selection()), readUsage: (owner, id, _) =>
        {
            Assert.Equal("019fc8ab-1fb2-7000-8000-000000000123", id);
            return Task.FromResult(Observe(owner, new CodexAccountTokenUsage(new(null, null, null, null, null), null)));
        });
        var result = await rpc.InvokeAsync("account/usage/read", Json($$"""{"threadId":"{{input}}"}"""),
            TestContext.Current.CancellationToken);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("threadUsage").ValueKind);
    }

    [Theory]
    [InlineData("not-a-thread-id")]
    [InlineData(" 019fc8ab-1fb2-7000-8000-000000000123")]
    [InlineData("(019fc8ab-1fb2-7000-8000-000000000123)")]
    [InlineData("019fc8ab-1fb2-7000-8000-00000000012z")]
    [InlineData("urn:uuid:019fc8ab1fb270008000000000000123")]
    public async Task MalformedThreadIdsFailBeforeSelectionWithoutEchoingInput(string input)
    {
        var rpc = new CodexAccountRpc((_, _) => throw new InvalidOperationException("Unexpected selection."));
        var error = await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
            rpc.InvokeAsync("account/usage/read", Json($$"""{"threadId":"{{input}}"}"""), TestContext.Current.CancellationToken));
        Assert.Equal(-32600, error.Code);
        Assert.StartsWith("invalid thread id:", error.Message);
        Assert.DoesNotContain(input, error.Message);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task UnavailableBillingIsHiddenOnlyForTheOriginalThreadSelection(int status)
    {
        var ct = TestContext.Current.CancellationToken;
        var selection = Selection();
        var change = false;
        var rpc = new CodexAccountRpc((_, _) => Task.FromResult(selection), readUsage: (_, _, _) =>
        {
            if (change) selection = Selection("new-epoch");
            if (status == 403) throw new CodexProtocolException("private detail", status);
            throw new HttpRequestException("private detail", null, System.Net.HttpStatusCode.NotFound);
        });
        var request = Json("""{"threadId":"019fc8ab-1fb2-7000-8000-000000000789"}""");
        var result = await rpc.InvokeAsync("account/usage/read", request, ct);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("threadUsage").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("dailyUsageBuckets").ValueKind);
        Assert.All(result.GetProperty("summary").EnumerateObject(), item => Assert.Equal(JsonValueKind.Null, item.Value.ValueKind));
        Assert.DoesNotContain("private detail", result.GetRawText());
        if (status == 403)
            await Assert.ThrowsAsync<CodexProtocolException>(() => rpc.InvokeAsync("account/usage/read", cancellationToken: ct));
        else
            await Assert.ThrowsAsync<HttpRequestException>(() => rpc.InvokeAsync("account/usage/read", cancellationToken: ct));
        change = true;
        await Assert.ThrowsAsync<CodexOAuthRefreshException>(() => rpc.InvokeAsync("account/usage/read", request, ct));
    }

    [Fact]
    public async Task NotificationPublishesOnlyObservedBucketAndRejectsStaleOwner()
    {
        var ct = TestContext.Current.CancellationToken;
        var selection = Selection();
        var original = selection;
        var events = new List<(string Method, JsonElement Payload)>();
        var rpc = new CodexAccountRpc((_, _) => Task.FromResult(selection), notify: (owner, method, value, _) =>
        {
            Assert.Equal(selection.SelectionEpoch, owner.SelectionEpoch);
            events.Add((method, value.Clone()));
            return Task.CompletedTask;
        });
        await rpc.NotifyAccountUpdatedAsync(selection, cancellationToken: ct);
        await rpc.NotifyRateLimitsUpdatedAsync(selection, Observe(selection, Rates()), "other", ct);
        Assert.Equal("account/updated", events[0].Method);
        Assert.Equal("chatgpt", events[0].Payload.GetProperty("authMode").GetString());
        Assert.DoesNotContain("user@example.test", events[0].Payload.GetRawText());
        Assert.Equal("account/rateLimits/updated", events[1].Method);
        Assert.Equal("other", events[1].Payload.GetProperty("rateLimits").GetProperty("limitId").GetString());
        Assert.False(events[1].Payload.TryGetProperty("ordinaryUsageAllowed", out _));
        selection = selection with { SelectionEpoch = "new" };
        await Assert.ThrowsAsync<CodexOAuthRefreshException>(() => rpc.NotifyAccountUpdatedAsync(original, cancellationToken: ct));
        await Assert.ThrowsAsync<CodexOAuthRefreshException>(() => rpc.NotifyRateLimitsUpdatedAsync(original, Observe(original, Rates()), "other", ct));
        Assert.Equal(2, events.Count);
    }

    [Theory]
    [InlineData("account/read", "{\"refreshToken\":1}")]
    [InlineData("account/read", "{\"refreshToken\":true,\"refreshToken\":false}")]
    [InlineData("account/rateLimits/read", "{\"accountId\":\"other\"}")]
    [InlineData("account/usage/read", "{\"threadId\":123}")]
    public async Task InvalidParametersNeverReachHost(string method, string json)
    {
        var rpc = new CodexAccountRpc((_, _) => throw new InvalidOperationException("Unexpected host read."));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => rpc.InvokeAsync(method, Json(json), TestContext.Current.CancellationToken));
    }

    private static CodexRpcAccountRateLimits Rates()
    {
        var ordinary = new CodexRpcRateLimitSnapshot("codex", null, new(100, 300, 1234), null, null, "pro");
        var other = new CodexRpcRateLimitSnapshot("other", "Other", new(20, 60, 2345), null, null, "pro");
        return new(false, ordinary, new Dictionary<string, CodexRpcRateLimitSnapshot> { ["codex"] = ordinary, ["other"] = other })
        { AccountId = "account" };
    }

    private static JsonElement Json(string text) { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
}
