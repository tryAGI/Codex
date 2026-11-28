using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class RealtimeStartupContextTests
{
    [Fact]
    public void NewestConversationAndEveryBackgroundSectionAreBounded()
    {
        var history = Enumerable.Range(0, 40).SelectMany(i => new[] {
            new CodexRealtimeInitialItem("user", $"question-{i}: " + new string('я', 800)),
            new CodexRealtimeInitialItem("assistant", "answer-" + i) }).ToArray();
        var context = CodexRealtimeStartupContext.Build(history, new string('р', 20000), "worker workspace");
        Assert.Contains("question-39", context);
        Assert.DoesNotContain("question-0:", context);
        Assert.Contains("## Recent Work", context);
        Assert.Contains("## Machine / Workspace Map", context);
        Assert.True(CodexRealtimeStartupContext.ApproximateTokens((context ?? throw new InvalidDataException("Required data was null."))) <= 5400);
    }
    [Theory]
    [InlineData("я😀終", 80)]
    [InlineData("abc", 16)]
    public void TruncationPreservesUnicodeAndCountsItsMarker(string seed, int tokens)
    {
        var source = string.Concat(Enumerable.Repeat(seed, 1000));
        var result = CodexRealtimeStartupContext.Truncate(source, tokens);
        Assert.True(CodexRealtimeStartupContext.ApproximateTokens(result) <= tokens);
        Assert.DoesNotContain('\uFFFD', result);
        Assert.Contains("truncated", result);
        Assert.EndsWith(seed[^1].ToString(), result, StringComparison.Ordinal);
    }
    [Fact]
    public void InitialHistoryIsRejectedBeforeWireSerialization()
    {
        Assert.Throws<ArgumentException>(() => CodexRealtimeProtocol.Session(new("instructions") {
            InitialItems = Enumerable.Repeat(new CodexRealtimeInitialItem("user", "x"), 129).ToArray() }));
        Assert.Throws<ArgumentException>(() => CodexRealtimeProtocol.Session(new("instructions") {
            InitialItems = [new("user", new string('я', 16385))] }));
        var session = JsonSerializer.SerializeToElement(CodexRealtimeProtocol.Session(new("instructions") { InitialItems = [new("assistant", "spoken"), new("user", "heard")] }));
        Assert.Collection(session.GetProperty("initial_items").EnumerateArray(),
            item => Assert.Equal("output_text", item.GetProperty("content").EnumerateArray().Single().GetProperty("type").GetString()),
            item => Assert.Equal("input_text", item.GetProperty("content").EnumerateArray().Single().GetProperty("type").GetString()));
    }
    [Fact]
    public void HistoryImportIsImmutableAndValueComparable()
    {
        var source = new[] { new CodexRealtimeInitialItem("user", "hello") };
        var before = new CodexRealtimeInitialItems(source); source[0] = new("user", "changed");
        var after = (JsonSerializer.Deserialize<CodexRealtimeInitialItems>(JsonSerializer.Serialize(before)) ?? throw new InvalidDataException("Required data was null."));
        Assert.Equal(before, after); Assert.Equal("hello", before[0].Text);
    }
    [Fact]
    public void ReasoningFallbackExtractsConversationWithoutToolsOrEncryptedReasoning()
    {
        using var document = JsonDocument.Parse("""[{"type":"message","role":"user","content":[{"type":"input_text","text":"question"}]},{"type":"function_call","name":"action","arguments":"secret"},{"type":"reasoning","encrypted_content":"private"},{"type":"message","role":"developer","content":[{"type":"input_text","text":"authority"}]},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}]""");
        var messages = CodexRealtimeStartupContext.ConversationMessages(document.RootElement.EnumerateArray());
        Assert.Equal(2, messages.Count);
        var context = (CodexRealtimeStartupContext.Build(messages) ?? throw new InvalidDataException("Required data was null."));
        Assert.Contains("question", context); Assert.Contains("answer", context);
        Assert.DoesNotContain("secret", context); Assert.DoesNotContain("private", context); Assert.DoesNotContain("authority", context);
    }
    [Fact]
    public void NativeUserMessagesAreIncludedButContextualDelegationsAreNotReplayed()
    {
        using var document = JsonDocument.Parse("""[{"role":"assistant","content":"unpaired"},{"role":"user","content":"ask"},{"role":"user","content":"<realtime_delegation>old handoff</realtime_delegation>"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}]""");
        var messages = CodexRealtimeStartupContext.ConversationMessages(document.RootElement.EnumerateArray());
        var context = Assert.IsType<string>(CodexRealtimeStartupContext.Build(messages));
        Assert.StartsWith("<startup_context>\nStartup context from Codex.\nThis is background context", context, StringComparison.Ordinal);
        Assert.Contains("## Current Thread\nMost recent user/assistant turns", context);
        Assert.Contains("### Latest turn\nUser:\nask\n\nAssistant:\nanswer", context);
        Assert.DoesNotContain("unpaired", context);
        Assert.DoesNotContain("old handoff", context);
    }
    [Theory]
    [InlineData("omitted", true)]
    [InlineData("null", true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public async Task RpcStartupContextOptOutDoesNotReadOwnerMetadataOrAlterPrompt(string setting, bool include)
    {
        var ct = TestContext.Current.CancellationToken;
        using var settings = JsonDocument.Parse("{}");
        var store = new CodexThreadStore(new RealtimeHistoryTests.Storage(), "account");
        var thread = await store.CreateAsync(Guid.NewGuid(), settings.RootElement, ct);
        var rpc = new CodexThreadRpc(store, _ => Task.FromResult<IReadOnlyList<CodexThreadDocument>>([]),
            settings.RootElement, (_, _, _) => throw new InvalidOperationException("Unexpected inference."),
            (_, _) => Task.CompletedTask);
        CodexNativeRealtimeStart? captured = null;
        var metadataReads = 0;
        rpc.EnableRealtime((request, _) =>
        {
            captured = request;
            // Inspect the real RPC request without opening any transport or model request.
            throw new InvalidOperationException("fixture stops before transport");
        }, (ownerThread, _) =>
        {
            Assert.Equal(thread.Id, ownerThread.Id);
            Assert.Equal(thread.AccountId, ownerThread.AccountId);
            metadataReads++;
            return Task.FromResult<CodexRealtimeStartupMetadata?>(new("trusted recent work", "trusted workspace"));
        });
        var p = new System.Text.Json.Nodes.JsonObject
        {
            ["threadId"] = thread.Id.ToString(),
            ["outputModality"] = "audio",
            ["prompt"] = "explicit prompt",
        };
        if (setting != "omitted") p["includeStartupContext"] = setting == "null" ? null :
            System.Text.Json.Nodes.JsonValue.Create(setting == "true");
        var failure = await Assert.ThrowsAsync<CodexThreadRpcException>(() =>
            rpc.InvokeAsync("thread/realtime/start", JsonSerializer.SerializeToElement(p), ct));
        Assert.Equal("fixture stops before transport", failure.Message);
        var request = Assert.IsType<CodexNativeRealtimeStart>(captured);
        Assert.Equal(include ? 1 : 0, metadataReads);
        if (include)
        {
            Assert.StartsWith("explicit prompt\n\n<startup_context>", request.SessionOptions.Instructions);
            Assert.Contains("trusted recent work", request.SessionOptions.Instructions);
            Assert.Contains("trusted workspace", request.SessionOptions.Instructions);
        }
        else Assert.Equal("explicit prompt", request.SessionOptions.Instructions);
        Assert.Equal(thread.Revision, (await store.ReadAsync(thread.Id, ct)).Revision);
    }

    [Fact]
    public void EmptyContextDoesNotAddInstructionsAndDeveloperMessagesAreExcluded()
    {
        Assert.Null(CodexRealtimeStartupContext.Build([]));
        Assert.Null(CodexRealtimeStartupContext.Build([new("developer", "do not restore as conversation")]));
    }
}
