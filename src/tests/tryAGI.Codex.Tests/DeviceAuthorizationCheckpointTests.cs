using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace tryAGI.Codex.Tests;

public sealed class DeviceAuthorizationCheckpointTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FreshClient_ResumesAndExchangesTheOriginalPendingFlow()
    {
        string checkpoint;
        CodexDeviceCode original;
        using (var first = BeginClient())
        {
            original = await first.BeginAsync(Ct);
            checkpoint = first.ExportCheckpoint(original);
        }
        var requests = 0;
        using var restoredClient = new CodexDeviceAuthorization(handler: new Handler(async (request, ct) =>
        {
            requests++;
            var body = await (request.Content ?? throw new InvalidDataException()).ReadAsStringAsync(ct);
            if (request.RequestUri?.AbsolutePath == "/api/accounts/deviceauth/token")
            {
                Assert.Contains("private-handle", body);
                Assert.Contains("FIXTURE-CODE", body);
                return Json(new() { ["authorization_code"] = "approved", ["code_verifier"] = "verifier" });
            }
            Assert.Contains("code=approved", body);
            return Json(new() { ["access_token"] = "fixture-access", ["refresh_token"] = "fixture-refresh",
                ["id_token"] = IdToken(), ["expires_in"] = 3600 });
        }), timeProvider: new Clock(Now));
        var restored = restoredClient.RestoreCheckpoint(checkpoint);
        Assert.Equal(original.ExpiresAt, restored.ExpiresAt);
        Assert.Equal(original.PollInterval, restored.PollInterval);
        Assert.Equal(original.UserCode, restored.UserCode);
        var tokens = await restoredClient.PollAsync(restored, Ct);
        Assert.Equal("fixture-access", (tokens ?? throw new InvalidDataException()).AccessToken);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OrdinarySerializationAndToString_DoNotExposeThePrivateHandle()
    {
        using var auth = BeginClient();
        var code = await auth.BeginAsync(Ct);
        Assert.DoesNotContain("private-handle", code.ToString());
        Assert.DoesNotContain("private-handle", JsonSerializer.Serialize(code, DeviceCheckpointTestJson.Default.CodexDeviceCode));
        Assert.Contains("private-handle", auth.ExportCheckpoint(code));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{")]
    public void MalformedOrIncompleteCheckpoint_IsRejectedWithoutRequests(string checkpoint)
    {
        using var auth = NoRequestClient();
        Assert.Throws<ArgumentException>(() => auth.RestoreCheckpoint(checkpoint));
    }

    [Fact]
    public void OversizedCheckpoint_IsRejectedBeforeParsing()
    {
        using var auth = NoRequestClient();
        Assert.Throws<ArgumentException>(() => auth.RestoreCheckpoint(new string('x', 16385)));
    }

    [Theory]
    [InlineData("version", "2")]
    [InlineData("pollIntervalSeconds", "0")]
    [InlineData("pollIntervalSeconds", "61")]
    [InlineData("deviceAuthId", "")]
    [InlineData("userCode", "")]
    public async Task InvalidCheckpointFields_AreRejected(string property, string value)
    {
        using var auth = BeginClient();
        var checkpoint = auth.ExportCheckpoint(await auth.BeginAsync(Ct));
        var root = JsonNode.Parse(checkpoint) as JsonObject ?? throw new InvalidDataException();
        root[property] = int.TryParse(value, out var number) ? JsonValue.Create(number) : JsonValue.Create(value);
        using var restored = NoRequestClient();
        Assert.Throws<ArgumentException>(() => restored.RestoreCheckpoint(root.ToJsonString()));
    }

    [Fact]
    public async Task UnknownFields_AreRejected()
    {
        using var auth = BeginClient();
        var root = JsonNode.Parse(auth.ExportCheckpoint(await auth.BeginAsync(Ct))) as JsonObject ?? throw new InvalidDataException();
        root["verificationUri"] = "https://untrusted.example/";
        using var restored = NoRequestClient();
        Assert.Throws<ArgumentException>(() => restored.RestoreCheckpoint(root.ToJsonString()));
    }

    [Fact]
    public async Task DifferentOAuthClient_CannotExportOrRestoreTheFlow()
    {
        using var first = BeginClient();
        var code = await first.BeginAsync(Ct);
        var checkpoint = first.ExportCheckpoint(code);
        using var other = new CodexDeviceAuthorization("another-client",
            new Handler((_, _) => throw new InvalidOperationException("No issuer request expected.")), new Clock(Now));
        Assert.Throws<ArgumentException>(() => other.ExportCheckpoint(code));
        Assert.Throws<ArgumentException>(() => other.RestoreCheckpoint(checkpoint));
    }

    [Fact]
    public async Task ExpiredCheckpoint_IsRejectedWithoutExtendingExpiry()
    {
        using var first = BeginClient();
        var checkpoint = first.ExportCheckpoint(await first.BeginAsync(Ct));
        using var expired = NoRequestClient(Now.AddMinutes(16));
        Assert.Throws<CodexProtocolException>(() => expired.RestoreCheckpoint(checkpoint));
    }

    private static CodexDeviceAuthorization BeginClient() => new(handler: new Handler((_, _) =>
        Task.FromResult(Json(new() { ["device_auth_id"] = "private-handle", ["usercode"] = "FIXTURE-CODE", ["interval"] = 3 }))),
        timeProvider: new Clock(Now));

    private static CodexDeviceAuthorization NoRequestClient(DateTimeOffset? now = null) => new(
        handler: new Handler((_, _) => throw new InvalidOperationException("No issuer request expected.")),
        timeProvider: new Clock(now ?? Now));

    private static HttpResponseMessage Json(JsonObject body) => new(HttpStatusCode.OK)
    { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static string IdToken() => "header." + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JsonObject
        { ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = "fixture-account" } }.ToJsonString()))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".signature";

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
}

[JsonSerializable(typeof(CodexDeviceCode))]
internal sealed partial class DeviceCheckpointTestJson : JsonSerializerContext;
