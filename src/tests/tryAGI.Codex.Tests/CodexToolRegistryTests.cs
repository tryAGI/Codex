using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class CodexToolRegistryTests
{
    private static JsonElement Json(string value)
    {
        using var doc = JsonDocument.Parse(value);
        return doc.RootElement.Clone();
    }

    private static CodexRegisteredTool Tool(string? ns, string name, CodexToolExposure exposure,
        string kind = "function", string? searchText = null) =>
        new(new CodexToolIdentity(ns, name),
            Json($$"""{"type":"{{kind}}","name":"{{name}}","description":"example","parameters":{"type":"object"} }"""),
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
              {"description":" first "},{"properties":{"second":{"description":"value"}}}]}}}
            """), CodexToolExposure.Deferred);
        var custom = new CodexRegisteredTool(new(null, "apply_patch"), Json("""
            {"type":"custom","name":"apply_patch","description":"Apply a patch",
             "format":{"type":"grammar","syntax":"lark","definition":"hiddenGrammar"}}
            """), CodexToolExposure.Deferred);
        Assert.Equal("add_row add row first second value", CodexToolRegistry.SearchText(function));
        Assert.Equal("apply_patch Apply a patch lark", CodexToolRegistry.SearchText(custom));
        var registry = new CodexToolRegistry([function, custom]);
        Assert.Empty(registry.Search("functions hiddenGrammar anyOf grammar"));
        Assert.Equal(custom.Identity, Assert.Single(registry.Search("lark")).Identity);
        Assert.Equal(function.Identity, Assert.Single(registry.Search("second")).Identity);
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
}
