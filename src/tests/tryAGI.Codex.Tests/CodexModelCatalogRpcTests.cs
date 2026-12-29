using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class CodexModelCatalogRpcTests
{
    [Fact]
    public void ModelEventsPreserveProviderEvidenceAndTurnIdentity()
    {
        static CodexAppServerNotification Event(string method, string json)
        {
            using var document = JsonDocument.Parse(json);
            return new(method, document.RootElement.Clone());
        }

        var reroute = Event("model/rerouted",
            """{"threadId":"t","turnId":"1","fromModel":"requested","toModel":"actual","reason":"highRiskCyberActivity","future":42}""");
        Assert.False(CodexAppServerNotifications.ModelVerification.TryRead(reroute, out _));
        Assert.True(CodexAppServerNotifications.ModelRerouted.TryRead(reroute, out var route));
        Assert.Equal(("t", "1", "requested", "actual", "highRiskCyberActivity"),
            (route.ThreadId, route.TurnId, route.FromModel, route.ToModel, route.Reason));
        Assert.Equal(42, route.AdditionalProperties?["future"].GetInt32());

        var verification = Event("model/verification",
            """{"threadId":"t","turnId":"2","verifications":["trustedAccessForCyber","future"]}""");
        Assert.True(CodexAppServerNotifications.ModelVerification.TryRead(verification, out var verified));
        Assert.Equal(("t", "2"), (verified.ThreadId, verified.TurnId));
        Assert.Equal(new[] { "trustedAccessForCyber", "future" }, verified.Verifications);

        var buffering = Event("model/safetyBuffering/updated",
            """{"threadId":"t","turnId":"2","model":"actual","useCases":["a"],"reasons":["b"],"showBufferingUi":false}""");
        Assert.True(CodexAppServerNotifications.ModelSafetyBufferingUpdated.TryRead(buffering, out var update));
        Assert.Equal(("t", "2", "actual"), (update.ThreadId, update.TurnId, update.Model));
        Assert.Equal("a", Assert.Single(update.UseCases));
        Assert.Equal("b", Assert.Single(update.Reasons));
        Assert.False(update.ShowBufferingUi);
        Assert.Null(update.FasterModel);
        Assert.Throws<JsonException>(() => CodexAppServerNotifications.ModelVerification.TryRead(
            Event("model/verification", """{"threadId":"t","verifications":[]}"""), out _));
    }

    [Fact]
    public void NativeTurnReportsFirstMismatchAndVerificationButAllBufferTransitions()
    {
        var turn = new CodexModelTurnEvents("thread", "turn");
        IReadOnlyList<CodexAppServerPayload> Observe(string body, string type = "response.metadata")
        {
            using var document = JsonDocument.Parse(body);
            return turn.Observe(new(type, document.RootElement, 0), "alpha", "fallback");
        }

        Assert.Empty(Observe("""{"response":{"headers":{"OpenAI-Model":["ALPHA"]}},"headers":{"x-openai-model":"ignored"}}"""));
        Assert.Empty(Observe("""{"metadata":{"openai_verification_recommendation":["future"]}}"""));
        Assert.Empty(Observe("""{"metadata":{"openai_verification_recommendation":["trusted_access_for_cyber"]}}""", "response.created"));
        Assert.Empty(Observe("""{"response":{"model":"beta"}}""", "response.created"));
        const string combined = """
            {"response":{"headers":{"openai-model":"beta"},"model":"ignored"},
             "metadata":{"type":"safety_buffering","use_cases":["a"],"reasons":["b"],
              "openai_verification_recommendation":["trusted_access_for_cyber","trusted_access_for_cyber"]}}
            """;
        var events = Observe(combined);
        Assert.Equal(3, events.Count);
        var route = Assert.IsType<CodexAppServerModelReroutedNotification>(events[0]);
        Assert.Equal(("thread", "turn", "alpha", "beta"), (route.ThreadId, route.TurnId, route.FromModel, route.ToModel));
        Assert.Equal("trustedAccessForCyber", Assert.Single(
            Assert.IsType<CodexAppServerModelVerificationNotification>(events[1]).Verifications));
        var start = Assert.IsType<CodexAppServerModelSafetyBufferingUpdatedNotification>(events[2]);
        Assert.True(start.ShowBufferingUi);
        Assert.Equal("fallback", start.FasterModel);
        Assert.IsType<CodexAppServerModelSafetyBufferingUpdatedNotification>(Assert.Single(Observe(combined)));
        Assert.Empty(Observe("""{"safety_buffering":false,"metadata":{"type":"safety_buffering_released"}}"""));
        Assert.Empty(Observe("""{"safety_buffering":{"use_cases":[4],"reasons":[]}}"""));
        var update = Assert.IsType<CodexAppServerModelSafetyBufferingUpdatedNotification>(Assert.Single(
            Observe("""{"safety_buffering":{"use_cases":[],"reasons":[],"retry_model":null}}""")));
        Assert.Null(update.FasterModel);
        var end = Assert.IsType<CodexAppServerModelSafetyBufferingUpdatedNotification>(Assert.Single(
            Observe("""{"metadata":{"type":"safety_buffering_released"}}""")));
        Assert.False(end.ShowBufferingUi);
        Assert.Empty(end.UseCases);
        Assert.Null(end.FasterModel);
    }

    private const string Catalog = """
        {"models":[
          {"slug":"visible-later","display_name":"Later","visibility":"list","priority":5,"supported_in_api":true},
          {"slug":"hidden-first","display_name":"Hidden","visibility":"hide","priority":0,"supported_in_api":true},
          {"slug":"chat-only","display_name":"Chat only","visibility":"list","priority":1,"supported_in_api":false,
           "default_reasoning_level":"medium","supported_reasoning_levels":[{"effort":"medium","description":"Balanced"},{"effort":"future","description":"New"}],
           "input_modalities":["text"],"additional_speed_tiers":["fast"],"service_tiers":[{"id":"fast","name":"Fast","description":"Optional"}],
           "default_service_tier":"fast","multi_agent_version":"v2","model_specialty":"cyber",
           "available_access_programs":{"cyber":["standard","daybreak_blue","future"],"daybreak_availability":"enrollment_required"},
           "upgrade":{"model":"newer","migration_markdown":"Migration","retirement_at":"2030-01-01T00:00:00Z"},
           "availability_nux":{"message":"Notice"}}
        ]}
        """;

    private sealed class ProviderHost : ICodexModelProviderSettings
    {
        public string Default { get; set; } = "openai";
        public int Mutations { get; private set; }
        public CodexAppServerProviderSettingsPatch? LastPatch { get; private set; }
        public bool Editable { get; set; } = true;
        public bool RejectCommit { get; set; }
        public string? Url { get; set; }
        public bool BuiltinOnly { get; set; }

        public Task<CodexModelProviderSnapshot> ReadAsync(CancellationToken cancellationToken)
        {
            var providers = new List<CodexAppServerModelProviderSummary> { new("openai", "OpenAI", false, new("openai"), Url) };
            if (!BuiltinOnly)
            {
                providers.Add(new("amazon-bedrock", "Amazon Bedrock", Editable, new("bedrock")));
                providers.Add(new("amazon-bedrock-runtime", "Runtime", Editable, new("bedrock")));
                providers.Add(new("gcp", "Google Cloud Vertex AI", Editable, new("gcp")));
                providers.Add(new("proxy", "Proxy", Editable, new("customGateway", new("externallyConfigured")), "https://user:secret@example.test"));
            }
            return Task.FromResult(new CodexModelProviderSnapshot("v1", new(Editable, providers.ToArray(), Default),
                new(Default == "openai", Default != "amazon-bedrock-runtime")));
        }

        public Task<CodexAppServerConfigWriteResponse> SetDefaultAsync(string expectedRevision, string providerId,
            CancellationToken cancellationToken)
        {
            Assert.Equal("v1", expectedRevision);
            Mutations++;
            Default = providerId;
            return Task.FromResult(new CodexAppServerConfigWriteResponse("/fixture/config.toml", "ok", "v2"));
        }

        public Task<CodexAppServerModelProviderSummary> WriteAsync(string expectedRevision,
            CodexAppServerProviderSettingsPatch patch, CancellationToken cancellationToken)
        {
            Assert.Equal("v1", expectedRevision);
            Mutations++;
            if (RejectCommit) throw new IOException("Uncertain write.");
            LastPatch = patch;
            return Task.FromResult(patch switch
            {
                CodexAppServerBedrockPatch b => new CodexAppServerModelProviderSummary(b.ProviderId, "Bedrock", true, new("bedrock")),
                CodexAppServerGcpPatch => new CodexAppServerModelProviderSummary("gcp", "GCP", true, new("gcp")),
                _ => new CodexAppServerModelProviderSummary("proxy", "Proxy", true, new("customGateway", new("externallyConfigured"))),
            });
        }
    }

    [Theory]
    [InlineData("openai", true, true)]
    [InlineData("amazon-bedrock", false, true)]
    [InlineData("amazon-bedrock-runtime", false, false)]
    public async Task ProviderCapabilitiesFollowTheEffectiveHostSelection(string id, bool image, bool search)
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new ProviderHost();
        var rpc = new CodexModelProviderRpc(host);
        var write = await rpc.InvokeAsync("modelProvider/default/set", Json($$"""{"providerId":"{{id}}"}"""), ct);
        Assert.Equal("v2", write.GetProperty("version").GetString());
        var method = CodexAppServerMethods.ModelProviderCapabilitiesRead;
        var result = await rpc.InvokeAsync(method.Name, Json("{}"), ct);
        var capabilities = result.Deserialize(method.ResultType);
        Assert.NotNull(capabilities);
        Assert.Equal(image, capabilities.ImageGeneration);
        Assert.Equal(search, capabilities.WebSearch);
        Assert.Equal(1, host.Mutations);
        Assert.Throws<JsonException>(() => Json("""{"webSearch":false}""").Deserialize(method.ResultType));
    }

    [Fact]
    public async Task ProviderListPreservesUnlistedDefaultAndHidesSensitiveUrls()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new ProviderHost { BuiltinOnly = true, Default = "ollama", Url = "https://proxy.example.test/v1" };
        var rpc = new CodexModelProviderRpc(host);
        var result = await rpc.InvokeAsync("modelProvider/list", cancellationToken: ct);
        Assert.Equal("ollama", result.GetProperty("defaultProviderId").GetString());
        Assert.Equal(host.Url, Assert.Single(result.GetProperty("data").EnumerateArray()).GetProperty("baseUrl").GetString());
        host.BuiltinOnly = false;
        host.Url += "?token=secret";
        var list = await rpc.InvokeAsync("modelProvider/list", cancellationToken: ct);
        Assert.DoesNotContain("secret", list.GetRawText());
        var data = list.GetProperty("data");
        Assert.Equal(new[] { "amazon-bedrock", "amazon-bedrock-runtime", "gcp", "openai", "proxy" },
            data.EnumerateArray().Select(x => x.GetProperty("id").GetString()));
        Assert.All(data.EnumerateArray(), x => Assert.Equal(JsonValueKind.Null, x.GetProperty("baseUrl").ValueKind));
        Assert.Equal(JsonValueKind.Null, data[2].GetProperty("settings").GetProperty("credentialFile").ValueKind);
        Assert.Equal(0, host.Mutations);
    }

    [Fact]
    public async Task ProviderWritesPreserveOmissionsAndCannotChangeDefaultOrReplay()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new ProviderHost();
        var rpc = new CodexModelProviderRpc(host);
        const string method = "modelProvider/config/write";
        await rpc.InvokeAsync(method, Json("""{"settings":{"providerId":"amazon-bedrock","profile":null,"type":"bedrock"}}"""), ct);
        var aws = Assert.IsType<CodexAppServerBedrockPatch>(host.LastPatch);
        Assert.True(aws.Profile.IsSet);
        Assert.Null(aws.Profile.Value);
        Assert.False(aws.Region.IsSet);
        await rpc.InvokeAsync(method, Json("""{"settings":{"type":"gcp","providerId":"gcp","location":"global"}}"""), ct);
        var gcp = Assert.IsType<CodexAppServerGcpPatch>(host.LastPatch);
        Assert.Equal("global", gcp.Location.Value);
        Assert.False(gcp.CredentialFile.IsSet);
        var edit = Json("""{"settings":{"type":"customGateway","providerId":"proxy","name":"Renamed"}}""");
        await rpc.InvokeAsync(method, edit, ct);
        Assert.False(Assert.IsType<CodexAppServerGatewayPatch>(host.LastPatch).EnvKey.IsSet);
        host.Editable = false;
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => rpc.InvokeAsync(method, edit, ct));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => rpc.InvokeAsync("modelProvider/default/set",
            Json("""{"providerId":"gcp"}"""), ct));
        host.Editable = true;
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => rpc.InvokeAsync(method,
            Json("""{"settings":{"type":"customGateway","providerId":"openai","name":"Renamed"}}"""), ct));
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => rpc.InvokeAsync(method,
            Json("""{"settings":{"type":"customGateway","type":"bedrock","providerId":"amazon-bedrock"}}"""), ct));
        host.RejectCommit = true;
        await Assert.ThrowsAsync<IOException>(() => rpc.InvokeAsync(method, edit, ct));
        Assert.Equal(4, host.Mutations);
        Assert.Equal("openai", host.Default);
    }

    [Fact]
    public async Task ExplicitModelSelectionDistinguishesRequestedDefaultAndConfirmedValues()
    {
        var source = CodexModelCatalogSource.ForStatic("openai", CodexProviderAuthMode.ChatGptSubscription, "0.180.0", Json(Catalog));
        var catalog = await source.ReadAsync(TestContext.Current.CancellationToken);
        var choice = CodexModelProviderRpc.Select(catalog, "chat-only", inputModality: "text");
        Assert.Null(choice.RequestedEffort);
        Assert.Equal("medium", choice.EffectiveEffort);
        Assert.Null(choice.ConfirmedModel);
        Assert.Equal("future", CodexModelProviderRpc.Select(catalog, "chat-only", "future").EffectiveEffort);
        Assert.Throws<CodexThreadRpcException>(() => CodexModelProviderRpc.Select(catalog, "chat-only", "low"));
        Assert.Throws<CodexThreadRpcException>(() => CodexModelProviderRpc.Select(catalog, "chat-only", inputModality: "image"));
        Assert.Throws<CodexThreadRpcException>(() => CodexModelProviderRpc.Select(catalog, "chat-only", requireApiSupport: true));
        Assert.Throws<CodexThreadRpcException>(() => CodexModelProviderRpc.Select(catalog, "unknown"));
    }

    private sealed class DiscoveryHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }

    private static CodexModelDiscoverySelection Selection(CodexModelDiscoveryMode mode) =>
        new(new("owner", "epoch", "account", "user", "grants", "route", "private@example.test", "plan"), mode);

    [Theory]
    [InlineData(CodexProviderAuthMode.OpenAiApiKey, "https://api.openai.com/v1/")]
    [InlineData(CodexProviderAuthMode.CustomCredential, "https://catalog.example.test/custom/")]
    public async Task ExplicitDiscoveryRollbackAndRestartGateNetworkAndScopedDisk(CodexProviderAuthMode auth, string url)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var selection = Selection(CodexModelDiscoveryMode.Disabled);
            var credentials = 0;
            var requests = 0;
            var route = new CodexProviderRoute("explicit", auth, new Uri(url));
            CodexProviderModelDiscovery Create() => new(route, CodexProviderNetworkPolicy.Restricted([route.BaseUri.Host], ct),
                "0.180.0", new(directory.FullName), Json(Catalog), _ => Task.FromResult(selection),
                (selected, scope, _) =>
                {
                    Assert.Equal(route, selected);
                    Assert.Equal(selection.Scope, scope);
                    credentials++;
                    return Task.FromResult("synthetic-key");
                },
                new DiscoveryHandler(request =>
                {
                    requests++;
                    Assert.Equal(HttpMethod.Get, request.Method);
                    Assert.Equal(url + "models?client_version=0.180.0", request.RequestUri?.AbsoluteUri);
                    Assert.Equal("Bearer synthetic-key", request.Headers.Authorization?.ToString());
                    if (requests == 2)
                    {
                        Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                        return new HttpResponseMessage(System.Net.HttpStatusCode.NotModified);
                    }
                    var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"models":[{"slug":"dynamic","visibility":"list","supported_in_api":true,"future":42}]}"""),
                    };
                    response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
                    return response;
                }));
            using (var first = Create())
            {
                var rpc = new CodexModelCatalogRpc([first.Source], route.Id);
                await Assert.ThrowsAsync<CodexProviderRouteException>(() => rpc.InvokeAsync("model/list", cancellationToken: ct));
                var parameters = Json("""{"modelProvider":"explicit"}""");
                var bundled = await rpc.InvokeAsync("model/list", parameters, ct);
                Assert.Equal("visible-later", Assert.Single(bundled.GetProperty("data").EnumerateArray()).GetProperty("id").GetString());
                Assert.Equal(0, credentials);
                selection = Selection(CodexModelDiscoveryMode.Online);
                var live = await rpc.InvokeAsync("model/list", parameters, ct);
                Assert.Equal("dynamic", Assert.Single(live.GetProperty("data").EnumerateArray()).GetProperty("id").GetString());
                selection = Selection(CodexModelDiscoveryMode.Disabled);
                Assert.Null((await first.Source.ReadAsync(ct)).Find("dynamic"));
                Assert.Equal(1, requests);
            }
            using var reopened = Create();
            Assert.Null((await reopened.Source.ReadAsync(ct)).Find("dynamic"));
            foreach (var mode in new[] { CodexModelDiscoveryMode.Offline, CodexModelDiscoveryMode.OnlineIfUncached })
            {
                selection = Selection(mode);
                var snapshot = await reopened.Source.ReadAsync(ct);
                Assert.Equal(42, Assert.Single(snapshot.Models).Raw.GetProperty("future").GetInt32());
                Assert.Equal(1, requests);
            }
            selection = Selection(CodexModelDiscoveryMode.Online);
            Assert.NotNull((await reopened.Source.ReadAsync(ct)).Find("dynamic"));
            Assert.Equal(2, requests);
            selection = new(selection.Scope with { EntitlementRevision = "other" }, CodexModelDiscoveryMode.Offline);
            Assert.Null((await reopened.Source.ReadAsync(ct)).Find("dynamic"));
            Assert.Equal(2, credentials);
            var stored = await File.ReadAllTextAsync(Assert.Single(directory.GetFiles("*.json")).FullName, ct);
            Assert.DoesNotContain("synthetic-key", stored);
            Assert.DoesNotContain("private@example.test", stored);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task DiscoveryRejectsChangedSelectionBeforePublishingAndNeverFallsBackOnHttpFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var selection = Selection(CodexModelDiscoveryMode.Online);
            var route = new CodexProviderRoute("custom", CodexProviderAuthMode.CustomCredential, new Uri("https://catalog.example.test/"));
            var calls = 0;
            using var source = new CodexProviderModelDiscovery(route, CodexProviderNetworkPolicy.Restricted([route.BaseUri.Host], ct),
                "0.180.0", new(directory.FullName), Json(Catalog), _ => Task.FromResult(selection),
                (_, _, _) => Task.FromResult("synthetic-key"), new DiscoveryHandler(_ =>
                {
                    if (++calls == 1)
                    {
                        selection = selection with { Scope = selection.Scope with { SelectionEpoch = "switched" } };
                        return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(Catalog) };
                    }
                    return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { Content = new StringContent("private-body") };
                }));
            await Assert.ThrowsAsync<CodexProtocolException>(() => source.Source.ReadAsync(ct));
            Assert.Empty(directory.GetFiles("*.json"));
            var exception = await Assert.ThrowsAsync<CodexProtocolException>(() => source.Source.ReadAsync(ct));
            Assert.DoesNotContain("private-body", exception.Message);
            Assert.Equal(2, calls);
            Assert.Empty(directory.GetFiles("*.json"));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task ProviderCatalogPreservesDisplayOrderWhilePrioritySelectsDefaultBeforePagination()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = CodexModelCatalogSource.ForStatic("openai", CodexProviderAuthMode.ChatGptSubscription,
            "0.172.0", Json(Catalog));
        var snapshot = await fixture.ReadAsync(ct);
        var source = new CodexModelCatalogSource("openai", CodexProviderAuthMode.ChatGptSubscription,
            _ => Task.FromResult(snapshot), CodexModelCatalogOrigin.Provider);
        var host = new CodexModelCatalogRpc([source], "openai");

        var first = await host.InvokeAsync("model/list", Json("""{"limit":1}"""), ct);
        var earlier = Assert.Single(first.GetProperty("data").EnumerateArray());
        Assert.Equal("visible-later", earlier.GetProperty("id").GetString());
        Assert.False(earlier.GetProperty("isDefault").GetBoolean());
        Assert.Equal("1", first.GetProperty("nextCursor").GetString());

        var second = await host.InvokeAsync("model/list", Json("""{"cursor":"1","limit":1}"""), ct);
        var recommended = Assert.Single(second.GetProperty("data").EnumerateArray());
        Assert.Equal("chat-only", recommended.GetProperty("id").GetString());
        Assert.True(recommended.GetProperty("isDefault").GetBoolean());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);

        var all = await host.InvokeAsync("model/list", Json("""{"includeHidden":true}"""), ct);
        var rows = all.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal(new[] { "visible-later", "hidden-first", "chat-only" },
            rows.Select(row => row.GetProperty("id").GetString()));
        Assert.True(rows[1].GetProperty("hidden").GetBoolean());
        Assert.True(rows[2].GetProperty("isDefault").GetBoolean());
    }

    [Fact]
    public async Task StaticCatalogProjectsRustWireShapeAndPriorityDefaultBeforePagination()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = CodexModelCatalogSource.ForStatic("openai", CodexProviderAuthMode.ChatGptSubscription, "0.172.0",
            Json(Catalog), CodexModelCatalogOrigin.Bundled);
        var host = new CodexModelCatalogRpc([source], "openai");
        var first = await host.InvokeAsync("model/list", Json("""{"limit":1}"""), ct);
        var chat = Assert.Single(first.GetProperty("data").EnumerateArray());
        Assert.Equal("chat-only", chat.GetProperty("id").GetString());
        Assert.True(chat.GetProperty("isDefault").GetBoolean());
        Assert.False(chat.GetProperty("hidden").GetBoolean());
        Assert.False(chat.GetProperty("supportsPersonality").GetBoolean());
        Assert.Equal("future", chat.GetProperty("supportedReasoningEfforts")[1].GetProperty("reasoningEffort").GetString());
        Assert.Equal("medium", chat.GetProperty("defaultReasoningEffort").GetString());
        Assert.Equal("fast", chat.GetProperty("serviceTiers")[0].GetProperty("id").GetString());
        Assert.Equal("daybreakBlue", chat.GetProperty("availableAccessPrograms").GetProperty("cyber")[1].GetString());
        Assert.Equal(2, chat.GetProperty("availableAccessPrograms").GetProperty("cyber").GetArrayLength());
        Assert.Equal("enrollmentRequired", chat.GetProperty("availableAccessPrograms").GetProperty("daybreakAvailability").GetString());
        Assert.Equal(1893456000L, chat.GetProperty("upgradeInfo").GetProperty("retirementAt").GetInt64());
        Assert.Equal("1", first.GetProperty("nextCursor").GetString());
        var second = await host.InvokeAsync("model/list", Json("""{"cursor":"1","limit":1}"""), ct);
        Assert.Equal("visible-later", second.GetProperty("data")[0].GetProperty("id").GetString());
        Assert.False(second.GetProperty("data")[0].GetProperty("isDefault").GetBoolean());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);
        var all = await host.InvokeAsync("model/list", Json("""{"includeHidden":true}"""), ct);
        Assert.Equal("hidden-first", all.GetProperty("data")[0].GetProperty("id").GetString());
        Assert.True(all.GetProperty("data")[0].GetProperty("hidden").GetBoolean());
        Assert.True(all.GetProperty("data")[1].GetProperty("isDefault").GetBoolean());
        var original = await source.ReadAsync(ct);
        Assert.Null(original.Find("visible-later")!.InputModalities);
        Assert.Equal(CodexModelCatalogOrigin.Bundled, source.Origin);
    }

    [Fact]
    public async Task ExplicitProviderSelectionFiltersApiModelsAndDoesNotChangeDefault()
    {
        var ct = TestContext.Current.CancellationToken;
        var chat = CodexModelCatalogSource.ForStatic("openai", CodexProviderAuthMode.ChatGptSubscription, "v", Json(Catalog));
        var api = CodexModelCatalogSource.ForStatic("api", CodexProviderAuthMode.OpenAiApiKey, "v", Json(Catalog));
        var host = new CodexModelCatalogRpc([chat, api], "openai");
        var alternate = await host.InvokeAsync("model/list", Json("""{"modelProvider":"api","includeHidden":true}"""), ct);
        var entries = alternate.GetProperty("data");
        Assert.Equal(2, entries.GetArrayLength());
        Assert.Equal("visible-later", entries[1].GetProperty("id").GetString());
        Assert.True(entries[1].GetProperty("isDefault").GetBoolean());
        var current = await host.InvokeAsync("model/list", cancellationToken: ct);
        Assert.Equal("chat-only", current.GetProperty("data")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task DynamicPaidProviderIsNeverSelectedImplicitlyAndFailureDoesNotFallback()
    {
        var calls = 0;
        var api = new CodexModelCatalogSource("api", CodexProviderAuthMode.OpenAiApiKey, _ =>
        {
            calls++;
            throw new CodexProtocolException("Unavailable provider.");
        });
        var chat = CodexModelCatalogSource.ForStatic("openai", CodexProviderAuthMode.ChatGptSubscription, "v", Json(Catalog));
        var host = new CodexModelCatalogRpc([api, chat], "api");
        var ct = TestContext.Current.CancellationToken;
        var implicitError = await Assert.ThrowsAsync<CodexProviderRouteException>(() => host.InvokeAsync("model/list", cancellationToken: ct));
        Assert.Equal(CodexProviderRouteFailure.ExplicitPaidProviderRequired, implicitError.Failure);
        await Assert.ThrowsAsync<CodexProtocolException>(() => host.InvokeAsync("model/list", Json("""{"modelProvider":"api"}"""), ct));
        Assert.Equal(1, calls);
        var missing = await Assert.ThrowsAsync<CodexProviderRouteException>(() => host.InvokeAsync("model/list", Json("""{"modelProvider":"missing"}"""), ct));
        Assert.Equal(CodexProviderRouteFailure.UnknownProvider, missing.Failure);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("{\"cursor\":\"-1\"}")]
    [InlineData("{\"cursor\":\"999\"}")]
    [InlineData("{\"limit\":-1}")]
    [InlineData("{\"includeHidden\":\"false\"}")]
    [InlineData("{\"limit\":1,\"limit\":2}")]
    public async Task RejectsInvalidParameters(string json)
    {
        var source = CodexModelCatalogSource.ForStatic("openai", CodexProviderAuthMode.ChatGptSubscription, "v", Json(Catalog));
        var host = new CodexModelCatalogRpc([source], "openai");
        await Assert.ThrowsAsync<CodexThreadRpcException>(() => host.InvokeAsync("model/list", Json(json), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProviderMismatchIsRejected()
    {
        var source = new CodexModelCatalogSource("openai", CodexProviderAuthMode.ChatGptSubscription,
            _ => Task.FromResult(new CodexModelCatalogSnapshot("different", "v", DateTimeOffset.UtcNow, null, [])));
        var host = new CodexModelCatalogRpc([source], "openai");
        await Assert.ThrowsAsync<CodexProtocolException>(() => host.InvokeAsync("model/list", cancellationToken: TestContext.Current.CancellationToken));
    }

    private static JsonElement Json(string text) { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
}
