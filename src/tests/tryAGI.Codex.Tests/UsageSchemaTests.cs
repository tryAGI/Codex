using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class UsageSchemaTests
{
    [Fact]
    public void PreservesTypesBooleansAndUnknownNumbersWithoutPrivateValues()
    {
        using var payload = JsonDocument.Parse("""
            {"type":"session.usage.updated","usage":{"audio_duration_ms":12.5,"settled":false,
            "status":"private billing value","future":1e100,"signed":-2,"unknown":null,
            "details":[{"secret":"private array value"}]},"usage_limit":{"allowed":true},
            "context_window":{"usage_ratio":0.25},"transcript":"private transcript",
            "session":{"token":"private token"}}
            """);
        var at = DateTimeOffset.UtcNow;
        var snapshot = Assert.IsType<CodexUsageSchemaSnapshot>(CodexUsageSchema.ObserveSession(payload.RootElement, at));
        Assert.Equal(at, snapshot.ObservedAt);
        Assert.False(snapshot.Truncated);
        var fields = snapshot.Fields.ToDictionary(f => f.Path);
        Assert.Equal(12.5m, fields["usage.audio_duration_ms"].Number);
        Assert.False(fields["usage.settled"].Boolean);
        Assert.True(fields["usage_limit.allowed"].Boolean);
        Assert.Null(fields["usage.future"].Number);
        Assert.Equal("1e100", fields["usage.future"].NumberLiteral);
        Assert.Equal("number", fields["usage.future"].Kind);
        Assert.Equal(-2m, fields["usage.signed"].Number);
        Assert.Equal("null", fields["usage.unknown"].Kind);
        Assert.Equal(1, fields["usage.details"].ArrayLength);
        Assert.Equal("object", fields["usage.details[0]"].Kind);
        Assert.False(fields.ContainsKey("usage.details[0].secret"));
        Assert.Equal(1, snapshot.SensitiveFieldsOmitted);
        Assert.Equal(21, fields["usage.status"].StringLength);
        var encoded = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("private", encoded);
        Assert.DoesNotContain("transcript", encoded);
        Assert.DoesNotContain("token", encoded);
        Assert.Equal(snapshot.Fields, JsonSerializer.Deserialize<CodexUsageSchemaSnapshot>(encoded)?.Fields);
    }

    [Fact]
    public void PerModelArraysAndNewRootAccountingFieldsRetainNestedEvidence()
    {
        using var payload = JsonDocument.Parse("""
            {"type":"session.usage.updated","usage":{"backend_model_usage":[
              {"model":"gpt-live-1.1-codex","usage":{"input_tokens":42,"cached_tokens":20,"credits":0.125}},
              {"model":"gpt-6-luna","usage":{"output_tokens":7,"credits":null}}]},
              "billing":{"credits_used":2.25},"remaining_credits":9.5,"future_counter":12,
              "usage_limit":{"status":"limited"},"transcript":"private text"}
            """);
        var snapshot = Assert.IsType<CodexUsageSchemaSnapshot>(CodexUsageSchema.ObserveSession(payload.RootElement, DateTimeOffset.UtcNow));
        var fields = snapshot.Fields.ToDictionary(f => f.Path);
        Assert.False(snapshot.Truncated);
        Assert.Equal("gpt-live-1.1-codex", fields["usage.backend_model_usage[0].model"].StringValue);
        Assert.Equal(42m, fields["usage.backend_model_usage[0].usage.input_tokens"].Number);
        Assert.Equal(20m, fields["usage.backend_model_usage[0].usage.cached_tokens"].Number);
        Assert.Equal(.125m, fields["usage.backend_model_usage[0].usage.credits"].Number);
        Assert.Equal("null", fields["usage.backend_model_usage[1].usage.credits"].Kind);
        Assert.Equal(2.25m, fields["billing.credits_used"].Number);
        Assert.Equal(9.5m, fields["remaining_credits"].Number);
        Assert.Equal(12m, fields["future_counter"].Number);
        Assert.Equal("limited", fields["usage_limit.status"].StringValue);
        Assert.DoesNotContain("private text", JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public void ResponseAccountingPreservesNewFieldsButNotResponseBody()
    {
        using var payload = JsonDocument.Parse("""
            {"type":"response.event","event":{"type":"response.done","response":{
              "id":"resp_1","model":"gpt-6-luna","status":"completed",
              "output":[{"text":"private output"}],"usage":{"input_tokens":10,
                "input_tokens_details":{"cached_tokens":3},"credits":0.123456789012345678901234567890123,
                "future":[1,null,false]}}}}
            """);
        var snapshot = Assert.IsType<CodexUsageSchemaSnapshot>(CodexUsageSchema.ObserveResponse(payload.RootElement, DateTimeOffset.UtcNow));
        var fields = snapshot.Fields.ToDictionary(f => f.Path);
        Assert.Equal("response.done", snapshot.EventType);
        Assert.Equal("gpt-6-luna", fields["response.model"].StringValue);
        Assert.Equal(3m, fields["response.usage.input_tokens_details.cached_tokens"].Number);
        Assert.Equal("0.123456789012345678901234567890123", fields["response.usage.credits"].NumberLiteral);
        Assert.Equal("null", fields["response.usage.future[1]"].Kind);
        Assert.False(fields["response.usage.future[2]"].Boolean);
        Assert.DoesNotContain(snapshot.Fields, f => f.Path.StartsWith("response.output", StringComparison.Ordinal));
        Assert.DoesNotContain("private output", JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public void ArrayTraversalSharesGlobalBounds()
    {
        var elements = string.Join(',', Enumerable.Repeat("{\"model\":\"gpt-6-luna\",\"tokens\":5}", 1000));
        using var payload = JsonDocument.Parse("{\"type\":\"session.usage.updated\",\"usage\":{\"backend_model_usage\":[" + elements + "]}}");
        var snapshot = Assert.IsType<CodexUsageSchemaSnapshot>(CodexUsageSchema.ObserveSession(payload.RootElement, DateTimeOffset.UtcNow));
        Assert.True(snapshot.Truncated);
        Assert.Equal(CodexUsageSchema.MaximumFields, snapshot.Fields.Length);
        Assert.True(snapshot.Fields.Sum(f => f.Path.Length) <= CodexUsageSchema.MaximumPathCharacters);
    }

    [Fact]
    public void AppServerAndReasoningShareBoundsWithoutConflatingUsageScopes()
    {
        using var app = JsonDocument.Parse("""
            {"tokenUsage":{"last":{"inputTokens":12,"credits":0.125},
             "total":{"inputTokens":120,"credits":1.5},"modelContextWindow":256},
             "rateLimits":{"primary":{"usedPercent":10},"credits":{"balance":"3.25"}},
             "private_text":"private"}
            """);
        var at = DateTimeOffset.UtcNow;
        var snapshot = Assert.IsType<CodexUsageSchemaSnapshot>(CodexUsageSchema.ObserveAppServer("thread/tokenUsage/updated", app.RootElement, at));
        Assert.Equal("thread/tokenUsage/updated", snapshot.EventType);
        Assert.Equal(12m, snapshot.Fields.Single(f => f.Path == "tokenUsage.last.inputTokens").Number);
        Assert.Equal(120m, snapshot.Fields.Single(f => f.Path == "tokenUsage.total.inputTokens").Number);
        Assert.Equal("3.25", snapshot.Fields.Single(f => f.Path == "rateLimits.credits.balance").StringValue);
        Assert.Null(CodexUsageSchema.ObserveAppServer("item/agentMessage/delta", app.RootElement, at));
        using var response = JsonDocument.Parse("""
            {"status":"completed","model":"gpt-6-luna","usage":{"credits":1e100,"extra":[true,null,1]},
              "output":[{"text":"private output"}]}
            """);
        var reasoning = Assert.IsType<CodexUsageSchemaSnapshot>(CodexUsageSchema.ObserveReasoningResponse(response.RootElement, at));
        Assert.Equal("native.reasoning.usage", reasoning.EventType);
        Assert.Equal("1e100", reasoning.Fields.Single(f => f.Path == "response.usage.credits").NumberLiteral);
        Assert.True(reasoning.Fields.Single(f => f.Path == "response.usage.extra[0]").Boolean);
        Assert.DoesNotContain("private output", JsonSerializer.Serialize(reasoning));
    }

    [Fact]
    public void BareCloseIsAnEmptyObservationRatherThanFinalBilling()
    {
        using var payload = JsonDocument.Parse("""{"type":"session.closed"}""");
        var snapshot = Assert.IsType<CodexUsageSchemaSnapshot>(CodexUsageSchema.ObserveSession(payload.RootElement, DateTimeOffset.UtcNow));
        Assert.Empty(snapshot.Fields);
        Assert.Equal("session.closed", snapshot.EventType);
        Assert.False(snapshot.Truncated);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"type\":false}")]
    [InlineData("{\"type\":\"response.completed\",\"usage\":{\"settled\":true}}")]
    public void DoesNotInterpretUnrelatedEvents(string json)
    {
        using var payload = JsonDocument.Parse(json);
        Assert.Null(CodexUsageSchema.ObserveSession(payload.RootElement, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void GlobalFieldAndPathBoundsAreVisible()
    {
        var counters = string.Join(',', Enumerable.Range(0, 1000).Select(i => $"\"metric_{i}\":true"));
        using var payload = JsonDocument.Parse("{\"type\":\"session.usage.updated\",\"usage\":{" + counters + "}}");
        var snapshot = Assert.IsType<CodexUsageSchemaSnapshot>(CodexUsageSchema.ObserveSession(payload.RootElement, DateTimeOffset.UtcNow));
        Assert.True(snapshot.Truncated);
        Assert.Equal(CodexUsageSchema.MaximumFields, snapshot.Fields.Length);
        Assert.True(snapshot.Fields.Sum(f => f.Path.Length) <= CodexUsageSchema.MaximumPathCharacters);
    }

    [Fact]
    public void RejectsAmbiguousPathsAndReportsDepthOrNameLoss()
    {
        using var payload = JsonDocument.Parse("""
            {"type":"session.closed","usage":{"a":true,"a":false,"a.b":42,
            "deep":{"a":{"b":{"c":{"d":{"f":{"g":{"h":{"i":{"e":true}}}}}}}}}}}
            """);
        var snapshot = Assert.IsType<CodexUsageSchemaSnapshot>(CodexUsageSchema.ObserveSession(payload.RootElement, DateTimeOffset.UtcNow));
        Assert.True(snapshot.Truncated);
        Assert.True(Assert.Single(snapshot.Fields, f => f.Path == "usage.a").Boolean);
        Assert.DoesNotContain(snapshot.Fields, f => f.Path == "usage.a.b" || f.Path.EndsWith(".e", StringComparison.Ordinal));
    }

    [Fact]
    public void ObservedUsagePreservesRustTokenCountEnvelope()
    {
        using var payload = JsonDocument.Parse("""
            {"type":"token_count","info":{"total_token_usage":{"input_tokens":9},
            "last_token_usage":{"output_tokens":2},"model_context_window":1000}}
            """);
        var observed = Assert.IsType<CodexObservedUsage>(CodexObservedUsage.Read(payload.RootElement));
        var schema = Assert.IsType<CodexUsageSchemaSnapshot>(observed.Schema);
        Assert.Equal(9m, Assert.Single(schema.Fields, field => field.Path == "info.total_token_usage.input_tokens").Number);
        Assert.Equal(2m, Assert.Single(schema.Fields, field => field.Path == "info.last_token_usage.output_tokens").Number);
    }
}
