using System.Net;
using System.Text;

namespace tryAGI.Codex.Tests;

public sealed class CodexAccountVoiceSettingsTests
{
    private const string Catalog = """{"selected":"future","voices":[{"voice":"haetsal","name":"Haetsal"},{"voice":"future"}]}""";

    [Fact]
    public async Task ReadsAccountCatalogWithoutWritingOrFilteringUnknownVoices()
    {
        var calls = 0;
        using var client = new CodexClient(new Credentials(), handler: new Handler((request, _) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://chatgpt.com/backend-api/settings/voices?voice_mode=wingman", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
            Assert.Equal("test-account", Assert.Single(request.Headers.GetValues("ChatGPT-Account-Id")));
            Assert.Null(request.Content);
            return Task.FromResult(Response(Catalog));
        }));
        var result = await client.GetAccountVoiceSettingsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
        Assert.Equal("future", result.Selected);
        Assert.Equal(new CodexAccountVoiceOption("haetsal", "Haetsal"), result.Voices[0]);
        Assert.Equal(new CodexAccountVoiceOption("future", "future"), result.Voices[1]);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"selected":"sol","voices":null}""")]
    [InlineData("""{"selected":null,"voices":[]}""")]
    [InlineData("""{"selected":"sol","voices":[null]}""")]
    [InlineData("""{"selected":"sol","voices":[{"name":"missing id"}]}""")]
    [InlineData("""{"selected":"sol","voices":[{"voice":""}]}""")]
    public async Task RejectsMalformedCatalogWithoutLeakingBody(string body)
    {
        using var client = new CodexClient(new Credentials(), handler: new Handler((_, _) => Task.FromResult(Response(body))));
        var error = await Assert.ThrowsAsync<CodexProtocolException>(() => client.GetAccountVoiceSettingsAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain(body, error.Message);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(302)]
    public async Task PreservesHttpFailureWithoutExposingResponse(int status)
    {
        using var client = new CodexClient(new Credentials(), handler: new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("private body") })));
        var error = await Assert.ThrowsAsync<CodexProtocolException>(() => client.GetAccountVoiceSettingsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(status, error.StatusCode);
        Assert.DoesNotContain("private body", error.Message);
    }

    [Fact]
    public async Task DiscardsResultsFromChangedAccount()
    {
        var credentials = new Credentials();
        using var client = new CodexClient(credentials, handler: new Handler((_, _) =>
        {
            credentials.Account = "replacement";
            return Task.FromResult(Response(Catalog));
        }));
        await Assert.ThrowsAsync<CodexProtocolException>(() => client.GetAccountVoiceSettingsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EnforcesResponseBound()
    {
        using var client = new CodexClient(new Credentials(), new CodexEndpointOptions { MaximumMessageBytes = 1024 },
            new Handler((_, _) => Task.FromResult(Response(new string('x', 2048)))));
        await Assert.ThrowsAsync<CodexProtocolException>(() => client.GetAccountVoiceSettingsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancellationStopsRead()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var client = new CodexClient(new Credentials(), handler: new Handler(async (_, token) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return Response(Catalog);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAccountVoiceSettingsAsync(cts.Token));
    }

    private static HttpResponseMessage Response(string body) => new(HttpStatusCode.OK)
    { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Credentials : ICodexCredentialProvider
    {
        public string Account { get; set; } = "test-account";
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new CodexCredentials("test-token", Account));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
