using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexMcpClient
{
    private const string TasksExtension = "io.modelcontextprotocol/tasks";
    private readonly ConcurrentDictionary<string, byte> activeTasks = new(StringComparer.Ordinal);

    /// <summary>Opt into modern tool tasks for this call only. The peer must offer the tasks
    /// extension. Each poll, input update and cancellation is independently authorized.
    /// The deadline covers the whole operation, including host prompts. Cleanup after a
    /// local failure attempts one bounded cancellation without replaying the tool.</summary>
    public async Task<JsonElement> CallToolWithTasksAsync(string name, JsonElement? arguments,
        TimeSpan operationTimeout, Func<CodexMcpInputRound, CancellationToken, Task<JsonElement?>>? resolveInput = null,
        JsonElement? metadata = null, int maximumRounds = 8, CancellationToken cancellationToken = default)
    {
        if (operationTimeout <= TimeSpan.Zero || operationTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(operationTimeout));
        if (ServerInfo is not { ProtocolVersion: ModernProtocolVersion } server ||
            !server.Capabilities.TryGetProperty("extensions", out var extensions) ||
            extensions.ValueKind != JsonValueKind.Object ||
            !extensions.TryGetProperty(TasksExtension, out var tasks) || tasks.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("The MCP peer did not negotiate tool tasks.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop);
        deadline.CancelAfter(operationTimeout);
        try
        {
            return await InvokeWithInputAsync("tools/call", "tools", WithMetadata(Named(name, arguments), metadata),
                resolveInput, maximumRounds, deadline.Token, allowTasks: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            throw new TimeoutException("MCP tool task deadline elapsed.");
        }
    }

    private async Task<JsonElement> DriveTaskAsync(JsonElement seed, JsonElement original,
        Func<CodexMcpInputRound, CancellationToken, Task<JsonElement?>>? resolveInput,
        int round, int maximumRounds, CancellationToken ct)
    {
        var id = CodexRealtimeProtocol.Text(seed, "taskId");
        if (string.IsNullOrEmpty(id) || id.Any(c => c < ' ' || c == 127))
            throw new CodexProtocolException("Invalid MCP task identity.");
        if (!activeTasks.TryAdd(id, 0)) throw new CodexProtocolException("MCP task is already active.");
        var terminal = false;
        var answered = new HashSet<string>(StringComparer.Ordinal);
        var status = seed;
        int? interval = null;
        var fallback = 0;
        CancellationTokenSource? prompt = null;
        Task<JsonElement?>? pendingAnswer = null;
        JsonElement outstanding = default;

        JsonObject Parameters() => WithMetadata(new JsonObject { ["taskId"] = id },
            original.TryGetProperty("_meta", out var metadata) ? metadata : null);

        void Dismiss()
        {
            prompt?.Cancel();
            prompt?.Dispose();
            prompt = null;
            pendingAnswer = null;
        }

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (status.TryGetProperty("pollIntervalMs", out var hint) && hint.ValueKind != JsonValueKind.Null)
                {
                    if (hint.ValueKind != JsonValueKind.Number || !hint.TryGetInt32(out var ms) || ms < 0)
                        throw new CodexProtocolException("Invalid MCP task polling interval.");
                    interval = ms == 0 ? 100 : ms;
                }
                fallback = Math.Clamp(fallback * 2, 1000, 30000);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delay = Task.Delay(interval ?? fallback, wait.Token);
                if (pendingAnswer is { } answer && await Task.WhenAny(answer, delay).ConfigureAwait(false) == answer)
                {
                    wait.Cancel();
                    var values = await answer.ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (values is not { } responses)
                        throw new UnauthorizedAccessException("MCP task input was not authorized.");
                    var inputs = outstanding.EnumerateObject().ToArray();
                    ValidateInputResponses(inputs, responses);
                    var update = Parameters();
                    update["inputResponses"] = JsonNode.Parse(responses.GetRawText());
                    var ack = await RequestAsync("tasks/update", update, ct, allowTasks: true).ConfigureAwait(false);
                    RequireUniqueObject(ack, "MCP task acknowledgement");
                    if ((ack.TryGetProperty("resultType", out _) && CodexRealtimeProtocol.Text(ack, "resultType") != "complete") ||
                        (ack.TryGetProperty("taskId", out _) && CodexRealtimeProtocol.Text(ack, "taskId") != id))
                        throw new CodexProtocolException("Invalid MCP task acknowledgement.");
                    foreach (var input in inputs) answered.Add(input.Name);
                    Dismiss();
                    fallback = 0;
                    continue;
                }
                await delay.ConfigureAwait(false);
                status = await RequestAsync("tasks/get", Parameters(), ct, allowTasks: true).ConfigureAwait(false);
                RequireUniqueObject(status, "MCP task response");
                if (CodexRealtimeProtocol.Text(status, "taskId") != id ||
                    CodexRealtimeProtocol.Text(status, "resultType") != "complete")
                    throw new CodexProtocolException("Unexpected MCP task response.");
                switch (CodexRealtimeProtocol.Text(status, "status"))
                {
                    case "completed":
                        terminal = true;
                        if (!status.TryGetProperty("result", out var result))
                            throw new CodexProtocolException("Missing MCP task result.");
                        return TaskToolResult(result);
                    case "failed":
                    case "cancelled":
                        terminal = true;
                        throw new CodexProtocolException("Remote MCP tool task failed or was cancelled.");
                    case "working":
                        Dismiss();
                        break;
                    case "input_required":
                        if (!status.TryGetProperty("inputRequests", out var requests))
                            throw new CodexProtocolException("Missing MCP task input requests.");
                        RequireUniqueObject(requests, "MCP task input requests");
                        var current = requests.EnumerateObject().ToArray();
                        if (current.Length is 0 or > 32)
                            throw new CodexProtocolException("Invalid MCP task input count.");
                        var fresh = new JsonObject();
                        foreach (var input in current)
                        {
                            if (answered.Contains(input.Name)) continue;
                            ValidateInputRequest(input);
                            fresh[input.Name] = JsonNode.Parse(input.Value.GetRawText());
                        }
                        var next = ToElement(fresh);
                        if (pendingAnswer is not null && JsonElement.DeepEquals(outstanding, next)) break;
                        Dismiss();
                        if (fresh.Count == 0) break;
                        if (++round > maximumRounds) throw new CodexProtocolException("MCP task input limit exceeded.");
                        if (resolveInput is null) throw new UnauthorizedAccessException("No MCP task input responder.");
                        outstanding = next;
                        prompt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        pendingAnswer = resolveInput(new("tools/call", round, original, id, next, status.Clone()), prompt.Token);
                        break;
                    default:
                        throw new CodexProtocolException("Unknown MCP task status.");
                }
            }
        }
        finally
        {
            try
            {
                Dismiss();
                if (!terminal && State == CodexMcpState.Ready && !stop.IsCancellationRequested)
                {
                    using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    cleanup.CancelAfter(TimeSpan.FromSeconds(1));
                    try
                    {
                        await RequestAsync("tasks/cancel", Parameters(), cleanup.Token, allowTasks: true).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                        OperationCanceledException or TimeoutException or ObjectDisposedException)
                    {
                        // Best effort only. Preserve the original failure, never resubmit the tool.
                    }
                }
            }
            finally { activeTasks.TryRemove(id, out _); }
        }
    }

    private static JsonElement TaskToolResult(JsonElement result)
    {
        RequireUniqueObject(result, "MCP task tool result");
        if (result.TryGetProperty("resultType", out _) && CodexRealtimeProtocol.Text(result, "resultType") != "complete")
            throw new CodexProtocolException("Unexpected MCP task tool result.");
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array) return result.Clone();
        if (content.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
            (result.EnumerateObject().Any(p => p.Name != "resultType") &&
             !(result.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object)))
            throw new CodexProtocolException("Invalid MCP task tool receipt.");
        var receipt = JsonNode.Parse(result.GetRawText()) as JsonObject ?? throw new CodexProtocolException("Invalid receipt.");
        receipt["content"] = new JsonArray();
        return ToElement(receipt);
    }
}
