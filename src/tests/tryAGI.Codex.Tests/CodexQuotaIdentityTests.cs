using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex.Tests;

public sealed class CodexQuotaIdentityTests
{
    private sealed class Credentials : ICodexCredentialProvider
    {
        internal CodexCredentials Active = new("opaque-token", "workspace-a") { ChatGptUserId = "user-a" };
        internal bool LoggedOut;
        internal int Reads;
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken ct = default)
        {
            Reads++;
            if (LoggedOut) throw new CodexAuthorizationUnavailableException();
            return ValueTask.FromResult(Active);
        }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(send(request));
    }
    private static HttpResponseMessage Json(JsonObject value) => new(HttpStatusCode.OK)
    { Content = new StringContent(value.ToJsonString(), Encoding.UTF8, "application/json") };
    private static JsonObject Quota(string? account = "workspace-a", string? user = "user-a", bool allowed = true) => new()
    {
        ["account_id"] = account, ["user_id"] = user,
        ["rate_limit"] = new JsonObject { ["allowed"] = allowed, ["primary_window"] = new JsonObject
            { ["used_percent"] = 42, ["limit_window_seconds"] = 3600, ["reset_at"] = 2000000000 } }
    };
    private static string Token(string account, string? user, bool restricted = false, bool alternateUserKey = false) =>
        "header." + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JsonObject
        { ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = account,
            [alternateUserKey ? "user_id" : "chatgpt_user_id"] = user, ["chatgpt_account_is_fedramp"] = restricted } }.ToJsonString()))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".signature";

    [Theory]
    [InlineData("workspace-a", "user-a", false, "matched")]
    [InlineData("workspace-a", "user-a", true, "restricted")]
    [InlineData("other", "user-a", false, "mismatch")]
    [InlineData("workspace-a", "other", false, "mismatch")]
    [InlineData(null, "user-a", false, "missing_identity")]
    [InlineData("workspace-a", null, false, "missing_identity")]
    public async Task AccountAndUserMustMatchActiveNonrestrictedIdentity(string? account, string? user, bool restricted, string validation)
    {
        var credentials = new Credentials { Active = new("opaque-token", "workspace-a")
            { ChatGptUserId = "user-a", IsFedRampAccount = restricted } };
        using var client = new CodexClient(credentials, handler: new Handler(_ => Json(Quota(account, user))));
        var report = await client.GetAccountUsageAsync(TestContext.Current.CancellationToken);
        Assert.Equal(validation, report.IdentityValidation);
        Assert.Equal(validation == "matched" ? true : (bool?)null, report.OrdinaryUsageAllowed);
        Assert.Single(report.Windows); Assert.True(report.Allowed);
        Assert.Equal(2, credentials.Reads);
        var serialized = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("workspace-a", serialized); Assert.DoesNotContain("user-a", serialized);
        Assert.DoesNotContain("opaque-token", serialized);
    }

    // Rust app-server/tests/suite/v2/rate_limits.rs and backend-client/src/client.rs.
    [Theory]
    [InlineData(null, "credit")]
    [InlineData("usd", "usd")]
    [InlineData("future", null)]
    public async Task VerifiedUsageReachesRpcWithoutSharingSpendControlsWithMeteredAliases(string? unit, string? expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var body = Quota(allowed: false);
        body["rate_limit_reset_credits"] = JsonNode.Parse("""{"available_count":0}""");
        body["rate_limit_upsell"] = JsonNode.Parse("""{"banner_type":"limit","future_extension":{"id":7}}""");
        body["rate_limit_reached_type"] = JsonNode.Parse("""{"type":"workspace_member_usage_limit_reached"}""");
        body["additional_rate_limits"] = JsonNode.Parse("""[{"limit_name":"Other","metered_feature":"other","normal_model_slug":"model-a"}]""");
        var limit = new JsonObject
        {
            ["limit"] = "25000", ["used"] = "8000.00", ["remaining_percent"] = 68, ["reset_at"] = 2000000000,
        };
        if (unit is not null) limit["unit"] = unit;
        body["spend_control"] = new JsonObject { ["reached"] = false, ["individual_limit"] = limit };
        using var client = new CodexClient(new Credentials(), handler: new Handler(_ => Json(body)));
        var selection = new CodexAccountSelection("epoch", CodexAccountKind.ChatGpt, "chatgpt", true,
            "workspace-a", "user-a", "fixture@example.test", "pro", "Workspace");
        var rpc = new CodexAccountRpc((_, _) => Task.FromResult(selection),
            async (owner, token) => new CodexAccountObservation<CodexRpcAccountRateLimits>(
                owner.SelectionEpoch, owner.AccountId, owner.UserId, await client.GetVerifiedAccountRateLimitsAsync(token)));
        var result = await rpc.InvokeAsync("account/rateLimits/read", cancellationToken: ct);
        Assert.False(result.GetProperty("ordinaryUsageAllowed").GetBoolean());
        Assert.Equal("workspace-a", result.GetProperty("accountId").GetString());
        var summary = result.GetProperty("rateLimitResetCredits");
        Assert.Equal(0, summary.GetProperty("availableCount").GetInt64());
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("credits").ValueKind);
        Assert.Equal(7, result.GetProperty("rateLimitUpsell").GetProperty("future_extension").GetProperty("id").GetInt32());
        var rate = result.GetProperty("rateLimits");
        var buckets = result.GetProperty("rateLimitsByLimitId");
        Assert.Equal(rate.GetRawText(), buckets.GetProperty("codex").GetRawText());
        Assert.False(rate.GetProperty("spendControlReached").GetBoolean());
        Assert.Equal("workspace_member_usage_limit_reached", rate.GetProperty("rateLimitReachedType").GetString());
        var spend = rate.GetProperty("individualLimit");
        if (expected is null) Assert.Equal(JsonValueKind.Null, spend.ValueKind);
        else
        {
            Assert.Equal(expected, spend.GetProperty("unit").GetString());
            Assert.Equal("8000.00", spend.GetProperty("used").GetString());
            Assert.Equal(68, spend.GetProperty("remainingPercent").GetInt32());
            Assert.Equal(2000000000L, spend.GetProperty("resetsAt").GetInt64());
        }
        var other = buckets.GetProperty("other");
        Assert.Equal("model-a", other.GetProperty("normalModelSlug").GetString());
        foreach (var key in new[] { "spendControlReached", "individualLimit", "rateLimitReachedType" })
            Assert.Equal(JsonValueKind.Null, other.GetProperty(key).ValueKind);
    }

    [Fact]
    public async Task VerifiedUsageRejectsResponseMatchingOnlyTheNewLogin()
    {
        var credentials = new Credentials();
        using var client = new CodexClient(credentials, handler: new Handler(_ =>
        {
            credentials.Active = new("new-token", "workspace-b") { ChatGptUserId = "user-b" };
            return Json(Quota("workspace-b", "user-b"));
        }));
        await Assert.ThrowsAsync<CodexProtocolException>(() =>
            client.GetVerifiedAccountRateLimitsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnknownRateMetadataCannotFabricateZeroOrRecovery()
    {
        var body = Quota(allowed: false);
        body["rate_limit_reset_credits"] = JsonNode.Parse("""{"available_count":"0"}""");
        body["rate_limit_reached_type"] = JsonNode.Parse("""{"type":"future"}""");
        body["spend_control"] = JsonNode.Parse("""{"reached":"false","individual_limit":{"used":"0"}}""");
        using var client = new CodexClient(new Credentials(), handler: new Handler(_ => Json(body)));
        var limits = await client.GetVerifiedAccountRateLimitsAsync(TestContext.Current.CancellationToken);
        Assert.Null(limits.RateLimitResetCredits);
        Assert.Null(limits.RateLimits.SpendControlReached);
        Assert.Null(limits.RateLimits.IndividualLimit);
        Assert.Null(limits.RateLimits.RateLimitReachedType);
        Assert.False(limits.OrdinaryUsageAllowed);
    }

    [Fact]
    public async Task MatchedIdentityDoesNotConvertProviderDenialToRecovery()
    {
        using var client = new CodexClient(new Credentials(), handler: new Handler(_ => Json(Quota(allowed: false))));
        var report = await client.GetAccountUsageAsync(TestContext.Current.CancellationToken);
        Assert.Equal("matched", report.IdentityValidation); Assert.False(report.OrdinaryUsageAllowed);
    }

    [Fact]
    public async Task LoginSwitchDuringHttpReadCannotAuthorizePreviousAccount()
    {
        var credentials = new Credentials();
        using var client = new CodexClient(credentials, handler: new Handler(_ =>
        {
            credentials.Active = new("new-token", "workspace-b") { ChatGptUserId = "user-b" };
            return Json(Quota());
        }));
        var report = await client.GetAccountUsageAsync(TestContext.Current.CancellationToken);
        Assert.Equal("mismatch", report.IdentityValidation); Assert.Null(report.OrdinaryUsageAllowed);
        Assert.Single(report.Windows);
    }

    [Fact]
    public async Task LogoutDuringReadKeepsDisplayWindowsWithUnknownPermission()
    {
        var credentials = new Credentials();
        using var client = new CodexClient(credentials, handler: new Handler(_ =>
        { credentials.LoggedOut = true; return Json(Quota()); }));
        var report = await client.GetAccountUsageAsync(TestContext.Current.CancellationToken);
        Assert.Equal("auth_unavailable", report.IdentityValidation); Assert.Null(report.OrdinaryUsageAllowed);
        Assert.Single(report.Windows);
    }

    [Fact]
    public async Task LegacyCredentialWithoutUserDoesNotClaimValidatedPermission()
    {
        var credentials = new Credentials { Active = new("legacy-token", "workspace-a") };
        using var client = new CodexClient(credentials, handler: new Handler(_ => Json(Quota())));
        var report = await client.GetAccountUsageAsync(TestContext.Current.CancellationToken);
        Assert.Equal("missing_identity", report.IdentityValidation); Assert.Null(report.OrdinaryUsageAllowed);
        Assert.True(report.Allowed);
    }

    [Fact]
    public async Task IdTokenMetadataSurvivesTokenProjectionWithoutDisclosure()
    {
        using var oauth = new CodexDeviceAuthorization(handler: new Handler(_ => Json(new()
        { ["access_token"] = "access", ["refresh_token"] = "refresh", ["id_token"] = Token("workspace-a", "user-a", true, true) })));
        var tokens = await oauth.RefreshAsync(new("old", "refresh", "workspace-a", DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        Assert.Equal("user-a", tokens.ChatGptUserId); Assert.True(tokens.IsFedRampAccount);
        Assert.Equal("user-a", tokens.Credentials.ChatGptUserId); Assert.True(tokens.Credentials.IsFedRampAccount);
        var serialized = JsonSerializer.Serialize(tokens);
        Assert.DoesNotContain("user-a", serialized); Assert.DoesNotContain("workspace-a", serialized);
        Assert.DoesNotContain("access", serialized); Assert.DoesNotContain("refresh", serialized);
        Assert.Equal("{}", JsonSerializer.Serialize(tokens.Credentials));
        Assert.DoesNotContain("user-a", tokens.ToString());
    }

    [Fact]
    public async Task RefreshWithoutIdTokenPreservesPriorIdentity()
    {
        using var oauth = new CodexDeviceAuthorization(handler: new Handler(_ => Json(new()
        { ["access_token"] = "new-access", ["refresh_token"] = "new-refresh" })));
        var tokens = await oauth.RefreshAsync(new("old", "refresh", "workspace-a", DateTimeOffset.UtcNow, "user-a", true), TestContext.Current.CancellationToken);
        Assert.Equal("user-a", tokens.ChatGptUserId); Assert.True(tokens.IsFedRampAccount);
    }

    [Fact]
    public async Task RefreshCannotReplaceKnownUser()
    {
        using var oauth = new CodexDeviceAuthorization(handler: new Handler(_ => Json(new()
        { ["access_token"] = "access", ["refresh_token"] = "refresh", ["id_token"] = Token("workspace-a", "other") })));
        await Assert.ThrowsAsync<CodexProtocolException>(() => oauth.RefreshAsync(new("old", "refresh", "workspace-a", DateTimeOffset.UtcNow, "user-a"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExplicitNewIdTokenWithoutUserDoesNotInheritPriorUser()
    {
        using var oauth = new CodexDeviceAuthorization(handler: new Handler(_ => Json(new()
        { ["access_token"] = "access", ["refresh_token"] = "refresh", ["id_token"] = Token("workspace-a", null) })));
        var tokens = await oauth.RefreshAsync(new("old", "refresh", "workspace-a", DateTimeOffset.UtcNow, "user-a"), TestContext.Current.CancellationToken);
        Assert.Null(tokens.ChatGptUserId);
    }

    [Fact]
    public void MalformedOrOversizedClaimsRemainUnavailable()
    {
        Assert.Null(CodexIdentityClaims.Read("not-a-jwt"));
        Assert.Null(CodexIdentityClaims.Read("header.e30.signature"));
        Assert.Null(CodexIdentityClaims.Read(new string('a', 131073)));
        var claims = CodexIdentityClaims.Read(Token("workspace-a", "user-a"));
        Assert.NotNull(claims); Assert.Equal("CodexIdentityClaims [redacted]", claims.ToString());
    }

    [Fact]
    public void PriorFourParameterTokenConstructorRemainsBinaryCompatible()
    {
        Assert.NotNull(typeof(CodexOAuthTokens).GetConstructor(
            [typeof(string), typeof(string), typeof(string), typeof(DateTimeOffset)]));
        var tokens = new CodexOAuthTokens("old", "refresh", "workspace-a", DateTimeOffset.UtcNow);
        Assert.Null(tokens.Credentials.ChatGptUserId);
        Assert.False(tokens.Credentials.IsFedRampAccount);
    }
}
