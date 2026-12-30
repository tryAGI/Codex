using System.Text;
using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class CodexRolloutTraceTests
{
    private const string Manifest = """{"schema_version":3,"trace_id":"t","rollout_id":"r","root_thread_id":"root","started_at_unix_ms":0,"raw_event_log":"trace.jsonl","payloads_dir":"payloads"}""";
    private const string Begin = """{"type":"rollout_started","trace_id":"t","root_thread_id":"root"}""";
    private const string Start = """{"type":"inference_started","thread_id":"root","inference_call_id":"first","request_payload":{"raw_payload_id":"q","shard":1}}""";
    private const string End = """{"type":"inference_completed","inference_call_id":"first","response_id":"response","upstream_request_id":"remote","response_payload":{"raw_payload_id":"a","shard":1}}""";
    private const string Accepted = """{"type":"history_item_accepted","item_id":"answer"}""";
    private const string Tool = """{"type":"history_item_accepted","item_id":"out","source_tool_call_id":"tc","tool_output_payload":{"raw_payload_id":"tool"}}""";
    private const string Compact = """{"type":"compaction_installed","compaction_id":"reset","checkpoint_payload":{"raw_payload_id":"c"}}""";
    private const string Done = """{"type":"recording_completed"}""";
    private const string Input = """{"input":[{"type":"message","id":"question"}]}""";
    private const string Output = """{"output_items":[{"id":"answer","type":"message","text":"private"}]}""";

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private static JsonElement Event(int seq, string payload, string thread = "root") =>
        Json($$"""{"schema_version":3,"seq":{{seq}},"wall_time_unix_ms":{{seq}},"rollout_id":"r","thread_id":"{{thread}}","payload":{{payload}}}""");

    private static Dictionary<string, JsonElement> Bodies() => new()
    {
        ["q"] = Json(Input),
        ["a"] = Json(Output),
        ["b"] = Json(Output.Replace("answer", "discarded", StringComparison.Ordinal)),
        ["tool"] = Json("""{"type":"function_call_output","id":"out","call_id":"tc","output":"private"}"""),
        ["c"] = Json("""{"input_history":[{"type":"message","id":"answer"}],"replacement_history":[{"type":"configuration_update"},{"type":"message","id":"answer"}]}"""),
    };

    private static JsonElement[] Entries(params string[] entries) =>
        entries.Prepend(Begin).Select((payload, index) => Event(index + 1, payload)).ToArray();

    private static CodexRolloutTrace Read(params string[] entries) =>
        CodexRolloutTrace.Read(Json(Manifest), Entries(entries), Bodies());

    [Fact]
    public void RetryUsesIdentityEvenWhenAcceptancePrecedesCompletion()
    {
        var trace = Read(Start, End.Replace("\"a\"", "\"b\"", StringComparison.Ordinal),
            Start.Replace("first", "retry", StringComparison.Ordinal), Accepted,
            End.Replace("first", "retry", StringComparison.Ordinal), Done);
        Assert.True(trace.RecordingCompleted);
        Assert.Equal("discarded", Assert.Single(trace.Attempts[0].OutputIds));
        Assert.DoesNotContain(Assert.Single(trace.Attempts[0].OutputKeys), trace.Conversation);
        Assert.Equal(trace.Attempts[1].InputKeys.Concat(trace.Attempts[1].OutputKeys), trace.Conversation);
        Assert.Equal("retry", trace.History[1].InferenceId);
        Assert.Equal(5UL, trace.History[1].AcceptedAt);
        Assert.Equal(2, trace.History.Count);
        Assert.Equal("remote", trace.Attempts[1].Diagnostic.UpstreamRequestId);
        Assert.Equal("response", trace.Attempts[1].Diagnostic.ResponseId);
        Assert.Equal(2d, trace.Attempts[1].Diagnostic.ElapsedMilliseconds);
        Assert.DoesNotContain("private", trace.Attempts[1].ToString());
    }

    [Fact]
    public void LateResponseBindsOnlyToCheckpointInput()
    {
        var trace = Read(Start, Compact, End);
        Assert.Equal(3, trace.History.Count);
        Assert.Equal("first", trace.History[1].InferenceId);
        Assert.Equal("reset", trace.History[2].ReplacementFor);
        Assert.Null(trace.History[2].InferenceId);
        Assert.Equal(1, trace.History[2].Generation);
    }

    [Fact]
    public void ForkPrefillHasNoParentSamplingIdentity()
    {
        var bodies = Bodies();
        bodies["child"] = Json("""{"input":[{"type":"message","id":"answer"}]}""");
        var child = Start.Replace("first", "next", StringComparison.Ordinal)
            .Replace("root", "child", StringComparison.Ordinal).Replace("\"q\"", "\"child\"", StringComparison.Ordinal);
        var trace = CodexRolloutTrace.Read(Json(Manifest),
            [.. Entries(Start, End), Event(4, child, "child"), Event(5, Accepted)], bodies);
        Assert.NotEqual(Assert.Single(trace.Attempts[0].OutputKeys), Assert.Single(trace.Attempts[1].InputKeys));
        Assert.Equal(trace.History[1].Key, trace.Attempts[1].InputKeys[0]);
        Assert.Null(trace.History[1].AcceptedAtUnixMs);
        Assert.Null(trace.History[1].InferenceId);
        Assert.Null(trace.History[1].AcceptedAt);
        Assert.Equal("first", trace.History[2].InferenceId);
    }

    [Theory]
    [InlineData("function_call_output")]
    [InlineData("custom_tool_call_output")]
    public void AcceptedToolSurvivesAndReusesStrippedIdentity(string type)
    {
        var before = Assert.Single(Read(Tool).History);
        Assert.Equal("tc", before.ToolCallId);
        var bodies = Bodies();
        bodies["q"] = Json($$$"""{"input":[{"type":"{{{type}}}","output":"trimmed"}]}""");
        var request = Start.Insert(1, "\"stripped_tool_output_ids\":[[0,\"out\"]],");
        Assert.Equal(before, Assert.Single(CodexRolloutTrace.Read(Json(Manifest), Entries(Tool, request), bodies).History));
    }

    [Theory]
    [InlineData("inference_cancelled")]
    [InlineData("inference_failed")]
    public void TerminalDoesNotImplyAcceptance(string kind)
    {
        var terminal = End.Replace("inference_completed", kind, StringComparison.Ordinal)
            .Replace("response_payload", "partial_response_payload", StringComparison.Ordinal);
        var trace = Read(Start, terminal);
        Assert.Equal(kind, Assert.Single(trace.Attempts).Diagnostic.Phase);
        Assert.Equal("question", Assert.Single(trace.History).ItemId);
        Assert.False(trace.RecordingCompleted);
    }

    [Theory]
    [InlineData("3", "4")]
    [InlineData("3", "2")]
    [InlineData("trace.jsonl", "../trace.jsonl")]
    [InlineData("payloads", "outside")]
    public void RejectsManifestMismatch(string from, string to) =>
        Assert.Throws<InvalidDataException>(() =>
            CodexRolloutTrace.Read(Json(Manifest.Replace(from, to, StringComparison.Ordinal)), Entries(), Bodies()));

    [Fact]
    public void RejectsSequenceGap() => Assert.Throws<InvalidDataException>(() =>
        CodexRolloutTrace.Read(Json(Manifest), [Event(1, Begin), Event(3, Start)], Bodies()));

    [Fact]
    public void RejectsDuplicateTerminal() => Assert.Throws<InvalidDataException>(() => Read(Start, End, End));

    [Fact]
    public void RejectsAfterSeal() => Assert.Throws<InvalidDataException>(() => Read(Done, Accepted));

    [Fact]
    public void RejectsIncompleteBody() => Assert.Throws<InvalidDataException>(() =>
        Read(Start.Replace("\"shard\":1", "\"capture\":{\"status\":\"truncated\"}", StringComparison.Ordinal)));

    private static byte[] Shard()
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        foreach (var (id, value) in new[] { ("q", Input), ("a", Output), ("layout", """["[","]"]""") })
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            writer.Write((ushort)id.Length);
            writer.Write((ulong)bytes.Length);
            writer.Write(Encoding.UTF8.GetBytes(id));
            writer.Write(bytes);
        }
        return output.ToArray();
    }

    [Fact]
    public void NestedFragmentsRespectExpansionBudget()
    {
        var records = new Dictionary<(long, string), ReadOnlyMemory<byte>>();
        CodexRolloutTrace.IndexShard(1, Shard(), records);
        var reference = Json("""{"raw_payload_id":"layout","shard":1,"parts":[{"raw_payload_id":"q","shard":1}]}""");
        using var buffer = new MemoryStream();
        var budget = Input.Length + 2;
        CodexRolloutTrace.Expand(reference, records, buffer, ref budget);
        Assert.Equal("[" + Input + "]", Encoding.UTF8.GetString(buffer.ToArray()));
        Assert.Equal(0, budget);
        Assert.Throws<InvalidDataException>(() => CodexRolloutTrace.Expand(reference, records, buffer, ref budget));
    }

    [Fact]
    public void SealedShardRejectsPartialBody() =>
        Assert.Throws<InvalidDataException>(() => CodexRolloutTrace.IndexShard(1, Shard()[..^1], new()));

    [Fact]
    public async Task ReadCompressedBundle()
    {
        var path = OperatingSystem.IsMacOS() ? "/opt/homebrew/opt/zstd/lib/libzstd.dylib" :
            OperatingSystem.IsLinux() ? "/usr/lib/x86_64-linux-gnu/libzstd.so.1" : "";
        Assert.SkipUnless(File.Exists(path), "Requires an installed libzstd.");
        var ct = TestContext.Current.CancellationToken;
        await using var codec = CodexRolloutZstandard.Open(path);
        using var input = new MemoryStream(Shard());
        using var encoded = new MemoryStream();
        await codec.EncodeAsync(input, encoded, 4096, 4096, ct);
        encoded.Position = 0;
        var trace = await CodexRolloutTrace.ReadBundleAsync(Json(Manifest), Entries(Start, End, Accepted, Done),
            new Dictionary<long, Stream> { [1] = encoded }, codec, 4096, ct);
        Assert.Equal("first", trace.History[1].InferenceId);
        Assert.True(encoded.CanRead);
    }

    private const string Turn = """{"type":"codex_turn_started","thread_id":"root","codex_turn_id":"turn"}""";
    private const string Finished = """{"type":"codex_turn_ended","codex_turn_id":"turn","status":"completed"}""";
    private static string Sample => Start.Insert(1, "\"codex_turn_id\":\"turn\",");

    [Theory]
    [InlineData("completed", "inference_cancelled")]
    [InlineData("cancelled", "inference_cancelled")]
    [InlineData("aborted", "inference_aborted")]
    [InlineData("failed", "inference_failed")]
    public void CloseAtTurnBoundaryPreservingLateServerEvidence(string status, string phase)
    {
        var trace = Read(Turn, Sample, Finished.Replace("completed", status, StringComparison.Ordinal), End);
        var attempt = Assert.Single(trace.Attempts);
        Assert.True(attempt.ClosedByTurn);
        Assert.Equal(phase, attempt.Diagnostic.Phase);
        Assert.Equal(1d, attempt.Diagnostic.ElapsedMilliseconds);
        Assert.Equal("turn", attempt.TurnId);
        Assert.Equal("remote", attempt.Diagnostic.UpstreamRequestId);
        Assert.Equal("answer", Assert.Single(attempt.OutputIds));
    }

    [Fact]
    public void ClosingTurnLeavesAlreadyCompletedCallIntact()
    {
        var trace = Read(Turn, Sample, End, Sample.Replace("first", "retry", StringComparison.Ordinal), Finished);
        Assert.False(trace.Attempts[0].ClosedByTurn);
        Assert.True(trace.Attempts[1].ClosedByTurn);
        Assert.Equal("inference_completed", trace.Attempts[0].Diagnostic.Phase);
    }

    [Fact]
    public void TurnCannotOwnAnotherThreadsCall() =>
        Assert.Throws<InvalidDataException>(() => CodexRolloutTrace.Read(Json(Manifest), [Event(1, Begin), Event(2, Turn.Replace("root", "other", StringComparison.Ordinal), "other"), Event(3, Sample)], Bodies()));

    [Fact]
    public void UnknownTurnRejected() => Assert.Throws<InvalidDataException>(() => Read(Sample));

    [Fact]
    public void EndedTurnRejected() => Assert.Throws<InvalidDataException>(() => Read(Turn, Finished, Sample));

    [Fact]
    public void RepeatedTurnEndRejected() => Assert.Throws<InvalidDataException>(() => Read(Turn, Finished, Finished));

    [Theory]
    [InlineData("omitted")]
    [InlineData("truncated")]
    public void CappedReceiptPreservesAcceptance(string status)
    {
        var capped = Tool.Replace("\"raw_payload_id\":\"tool\"",
            "\"raw_payload_id\":\"missing\",\"capture\":{\"status\":\"" + status + "\"}", StringComparison.Ordinal);
        var item = Assert.Single(Read(capped).History);
        Assert.Equal("out", item.ItemId);
        Assert.Equal(2UL, item.AcceptedAt);
    }

    [Fact]
    public void WarmupSuppliesActualPrefillInsteadOfEmptyDelta()
    {
        var bodies = Bodies();
        bodies["delta"] = Json("""{"input":[]}""");
        var call = Start.Replace("\"q\"", "\"delta\"", StringComparison.Ordinal)
            .Insert(1, "\"warmup_context_payload\":{\"raw_payload_id\":\"q\"},");
        var trace = CodexRolloutTrace.Read(Json(Manifest), Entries(call), bodies);
        Assert.Equal("question", Assert.Single(Assert.Single(trace.Attempts).InputIds));
    }

    [Fact]
    public void RequestOrderRemainsIndependentOfReceiptOrder()
    {
        var bodies = Bodies();
        bodies["q"] = Json("""{"input":[{"id":"a","type":"message"},{"id":"out","type":"function_call_output"}]}""");
        var trace = CodexRolloutTrace.Read(Json(Manifest), Entries(Tool, Start), bodies);
        Assert.Equal(new[] { "a", "out" }, Assert.Single(trace.Attempts).InputIds);
        Assert.Equal("out", trace.History[0].ItemId);
    }

    [Fact]
    public void FirstAcceptanceWinsAcrossClockRegressionAndMetadataIsLocal()
    {
        var accepted = Accepted.Insert(1, "\"internal_chat_message_metadata_passthrough\":{\"turn_id\":\"private\"},");
        var duplicate = Event(6, accepted.Replace("private", "later", StringComparison.Ordinal));
        var reversed = Json(duplicate.GetRawText().Replace("\"wall_time_unix_ms\":6", "\"wall_time_unix_ms\":1", StringComparison.Ordinal));
        JsonElement[] events = [.. Entries(Turn, Sample, End),
            Json(Event(5, accepted).GetRawText().Insert(1, "\"codex_turn_id\":\"turn\",")), reversed];
        var local = CodexRolloutTrace.Read(Json(Manifest), events, Bodies(), retainAcceptanceMetadata: true);
        var item = local.History[1];
        Assert.Equal(5UL, item.AcceptedAt);
        Assert.Equal(5L, item.AcceptedAtUnixMs);
        Assert.Equal("turn", item.AcceptedTurnId);
        Assert.True(local.TryGetAcceptanceMetadata("root", "answer", out var annotation));
        Assert.Equal("private", annotation.GetProperty("turn_id").GetString());
        Assert.False(local.TryGetAcceptanceMetadata("child", "answer", out _));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(local));
        Assert.False(CodexRolloutTrace.Read(Json(Manifest), events, Bodies()).TryGetAcceptanceMetadata("root", "answer", out _));
    }

    [Fact]
    public void DuplicateReceiptCanSupplyTheFirstAvailableAnnotation()
    {
        var annotated = Accepted.Insert(1, "\"internal_chat_message_metadata_passthrough\":{\"turn_id\":\"turn\"},");
        var trace = CodexRolloutTrace.Read(Json(Manifest), Entries(Accepted, annotated), Bodies(), true);
        Assert.True(trace.TryGetAcceptanceMetadata("root", "answer", out _));
        Assert.Equal(2L, Assert.Single(trace.History).AcceptedAtUnixMs);
    }

    [Fact]
    public void CrossThreadReceiptCannotClaimAnotherTurn()
    {
        var misplaced = Json(Event(3, Accepted, "child").GetRawText().Insert(1, "\"codex_turn_id\":\"turn\","));
        Assert.Throws<InvalidDataException>(() =>
            CodexRolloutTrace.Read(Json(Manifest), [.. Entries(Turn), misplaced], Bodies()));
    }

    [Fact]
    public void CompactionSeparatesIdenticalWireIdsFromMarkerAndSubsequentRequest()
    {
        var bodies = Bodies();
        bodies["later"] = Json("""{"input":[{"type":"message","id":"answer"}]}""");
        var later = Start.Replace("first", "later", StringComparison.Ordinal)
            .Replace("\"q\"", "\"later\"", StringComparison.Ordinal);
        var trace = CodexRolloutTrace.Read(Json(Manifest), Entries(Start,
            Compact.Replace("reset", "answer", StringComparison.Ordinal), End, later), bodies);
        var checkpoint = Assert.Single(trace.Compactions);
        Assert.Equal(3UL, checkpoint.Sequence);
        Assert.True(checkpoint.Marker.IsMarker);
        Assert.NotEqual(checkpoint.Marker, Assert.Single(checkpoint.Input));
        Assert.Equal(trace.Attempts[0].OutputKeys, checkpoint.Input);
        Assert.Equal(trace.Attempts[1].InputKeys, checkpoint.Replacement);
        Assert.NotEqual(checkpoint.Input[0], checkpoint.Replacement[0]);
        Assert.Equal(new[] { trace.History[0].Key, checkpoint.Input[0], checkpoint.Marker,
            checkpoint.Replacement[0] }, trace.Conversation);
        Assert.Null(trace.History[2].InferenceId);
    }

    [Fact]
    public void AcceptanceSurvivesReplacementWithoutCopyingItsProducer()
    {
        var trace = Read(Start, End, Accepted, Compact, Accepted);
        Assert.Equal(3, trace.History.Count);
        Assert.Equal(4UL, trace.History[2].AcceptedAt);
        Assert.Equal(4L, trace.History[2].AcceptedAtUnixMs);
        Assert.Null(trace.History[2].InferenceId);
        Assert.Equal("first", trace.History[1].InferenceId);
    }

    [Fact]
    public void DuplicateReceiptAfterRemovalDoesNotResurrectHistory()
    {
        var bodies = Bodies();
        bodies["c"] = Json("""{"input_history":[{"id":"answer","type":"message"}],"replacement_history":[]}""");
        var trace = CodexRolloutTrace.Read(Json(Manifest), Entries(Accepted, Compact, Accepted), bodies);
        Assert.Equal(0, Assert.Single(trace.History).Generation);
        Assert.True(trace.Conversation[^1].IsMarker);
    }

    [Fact]
    public void ConsecutiveCheckpointsPreserveReplacementIdentity()
    {
        var trace = Read(Compact, Compact.Replace("reset", "next", StringComparison.Ordinal));
        Assert.Equal(trace.Compactions[0].Replacement, trace.Compactions[1].Input);
        Assert.Equal(2, Assert.Single(trace.Compactions[1].Replacement).Generation);
        Assert.Equal("reset", trace.History[1].ReplacementFor);
        Assert.Equal("next", trace.History[2].ReplacementFor);
    }

    [Fact]
    public void LateTerminalReusesRequestSightingWithoutChangingInputOrder()
    {
        var bodies = Bodies();
        bodies["later"] = Json("""{"input":[{"type":"message","id":"question"},{"type":"message","id":"answer"}]}""");
        var later = Start.Replace("first", "later", StringComparison.Ordinal).Replace("\"q\"", "\"later\"", StringComparison.Ordinal);
        var trace = CodexRolloutTrace.Read(Json(Manifest), Entries(Start, later, End), bodies);
        Assert.Equal(trace.Attempts[1].InputKeys[1], Assert.Single(trace.Attempts[0].OutputKeys));
        Assert.Equal(trace.Attempts[1].InputKeys, trace.Conversation);
        Assert.Equal("first", trace.History[1].InferenceId);
    }

    private static CodexRolloutTrace WithOutputs(Dictionary<string, JsonElement> bodies, params string[] events) =>
        CodexRolloutTrace.Read(Json(Manifest), Entries(events), bodies,
            retainAcceptanceMetadata: false, retainToolOutputs: true);

    [Fact]
    public void AcceptedResultsSurviveWithoutInferenceAndReuseTheirIds()
    {
        var bodies = Bodies();
        var custom = Tool.Replace("\"out\"", "\"other\"", StringComparison.Ordinal)
            .Replace("\"tool\"", "\"custom\"", StringComparison.Ordinal);
        bodies["custom"] = Json("""{"type":"custom_tool_call_output","id":"other","output":"full custom"}""");
        bodies["q"] = Json("""
            {"input":[{"type":"function_call_output","id":"out","output":"trimmed"},
                      {"type":"custom_tool_call_output","id":"other","output":"trimmed custom"}]}
            """);
        var before = WithOutputs(bodies, Tool, custom);
        Assert.Empty(before.Attempts);
        Assert.Equal(2, before.Conversation.Count);
        var after = WithOutputs(bodies, Tool, custom, Start);
        Assert.Equal(before.Conversation, after.Conversation);
        Assert.Equal(before.Conversation, Assert.Single(after.Attempts).InputKeys);
        for (var i = 0; i < 2; i++)
        {
            var key = before.Conversation[i];
            Assert.Equal((ulong)i + 2, before.History[i].AcceptedAt);
            Assert.Equal(before.History[i].AcceptedAt, after.History[i].AcceptedAt);
            Assert.True(before.TryGetToolOutput(key, out var full));
            Assert.True(after.TryGetToolOutput(key, out var trimmed));
            Assert.Equal(i == 0 ? "private" : "full custom", full.GetString());
            Assert.Equal(i == 0 ? "trimmed" : "trimmed custom", trimmed.GetString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InjectedResultsFollowWireOrderRegardlessOfAcceptanceOrder(bool acceptFirst)
    {
        var bodies = Bodies();
        bodies["q"] = Json("""
            {"input":[{"type":"function_call_output","id":"inherited","output":"same"},
                      {"type":"message","id":"context"},
                      {"type":"function_call_output","output":"same"}]}
            """);
        var start = Start.Insert(1, "\"stripped_tool_output_ids\":[[2,\"out\"]],");
        var trace = WithOutputs(bodies, acceptFirst ? [Tool, start] : [start, Tool]);
        Assert.Equal(Assert.Single(trace.Attempts).InputKeys, trace.Conversation);
        Assert.Equal(new[] { "inherited", "context", "out" }, trace.Conversation.Select(k => k.Id));
        Assert.Null(Assert.Single(trace.History, h => h.ItemId == "inherited").AcceptedAt);
        Assert.NotNull(Assert.Single(trace.History, h => h.ItemId == "out").AcceptedAt);
        Assert.True(trace.TryGetToolOutput(trace.Conversation[2], out var value));
        Assert.Equal("same", value.GetString());
        Assert.False(bodies["q"].GetProperty("input")[2].TryGetProperty("id", out _));
    }

    [Fact]
    public void OutputRetentionRequiresSeparateOptIn()
    {
        var trace = CodexRolloutTrace.Read(Json(Manifest), Entries(Tool), Bodies(), retainAcceptanceMetadata: true);
        Assert.False(trace.TryGetToolOutput(Assert.Single(trace.Conversation), out _));
        var local = WithOutputs(Bodies(), Tool);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(local));
        Assert.DoesNotContain("private", local.ToString() ?? "");
    }

    [Fact]
    public void NoCrossThreadOrMarkerLookup()
    {
        var local = WithOutputs(Bodies(), Tool);
        var key = Assert.Single(local.Conversation);
        Assert.False(local.TryGetToolOutput(key with { ThreadId = "child" }, out _));
        Assert.False(local.TryGetToolOutput(key with { IsMarker = true }, out _));
    }

    [Fact]
    public void RepeatedRequestsKeepOneResultAndTheLatestSnapshot()
    {
        var bodies = Bodies();
        bodies["q"] = Json("""{"input":[{"type":"function_call_output","id":"out","output":"earlier"}]}""");
        bodies["next"] = Json("""{"input":[{"type":"function_call_output","id":"out","output":[{"text":"latest"}]}]}""");
        var next = Start.Replace("first", "next", StringComparison.Ordinal).Replace("\"q\"", "\"next\"", StringComparison.Ordinal);
        var trace = WithOutputs(bodies, Tool, Start, next, Tool);
        Assert.True(trace.TryGetToolOutput(Assert.Single(trace.Conversation), out var output));
        Assert.Equal("latest", output[0].GetProperty("text").GetString());
        Assert.Equal(2UL, Assert.Single(trace.History).AcceptedAt);
    }

    [Fact]
    public void ReplacementSnapshotsDoNotRewriteTheInputGeneration()
    {
        var bodies = Bodies();
        bodies["c"] = Json("""
            {"input_history":[{"type":"function_call_output","id":"out","output":"input"}],
             "replacement_history":[{"type":"function_call_output","id":"out","output":"summary"}]}
            """);
        var trace = WithOutputs(bodies, Tool, Compact);
        var checkpoint = Assert.Single(trace.Compactions);
        Assert.True(trace.TryGetToolOutput(Assert.Single(checkpoint.Input), out var input));
        Assert.True(trace.TryGetToolOutput(Assert.Single(checkpoint.Replacement), out var replacement));
        Assert.Equal("input", input.GetString());
        Assert.Equal("summary", replacement.GetString());
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("omitted")]
    public void IncompleteReceiptsDoNotInventOutputs(string status)
    {
        var receipt = Tool.Replace("\"raw_payload_id\":\"tool\"",
            "\"capture\":{\"status\":\"" + status + "\"}", StringComparison.Ordinal);
        var trace = WithOutputs(Bodies(), receipt);
        Assert.False(trace.TryGetToolOutput(Assert.Single(trace.Conversation), out _));
        Assert.Equal(2UL, Assert.Single(trace.History).AcceptedAt);
    }

    [Fact]
    public void InferenceOutputWithoutAcceptanceIsNotARetainedToolResult()
    {
        var bodies = Bodies();
        bodies["a"] = Json("""{"output_items":[{"id":"out","type":"function_call_output","output":"private"}]}""");
        var trace = WithOutputs(bodies, Start, End);
        Assert.False(trace.TryGetToolOutput(Assert.Single(Assert.Single(trace.Attempts).OutputKeys), out _));
    }
}
