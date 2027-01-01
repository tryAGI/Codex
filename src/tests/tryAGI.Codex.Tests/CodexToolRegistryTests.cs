using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class CodexToolRegistryTests
{
    private static JsonElement Json(string value)
    {
        using var doc = JsonDocument.Parse(value);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void StopWordsInBothDescriptionAndQueryDoNotProduceHits()
    {
        var tool = Tool(null, "lookup", CodexToolExposure.Deferred, searchText: "example second inventory");
        var registry = new CodexToolRegistry([tool]);
        Assert.Empty(registry.Search("example second"));
        Assert.Equal(tool.Identity, Assert.Single(registry.Search("example second inventory")).Identity);
    }

    private static CodexRegisteredTool Tool(string? ns, string name, CodexToolExposure exposure,
        string kind = "function", string? searchText = null) =>
        new(new CodexToolIdentity(ns, name),
            Json($$"""{"type":"{{kind}}","name":"{{name}}","description":"inventory","parameters":{"type":"object"} }"""),
            exposure, SearchText: searchText);

    // Rust 0.180.0 tools/src/tool_search_tests.rs
    // default_search_text_uses_model_visible_namespace_metadata_once
    [Fact]
    public void NestedPolicyPreservesCorpusRankingAndFiltersBeforeLimit()
    {
        var registry = new CodexToolRegistry([
            Tool(null, "a", CodexToolExposure.Deferred, searchText: "red"),
            Tool(null, "b", CodexToolExposure.Deferred, searchText: "blue"),
            Tool(null, "c", CodexToolExposure.DeferredModelOnly, searchText: "red blue blue blue"),
            Tool(null, "d", CodexToolExposure.DeferredModelOnly, searchText: "red"),
            Tool(null, "e", CodexToolExposure.Hidden, searchText: "blue")]);
        var all = registry.Search("red blue");
        Assert.Equal("c", all[0].Identity.Name);
        Assert.Equal("b", Assert.Single(registry.Search("red blue", 1, codeMode: true)).Identity.Name);
        Assert.Equal(all.Where(item => item.Exposure == CodexToolExposure.Deferred),
            registry.Search("red blue", codeMode: true));
    }

    [Fact]
    public void DefaultMetadataMatchesRustNamespaceFixture()
    {
        var tool = new CodexRegisteredTool(new("codex_app", "automation_update"), Json("""
            {"type":"function","name":"automation_update","description":" Create or update automations. ",
             "strict":true,"output_schema":{"description":"privateOutput"},
             "parameters":{"type":"object","description":"Automation options.","properties":{
               "mode":{"description":"Update mode.","enum":["internalValue"]},
               "schedule":{"description":"Schedule settings.","properties":{
                 "timezone":{"description":"IANA timezone."}}}}}}
            """), CodexToolExposure.Deferred, "Manage Codex automations.");
        Assert.Equal("codex_app Manage Codex automations. automation_update automation update Create or update automations. Automation options. mode Update mode. schedule Schedule settings. timezone IANA timezone.",
            CodexToolRegistry.SearchText(tool));
        var registry = new CodexToolRegistry([tool]);
        Assert.Empty(registry.Search("privateOutput strict object internalValue"));
        var spec = Assert.Single(registry.SearchModelTools("IANA")).GetProperty("tools")[0];
        Assert.True(spec.GetProperty("strict").GetBoolean());
        Assert.False(spec.TryGetProperty("output_schema", out _));
        Assert.True(tool.Definition.TryGetProperty("output_schema", out _));
    }

    [Fact]
    public void SearchTraversesItemsAndVariantsAndOnlyIndexesCustomSyntax()
    {
        var function = new CodexRegisteredTool(new(null, "add_row"), Json("""
            {"type":"function","name":"add_row","parameters":{"items":{"anyOf":[
              {"description":" first "},{"properties":{"quantity":{"description":"value"}}}]}}}
            """), CodexToolExposure.Deferred);
        var custom = new CodexRegisteredTool(new(null, "apply_patch"), Json("""
            {"type":"custom","name":"apply_patch","description":"Apply a patch",
             "format":{"type":"grammar","syntax":"lark","definition":"hiddenGrammar"}}
            """), CodexToolExposure.Deferred);
        Assert.Equal("add_row add row first quantity value", CodexToolRegistry.SearchText(function));
        Assert.Equal("apply_patch Apply a patch lark", CodexToolRegistry.SearchText(custom));
        var registry = new CodexToolRegistry([function, custom]);
        Assert.Empty(registry.Search("functions hiddenGrammar anyOf grammar"));
        Assert.Equal(custom.Identity, Assert.Single(registry.Search("lark")).Identity);
        Assert.Equal(function.Identity, Assert.Single(registry.Search("quantity")).Identity);
        var overridden = new CodexToolRegistry([custom with { SearchText = "override" }]);
        Assert.Empty(overridden.Search("lark"));
        Assert.Single(overridden.Search("override"));
    }

    [Fact]
    public void DefaultNamespacesCollideButDistinctNamespacesAndCaseRemainSeparate()
    {
        Assert.Throws<ArgumentException>(() => new CodexToolRegistry([
            Tool(null, "read", CodexToolExposure.Direct),
            Tool("functions", "read", CodexToolExposure.Deferred)]));
        Assert.Throws<ArgumentException>(() => new CodexToolRegistry([
            Tool("", "read", CodexToolExposure.Direct),
            Tool(null, "read", CodexToolExposure.Hidden)]));
        var registry = new CodexToolRegistry([
            Tool(null, "read", CodexToolExposure.Direct),
            Tool("files", "read", CodexToolExposure.Direct),
            Tool("files", "Read", CodexToolExposure.Direct)]);
        Assert.Equal(3, CodexToolCalls.Advertised(registry.CreateModelTools(), true).Count);
    }

    [Fact]
    public void SearchCoalescesNamespacesWithoutAdmittingDeferredTools()
    {
        var first = Tool("files", "read", CodexToolExposure.Deferred, searchText: "read file");
        var second = Tool("files", "write", CodexToolExposure.DeferredModelOnly, searchText: "write file");
        var registry = new CodexToolRegistry([
            Tool(null, "clock", CodexToolExposure.Direct), first, second,
            Tool("files", "secret", CodexToolExposure.Hidden, searchText: "file"),
            Tool("files", "nested", CodexToolExposure.CodeModeOnly, searchText: "file")]);
        var result = Assert.Single(registry.SearchModelTools("file"));
        Assert.Equal("namespace", result.GetProperty("type").GetString());
        Assert.Equal("files", result.GetProperty("name").GetString());
        var children = result.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(2, children.Length);
        Assert.All(children, child => Assert.True(child.GetProperty("defer_loading").GetBoolean()));
        Assert.Single(registry.CreateModelTools());
        Assert.Single(registry.Search("file", codeMode: true));
        Assert.Contains(registry.CodeModeTools(), x => x.Identity.Name == "nested");
        Assert.DoesNotContain(registry.CodeModeTools(), x => x.Identity == second.Identity);

        var call = Json("""{"type":"function_call","call_id":"1","name":"read","namespace":"files","arguments":"{}"}""");
        Assert.Throws<CodexProtocolException>(() => CodexToolCalls.Validate(call,
            CodexToolCalls.Advertised(registry.CreateModelTools(), true), true));
        var admitted = CodexToolCalls.Advertised(registry.CreateModelTools([first.Identity]), true);
        Assert.Equal("read", CodexToolCalls.Validate(call, admitted, true).Name);
        Assert.Throws<ArgumentException>(() => registry.CreateModelTools([new("files", "secret")]));
    }

    [Fact]
    public void SearchDefaultsAndLimitsAreDeterministic()
    {
        var registry = new CodexToolRegistry(Enumerable.Range(0, 12)
            .Select(i => Tool(null, $"tool{i:D2}", CodexToolExposure.Deferred, searchText: "document")));
        Assert.Equal(8, registry.Search("document").Count);
        Assert.Equal(new[] { "tool00", "tool01" }, registry.Search("document", 2).Select(x => x.Identity.Name));
        Assert.Empty(registry.Search("nonexistent"));
        Assert.Throws<ArgumentException>(() => registry.Search(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.Search("document", 0));
        var ns = Assert.Single(registry.SearchModelTools("document", 1));
        Assert.Equal("functions", ns.GetProperty("name").GetString());
    }

    [Fact]
    public void CustomAndFunctionDefinitionsRetainKindsAndSnapshotInput()
    {
        CodexToolRegistry registry;
        using (var doc = JsonDocument.Parse("""{"type":"custom","name":"patch","format":{"type":"text"},"future":1}"""))
            registry = new([new(new(null, "patch"), doc.RootElement, CodexToolExposure.DirectModelOnly)]);
        var spec = Assert.Single(registry.CreateModelTools());
        Assert.Equal(1, spec.GetProperty("future").GetInt32());
        Assert.Equal(CodexToolCallKind.Custom, CodexToolCalls.Advertised([spec], true)[("functions", "patch")]);
        Assert.Empty(registry.CodeModeTools());
        Assert.Throws<ArgumentException>(() => new CodexToolRegistry([
            new(new(null, "other"), spec, CodexToolExposure.Direct)]));
    }

    [Fact]
    public void RepeatedTokensChangeBm25OrderBeforeLimiting()
    {
        var registry = new CodexToolRegistry([
            Tool(null, "first", CodexToolExposure.Deferred, searchText: "red"),
            Tool(null, "second", CodexToolExposure.Deferred, searchText: "blue")]);
        Assert.Equal("second", Assert.Single(registry.Search("blue red blue", 1)).Identity.Name);
        Assert.Equal("first", Assert.Single(registry.Search("red blue red", 1)).Identity.Name);
    }

    private static CodexRegisteredTool External(string schema) => new(new(null, "lookup"),
        Json("{\"type\":\"function\",\"name\":\"lookup\",\"parameters\":" + schema + "}"), CodexToolExposure.Deferred);

    [Fact]
    public void ByteThresholdUsesCompactUtf8AndKeepsInput()
    {
        const string compact = """{"type":"object","description":"á😀"}""";
        var size = System.Text.Encoding.UTF8.GetByteCount(compact);
        var tool = External(compact.Replace(",", ",   ", StringComparison.Ordinal));
        Assert.Same(tool, tool.CompactForDiscovery(size));
        var projected = tool.CompactForDiscovery(size - 1);
        Assert.False(projected.Definition.GetProperty("parameters").TryGetProperty("description", out _));
        Assert.Equal("á😀", tool.Definition.GetProperty("parameters").GetProperty("description").GetString());
        Assert.Throws<ArgumentOutOfRangeException>(() => tool.CompactForDiscovery(0));
    }

    [Fact]
    public void FirstPassKeepsReferencesAndDescriptionPropertyNames()
    {
        var tool = External("""
            {"type":"object","properties":{"description":{"$ref":"#/$defs/Text"}},
             "$defs":{"Text":{"type":"string","description":"LONG"}}}
            """.Replace("LONG", new string('x', 5000), StringComparison.Ordinal));
        var projected = tool.CompactForDiscovery();
        var schema = projected.Definition.GetProperty("parameters");
        Assert.Equal("#/$defs/Text", schema.GetProperty("properties").GetProperty("description").GetProperty("$ref").GetString());
        Assert.False(schema.GetProperty("$defs").GetProperty("Text").TryGetProperty("description", out _));
        Assert.Equal("string", schema.GetProperty("$defs").GetProperty("Text").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("#/$defs/Text")]
    [InlineData("#/definitions/Text/properties/name")]
    [InlineData("#/%24defs/Text")]
    public void LocalReferencesCollapseWithDefinitionTables(string reference)
    {
        var tool = External("""
            {"type":"object","properties":{"key":{"$ref":"REF"}},"$defs":{"Text":{}},"definitions":{"Text":{}}}
            """.Replace("REF", reference, StringComparison.Ordinal));
        var schema = tool.CompactForDiscovery(1).Definition.GetProperty("parameters");
        Assert.False(schema.TryGetProperty("$defs", out _));
        Assert.False(schema.TryGetProperty("definitions", out _));
        Assert.Empty(schema.GetProperty("properties").GetProperty("key").EnumerateObject());
    }

    [Fact]
    public void CollapsesDeepObjectsAndCompositionsButKeepsShallowExternalRefs()
    {
        var tool = External("""
            {"type":"object","properties":{
                "deep":{"items":{"items":{"properties":{"id":{"type":"string"}}}}},
                "alternative":{"anyOf":[{"type":"string"},{"type":"integer"}]},
                "external":{"$ref":"https://example.test/types.json#/definitions/Text"}}}
            """);
        var properties = tool.CompactForDiscovery(1).Definition.GetProperty("parameters").GetProperty("properties");
        Assert.Empty(properties.GetProperty("deep").GetProperty("items").GetProperty("items").EnumerateObject());
        Assert.Empty(properties.GetProperty("alternative").EnumerateObject());
        Assert.True(properties.GetProperty("external").TryGetProperty("$ref", out _));
    }

    [Fact]
    public void CompactionCannotDropEncryptionOrRelaxStrictSchemas()
    {
        var protectedTool = External("""
            {"type":"object","properties":{"k":{"encrypted":true,"oneOf":[{"type":"string"}]}}}
            """);
        Assert.Throws<InvalidOperationException>(() => protectedTool.CompactForDiscovery(45));
        var strict = protectedTool with { Definition = Json("""
            {"type":"function","name":"lookup","strict":true,"parameters":{"type":"object","required":["q"]}}
            """) };
        Assert.Same(strict, strict.CompactForDiscovery(1));
        var custom = Tool(null, "patch", CodexToolExposure.Deferred, "custom");
        Assert.Same(custom, custom.CompactForDiscovery(1));
    }

    [Fact]
    public void ProjectedRegistryOnlyIndexesSurvivingMetadata()
    {
        var tool = External("""{"type":"object","description":"needle"}""");
        var original = new CodexToolRegistry([tool]);
        var projected = new CodexToolRegistry([tool.CompactForDiscovery(20)]);
        Assert.Single(original.Search("needle"));
        Assert.Empty(projected.Search("needle"));
        Assert.Single(projected.SearchModelTools("lookup"));
    }

    private static Dictionary<string, string> Guidance(string key, string value) =>
        new(StringComparer.Ordinal) { [key] = value };

    [Fact]
    public void MatchingServerAndNamespacePrefixesRenderOnceAfterCoalescing()
    {
        var a = Tool("desk", "a", CodexToolExposure.Deferred);
        var b = Tool("desk", "b", CodexToolExposure.Deferred);
        var options = new CodexIndirectToolPrefixes(Guidance("desk", "  hint "), Guidance("server", "hint"),
            Guidance("desk", "hint"), new Dictionary<CodexToolIdentity, string> { [a.Identity] = "server" }, [b.Identity]);
        var registry = new CodexToolRegistry([a, b], options);
        Assert.Empty(registry.Search("hint"));
        for (var i = 0; i < 2; i++)
        {
            var ns = Assert.Single(registry.SearchModelTools("inventory"));
            Assert.Equal("hint\n\nTools in the desk namespace.", ns.GetProperty("description").GetString());
            Assert.Equal(2, ns.GetProperty("tools").GetArrayLength());
            Assert.All(ns.GetProperty("tools").EnumerateArray(),
                child => Assert.Equal("inventory", child.GetProperty("description").GetString()));
        }
        Assert.DoesNotContain("hint", options.ToString());
        Assert.DoesNotContain("hint", Assert.Single(registry.CreateModelTools([a.Identity])).GetRawText());
        Assert.All(registry.Registrations, tool => Assert.Equal("inventory", tool.Definition.GetProperty("description").GetString()));
    }

    [Theory]
    [InlineData("private-a", "private-b")]
    [InlineData(" ", "private-b")]
    [InlineData("private-a", "")]
    public void ConflictsNameSelectorsWithoutPromptText(string first, string second)
    {
        var tool = Tool("desk", "a", CodexToolExposure.Deferred);
        var options = new CodexIndirectToolPrefixes(Guidance("desk", first), Guidance("server", second),
            McpBindings: new Dictionary<CodexToolIdentity, string> { [tool.Identity] = "server" });
        var error = Assert.Throws<ArgumentException>(() => new CodexToolRegistry([tool], options));
        Assert.Contains("namespaces.desk", error.Message);
        Assert.Contains("mcp_servers.server", error.Message);
        Assert.DoesNotContain("private-", error.Message);
    }

    [Fact]
    public void TwoMcpServersCannotDisagreeOnFinalNamespace()
    {
        var a = Tool("shared", "a", CodexToolExposure.Deferred);
        var b = Tool("shared", "b", CodexToolExposure.Deferred);
        var options = new CodexIndirectToolPrefixes(
            McpServers: new Dictionary<string, string> { ["left"] = "x", ["right"] = "y" },
            McpBindings: new Dictionary<CodexToolIdentity, string> { [a.Identity] = "left", [b.Identity] = "right" });
        var error = Assert.Throws<ArgumentException>(() => new CodexToolRegistry([a, b], options));
        Assert.Contains("mcp_servers.left", error.Message);
        Assert.Contains("mcp_servers.right", error.Message);
    }

    [Fact]
    public void BuiltinPrefixIsHeaderOnlyAndRequiresRegisteredTool()
    {
        var tool = Tool(null, "a", CodexToolExposure.Deferred);
        var options = new CodexIndirectToolPrefixes(BuiltinToolNamespaces: Guidance("functions", " hint "),
            BuiltinTools: [tool.Identity]);
        var registry = new CodexToolRegistry([tool], options);
        Assert.Equal("hint", Assert.Single(registry.SearchModelTools("inventory")).GetProperty("description").GetString());
        Assert.Equal("inventory", Assert.Single(registry.CodeModeTools()).Definition.GetProperty("description").GetString());
        Assert.Equal("inventory", Assert.Single(registry.Search("inventory", codeMode: true)).Definition.GetProperty("description").GetString());
        var other = new CodexToolRegistry([tool], options with { BuiltinTools = [new(null, "unknown")] });
        Assert.Equal("", Assert.Single(other.SearchModelTools("inventory")).GetProperty("description").GetString());
    }

    [Fact]
    public void CatalogOwnsSnapshotAndCodeModeGuidanceNeverChangesRankingOrExposure()
    {
        var prefixes = Guidance("functions", "  rules  ");
        var registry = new CodexToolRegistry([
            Tool(null, "direct", CodexToolExposure.Direct),
            Tool(null, "nested", CodexToolExposure.Deferred),
            Tool(null, "model", CodexToolExposure.DeferredModelOnly),
            Tool(null, "hidden", CodexToolExposure.Hidden)], new(prefixes));
        prefixes.Clear();
        Assert.Empty(registry.Search("rules", codeMode: true));
        Assert.Equal("inventory", Assert.Single(registry.CreateModelTools()).GetProperty("description").GetString());
        Assert.Equal(2, registry.CodeModeTools().Count);
        Assert.All(registry.CodeModeTools(),
            tool => Assert.Equal("rules\n\ninventory", tool.Definition.GetProperty("description").GetString()));
        var nested = Assert.Single(registry.Search("inventory", codeMode: true));
        Assert.Equal("nested", nested.Identity.Name);
        Assert.Equal("rules\n\ninventory", nested.Definition.GetProperty("description").GetString());
    }

    [Fact]
    public void ExplicitEmptyNamespaceCannotBeOverriddenByBuiltin()
    {
        var tool = Tool(null, "a", CodexToolExposure.Deferred);
        var options = new CodexIndirectToolPrefixes(Guidance("functions", ""),
            BuiltinToolNamespaces: Guidance("functions", "other"), BuiltinTools: [tool.Identity]);
        Assert.Throws<ArgumentException>(() => new CodexToolRegistry([tool], options));
    }

    [Fact]
    public void ServerSelectorsStayOrdinalAndIgnoreMissingRegistrations()
    {
        var tool = Tool("desk", "a", CodexToolExposure.Deferred);
        var options = new CodexIndirectToolPrefixes(
            McpServers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Desk"] = "hint" },
            McpBindings: new Dictionary<CodexToolIdentity, string>
            {
                [tool.Identity] = "desk", [new("desk", "unknown")] = "Desk"
            });
        var registry = new CodexToolRegistry([tool], options);
        Assert.DoesNotContain("hint", Assert.Single(registry.SearchModelTools("inventory")).GetRawText());
    }
}
