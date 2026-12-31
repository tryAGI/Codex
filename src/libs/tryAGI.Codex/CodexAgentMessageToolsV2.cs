using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Opt-in native V2 message tools for one authenticated sender. Install only when
/// delegation, native tools and direct messages are enabled. The host still controls tool
/// admission and the execution of queued wake requests. V3 has different wake semantics.</summary>
public sealed class CodexAgentMessageToolsV2
{
    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly Guid sender;
    private readonly string? toolNamespace;

    /// <summary>Bind to the same account store and thread used by the native runner.</summary>
    public CodexAgentMessageToolsV2(CodexThreadStore store, Guid rootThreadId, Guid senderThreadId,
        string? toolNamespace = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (rootThreadId == Guid.Empty || senderThreadId == Guid.Empty)
            throw new ArgumentException("A root and sender are required.");
        if (toolNamespace is not null && (string.IsNullOrWhiteSpace(toolNamespace) ||
            toolNamespace.Length > 128 || toolNamespace.Any(char.IsControl)))
            throw new ArgumentException("Invalid agent tool namespace.", nameof(toolNamespace));
        this.store = store;
        root = rootThreadId;
        sender = senderThreadId;
        this.toolNamespace = toolNamespace;
    }

    /// <summary>Function schemas for CodexResponseOptions.Tools, optionally namespaced.</summary>
    public IReadOnlyList<JsonElement> Tools => Wrap(MessageDefinitions(), toolNamespace);

    internal static JsonObject[] MessageDefinitions() =>
    [
        Definition("send_message", "Queue a message without starting an idle turn."),
        Definition("followup_task", "Give an existing non-root agent another task."),
    ];

    internal static IReadOnlyList<JsonElement> Wrap(IEnumerable<JsonObject> definitions, string? toolNamespace)
    {
        if (toolNamespace is null) return definitions.Select(Element).ToArray();
        return [Element(new JsonObject
        {
            ["type"] = "namespace", ["name"] = toolNamespace,
            ["description"] = "Communicate with agents in this task.",
            ["tools"] = new JsonArray(definitions.Cast<JsonNode>().ToArray()),
        })];
    }

    private static JsonObject Definition(string name, string description) => new()
    {
        ["type"] = "function", ["name"] = name, ["description"] = description, ["strict"] = false,
        ["parameters"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["required"] = new JsonArray("target", "message"),
            ["properties"] = new JsonObject
            {
                ["target"] = new JsonObject { ["type"] = "string", ["description"] = "Relative or canonical agent path." },
                ["message"] = new JsonObject { ["type"] = "string", ["encrypted"] = true },
            },
        },
    };

    internal static JsonElement Element(JsonObject value)
    {
        using var document = JsonDocument.Parse(value.ToJsonString());
        return document.RootElement.Clone();
    }

    /// <summary>Match the advertised identity only. This does not authorize execution.</summary>
    public bool Handles(CodexToolCall call)
        => call.Kind == CodexToolCallKind.Function && call.Name is "send_message" or "followup_task" &&
            CodexToolCalls.NormalizeNamespace(call.Namespace) == CodexToolCalls.NormalizeNamespace(toolNamespace);

    /// <summary>Execute once inside a live CodexThreadAgent callback. The persisted mailbox
    /// confirms acceptance only. An ambiguous write must be inspected, never blindly replayed.</summary>
    public async Task<CodexToolOutput> ExecuteAsync(CodexToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!Handles(call)) throw new InvalidOperationException("Expected an agent message tool.");
        var (context, turn) = await ClaimAsync(call, cancellationToken).ConfigureAwait(false);
        if (!TryRead(call.Input, out var target, out var message))
            return Error("Expected string arguments target and message.");
        if (string.IsNullOrWhiteSpace(message)) return Error("Empty message can't be sent to an agent");
        if (Encoding.UTF8.GetByteCount(message) > CodexThreadStore.MaximumAgentMailBytes)
            return Error("Agent message exceeds mailbox capacity.");
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        var caller = directory.GetActive(sender);
        string path;
        try { path = CodexAgentPath.Resolve(caller.Path, target); }
        catch (ArgumentException) { return Error("Invalid agent path."); }
        CodexNamedAgentIdentity recipient;
        try { recipient = directory.Resolve(sender, path); }
        catch (KeyNotFoundException) { return Error($"live agent path `{path}` not found"); }

