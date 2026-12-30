using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex.Tests;

/// <summary>
/// Pins the hand-maintained App Server models to the newest schema snapshot. A drift pull request that
/// renames or removes a member they declare, or makes a new parameter required, fails here.
/// </summary>
public sealed class AppServerModelSchemaTests
{
    public static TheoryData<string, string, bool> Models => new()
    {
        // Model type, schema definition, whether it is sent (all required members must then be declared).
        { nameof(CodexAppServerModelReroutedNotification), "ModelReroutedNotification", false },
        { nameof(CodexAppServerModelVerificationNotification), "ModelVerificationNotification", false },
        { nameof(CodexAppServerModelSafetyBufferingUpdatedNotification), "ModelSafetyBufferingUpdatedNotification", false },
        { nameof(CodexAppServerGetAccountParams), "GetAccountParams", true },
        { nameof(CodexAppServerGetAccountResponse), "GetAccountResponse", false },
        { nameof(CodexAppServerGetAccountRateLimitsParams), "GetAccountRateLimitsParams", true },
        { nameof(CodexAppServerGetAccountRateLimitsResponse), "GetAccountRateLimitsResponse", false },
        { nameof(CodexAppServerGetAccountTokenUsageParams), "GetAccountTokenUsageParams", true },
        { nameof(CodexAppServerGetAccountTokenUsageResponse), "GetAccountTokenUsageResponse", false },
        { nameof(CodexAppServerAccountUpdatedNotification), "AccountUpdatedNotification", false },
        { nameof(CodexAppServerAccountRateLimitsUpdatedNotification), "AccountRateLimitsUpdatedNotification", false },
        { nameof(CodexAppServerModelProviderCapabilitiesReadParams), "ModelProviderCapabilitiesReadParams", true },
        { nameof(CodexAppServerModelProviderCapabilitiesReadResponse), "ModelProviderCapabilitiesReadResponse", false },
        { nameof(CodexAppServerModelProviderListParams), "ModelProviderListParams", true },
        { nameof(CodexAppServerModelProviderListResponse), "ModelProviderListResponse", false },
        { nameof(CodexAppServerModelProviderSummary), "ModelProviderSummary", false },
        { nameof(CodexAppServerModelProviderConfigWriteParams), "ModelProviderConfigWriteParams", true },
        { nameof(CodexAppServerModelProviderConfigWriteResponse), "ModelProviderConfigWriteResponse", false },
        { nameof(CodexAppServerModelProviderDefaultSetParams), "ModelProviderDefaultSetParams", true },
        { nameof(CodexAppServerConfigWriteResponse), "ConfigWriteResponse", false },
        { nameof(CodexAppServerAccountSecuritySetupAction), "AccountSecuritySetupAction", false },
        { nameof(CodexAppServerAccountSecuritySetupNotice), "AccountSecuritySetupNotice", false },
        { nameof(CodexAppServerGetAccountSecuritySetupResponse), "GetAccountSecuritySetupResponse", false },
        { nameof(CodexAppServerFeedbackSaveParams), "FeedbackSaveParams", true },
        { nameof(CodexAppServerFeedbackSaveResponse), "FeedbackSaveResponse", false },
        { nameof(CodexAppServerThreadAttachmentOwnerListParams), "ThreadAttachmentOwnerListParams", true },
        { nameof(CodexAppServerThreadAttachmentOwnerListResponse), "ThreadAttachmentOwnerListResponse", false },
        { nameof(CodexAppServerThreadAttachmentOwner), "ThreadAttachmentOwner", false },
        { nameof(CodexAppServerThreadReadState), "ThreadReadState", false },
        { nameof(CodexAppServerThreadReadStateChangedNotification), "ThreadReadStateChangedNotification", false },
        { nameof(CodexAppServerThreadPredictionUpdatedNotification), "ThreadPredictionUpdatedNotification", false },
        { nameof(CodexAppServerThreadSectionChangedNotification), "ThreadSectionChangedNotification", false },
        { nameof(CodexAppServerThreadSampleTextDeltaNotification), "ThreadSampleTextDeltaNotification", false },
        { nameof(CodexAppServerThreadSearchPartialNotification), "ThreadSearchPartialNotification", false },
        { nameof(CodexAppServerThreadSearchResult), "ThreadSearchResult", false },
        { nameof(CodexAppServerThreadStartParams), "ThreadStartParams", true },
        { nameof(CodexAppServerThreadStartResponse), "ThreadStartResponse", false },
        { nameof(CodexAppServerTurnStartParams), "TurnStartParams", true },
        { nameof(CodexAppServerTurnToolOutput), "TurnToolOutput", true },
        { nameof(CodexAppServerTurnStartResponse), "TurnStartResponse", false },
        { nameof(CodexAppServerTurnInterruptParams), "TurnInterruptParams", true },
        { nameof(CodexAppServerEmpty), "TurnInterruptResponse", false },
        { "CodexAppServerThread", "Thread", false },
        { "CodexAppServerTurn", "Turn", false },
        { "CodexAppServerTurnError", "TurnError", false },
        { nameof(CodexAppServerTurnNotification), "TurnStartedNotification", false },
        { nameof(CodexAppServerTurnNotification), "TurnCompletedNotification", false },
        { nameof(CodexAppServerAgentMessageDelta), "AgentMessageDeltaNotification", false },
        { nameof(CodexAppServerErrorNotification), "ErrorNotification", false },
        { nameof(CodexAppServerThreadIdParams), "ThreadArchiveParams", true },
        { nameof(CodexAppServerThreadIdParams), "ThreadUnarchiveParams", true },
        { nameof(CodexAppServerThreadUnarchiveResponse), "ThreadUnarchiveResponse", false },
        { nameof(CodexAppServerThreadSetNameParams), "ThreadSetNameParams", true },
        { nameof(CodexAppServerEmpty), "ThreadArchiveResponse", false },
        { nameof(CodexAppServerEmpty), "ThreadSetNameResponse", false },
        { nameof(CodexAppServerThreadNotification), "ThreadArchivedNotification", false },
        { nameof(CodexAppServerThreadNotification), "ThreadUnarchivedNotification", false },
        { nameof(CodexAppServerThreadNotification), "ThreadClosedNotification", false },
        { nameof(CodexAppServerThreadNameNotification), "ThreadNameUpdatedNotification", false },
    };

