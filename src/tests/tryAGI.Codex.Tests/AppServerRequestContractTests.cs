using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex.Tests;

public sealed class AppServerRequestContractTests
{
    [Fact]
    public void EveryServerRequestBindsItsPinnedParametersAndResult()
    {
        using var schema = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "specs", CodexAppServerProtocol.Version, "codex_app_server_protocol.schemas.json")));
        var definitions = schema.RootElement.GetProperty("definitions");
        var inventory = definitions.GetProperty("ServerRequest").GetProperty("oneOf").EnumerateArray()
            .Select(r => r.GetProperty("properties"))
            .ToDictionary(p => p.GetProperty("method").GetProperty("enum")[0].GetString() ?? "",
                p => p.GetProperty("params").GetProperty("$ref").GetString());
        Check(CodexAppServerRequests.CommandExecutionRequestApproval);
        Check(CodexAppServerRequests.FileChangeRequestApproval);
        Check(CodexAppServerRequests.ToolRequestUserInput);
        Check(CodexAppServerRequests.McpServerElicitationRequest);
        Check(CodexAppServerRequests.PermissionsRequestApproval);
        Check(CodexAppServerRequests.DynamicToolCall);
        Check(CodexAppServerRequests.ChatgptAuthTokensRefresh);
        Check(CodexAppServerRequests.AttestationGenerate);
        Check(CodexAppServerRequests.ApplyPatchApproval);
        Check(CodexAppServerRequests.ExecCommandApproval);

        Assert.Empty(inventory);

        void Check<T, TResult>(CodexAppServerCallback<T, TResult> callback)
            where T : CodexAppServerPayload where TResult : CodexAppServerPayload
        {
            Assert.True(inventory.Remove(callback.Method, out var reference), callback.Method);
            var name = typeof(T).Name["CodexAppServer".Length..];
            Assert.Equal("#/definitions/" + name, reference);
            Assert.Equal("CodexAppServer" + name[..^"Params".Length] + "Response", typeof(TResult).Name);
            Assert.False(callback.TryRead(new(default, callback.Method + "/other", null), out _));
            Assert.Throws<JsonException>(() => callback.TryRead(new(default, callback.Method, null), out _));
            Fields(callback.ParamsType);
            Fields(callback.ResultType);
        }

        void Fields(JsonTypeInfo metadata)
        {
            var definition = definitions.GetProperty(metadata.Type.Name["CodexAppServer".Length..]);
            Assert.Single(metadata.Properties, p => p.IsExtensionData);
            if (definition.TryGetProperty("properties", out var properties))
                foreach (var member in properties.EnumerateObject())
                    Assert.Contains(metadata.Properties, p => p.Name == member.Name);
            if (definition.TryGetProperty("required", out var required))
                foreach (var field in required.EnumerateArray())
                    Assert.Contains(metadata.Properties, p => p.Name == field.GetString() && p.IsRequired);
        }
    }

    [Theory]
    [InlineData("12")]
    [InlineData("\"12\"")]
    public void DynamicCallRetainsCorrelationAndUnknownFields(string id)
    {
        var callback = CodexAppServerRequests.DynamicToolCall;
        using var source = JsonDocument.Parse("""
            {"threadId":"t","turnId":"u","callId":"c","tool":"lookup","namespace":"fixture",
             "arguments":{"key":"private-value"},"supportedResultFormat":"structuredContent","future":true}
            """);
        using var identity = JsonDocument.Parse(id);
        var request = new CodexAppServerRequest(identity.RootElement, callback.Method, source.RootElement);
        Assert.True(callback.TryRead(request, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(id, request.Id.GetRawText());
        Assert.Equal("c", parsed.CallId);
        Assert.Equal("private-value", parsed.Arguments.GetProperty("key").GetString());
        Assert.DoesNotContain("private-value", parsed.ToString());
        Assert.True(JsonElement.DeepEquals(source.RootElement, JsonSerializer.SerializeToElement(parsed, callback.ParamsType)));
    }

    [Theory]
    [InlineData("""{"success":true,"structuredContent":null}""")]
    [InlineData("""{"success":true,"structuredContent":{"result":42}}""")]
    [InlineData("""{"success":true,"contentItems":[{"type":"inputText","text":"done"}]}""")]
    [InlineData("""{"success":false,"errorMessage":"unavailable"}""")]
    public void ExplicitToolResultKeepsExactlyOneVariant(string json)
    {
        var callback = CodexAppServerRequests.DynamicToolCall;
        using var original = JsonDocument.Parse(json);
        var result = original.RootElement.Deserialize(callback.ResultType);
        Assert.NotNull(result);
        Assert.True(JsonElement.DeepEquals(original.RootElement, callback.WriteResult(result)));
    }

    [Theory]
    [InlineData("""{"success":true}""")]
    [InlineData("""{"success":true,"errorMessage":"failure"}""")]
    [InlineData("""{"success":false,"contentItems":[],"structuredContent":null}""")]
    public void AmbiguousToolResultsAreRejected(string json)
    {
        var callback = CodexAppServerRequests.DynamicToolCall;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, callback.ResultType));
        Assert.Throws<JsonException>(() => callback.WriteResult(new(true, ErrorMessage: "failure")));
    }

    [Theory]
    [InlineData("""{"mode":"form","message":"ask","requestedSchema":{"type":"object"}}""")]
    [InlineData("""{"mode":"url","message":"ask","url":"https://example.invalid","elicitationId":"e"}""")]
    [InlineData("""{"mode":"openai/userVerification","challenge":"private","title":"ask","description":"verify"}""")]
    public void ElicitationKeepsHostMetadataWithoutImplyingConsent(string fields)
    {
        var callback = CodexAppServerRequests.McpServerElicitationRequest;
        using var source = JsonDocument.Parse("""{"serverName":"fixture","threadId":"t","_meta":{"n":5},""" + fields[1..]);
        Assert.True(callback.TryRead(new(default, callback.Method, source.RootElement), out var parsed));
        Assert.NotNull(parsed);
        Assert.DoesNotContain("private", parsed.ToString());
        Assert.True(JsonElement.DeepEquals(source.RootElement, JsonSerializer.SerializeToElement(parsed, callback.ParamsType)));
        var result = callback.WriteResult(new("decline"));
        Assert.Equal("decline", result.GetProperty("action").GetString());
        Assert.False(result.TryGetProperty("content", out _));
    }

    [Fact]
    public void AuthorizationAndAttestationResultsAreRedacted()
    {
        var refresh = new CodexAppServerChatgptAuthTokensRefreshResponse("private-token", "private-account");
        var proof = new CodexAppServerAttestationGenerateResponse("private-proof");
        Assert.DoesNotContain("private", refresh.ToString());
        Assert.DoesNotContain("private", proof.ToString());
        var wire = CodexAppServerRequests.ChatgptAuthTokensRefresh.WriteResult(refresh);
        Assert.Equal("private-token", wire.GetProperty("accessToken").GetString());
        Assert.Equal("private-account", wire.GetProperty("chatgptAccountId").GetString());
        Assert.Equal("private-proof", CodexAppServerRequests.AttestationGenerate.WriteResult(proof).GetProperty("token").GetString());
    }
}
