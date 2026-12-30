using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class CodexMemoryPolicyTests
{
    // Pinned Rust: ext/memories/src/extension.rs and tests.rs.
    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, true, true, true)]
    public void ContextAndDedicatedToolsRequireEffectiveOptIn(
        bool feature, bool use, bool dedicated, bool readEnabled, bool toolsEnabled)
    {
        var policy = new CodexMemoryPolicy(feature, use, dedicated);
        Assert.Equal(readEnabled, policy.IsReadPathEnabled);
        Assert.Equal(toolsEnabled, policy.AreDedicatedToolsEnabled);
    }

    [Theory]
    [InlineData(CodexMemoryVersion.V1, "memories")]
    [InlineData(CodexMemoryVersion.V2, "memories_v2")]
    public void ThreadNamespaceRemainsPinnedWhenConfigurationChanges(CodexMemoryVersion version, string directory)
    {
        var original = new CodexMemoryPolicy(true, true, true, version);
        var disabled = original.WithConfiguration(true, false, true);
        Assert.False(disabled.IsReadPathEnabled);
        Assert.False(disabled.AreDedicatedToolsEnabled);
        Assert.Equal(version, disabled.Version);
        Assert.Equal(directory, disabled.DirectoryName);

        var enabled = disabled.WithConfiguration(true, true, true);
        Assert.True(enabled.AreDedicatedToolsEnabled);
        Assert.Equal(directory, enabled.DirectoryName);
    }

    [Fact]
    public void UnknownVersionIsRejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new CodexMemoryPolicy(true, true, true, (CodexMemoryVersion)42));

    // Pinned Rust: rollout/src/policy.rs, should_persist_response_item_for_memories.
    [Theory]
    [InlineData("agent_message", true)]
    [InlineData("local_shell_call", true)]
    [InlineData("function_call", true)]
    [InlineData("tool_search_call", true)]
    [InlineData("function_call_output", true)]
    [InlineData("tool_search_output", true)]
    [InlineData("custom_tool_call", true)]
    [InlineData("custom_tool_call_output", true)]
    [InlineData("web_search_call", true)]
    [InlineData("reasoning", false)]
    [InlineData("additional_tools", false)]
    [InlineData("configuration_update", false)]
    [InlineData("image_generation_call", false)]
    [InlineData("compaction", false)]
    [InlineData("compaction_trigger", false)]
    [InlineData("context_compaction", false)]
    [InlineData("other", false)]
    [InlineData("future_item", false)]
    public void ExtractionUsesPinnedResponseItemDiscriminators(string type, bool expected)
    {
        using var document = JsonDocument.Parse("{\"type\":\"" + type + "\"}");
        Assert.Equal(expected, CodexMemoryPolicy.IsExtractionCandidate(document.RootElement));
    }

    [Theory]
    [InlineData("{\"type\":\"message\",\"role\":\"user\"}", true)]
    [InlineData("{\"type\":\"message\",\"role\":\"assistant\"}", true)]
    [InlineData("{\"type\":\"message\",\"role\":\"developer\"}", false)]
    [InlineData("{\"type\":\"message\"}", false)]
    [InlineData("{\"type\":\"message\",\"role\":null}", false)]
    [InlineData("{}", false)]
    [InlineData("null", false)]
    [InlineData("[]", false)]
    public void DeveloperAndMalformedMessagesDoNotEnterExtraction(string json, bool expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, CodexMemoryPolicy.IsExtractionCandidate(document.RootElement));
        Assert.Equal(json, document.RootElement.GetRawText());
    }

    [Fact]
    public void CitationsPreservePathsAndDeduplicateAcrossLegacyAndCurrentBlocks()
    {
        const string text = "A<oai-mem-citation><citation_entries>\n" +
            "MEMORY.md:1-2|note=[summary]\r\nC:/a:b.md: 10 - 12 |note=[ details ]\n" +
            "</citation_entries><thread_ids>one\ntwo</thread_ids></oai-mem-citation>B" +
            "<oai-mem-citation><thread_ids>ignored</thread_ids><rollout_ids> two \nthree\n</rollout_ids>";
        var result = Assert.IsType<CodexMemoryCitation>(CodexMemoryCitation.Extract(text, out var visible));
        Assert.Equal("AB", visible);
        Assert.Equal(new[] { "one", "two", "three" }, result.RolloutIds);
        Assert.Equal(new CodexMemoryCitationEntry("MEMORY.md", 1, 2, "summary"), result.Entries[0]);
        Assert.Equal(new CodexMemoryCitationEntry("C:/a:b.md", 10, 12, "details"), result.Entries[1]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("file:1-2|note=[unfinished")]
    [InlineData("file:-1-2|note=[negative]")]
    [InlineData("file:1-4294967296|note=[overflow]")]
    [InlineData("file:1-2x|note=[suffix]")]
    public void InvalidCitationMetadataNeverBecomesVisibleText(string entry)
    {
        var text = "before<oai-mem-citation><citation_entries>" + entry +
            "</citation_entries></oai-mem-citation>after";
        Assert.Null(CodexMemoryCitation.Extract(text, out var visible));
        Assert.Equal("beforeafter", visible);
    }

    [Fact]
    public void PlainAssistantTextIsUnchanged()
    {
        const string text = "example <oai-mem-cita";
        Assert.Null(CodexMemoryCitation.Extract(text, out var visible));
        Assert.Same(text, visible);
    }
}
