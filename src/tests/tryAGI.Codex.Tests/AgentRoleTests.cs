using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class AgentRoleTests
{
    private static JsonElement Json(string value)
    {
        using var doc = JsonDocument.Parse(value);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void FileOverridesDeclarationAndHigherLayerInheritsDescriptionAndFile()
    {
        CodexThreadConfigurationSnapshot snapshot = new("v1", [
            new(CodexConfigurationLayerKind.User, "user", Json("""
                {"agents":{"max_threads":3,"alias":{"config_file":"./agents/a.toml","description":"inline"}}}
                """)),
            new(CodexConfigurationLayerKind.Profile, "profile", Json("""
                {"agents":{"worker":{"nickname_candidates":[" One Two ", "R-2_D"]}}}
                """)),
            new(CodexConfigurationLayerKind.Project, "disabled", Json("""
                {"agents":{"worker":{"description":"ignored"}}}
                """), Trusted: false)
        ]);
        var result = CodexAgentRoles.Resolve(snapshot, [
            new(0, "agents/a.toml", Json("""{"name":" worker ","description":" file ","nickname_candidates":["A"]}""")),
            new(2, "agents/other.toml", Json("""{"name":"other","description":"x","developer_instructions":"y"}"""))
        ]);
        Assert.Empty(result.Warnings);
        var role = Assert.Single(result.Roles);
        Assert.Equal("worker", role.Key);
        Assert.Equal("file", role.Value.Description);
        Assert.Equal("agents/a.toml", role.Value.Source?.Path);
        Assert.Equal(new[] { "One Two", "R-2_D" }, role.Value.NicknameCandidates);
    }

    [Fact]
    public void DiscoveryUsesSortedPathsAfterDeclarationsAndSkipsInvalidFiles()
    {
        CodexThreadConfigurationSnapshot snapshot = new("r", [
            new(CodexConfigurationLayerKind.User, "u", Json("""
                {"agents":{"a":{"description":"explicit"},"bad":{"config_file":"missing.toml"},"empty":{}}}
                """))
        ]);
        var result = CodexAgentRoles.Resolve(snapshot, [
            new(0, "agents/z.toml", Json("""{"name":"b","description":"last","developer_instructions":"go"}""")),
            new(0, "agents/nested/b.toml", Json("""{"name":"b","description":"first","developer_instructions":"go"}""")),
            new(0, "agents/a.toml", Json("""{"name":"a","description":"duplicate","developer_instructions":"go"}""")),
            new(0, "agents/c.toml", Json("""{"name":"c","description":"no instructions"}"""))
        ]);
        Assert.Equal(2, result.Roles.Count);
        Assert.Equal("explicit", result.Roles["a"].Description);
        Assert.Equal("first", result.Roles["b"].Description);
        Assert.Equal(5, result.Warnings.Count);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""["same"," same "]""")]
    [InlineData("""["  "]""")]
    [InlineData("""["é"]""")]
    [InlineData("""["a/b"]""")]
    [InlineData("[1]")]
    public void InvalidNicknamesCannotReplaceTrustedRole(string names)
    {
        var result = CodexAgentRoles.Resolve(new("r", [
            new(CodexConfigurationLayerKind.User, "u", Json("""{"agents":{"a":{"description":"base"}}}""")),
            new(CodexConfigurationLayerKind.Project, "p",
                Json("{\"agents\":{\"a\":{\"description\":\"new\",\"nickname_candidates\":" + names + "}}}"))
        ]));
        Assert.Single(result.Warnings);
        Assert.Equal("base", result.Roles["a"].Description);
    }
}
