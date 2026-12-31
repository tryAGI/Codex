using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Exact V1 submission. Items preserve the original Rust input objects and ordering.
/// An absent items array is represented by an undefined element.</summary>
public sealed record CodexAgentInputRequest(string AccountId, Guid RootThreadId, Guid SenderThreadId,
    Guid TargetThreadId, Guid TurnId, Guid RootTurnId, string CallId, string GraphRevision,
    Guid SubmissionId, string? Message, JsonElement Items, bool Interrupt);

/// <summary>Opt-in multi_agent_v1.send_input. Text defaults to durable follow-up mail without
/// starting a worker. Structured inputs and interruption require a host submission adapter.</summary>
public sealed class CodexAgentSendInputToolV1
{
    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly Guid sender;
    private readonly CodexAgentMessageToolsV2 admission;
    private readonly Func<CodexAgentInputRequest, CancellationToken, ValueTask<bool>> authorize;
    private readonly Func<CodexAgentInputRequest, CancellationToken, Task<Guid>>? submit;

    /// <summary>Bind a sender to the authenticated tree. If supplied, submit owns all delivery,
    /// including media resolution under current grants, interruption before submission,
    /// and atomic dispatch and target validation. Return the exact submission ID only after
    /// durable acceptance. No fallback or replay follows a host failure.</summary>
    public CodexAgentSendInputToolV1(CodexThreadStore store, Guid rootThreadId, Guid senderThreadId,
        Func<CodexAgentInputRequest, CancellationToken, ValueTask<bool>> authorize,
        Func<CodexAgentInputRequest, CancellationToken, Task<Guid>>? submit = null)
    {
        ArgumentNullException.ThrowIfNull(authorize);
        admission = new(store, rootThreadId, senderThreadId, CodexAgentWaitToolV1.Scope);
        this.store = store;
        root = rootThreadId;
        sender = senderThreadId;
        this.authorize = authorize;
        this.submit = submit;
    }