        var followup = call.Name == "followup_task";
        if (followup && recipient.ThreadId == root) return Error("Cannot send a follow-up task to the root agent.");
        var mailbox = await store.ReadAgentMailboxAsync(root, recipient.ThreadId, cancellationToken).ConfigureAwait(false);
        var mail = new CodexAgentMail(DeliveryId(sender, turn.Id, call.Id), sender,
            followup ? CodexAgentMailMode.Followup : CodexAgentMailMode.QueueOnly, message);
        if (followup)
            await store.EnqueueNamedAgentFollowupAsync(root, recipient.ThreadId, mailbox.Revision, mail,
                turn.Id, turn.OwnerId, call.Id, cancellationToken).ConfigureAwait(false);
        else
            await store.EnqueueAgentMailAsync(root, recipient.ThreadId, mailbox.Revision, mail,
                cancellationToken).ConfigureAwait(false);
        await context.ObserveAsync(CodexNativeArtifactStage.Completed,
            CodexThreadStore.NamedAgentActivityItem(recipient, "interacted", call.Id, null, null),
            cancellationToken).ConfigureAwait(false);
        return new(string.Empty) { Outcome = CodexToolOutcome.CompletedSuccess };
    }

    internal async Task<(CodexNativeToolArtifactContext Context, CodexStoredTurn Turn)> ClaimAsync(
        CodexToolCall call, CancellationToken cancellationToken)
    {
        if (call.NativeArtifacts is not { } context || context.ThreadId != sender ||
            context.CallId != call.Id || !ReferenceEquals(context.SourceStore, store) ||
            context.SourceCall != (call with { NativeArtifacts = null }))
            throw new InvalidOperationException("Expected the original admitted agent call.");

        await context.ClaimInvocationAsync(cancellationToken).ConfigureAwait(false);
        var document = await store.ReadAsync(sender, cancellationToken).ConfigureAwait(false);
        var turn = document.Turns.LastOrDefault();
        if (document.AccountId != context.AccountId || turn is not { Status: "inProgress" } ||
            turn.Id != context.TurnId || !turn.Dispatches.Any(d => d.CallId == call.Id &&
                d.Kind == "tool" && d.State == "dispatching"))
            throw new InvalidOperationException("The agent dispatch is no longer active.");
        if (turn.Output.Any(item => CodexRealtimeProtocol.Text(item, "id") == call.Id))
            throw new InvalidOperationException("Agent activity identity collides with a model item.");

        return (context, turn);
    }

    /// <summary>Stable mailbox lookup key after a lost acknowledgement.</summary>
    public static Guid DeliveryId(Guid senderThreadId, Guid turnId, string callId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        if (senderThreadId == Guid.Empty || turnId == Guid.Empty) throw new ArgumentException("Invalid agent identity.");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"agent-message-v2:{senderThreadId:N}:{turnId:N}:{callId}"));
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    private static CodexToolOutput Error(string text) => new(text) { Outcome = CodexToolOutcome.CompletedUnsuccessful };

    private static bool TryRead(string input, out string target, out string message)
    {
        target = message = string.Empty;
        using var args = CodexAgentToolArguments.Read(input);
        if (args is null) return false;
        if (args.RootElement.ValueKind != JsonValueKind.Object) return false;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in args.RootElement.EnumerateObject())
        {
            if (!fields.Add(field.Name) || field.Value.ValueKind != JsonValueKind.String ||
                field.Value.GetString() is not { } text) return false;
            if (field.Name == "target") target = text;
            else if (field.Name == "message") message = text;
            else return false;
        }
        return fields.Count == 2;
    }
}
