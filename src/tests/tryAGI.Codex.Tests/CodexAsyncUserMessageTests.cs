using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class CodexAsyncUserMessageTests
{
    private static CodexAsyncUserMessagePolicy Policy(bool restricted = false, bool questions = true,
        bool feature = false, params string[] capabilities) =>
        new(restricted, questions, feature, capabilities);
    private static readonly CodexAsyncUserMessagePolicy Enabled = Policy(capabilities:
        [CodexAsyncUserMessageTools.RequestUserInput, CodexAsyncUserMessageTools.SendMessage]);

    private static CodexToolCall Call(string name, string input) => new("call", name, input, CodexToolCallKind.Function);

    [Theory]
    [InlineData(false, true, false, "request_user_input_async", true, false)]
    [InlineData(false, true, false, "send_user_message_async", true, false)]
    [InlineData(false, false, false, "send_user_message_async", false, false)]
    [InlineData(false, true, false, "send_message_to_user_async", false, true)]
    [InlineData(false, true, true, "", false, true)]
    [InlineData(false, true, false, "", false, false)]
    [InlineData(true, true, true, "request_user_input_async", false, false)]
    [InlineData(true, true, true, "send_message_to_user_async", false, false)]
    public void RegistrationMatchesRootFeatureAndCatalogPolicy(bool restricted, bool questions, bool feature,
        string capability, bool expectQuestion, bool expectMessage)
    {
        var registered = CodexAsyncUserMessageTools.Register(Policy(restricted, questions, feature,
            capability.Length == 0 ? [] : [capability]));
        Assert.Equal(expectQuestion, registered.Any(tool => tool.Identity.Name == CodexAsyncUserMessageTools.RequestUserInput));
        Assert.Equal(expectMessage, registered.Any(tool => tool.Identity.Name == CodexAsyncUserMessageTools.SendMessage));
        Assert.All(registered, tool => Assert.Equal(CodexToolExposure.DirectModelOnly, tool.Exposure));
        var registry = new CodexToolRegistry(registered);
        Assert.Empty(registry.CodeModeTools());
        Assert.Equal(registered.Count, CodexToolCalls.Advertised(registry.CreateModelTools(), allowCustom: true).Count);
    }

    [Fact]
    public async Task QuestionsPublishAsyncAgentMessageAndReturnAcceptedWithoutWaitingForAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        var call = Call(CodexAsyncUserMessageTools.RequestUserInput, """
            {"questions":[{"title":"Which environment?","options":["Staging","Production"]},{"title":"What deadline?"}]}
            """);
        var publications = new List<CodexAsyncUserMessagePublication>();
        var output = await CodexAsyncUserMessageTools.ExecuteAsync(Enabled, "thread", "turn", call, (publication, token) =>
        {
            token.ThrowIfCancellationRequested();
            publications.Add(publication);
            return Task.FromResult(true);
        }, ct);
        var published = Assert.Single(publications);
        Assert.Equal("thread", published.ThreadId);
        Assert.Equal("turn", published.TurnId);
        Assert.Equal("call", published.CallId);
        var item = published.Item;
        Assert.Equal("agentMessage", item.GetProperty("type").GetString());
        Assert.Equal("call", item.GetProperty("id").GetString());
        Assert.Equal("final_answer", item.GetProperty("phase").GetString());
        Assert.Equal("async", item.GetProperty("delivery").GetString());
        Assert.Equal("Which environment?\n- Staging\n- Production\n\nWhat deadline?", item.GetProperty("text").GetString());
        Assert.Equal("Staging", item.GetProperty("questions")[0].GetProperty("options")[0].GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("questions")[1].GetProperty("options").ValueKind);
        Assert.Equal("""{"accepted":true}""", output.Text);
    }

    [Fact]
    public void FreeformMessageTrimsAndPreservesNoQuestionPayload()
    {
        var item = CodexAsyncUserMessageTools.Prepare(Enabled, "thread", "turn",
            Call(CodexAsyncUserMessageTools.SendMessage, """{"message":"  Important update.  "}""")).Item;
        Assert.Equal("Important update.", item.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("questions").ValueKind);
        Assert.Equal("async", item.GetProperty("delivery").GetString());
    }

    [Theory]
    [InlineData("request_user_input_async", """{"questions":[]}""")]
    [InlineData("request_user_input_async", """{"questions":[{"title":" "}]}""")]
    [InlineData("request_user_input_async", """{"questions":[{"title":"Q","options":[]}]}""")]
    [InlineData("request_user_input_async", """{"questions":[{"title":"Q","options":[" "]}]}""")]
    [InlineData("request_user_input_async", """{"questions":[{"title":"Q","unexpected":true}]}""")]
    [InlineData("request_user_input_async", """{"questions":[{"title":"Q"}],"approval":true}""")]
    [InlineData("send_message_to_user_async", """{"message":" "}""")]
    [InlineData("send_message_to_user_async", """{"message":"one","message":"two"}""")]
    public void InvalidArgumentsNeverPrepareAnItem(string name, string arguments) =>
        Assert.Throws<CodexProtocolException>(() =>
            CodexAsyncUserMessageTools.Prepare(Enabled, "thread", "turn", Call(name, arguments)));

    [Fact]
    public async Task RestrictedOrDeniedPublicationCannotReturnAccepted()
    {
        var ct = TestContext.Current.CancellationToken;
        var call = Call(CodexAsyncUserMessageTools.SendMessage, """{"message":"update"}""");
        Assert.Throws<UnauthorizedAccessException>(() =>
            CodexAsyncUserMessageTools.Prepare(Enabled with { RootCapabilitiesRestricted = true }, "thread", "turn", call));
        Assert.Throws<UnauthorizedAccessException>(() =>
            CodexAsyncUserMessageTools.Prepare(Enabled, "thread", "turn", call with { Namespace = "other" }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CodexAsyncUserMessageTools.ExecuteAsync(Enabled, "thread", "turn", call, (_, _) => Task.FromResult(false), ct));
    }

    [Theory]
    [InlineData(CodexAsyncMessageAgent.Root, false, false, true, true)]
    [InlineData(CodexAsyncMessageAgent.SpawnedChild, false, false, false, false)]
    [InlineData(CodexAsyncMessageAgent.SpawnedChild, true, false, false, true)]
    [InlineData(CodexAsyncMessageAgent.SpawnedChild, true, true, false, false)]
    [InlineData(CodexAsyncMessageAgent.Helper, true, false, false, false)]
    public void IndependentAgentOptInsApplyAtRegistrationAndDispatch(CodexAsyncMessageAgent agent,
        bool children, bool restricted, bool questions, bool messages)
    {
        var policy = Enabled with { Agent = agent, SubagentMessagesEnabled = children,
            RootCapabilitiesRestricted = restricted, SendMessageFeatureEnabled = true, DeferredMessageUserTools = true };
        var tools = CodexAsyncUserMessageTools.Register(policy);
        Assert.Equal(questions, tools.Any(t => t.Identity.Name == CodexAsyncUserMessageTools.RequestUserInput));
        Assert.Equal(messages, tools.Any(t => t.Identity.Name == CodexAsyncUserMessageTools.SendMessage));
        foreach (var (call, allowed) in new[]
        {
            (Call(CodexAsyncUserMessageTools.SendMessage, """{"message":"progress"}"""), messages),
            (Call(CodexAsyncUserMessageTools.RequestUserInput, """{"questions":[{"title":"Which?"}]}"""), questions),
        })
        {
            Assert.Throws<UnauthorizedAccessException>(() => CodexAsyncUserMessageTools.Prepare(policy, "thread", "turn", call));
            var scoped = call with { Namespace = "message_user" };
            if (allowed) Assert.Equal("call", CodexAsyncUserMessageTools.Prepare(policy, "thread", "turn", scoped).CallId);
            else Assert.Throws<UnauthorizedAccessException>(() => CodexAsyncUserMessageTools.Prepare(policy, "thread", "turn", scoped));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NamespacedQuestionsStayModelOnlyWhenFreeformMessagesOptIntoCodeMode(bool deferred, bool code)
    {
        var policy = Enabled with { DeferredMessageUserTools = true, CanDeferUserMessages = deferred, MessagesInCodeMode = code };
        var registry = new CodexToolRegistry(CodexAsyncUserMessageTools.Register(policy));
        Assert.All(registry.Registrations, t => Assert.Equal("message_user", t.Identity.Namespace));
        Assert.Equal(deferred, registry.CreateModelTools().Count == 0);
        var selected = deferred ? registry.Registrations.Select(t => t.Identity) : [];
        var spec = Assert.Single(registry.CreateModelTools(selected));
        Assert.Equal("message_user", spec.GetProperty("name").GetString());
        Assert.Equal(2, spec.GetProperty("tools").GetArrayLength());
        if (code) Assert.Equal(CodexAsyncUserMessageTools.SendMessage, Assert.Single(registry.CodeModeTools()).Identity.Name);
        else Assert.Empty(registry.CodeModeTools());
    }

    [Fact]
    public void PersistentInstructionsTrackCapabilityChangesAndRetireExactlyOnce()
    {
        const string template = " Ask{{ approval_request_channel }}. Avoid duplicate messages with {{ async_message_tool }}. ";
        var policy = Enabled with { DeferredMessageUserTools = true };
        var first = CodexAsyncUserMessageTools.PersistentGuidance(policy, true, template);
        Assert.StartsWith("<persistent_mode>\nAsk via message_user.send_message_to_user_async.", first.DeveloperFragment);
        Assert.Null(CodexAsyncUserMessageTools.PersistentGuidance(policy, true, template, first.Snapshot).DeveloperFragment);
        var child = policy with { Agent = CodexAsyncMessageAgent.SpawnedChild };
        var next = CodexAsyncUserMessageTools.PersistentGuidance(child, true, template, first.Snapshot);
        Assert.Contains("replace all previously provided", next.DeveloperFragment);
        Assert.DoesNotContain(" via ", next.Snapshot);
        var off = CodexAsyncUserMessageTools.PersistentGuidance(child, false, template, next.Snapshot);
        Assert.Contains("no longer apply", off.DeveloperFragment);
        Assert.Null(CodexAsyncUserMessageTools.PersistentGuidance(child, false, template, off.Snapshot).DeveloperFragment);
        Assert.Contains("no longer apply", CodexAsyncUserMessageTools.PersistentGuidance(child, false, template,
            previousUnknown: true).DeveloperFragment);
        var legacy = Policy(capabilities: ["send_user_message_async"]);
        Assert.Contains(" via functions.send_user_message_async", CodexAsyncUserMessageTools.PersistentGuidance(legacy, true, template).Snapshot);
        Assert.DoesNotContain(" via ", CodexAsyncUserMessageTools.PersistentGuidance(
            legacy with { DeferredMessageUserTools = true }, true, template).Snapshot);
    }
}
