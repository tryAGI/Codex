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
    [InlineData("true", true, "")]
    [InlineData("true", true, "override")]
    [InlineData("false", false, "ignored")]
    public async Task RpcStartupContextOptOutDoesNotReadOwnerMetadataOrAlterPrompt(string setting, bool include, string? replacement = null)
    {
        var ct = TestContext.Current.CancellationToken;
        using var settings = JsonDocument.Parse(replacement is null ? "{}" :
            $$"""{"experimental_realtime_ws_startup_context":"{{replacement}}"}""");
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
        Assert.Equal(include && replacement is null ? 1 : 0, metadataReads);
        if (include && replacement is not null)
            Assert.Equal(replacement.Length == 0 ? "explicit prompt" : "explicit prompt\n\n" + replacement,
                request.SessionOptions.Instructions);
        else if (include)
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

    private static CodexRealtimeSessionOptions Start(string settings, string fields = "")
    {
        var thread = new CodexThreadDocument(1, Guid.NewGuid(), "account", 1, RealtimeHistoryTests.Json(settings),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, []);
        var request = RealtimeHistoryTests.Json("{\"outputModality\":\"audio\"" + fields + "}");
        return CodexThreadRpc.RealtimeStart(thread, request).SessionOptions;
    }

    [Fact]
    public void OmissionUsesEmbeddedInstructionsWithoutHostIdentity()
    {
        var prompt = Start("{}").Instructions;
        Assert.Contains("The user's name is there.", prompt);
        Assert.DoesNotContain("{{ user_first_name }}", prompt);
        Assert.Equal(prompt.TrimEnd(), prompt);
        Assert.Equal(prompt, Start("""{"experimental_realtime_ws_backend_prompt":"  "}""").Instructions);
    }

    [Theory]
    [InlineData("{}", ",\"prompt\":null", "")]
    [InlineData("{}", ",\"prompt\":\"\"", "")]
    [InlineData("{}", ",\"prompt\":\"  hi  \"", "  hi  ")]
    [InlineData("{\"experimental_realtime_ws_backend_prompt\":\" cfg \"}", ",\"prompt\":null", " cfg ")]
    [InlineData("{\"experimental_realtime_ws_backend_prompt\":\"cfg\"}", ",\"prompt\":\"client\"", "cfg")]
    [InlineData("{\"experimental_realtime_ws_startup_context\":\"context\"}", ",\"prompt\":null", "context")]
    [InlineData("{\"experimental_realtime_ws_startup_context\":\"context\"}", ",\"prompt\":\"client\"", "client\n\ncontext")]
    public void ResolvesInstructions(string settings, string fields, string expected) =>
        Assert.Equal(expected, Start(settings, fields).Instructions);

    [Fact]
    public void ConfiguredModelAndTranscriptionRespectAdapterAndRequest()
    {
        const string settings = """{"experimental_realtime_ws_model":"configured","realtime":{"type":"transcription","version":"v2"}}""";
        var session = Start(settings);
        Assert.Equal("configured", session.Model);
        Assert.Equal(CodexRealtimeSessionMode.Transcription, session.Mode);
        Assert.Equal("override", Start(settings, ",\"model\":\"override\"").Model);
        Assert.Throws<CodexThreadRpcException>(() => Start(settings, ",\"version\":\"v3\""));
        Assert.Throws<CodexThreadRpcException>(() => Start("""{"realtime":{"type":"unknown"}}"""));
    }

    [Fact]
    public void ExistingCallIgnoresLocalSessionConfiguration()
    {
        var session = Start("""
            {"experimental_realtime_ws_model":"configured","realtime":{"type":"transcription"},
             "experimental_realtime_ws_backend_prompt":"private","experimental_realtime_ws_startup_context":"private"}
            """, ",\"includeStartupContext\":false,\"transport\":{\"type\":\"existingCall\",\"callId\":\"call_a\"}");
        Assert.Equal("", session.Instructions);
        Assert.NotEqual("configured", session.Model);
        Assert.Equal(CodexRealtimeSessionMode.Conversational, session.Mode);
    }

    [Fact]
    public void TightensBudgetWhenMarkerGrowsAndRoundsUnicodeBoundariesInward()
    {
        var edge = new string('a', 18);
        Assert.Equal(edge + "…16 tokens truncated…" + edge, CodexRealtimeStartupContext.Truncate(new string('a', 100), 16));
        var emoji = string.Concat(Enumerable.Repeat("😀", 25));
        Assert.Equal("😀😀😀😀…16 tokens truncated…😀😀😀😀", CodexRealtimeStartupContext.Truncate(emoji, 16));
        Assert.Equal("", CodexRealtimeStartupContext.Truncate(emoji, 6));
        Assert.Equal("…24 tokens truncated…", CodexRealtimeStartupContext.Truncate(emoji, 7));
        Assert.Equal(emoji, CodexRealtimeStartupContext.Truncate(emoji, 25));
    }
}
