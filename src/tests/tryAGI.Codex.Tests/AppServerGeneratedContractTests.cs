using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex.Tests;

public sealed class AppServerGeneratedContractTests
{
    [Fact]
    public void DescriptorNamesMatchEveryCatalogEntryExactlyOnce()
    {
        Check(typeof(CodexAppServerMethods), typeof(CodexAppServerMethod<,>), "Name", CodexAppServerProtocol.ClientRequests);
        Check(typeof(CodexAppServerNotifications), typeof(CodexAppServerNotificationType<>), "Method", CodexAppServerProtocol.ServerNotifications);
        Check(typeof(CodexAppServerRequests), typeof(CodexAppServerCallback<,>), "Method", CodexAppServerProtocol.ServerRequests);

        static void Check(Type holder, Type descriptor, string field, IReadOnlyList<string> expected)
        {
            var names = holder.GetProperties()
                .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == descriptor)
                .Select(p => Assert.IsType<string>(p.PropertyType.GetProperty(field)?.GetValue(p.GetValue(null))));
            Assert.Equal(expected.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void GeneratedMetadataPreservesFieldsAndRequiredMembers()
    {
        using var schema = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "specs", CodexAppServerProtocol.Version, "codex_app_server_protocol.schemas.json")));
        var definitions = schema.RootElement.GetProperty("definitions");
        var context = CodexAppServerContractsJson.Default;
        var models = typeof(CodexAppServerContractsJson).GetProperties()
            .Where(p => typeof(JsonTypeInfo).IsAssignableFrom(p.PropertyType) &&
                typeof(CodexAppServerPayload).IsAssignableFrom(p.PropertyType.GetGenericArguments().Single()));
        Assert.NotEmpty(models);
        foreach (var model in models)
        {
            var metadata = Assert.IsAssignableFrom<JsonTypeInfo>(model.GetValue(context));
            var name = metadata.Type.Name["CodexAppServer".Length..];
            if (!definitions.GetProperty("v2").TryGetProperty(name, out var definition))
                definition = definitions.GetProperty(name);
            var fields = new HashSet<string>(StringComparer.Ordinal);
            ReadFields(definition);
            foreach (var key in new[] { "oneOf", "anyOf" })
                if (definition.TryGetProperty(key, out var cases))
                    foreach (var variant in cases.EnumerateArray()) ReadFields(variant);
            Assert.Single(metadata.Properties, p => p.IsExtensionData);
            Assert.Equal(fields.Order(StringComparer.Ordinal),
                metadata.Properties.Where(p => !p.IsExtensionData).Select(p => p.Name).Order(StringComparer.Ordinal));
            if (definition.TryGetProperty("required", out var required))
                foreach (var field in required.EnumerateArray())
                    Assert.Contains(metadata.Properties, p => p.IsRequired && p.Name == field.GetString());

            void ReadFields(JsonElement shape)
            {
                if (shape.TryGetProperty("properties", out var properties))
                    foreach (var property in properties.EnumerateObject()) fields.Add(property.Name);
            }
        }
    }

    [Fact]
    public void ExplicitNullIsDistinctFromMissingAndExtensionsSurvive()
    {
        var type = CodexAppServerMethods.ThreadSectionMove.ParamsType;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"threadId":"t"}""", type));
        var move = JsonSerializer.Deserialize("""{"threadId":"t","sectionId":null,"future":[2]}""", type);
        Assert.NotNull(move);
        var wire = JsonSerializer.SerializeToElement(move, type);
        Assert.Equal(JsonValueKind.Null, wire.GetProperty("sectionId").ValueKind);
        Assert.False(wire.TryGetProperty("beforeThreadId", out _));
        Assert.Equal(2, wire.GetProperty("future")[0].GetInt32());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("4294967296")]
    [InlineData("\"7\"")]
    public void ImageReadRejectsInvalidIndices(string index)
    {
        var json = $$"""{"threadId":"t","itemId":"i","turnId":"r","index":{{index}}}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, CodexAppServerMethods.ThreadImageRead.ParamsType));
    }

    [Fact]
    public void LoginVariantsValidateRequiredCredentialsAndRedactText()
    {
        var type = CodexAppServerContractsJson.Default.CodexAppServerLoginAccountParams;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"type":"apiKey"}""", type));
        var login = JsonSerializer.Deserialize("""{"type":"apiKey","apiKey":"fixture-value"}""", type);
        Assert.NotNull(login);
        Assert.Equal("fixture-value", login.ApiKey);
        Assert.DoesNotContain("fixture-value", login.ToString());
    }
}