    /// <summary>Namespaced definition for an authorized V1 caller.</summary>
    public IReadOnlyList<JsonElement> Tools
    {
        get
        {
            var properties = new JsonObject
            {
                ["target"] = new JsonObject { ["type"] = "string" },
                ["message"] = new JsonObject { ["type"] = "string" },
            };
            if (submit is not null)
            {
                var fields = new JsonObject();
                foreach (var name in new[] { "type", "text", "image_url", "audio_url", "path", "name" })
                    fields[name] = new JsonObject { ["type"] = "string" };
                properties["items"] = new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject
                    {
                        ["type"] = "object", ["properties"] = fields, ["additionalProperties"] = false,
                    },
                };
                properties["interrupt"] = new JsonObject { ["type"] = "boolean" };
            }
            return CodexAgentMessageToolsV2.Wrap([new JsonObject
            {
                ["type"] = "function", ["name"] = "send_input", ["strict"] = false,
                ["description"] = submit is null ? "Send a text message to an agent." :
                    "Send either message or items to an agent. Set interrupt to redirect active work.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false,
                    ["required"] = new JsonArray("target"), ["properties"] = properties,
                },
                ["output_schema"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("submission_id"),
                    ["properties"] = new JsonObject { ["submission_id"] = new JsonObject { ["type"] = "string" } },
                },
            }], CodexAgentWaitToolV1.Scope);
        }
    }

    /// <summary>Match only the exact V1 function.</summary>
    public bool Handles(CodexToolCall call) => call.Kind == CodexToolCallKind.Function &&
        call.Name == "send_input" && call.Namespace == CodexAgentWaitToolV1.Scope;

    private static bool ValidItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in item.EnumerateObject())
            if (!names.Add(field.Name) || field.Value.ValueKind != JsonValueKind.String) return false;
        return CodexRealtimeProtocol.Text(item, "type") switch
        {
            "text" => names.SetEquals(["type", "text"]),
            "image" => names.SetEquals(["type", "image_url"]),
            "audio" => names.SetEquals(["type", "audio_url"]),
            "local_image" or "local_audio" => names.SetEquals(["type", "path"]),
            "skill" or "mention" => names.SetEquals(["type", "name", "path"]),
            _ => false,
        };
    }

    internal static string? Parse(string input, out Guid target, out string? message, out JsonElement items,
        out bool interrupt)
    {
        target = default;
        message = null;
        items = default;
        interrupt = false;
        using var doc = CodexAgentToolArguments.Read(input);
        if (doc is null) return "Invalid agent tool arguments.";
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object) return "Expected send_input arguments.";
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in args.EnumerateObject())
        {
            if (!names.Add(field.Name)) return "Duplicate send_input argument.";
            switch (field.Name)
            {
                case "target" when field.Value.ValueKind == JsonValueKind.String:
                    if (!Guid.TryParseExact(field.Value.GetString(), "D", out target)) return "invalid agent id";
                    break;
                case "message" when field.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null:
                    message = field.Value.GetString();
                    break;
                case "items" when field.Value.ValueKind == JsonValueKind.Null: break;
                case "items" when field.Value.ValueKind == JsonValueKind.Array:
                    items = field.Value.Clone();
                    break;
                case "interrupt" when field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    interrupt = field.Value.GetBoolean();
                    break;
                default: return "Invalid send_input argument.";
            }
        }
        if (target == Guid.Empty) return "invalid agent id";
        if (items.ValueKind == JsonValueKind.Array)
        {
            if (message is not null) return "Provide either message or items, but not both";
            if (items.GetArrayLength() == 0) return "Items can't be empty";
            if (!items.EnumerateArray().All(ValidItem)) return "Invalid input item.";
        }
        else if (message is null) return "Provide one of: message or items";
        else if (string.IsNullOrWhiteSpace(message)) return "Empty message can't be sent to an agent";
        return null;
    }

    private static CodexToolOutput Reject(string message) => new(message) { Outcome = CodexToolOutcome.CompletedUnsuccessful };

    /// <summary>Claim the original dispatch and report submission, never model completion.</summary>
    public async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!Handles(call)) throw new InvalidOperationException("Expected V1 send_input.");
        var (context, turn) = await admission.ClaimAsync(call, cancellationToken).ConfigureAwait(false);
        if (Parse(call.Input, out var target, out var message, out var items, out var interrupt) is { } error)
            return Reject(error);
        if (submit is null && (interrupt || message is null || target == root ||
            Encoding.UTF8.GetByteCount(message) > CodexThreadStore.MaximumAgentMailBytes))
            return Reject("This submission requires a host input adapter.");
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        _ = directory.GetActive(sender);
        try { _ = directory.GetActive(target); }
        catch (KeyNotFoundException) { return Reject("agent not found"); }
        var id = CodexAgentMessageToolsV2.DeliveryId(sender, turn.Id, call.Id);
        var request = new CodexAgentInputRequest(directory.Graph.AccountId, root, sender, target, turn.Id,
            turn.RootTurnId, call.Id, directory.Graph.Revision, id, message, items, interrupt);
        if (!await authorize(request, cancellationToken).ConfigureAwait(false)) return Reject("agent not found");
        cancellationToken.ThrowIfCancellationRequested();
        var key = target.ToString("D");
        JsonElement Item(string status) => CodexAgentMessageToolsV2.Element(new JsonObject
        {
            ["type"] = "collabAgentToolCall", ["id"] = call.Id, ["tool"] = "sendInput", ["status"] = status,
            ["senderThreadId"] = sender.ToString("D"), ["receiverThreadIds"] = new JsonArray(key),
            ["prompt"] = message, ["model"] = null, ["reasoningEffort"] = null, ["agentsStates"] = new JsonObject(),
        });
        await context.ObserveAsync(CodexNativeArtifactStage.Started, Item("inProgress"), cancellationToken).ConfigureAwait(false);
        if ((await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false)).Graph.Revision != request.GraphRevision)
        {
            await context.ObserveAsync(CodexNativeArtifactStage.Completed, Item("failed"), cancellationToken).ConfigureAwait(false);
            return Reject("agent graph changed");
        }
        if (submit is not null)
        {
            if (await submit(request, cancellationToken).ConfigureAwait(false) != id)
                throw new CodexProtocolException("Unexpected agent submission acknowledgement.");
        }
        else
        {
            var mailbox = await store.ReadAgentMailboxAsync(root, target, cancellationToken).ConfigureAwait(false);
            var mail = new CodexAgentMail(id, sender, CodexAgentMailMode.Followup,
                message ?? throw new InvalidOperationException("Missing agent message."));
            await store.EnqueueNamedAgentFollowupAsync(root, target, mailbox.Revision, mail,
                turn.Id, turn.OwnerId, call.Id, cancellationToken).ConfigureAwait(false);
        }
        await context.ObserveAsync(CodexNativeArtifactStage.Completed, Item("completed"), cancellationToken).ConfigureAwait(false);
        return new(new JsonObject { ["submission_id"] = id.ToString("D") }.ToJsonString())
            { Outcome = CodexToolOutcome.CompletedSuccess };
    }
}
