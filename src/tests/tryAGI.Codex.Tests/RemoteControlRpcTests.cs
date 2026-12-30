using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class RemoteControlRpcTests
{
    private static JsonElement Input(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData("enable", true)]
    [InlineData("disable", false)]
    public async Task TemporaryAndDurableChangesAreDistinct(string action, bool enabled)
    {
        var ct = TestContext.Current.CancellationToken;
        var session = new Session();
        var rpc = new CodexRemoteControlRpc(session);
        var method = "remoteControl/" + action;
        await rpc.InvokeAsync(method, Input("""{"ephemeral":true}"""), ct);
        Assert.Equal((enabled, true), Assert.Single(session.Changes));
        await rpc.InvokeAsync(method, null, ct);
        Assert.Equal((enabled, false), session.Changes[1]);
        Assert.Equal(new[] { method, method }, session.Checked);
    }

    [Fact]
    public async Task StatusIsReadOnlyAndPermissionIsCheckedAgainAfterRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        var session = new Session();
        var rpc = new CodexRemoteControlRpc(session);
        var status = await rpc.InvokeAsync("remoteControl/status/read", null, ct);
        Assert.Equal("env", status.GetProperty("environmentId").GetString());
        session.Allowed = false;
        var error = await Assert.ThrowsAsync<CodexAppServerException>(() => rpc.InvokeAsync("remoteControl/enable", null, ct));
        Assert.Equal(-32600, error.Code);
        Assert.Empty(session.Changes);
        Assert.Equal(1, session.Calls);
    }

    [Theory]
    [InlineData("client/list", """{"environmentId":"ENV"}""")]
    [InlineData("client/list", """{"environmentId":"env","order":"random"}""")]
    [InlineData("client/list", """{"environmentId":"env","limit":-1}""")]
    [InlineData("client/revoke", """{"environmentId":"other","clientId":"a"}""")]
    [InlineData("client/revoke", """{"environmentId":"env","clientId":""}""")]
    [InlineData("pairing/status", "{}")]
    [InlineData("pairing/status", """{"pairingCode":"x","manualPairingCode":"y"}""")]
    [InlineData("enable", """{"ephemeral":"yes"}""")]
    public async Task InvalidOrCrossEnvironmentInputCannotInvokeTransport(string action, string parameters)
    {
        var session = new Session();
        var rpc = new CodexRemoteControlRpc(session);
        var error = await Assert.ThrowsAsync<CodexAppServerException>(() =>
            rpc.InvokeAsync("remoteControl/" + action, Input(parameters), TestContext.Current.CancellationToken));
        Assert.Equal(-32600, error.Code);
        Assert.Equal(0, session.Calls);
    }

    [Fact]
    public async Task PairingAndClientManagementUseTheBoundSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var session = new Session();
        var rpc = new CodexRemoteControlRpc(session);
        var start = await rpc.InvokeAsync("remoteControl/pairing/start", Input("""{"manualCode":true}"""), ct);
        Assert.Equal("code", start.GetProperty("manualPairingCode").GetString());
        var status = await rpc.InvokeAsync("remoteControl/pairing/status", Input("""{"manualPairingCode":"code"}"""), ct);
        Assert.True(status.GetProperty("claimed").GetBoolean());
        var page = await rpc.InvokeAsync("remoteControl/client/list",
            Input("""{"environmentId":"env","cursor":"a","order":"desc","limit":1,"identity":"ignored"}"""), ct);
        Assert.Equal("client", page.GetProperty("data")[0].GetProperty("clientId").GetString());
        var result = await rpc.InvokeAsync("remoteControl/client/revoke",
            Input("""{"environmentId":"env","clientId":"client"}"""), ct);
        Assert.Empty(result.EnumerateObject());
        Assert.Equal(4, session.Calls);
        Assert.Equal(("env", "client"), session.Revoked);
    }

    [Fact]
    public async Task UnavailableUnknownAndCancelledRequestsHaveDistinctOutcomes()
    {
        var ct = TestContext.Current.CancellationToken;
        var rpc = new CodexRemoteControlRpc(null);
        var unavailable = await Assert.ThrowsAsync<CodexAppServerException>(() => rpc.InvokeAsync("remoteControl/status/read", null, ct));
        Assert.Equal(-32603, unavailable.Code);
        var unknown = await Assert.ThrowsAsync<CodexAppServerException>(() => rpc.InvokeAsync("remoteControl/other", null, ct));
        Assert.Equal(-32601, unknown.Code);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            rpc.InvokeAsync("remoteControl/enable", null, new CancellationToken(true)));
    }

    private sealed class Session : ICodexRemoteControlSession
    {
        public bool Allowed { get; set; } = true;
        public List<string> Checked { get; } = [];
        public List<(bool, bool)> Changes { get; } = [];
        public (string, string) Revoked { get; private set; }
        public int Calls { get; private set; }

        public ValueTask<string?> AuthorizeAsync(string method, CancellationToken cancellationToken)
        {
            Checked.Add(method);
            return ValueTask.FromResult<string?>(Allowed ? "env" : null);
        }

        public ValueTask<CodexRemoteControlStatus> ReadStatusAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(new CodexRemoteControlStatus("connected", "server", "installation", "env"));
        }

        public ValueTask<CodexRemoteControlStatus> SetEnabledAsync(bool enabled, bool ephemeral, CancellationToken cancellationToken)
        {
            Changes.Add((enabled, ephemeral));
            return ReadStatusAsync(cancellationToken);
        }

        public ValueTask<CodexRemoteControlPairingStartResponse> StartPairingAsync(bool manualCode, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(new CodexRemoteControlPairingStartResponse("auto", "env", 100, manualCode ? "code" : null));
        }

        public ValueTask<bool> IsClaimedAsync(string code, bool manual, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(manual && code == "code");
        }

        public ValueTask<CodexRemoteControlClientsListResponse> ListClientsAsync(CodexRemoteControlClientsListParams page,
            CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(new CodexRemoteControlClientsListParams("env", "a", 1, "desc"), page);
            return ValueTask.FromResult(new CodexRemoteControlClientsListResponse([new CodexRemoteControlClient("client")]));
        }

        public ValueTask RevokeAsync(string environmentId, string clientId, CancellationToken cancellationToken)
        {
            Calls++;
            Revoked = (environmentId, clientId);
            return ValueTask.CompletedTask;
        }
    }
}
