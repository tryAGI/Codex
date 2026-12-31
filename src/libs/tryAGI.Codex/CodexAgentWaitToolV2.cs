using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Rust V2 wait limits in milliseconds. Supply explicitly to enable wait_agent.</summary>
public sealed record CodexAgentWaitTimeouts(int Minimum = 10_000, int Default = 30_000, int Maximum = 3_600_000)
{
    internal void Validate()
    {
        if (Minimum < 0 || Maximum > 3_600_000 || Minimum > Default || Default > Maximum)
            throw new ArgumentOutOfRangeException(nameof(Minimum), "Expected 0 <= minimum <= default <= maximum <= 3600000.");
    }
}

/// <summary>V2 wait_agent for a live, controlled turn. Observes pending mail and commits through
/// the bound store instance. It never consumes mail, reads a message body into the response,
/// starts a worker or waits for a particular child. Supply the active CodexAgentControl to the runner.</summary>
public sealed class CodexAgentWaitToolV2
{
    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly Guid caller;
    private readonly string? toolNamespace;
    private readonly CodexAgentWaitTimeouts limits;
    internal CodexAgentWaitTimeouts Timeouts => limits;
    private readonly CodexAgentMessageToolsV2 admission;

    /// <summary>Bind to one account, tree and sender when the host permits V2 waits.</summary>
    public CodexAgentWaitToolV2(CodexThreadStore store, Guid rootThreadId, Guid callerThreadId,
        CodexAgentWaitTimeouts timeouts, string? toolNamespace = null)
    {
        ArgumentNullException.ThrowIfNull(timeouts);
        timeouts.Validate();
        admission = new(store, rootThreadId, callerThreadId, toolNamespace);
        this.store = store;
        root = rootThreadId;
        caller = callerThreadId;
        limits = timeouts;
        this.toolNamespace = toolNamespace;
    }

    /// <summary>Advertised definition for this enabled wait.</summary>
    public IReadOnlyList<JsonElement> Tools => CodexAgentMessageToolsV2.Wrap([Definition()], toolNamespace);

