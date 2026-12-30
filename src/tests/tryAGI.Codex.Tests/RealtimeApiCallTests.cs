using System.Net;
using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class RealtimeApiCallTests
{
    private sealed class ApiKeys : ICodexRealtimeApiKeyProvider
    {
        public int Requests { get; private set; }
        public ValueTask<string> GetApiKeyAsync(CancellationToken cancellationToken = default)
        {
            Requests++;
            return ValueTask.FromResult("api-test-key");
        }
    }

    private sealed class OAuth : ICodexCredentialProvider
    {
        public int Requests { get; private set; }
        public ValueTask<CodexCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
        {
            Requests++;
            return ValueTask.FromResult(new CodexCredentials("oauth-test-token", "test-account"));
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    // Rust realtime_call.rs sends_sdp_offer_as_raw_body and
    // extracts_call_id_from_forwarded_backend_location.
    [Theory]
    [InlineData(true, "https://api.openai.com/v1/realtime/calls", "/v1/realtime/calls/rtc_test", "rtc_test")]
    [InlineData(false, "https://chatgpt.com/backend-api/codex/realtime/calls", "/v1/realtime/calls/calls/rtc_backend_test", "rtc_backend_test")]
    [InlineData(true, "https://api.openai.com/v1/realtime/calls", "/v1/realtime/calls/calls/12345678-abcd-4321-aabc-123456789abc?forwarded=1", "12345678-abcd-4321-aabc-123456789abc")]
    public async Task RawSdpCallHasNoSessionOrImplicitLegacyQuery(bool api, string uri, string location, string callId)
    {
        const string offer = "v=offer\r\n";
        var keys = new ApiKeys();
        var oauth = new OAuth();
        var requests = 0;
        var handler = new Handler(async (request, ct) =>
        {
            requests++;
            Assert.Equal(uri, request.RequestUri?.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(api ? "api-test-key" : "oauth-test-token", request.Headers.Authorization?.Parameter);
            Assert.Equal(!api, request.Headers.Contains("ChatGPT-Account-Id"));
            Assert.False(request.Headers.Contains("openai-alpha"));
            Assert.False(request.Headers.Contains("x-session-id"));
            var content = request.Content ?? throw new InvalidDataException("Missing SDP.");
            Assert.Equal("application/sdp", content.Headers.ContentType?.ToString());
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(offer), await content.ReadAsByteArrayAsync(ct));
            var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("v=0\r\n") };
            response.Headers.TryAddWithoutValidation("Location", location);
            return response;
        });
        using var client = api ? CodexClient.ForRealtimeApi(keys, handler: handler) : new CodexClient(oauth, handler: handler);
        var result = await client.CreateRealtimeCallFromSdpAsync(offer, TestContext.Current.CancellationToken);
        Assert.Equal(callId, result.CallId);
        Assert.Equal("v=0\r\n", result.AnswerSdp);
        Assert.Equal(1, requests);
        Assert.Equal(api ? 1 : 0, keys.Requests);
        Assert.Equal(api ? 0 : 1, oauth.Requests);
    }

    [Theory]
    [InlineData(true, "v1", "quicksilver=v1")]
    [InlineData(true, "v3", "quicksilver=v2")]
    [InlineData(false, "v1", "quicksilver=v1")]
    [InlineData(false, "v3", "quicksilver=v2")]
    [InlineData(true, "v2", null)]
    [InlineData(false, null, null)]
    public async Task RawSdpExplicitHeadersPreserveTrustedRoutingAndBody(bool api, string? protocol, string? expectedAlpha)
    {
        const string offer = "v=offer\r\n";
        var keys = new ApiKeys();
        var oauth = new OAuth();
        var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal(api ? "https://api.openai.com/v1/realtime/calls" :
                "https://chatgpt.com/backend-api/codex/realtime/calls", request.RequestUri?.AbsoluteUri);
            Assert.Equal(api ? "api-test-key" : "oauth-test-token", request.Headers.Authorization?.Parameter);
            Assert.Equal(!api, request.Headers.Contains("ChatGPT-Account-Id"));
            Assert.Equal("session-1", request.Headers.GetValues("x-session-id").Single());
            Assert.Equal("voice_2", request.Headers.GetValues("voice-session-id").Single());
            Assert.Equal(expectedAlpha, request.Headers.TryGetValues("openai-alpha", out var values) ? values.Single() : null);
            var content = request.Content ?? throw new InvalidDataException("Missing SDP.");
            Assert.Equal("application/sdp", content.Headers.ContentType?.ToString());
            Assert.Equal(offer, await content.ReadAsStringAsync(ct));
            var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("v=0\r\n") };
            response.Headers.TryAddWithoutValidation("Location", "/v1/realtime/calls/rtc_test");
            return response;
        });
        using var client = api ? CodexClient.ForRealtimeApi(keys, handler: handler) : new CodexClient(oauth, handler: handler);
        var call = await client.CreateRealtimeCallFromSdpWithHeadersAsync(offer, "session-1", "voice_2", protocol, TestContext.Current.CancellationToken);
        Assert.Equal("rtc_test", call.CallId);
        Assert.Equal(api ? 1 : 0, keys.Requests);
        Assert.Equal(api ? 0 : 1, oauth.Requests);
    }

    [Theory]
    [InlineData("", null, null)]
    [InlineData("session\r\nAuthorization: invalid", null, null)]
    [InlineData(null, "bad identity", null)]
    [InlineData(null, null, "v4")]
    public async Task RawSdpInvalidHeadersFailBeforeCredentialAcquisition(string? sessionId, string? voiceId, string? protocol)
    {
        var keys = new ApiKeys();
        using var client = CodexClient.ForRealtimeApi(keys,
            handler: new Handler((_, _) => throw new InvalidOperationException("Invalid header dispatched.")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateRealtimeCallFromSdpWithHeadersAsync(
            "v=offer", sessionId, voiceId, protocol, TestContext.Current.CancellationToken));
        Assert.Equal(0, keys.Requests);
    }

    [Theory]
    [InlineData("invalid SDP", "/v1/realtime/calls/rtc_test")]
    [InlineData("v=0\r\n", null)]
    [InlineData("v=0\r\n", "/v1/realtime/calls/not-a-call-id")]
    public async Task RawSdpMalformedResponseIsRejectedWithoutReplay(string answer, string? location)
    {
        var requests = 0;
        using var client = CodexClient.ForRealtimeApi(new ApiKeys(), handler: new Handler((_, _) =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(answer) };
            if (location is not null) response.Headers.TryAddWithoutValidation("Location", location);
            return Task.FromResult(response);
        }));
        await Assert.ThrowsAsync<CodexProtocolException>(() => client.CreateRealtimeCallFromSdpAsync("v=offer", TestContext.Current.CancellationToken));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task RawSdpRejectsWrongDestinationBeforeGettingCredentials()
    {
        var oauth = new OAuth();
        using var client = new CodexClient(oauth, new() { BackendBaseUri = new("https://api.openai.com/v1/") },
            new Handler((_, _) => throw new InvalidOperationException("Invalid destination dispatched.")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateRealtimeCallFromSdpAsync("v=offer", TestContext.Current.CancellationToken));
        Assert.Equal(0, oauth.Requests);
    }

    [Fact]
    public async Task RawSdpAmbiguousCreateIsNotRetried()
    {
        var requests = 0;
        using var client = CodexClient.ForRealtimeApi(new ApiKeys(), handler: new Handler((_, _) =>
        {
            requests++;
            throw new HttpRequestException("Ambiguous network failure.");
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CreateRealtimeCallFromSdpAsync("v=offer", TestContext.Current.CancellationToken));
        Assert.Equal(1, requests);
    }

    // codex-api/src/endpoint/realtime_call.rs at rust-v0.180.0.
    [Theory]
    [InlineData("v1", "rtc_test")]
    [InlineData("v3", "rtc_backend_frameless")]
    public async Task SubscriptionCallPostsRustSessionAsJson(string protocol, string callId)
    {
        const string offer = "v=offer\r\n";
        var oauth = new OAuth();
        using var client = new CodexClient(oauth, handler: new Handler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://chatgpt.com/backend-api/codex/realtime/calls?intent=quicksilver&architecture=avas",
                request.RequestUri?.AbsoluteUri);
            Assert.Equal("sess-backend", Assert.Single(request.Headers.GetValues("x-session-id")));
            var content = request.Content ?? throw new InvalidDataException("Missing JSON offer.");
            Assert.Equal("application/json", content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await content.ReadAsStringAsync(ct));
            Assert.Equal(offer, doc.RootElement.GetProperty("sdp").GetString());
            var session = doc.RootElement.GetProperty("session");
            Assert.False(session.TryGetProperty("id", out _));
            Assert.Equal("hi", session.GetProperty("instructions").GetString());
            Assert.Equal("gpt-realtime", session.GetProperty("model").GetString());
            if (protocol == "v3")
            {
                Assert.Equal("client", session.GetProperty("delegation").GetProperty("type").GetString());
                Assert.False(session.TryGetProperty("audio", out _));
                var items = session.GetProperty("initial_items");
                Assert.Equal(2, items.GetArrayLength());
                AssertItem(items[0], "developer", "input_text", "Remember this.");
                AssertItem(items[1], "assistant", "output_text", "Understood.");
            }
            else
            {
                Assert.Equal("quicksilver", session.GetProperty("type").GetString());
                var audio = session.GetProperty("audio");
                var format = audio.GetProperty("input").GetProperty("format");
                Assert.Equal("audio/pcm", format.GetProperty("type").GetString());
                Assert.Equal(24000, format.GetProperty("rate").GetInt32());
                Assert.Equal("cove", audio.GetProperty("output").GetProperty("voice").GetString());
                Assert.False(session.TryGetProperty("initial_items", out _));
            }
            var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("v=0\r\n") };
            response.Headers.TryAddWithoutValidation("Location", (protocol == "v3" ? "/v1/live/" : "/v1/realtime/calls/") + callId);
            return response;
        }));
        var call = await client.CreateRealtimeCallAsync(offer, new("hi")
        {
            SessionId = "sess-backend", Protocol = protocol, Model = "gpt-realtime",
            InitialItems = protocol == "v3" ? [new("developer", "Remember this."), new("assistant", "Understood.")] : [],
        }, TestContext.Current.CancellationToken);
        Assert.Equal(callId, call.CallId);
        Assert.Equal("v=0\r\n", call.AnswerSdp);
        Assert.Equal(1, oauth.Requests);

        static void AssertItem(JsonElement item, string role, string kind, string text)
        {
            Assert.Equal("message", item.GetProperty("type").GetString());
            Assert.Equal(role, item.GetProperty("role").GetString());
            var part = Assert.Single(item.GetProperty("content").EnumerateArray());
            Assert.Equal(kind, part.GetProperty("type").GetString());
            Assert.Equal(text, part.GetProperty("text").GetString());
        }
    }

    // Rust realtime_call.rs sends_api_session_call_as_multipart_body and
    // sends_frameless_session_call_to_live_without_legacy_query_params.
    [Theory]
    [InlineData("v1", null, "cove", "https://api.openai.com/v1/realtime/calls?intent=quicksilver&architecture=avas", "quicksilver=v1")]
    [InlineData("v3", null, null, "https://api.openai.com/v1/live", "quicksilver=v2")]
    [InlineData("v3", "marin", "marin", "https://api.openai.com/v1/live", "quicksilver=v2")]
    [InlineData("v3", "cove", "cove", "https://api.openai.com/v1/live", "quicksilver=v2")]
    public async Task ApiSessionCallUsesRustMultipart(string protocol, string? voice, string? expectedVoice, string uri, string alpha)
    {
        const string boundary = "codex-realtime-call-boundary";
        const string offer = "v=offer\r\n";
        var apiKeys = new ApiKeys();
        using var client = CodexClient.ForRealtimeApi(apiKeys, handler: new Handler(async (request, ct) =>
        {
            Assert.Equal(uri, request.RequestUri?.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("api-test-key", request.Headers.Authorization?.Parameter);
            Assert.False(request.Headers.Contains("ChatGPT-Account-Id"));
            Assert.Equal(alpha, request.Headers.GetValues("openai-alpha").Single());
            var content = request.Content ?? throw new InvalidDataException("Missing call content.");
            Assert.Equal("multipart/form-data; boundary=" + boundary, content.Headers.ContentType?.ToString());
            var raw = await content.ReadAsStringAsync(ct);
            var prefix = $"--{boundary}\r\nContent-Disposition: form-data; name=\"sdp\"\r\nContent-Type: application/sdp\r\n\r\n{offer}\r\n" +
                $"--{boundary}\r\nContent-Disposition: form-data; name=\"session\"\r\nContent-Type: application/json\r\n\r\n";
            var suffix = $"\r\n--{boundary}--\r\n";
            Assert.StartsWith(prefix, raw);
            Assert.EndsWith(suffix, raw);
            using var doc = JsonDocument.Parse(raw[prefix.Length..^suffix.Length]);
            if (expectedVoice is null) Assert.False(doc.RootElement.TryGetProperty("audio", out _));
            else Assert.Equal(expectedVoice, doc.RootElement.GetProperty("audio").GetProperty("output").GetProperty("voice").GetString());
            Assert.Equal("gpt-realtime", doc.RootElement.GetProperty("model").GetString());
            if (protocol == "v3")
                Assert.Equal("client", doc.RootElement.GetProperty("delegation").GetProperty("type").GetString());
            Assert.False(doc.RootElement.TryGetProperty("id", out _));
            var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("v=0\r\n") };
            response.Headers.TryAddWithoutValidation("Location", "/v1/realtime/calls/calls/12345678-abcd-4321-aabc-123456789abc?forwarded=1");
            return response;
        }));
        var call = await client.CreateRealtimeCallAsync(offer, new("hi") { SessionId = "sess-api", Protocol = protocol, Voice = voice, Model = "gpt-realtime" }, TestContext.Current.CancellationToken);
        Assert.Equal("v=0\r\n", call.AnswerSdp);
        Assert.Equal("12345678-abcd-4321-aabc-123456789abc", call.CallId);
        Assert.Equal(1, apiKeys.Requests);
    }

    [Fact]
    public async Task WrongCredentialDomainAndV2CallsAreRejectedBeforeDispatch()
    {
        var oauth = new OAuth();
        var apiKeys = new ApiKeys();
        using var wrong = new CodexClient(oauth, new() { BackendBaseUri = new("https://api.openai.com/v1/") },
            new Handler((_, _) => throw new InvalidOperationException("Invalid destination dispatched.")));
        await Assert.ThrowsAsync<ArgumentException>(() => wrong.CreateRealtimeCallAsync("v=offer", new("hi"), TestContext.Current.CancellationToken));
        Assert.Equal(0, oauth.Requests);
        using var api = CodexClient.ForRealtimeApi(apiKeys, handler: new Handler((_, _) => throw new InvalidOperationException("Invalid version dispatched.")));
        await Assert.ThrowsAsync<ArgumentException>(() => api.CreateRealtimeCallAsync("v=offer", new("hi") { Protocol = "v2" }, TestContext.Current.CancellationToken));
        Assert.Equal(0, apiKeys.Requests);
    }

    [Fact]
    public async Task AmbiguousApiCallFailureIsNotReplayed()
    {
        var requests = 0;
        using var client = CodexClient.ForRealtimeApi(new ApiKeys(), handler: new Handler((_, _) =>
        {
            requests++;
            throw new HttpRequestException("Ambiguous network failure.");
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CreateRealtimeCallAsync("v=offer", new("hi"), TestContext.Current.CancellationToken));
        Assert.Equal(1, requests);
    }
}