    [Theory]
    [MemberData(nameof(Models))]
    public void DeclaredMembersExistInTheNewestSchema(string model, string definition, bool sent)
    {
        var info = TypeInfo(model);
        using var schema = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "specs", CodexAppServerProtocol.Version, "codex_app_server_protocol.schemas.json")));
        var type = schema.RootElement.GetProperty("definitions").GetProperty("v2").GetProperty(definition);
        var properties = type.TryGetProperty("properties", out var p) ? p.EnumerateObject().Select(x => x.Name).ToHashSet() : [];
        var required = type.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet() : [];
        // [JsonIgnore] members stay in the metadata without accessors; they are not on the wire.
        var declared = info.Properties.Where(x => !x.IsExtensionData && (x.Get is not null || x.Set is not null)).ToList();

        foreach (var member in declared)
            Assert.True(properties.Contains(member.Name), $"{model}.{member.Name} is not in {definition} of App Server {CodexAppServerProtocol.Version}.");
        if (sent)
        {
            foreach (var name in required)
                Assert.True(declared.Any(x => x.Name == name), $"{definition} requires {name}, which {model} does not declare.");
        }
        else
        {
            // A non-nullable member the server may omit would silently read as null.
            foreach (var member in declared.Where(x => !x.IsGetNullable))
                Assert.True(required.Contains(member.Name), $"{model}.{member.Name} is non-nullable but optional in {definition}.");
        }
        Assert.True(info.Properties.Count(x => x.IsExtensionData) == 1, $"{model} must keep undeclared members.");
    }

    [Fact]
    public void StandaloneOutputPreservesAudioAndExplicitRetention()
    {
        using var body = JsonDocument.Parse("""[{"type":"input_audio","audio_url":"data:audio/wav;base64,AQID"}]""");
        var output = new CodexAppServerTurnToolOutput("play", body.RootElement, "media", false);
        var request = CodexAppServerTurnStartParams.CreateWithToolOutput("thread", output) with
        {
            ServiceTierForTurn = "default", TurnTrigger = "agent"
        };
        var type = CodexAppServerMethods.TurnStart.ParamsType;
        var sent = JsonSerializer.SerializeToElement(request, type);
        Assert.Equal(0, sent.GetProperty("input").GetArrayLength());
        Assert.Equal("default", sent.GetProperty("serviceTierForTurn").GetString());
        Assert.False(sent.TryGetProperty("serviceTier", out _));
        Assert.Equal("agent", sent.GetProperty("turnTrigger").GetString());
        var tool = sent.GetProperty("toolOutput");
        Assert.Equal("media", tool.GetProperty("namespace").GetString());
        Assert.False(tool.GetProperty("retain").GetBoolean());
        Assert.True(JsonElement.DeepEquals(body.RootElement, tool.GetProperty("output")));
        var text = new CodexAppServerTurnToolOutput("read", tool.GetProperty("name"));
        var simple = JsonSerializer.SerializeToElement(CodexAppServerTurnStartParams.CreateWithToolOutput("t", text), type);
        Assert.False(simple.GetProperty("toolOutput").TryGetProperty("retain", out _));
        Assert.Throws<ArgumentException>(() => CodexAppServerTurnStartParams.CreateWithToolOutput("t", text with { Output = tool }));
    }

    [Fact]
    public void DelegatedTurnsKeepRootParentAndClientIdentifiersDistinct()
    {
        var method = CodexAppServerMethods.TurnStart;
        var request = CodexAppServerTurnStartParams.Create("thread", [new CodexTextInput("task")]);
        Assert.False(JsonSerializer.SerializeToElement(request, method.ParamsType).TryGetProperty("parentTurnId", out _));
        var delegated = request with { RootTurnId = "root", ParentTurnId = "parent" };
        var sent = JsonSerializer.SerializeToElement(delegated, method.ParamsType);
        Assert.Equal("root", sent.GetProperty("rootTurnId").GetString());
        Assert.Equal("parent", sent.GetProperty("parentTurnId").GetString());
        const string reply = """{"turn":{"id":"child","status":"completed","items":[],"rootTurnId":"root","clientTurnId":"client"}}""";
        var result = JsonSerializer.Deserialize(reply, method.ResultType);
        Assert.NotNull(result);
        Assert.Equal("child", result.Turn.Id);
        Assert.Equal("root", result.Turn.RootTurnId);
        Assert.Equal("client", result.Turn.ClientTurnId);
    }

    [Fact]
    public void RequiredValuesCannotDisappearFromNotifications()
    {
        var method = CodexAppServerNotifications.ThreadSectionChanged;
        using var missing = JsonDocument.Parse("""{"threadId":"t"}""");
        Assert.Throws<JsonException>(() => method.TryRead(new(method.Method, missing.RootElement), out _));
        Assert.Throws<ArgumentException>(() => new CodexAppServerBedrockPatch("other"));
    }

    [Fact]
    public void ProviderSettingsPreserveOmissionAndExplicitClears()
    {
        var method = CodexAppServerMethods.ModelProviderConfigWrite;
        var request = new CodexAppServerModelProviderConfigWriteParams(
            new CodexAppServerGatewayPatch("custom") { EnvKey = new(null) });
        var json = JsonSerializer.SerializeToElement(request, method.ParamsType);
        var settings = json.GetProperty("settings");
        Assert.Equal("customGateway", settings.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("envKey").ValueKind);
        Assert.False(settings.TryGetProperty("baseUrl", out _));
        var parsed = Assert.IsType<CodexAppServerGatewayPatch>(json.Deserialize(method.ParamsType)?.Settings);
        Assert.True(parsed.EnvKey.IsSet);
        Assert.False(parsed.BaseUrl.IsSet);
        var gcp = new CodexAppServerModelProviderConfigWriteParams(new CodexAppServerGcpPatch { Location = new("us") });
        var value = JsonSerializer.SerializeToElement(gcp, method.ParamsType).GetProperty("settings");
        Assert.Equal("gcp", value.GetProperty("providerId").GetString());
        Assert.Equal("us", value.GetProperty("location").GetString());
    }

    [Fact]
    public void EmptyProviderListAndNullSecuritySetupAreDistinct()
    {
        Assert.Equal("{}", JsonSerializer.Serialize(new CodexAppServerModelProviderListParams(),
            CodexAppServerMethods.ModelProviderList.ParamsType));
        Assert.Equal("null", JsonSerializer.Serialize(new CodexAppServerNoParams(),
            CodexAppServerMethods.GetAccountSecuritySetup.ParamsType));
    }

    [Fact]
    public void NotificationIdsAndNullableSectionMembershipSurviveRoundTrip()
    {
        var delta = CodexAppServerNotifications.ThreadSampleTextDelta;
        using var frame = JsonDocument.Parse("""{"requestId":9007199254740993,"delta":"a","extra":true}""");
        Assert.True(delta.TryRead(new("thread/sample/textDelta", frame.RootElement), out var sample));
        Assert.Equal(9007199254740993L, sample.RequestId.GetInt64());
        Assert.True(sample.AdditionalProperties?["extra"].GetBoolean());
        var section = CodexAppServerNotifications.ThreadSectionChanged;
        var value = JsonSerializer.SerializeToElement(new CodexAppServerThreadSectionChangedNotification("t", null),
            section.PayloadType);
        Assert.Equal(JsonValueKind.Null, value.GetProperty("sectionId").ValueKind);
        Assert.False(delta.TryRead(new(section.Method, value), out _));
    }

    private static JsonTypeInfo TypeInfo(string model) =>
        CodexAppServerJson.Default.GetTypeInfo(typeof(CodexAppServerJson).Assembly.GetType("tryAGI.Codex." + model)
            ?? throw new InvalidOperationException(model)) ?? throw new InvalidOperationException(model);
}