    internal JsonObject Definition() => new()
    {
        ["type"] = "function", ["name"] = "wait_agent", ["strict"] = false,
        ["description"] = "Wait for a mailbox update or new user input without consuming its contents.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = new JsonObject
            {
                ["timeout_ms"] = new JsonObject
                {
                    ["type"] = "number",
                    ["description"] = FormattableString.Invariant($"Timeout in milliseconds. Defaults to {limits.Default}, min {limits.Minimum}, max {limits.Maximum}."),
                },
            },
        },
        ["output_schema"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["required"] = new JsonArray("message", "timed_out"),
            ["properties"] = new JsonObject
            {
                ["message"] = new JsonObject { ["type"] = "string" },
                ["timed_out"] = new JsonObject { ["type"] = "boolean" },
            },
        },
    };

    /// <summary>Match the exact advertised tool and namespace.</summary>
    public bool Handles(CodexToolCall call) => call.Kind == CodexToolCallKind.Function &&
        call.Name == "wait_agent" && CodexToolCalls.NormalizeNamespace(call.Namespace) ==
        CodexToolCalls.NormalizeNamespace(toolNamespace);

    /// <summary>Observe the active input queue and mailbox without polling or acknowledgement.</summary>
    public async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!Handles(call)) throw new InvalidOperationException("Expected the enabled V2 wait tool.");
        var (context, _) = await admission.ClaimAsync(call, cancellationToken).ConfigureAwait(false);
        var control = context.SourceControl ?? throw new InvalidOperationException("Agent wait requires a controlled turn.");
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        _ = directory.GetActive(caller);
        if (!TryTimeout(call.Input, out var requested)) return Error("Expected an optional integer timeout_ms.");
        if (requested > limits.Maximum) return Error(FormattableString.Invariant($"timeout_ms must be at most {limits.Maximum}"));
        var duration = (int)Math.Max(limits.Minimum, requested ?? limits.Default);

        using var changes = store.SubscribeRuntimeObservations(caller, capacity: 1);
        var input = control.ObservePendingInput();
        var pending = await store.ReadAgentMailboxAsync(root, caller, cancellationToken).ConfigureAwait(false);
        await context.ObserveAsync(CodexNativeArtifactStage.Started, Item(call.Id, "inProgress"), cancellationToken)
            .ConfigureAwait(false);
        var outcome = pending.Pending.Count > 0 ? WaitOutcome.Mail :
            await WaitAsync(changes, input, duration, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var message = outcome switch
        {
            WaitOutcome.Mail => "Wait completed.",
            WaitOutcome.Input => "Wait interrupted by new input.",
            _ => "Wait timed out.",
        };
        if (requested is { } original && original < duration)
            message += FormattableString.Invariant($"\n\nRequested timeout of {original}ms was clamped to the minimum of {duration}ms.");
        await context.ObserveAsync(CodexNativeArtifactStage.Completed, Item(call.Id, "completed"), cancellationToken)
            .ConfigureAwait(false);
        return new(new JsonObject { ["message"] = message, ["timed_out"] = outcome == WaitOutcome.Timeout }.ToJsonString())
            { Outcome = CodexToolOutcome.CompletedSuccess };
    }

    private enum WaitOutcome { Mail, Input, Timeout }

    private async Task<WaitOutcome> WaitAsync(CodexRuntimeObservationSubscription changes, Task<bool> input,
        int duration, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (duration > 0) deadline.CancelAfter(duration);
        try
        {
            if (input.IsCompleted) return await InputAsync(input, ct).ConfigureAwait(false);
            // The initial read may have raced an enqueue. Check the durable queue again
            // before sleeping, including for a zero timeout. Coalesced observations are hints.
            while (true)
            {
                while (changes.Reader.TryRead(out _)) { }
                if ((await store.ReadAgentMailboxAsync(root, caller, deadline.Token).ConfigureAwait(false)).Pending.Count > 0)
                    return WaitOutcome.Mail;
                if (input.IsCompleted) return await InputAsync(input, ct).ConfigureAwait(false);
                if (duration == 0) return WaitOutcome.Timeout;
                var update = changes.Reader.WaitToReadAsync(deadline.Token).AsTask();
                if (await Task.WhenAny(input, update).ConfigureAwait(false) == input)
                    return await InputAsync(input, ct).ConfigureAwait(false);
                if (!await update.ConfigureAwait(false)) return WaitOutcome.Timeout;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return WaitOutcome.Timeout;
        }
        finally { await deadline.CancelAsync().ConfigureAwait(false); }
    }

    private static async Task<WaitOutcome> InputAsync(Task<bool> input, CancellationToken ct)
    {
        if (!await input.ConfigureAwait(false)) throw new OperationCanceledException("Turn interrupted.", ct);
        return WaitOutcome.Input;
    }

    private JsonElement Item(string id, string status) => CodexAgentMessageToolsV2.Element(new JsonObject
    {
        ["type"] = "collabAgentToolCall", ["id"] = id, ["tool"] = "wait", ["status"] = status,
        ["senderThreadId"] = caller.ToString("D"), ["receiverThreadIds"] = new JsonArray(),
        ["prompt"] = null, ["model"] = null, ["reasoningEffort"] = null, ["agentsStates"] = new JsonObject(),
    });

    private static CodexToolOutput Error(string message) => new(message) { Outcome = CodexToolOutcome.CompletedUnsuccessful };

    private static bool TryTimeout(string input, out long? requested)
    {
        requested = null;
        using var args = CodexAgentToolArguments.Read(input);
        if (args is null) return false;
        if (args.RootElement.ValueKind != JsonValueKind.Object) return false;
        var seen = false;
        foreach (var property in args.RootElement.EnumerateObject())
        {
            if (seen || property.Name != "timeout_ms") return false;
            seen = true;
            if (property.Value.ValueKind == JsonValueKind.Null) continue;
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt64(out var value))
                return false;
            requested = value;
        }
        return true;
    }
}
