using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexCodeModeRuntime
{
    /// <summary>Opt in to local discovery for the explicitly registered CodeModeOnly
    /// functions.tool_search function. The callback further restricts visibility for this
    /// execution. Ordinary session authorization still runs for search and every nested call.
    /// With no policy, the host executor keeps ownership of all registered tools.</summary>
    public Func<CodexCodeModeInvocation, CodexToolIdentity, bool>? NestedSearchVisibility { get; init; }

    /// <summary>Register this function on a trusted host to enable nested discovery.
    /// Enabling the visibility policy alone does not register a tool.</summary>
    public static CodexRegisteredTool NestedSearchTool()
    {
        using var definition = JsonDocument.Parse("""
            {"type":"function","name":"tool_search","description":"Search available tools by keyword.",
             "parameters":{"type":"object","additionalProperties":false,"required":["query"],
             "properties":{"query":{"type":"string","minLength":1,"maxLength":4096},
             "limit":{"type":"integer","minimum":1,"maximum":128}}}}
            """);
        return new(new(null, "tool_search"), definition.RootElement.Clone(), CodexToolExposure.CodeModeOnly);
    }

    private Func<CodexCodeModeInvocation, CancellationToken, Task<CodexToolOutput>> BindNestedSearch(
        CodexToolRegistry registry, IReadOnlyList<CodexCodeModeWireTool> tools,
        Func<CodexCodeModeInvocation, CancellationToken, Task<CodexToolOutput>> execute)
    {
        if (NestedSearchVisibility is not { } visible) return execute;
        var expected = NestedSearchTool();
        var registration = registry.Registrations.SingleOrDefault(tool => tool.Identity == expected.Identity);
        if (registration is null) return execute;
        if (registration.Exposure != expected.Exposure || !JsonElement.DeepEquals(registration.Definition, expected.Definition))
            throw new InvalidOperationException("Nested discovery conflicts with a registered function.");
        var catalog = tools.ToDictionary(tool => tool.Identity);
        return (invocation, ct) =>
        {
            var tool = invocation.Callback.Tool;
            if (tool.Name != expected.Identity.Name ||
                CodexToolCalls.NormalizeNamespace(tool.Namespace) != expected.Identity.Namespace)
                return execute(invocation, ct);
            ct.ThrowIfCancellationRequested();
            if (tool.Kind != CodexToolCallKind.Function || tool.Input.Length > 32768)
                throw new CodexProtocolException("Invalid nested discovery input.");
            using var document = JsonDocument.Parse(tool.Input);
            var args = document.RootElement;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (args.ValueKind != JsonValueKind.Object ||
                args.EnumerateObject().Any(p => p.Name is not ("query" or "limit") || !keys.Add(p.Name)) ||
                CodexRealtimeProtocol.Text(args, "query") is not { Length: > 0 and <= 4096 } query ||
                string.IsNullOrWhiteSpace(query))
                throw new CodexProtocolException("Invalid nested discovery query.");
            var limit = CodexToolRegistry.DefaultSearchLimit;
            if (args.TryGetProperty("limit", out var count) && count.ValueKind != JsonValueKind.Null &&
                (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out limit) || limit is < 1 or > 128))
                throw new CodexProtocolException("Invalid nested discovery limit.");
            var matches = registry.SearchNested(query.Trim(), identity =>
            {
                ct.ThrowIfCancellationRequested();
                return catalog.ContainsKey(identity) && visible(invocation, identity);
            }, limit);
            var results = new JsonArray();
            foreach (var match in matches)
            {
                var wire = catalog[match.Identity];
                results.Add((JsonNode)new JsonObject { ["name"] = wire.CallableName, ["description"] = wire.Description });
            }
            ct.ThrowIfCancellationRequested();
            var output = new JsonObject { ["tools"] = results };
            return Task.FromResult(new CodexToolOutput(output.ToJsonString()));
        };
    }
}
