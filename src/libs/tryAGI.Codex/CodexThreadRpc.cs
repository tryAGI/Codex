using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>A turn the RPC host asks the embedding host to execute.</summary>
/// <param name="Thread">The thread with the new turn recorded.</param>
/// <param name="TurnId">Turn ID.</param>
/// <param name="OwnerId">Owner recorded for the turn.</param>
/// <param name="Options">Resolved model options.</param>
/// <param name="Input">Input items.</param>
/// <param name="Control">Steers or interrupts the turn.</param>
/// <param name="ValidatedItem">Records each validated output item.</param>
public sealed record CodexThreadRun(CodexThreadDocument Thread, Guid TurnId, string OwnerId,
    CodexResponseOptions Options, IReadOnlyList<JsonElement> Input, CodexAgentControl Control,
    Func<JsonElement, CancellationToken, Task> ValidatedItem)
{
    /// <summary>Forwards provider events as App Server notifications.</summary>
    public Func<CodexResponseEvent, CancellationToken, Task>? ObserveProvider { get; init; }
    /// <summary>Executes the built-in <c>update_plan</c> tool.</summary>
    public Func<string, CancellationToken, Task<CodexToolOutput>>? ExecutePlan { get; init; }
    /// <summary>Publishes the turn diff after a patch was applied.</summary>
    public Func<CodexWorkspacePatchResult, Task>? AppliedPatch { get; init; }
}

/// <summary>A thread RPC request failed; <see cref="Code"/> is the JSON-RPC error code to return.</summary>
/// <param name="code">JSON-RPC error code.</param>
/// <param name="message">Error message.</param>
public sealed class CodexThreadRpcException(int code, string message) : Exception(message)
{
    /// <summary>JSON-RPC error code.</summary>
    public int Code { get; } = code;
    /// <summary>Optional structured JSON-RPC error data for the caller.</summary>
    public JsonElement? ErrorData { get; init; }
}

/// <summary>Account-bound native Thread/Turn RPC host. The embedding host supplies authenticated
/// storage, resolved defaults, budgeted execution and notifications. Unsupported host capabilities
/// are rejected before writes; optional Rust surfaces are never silently acknowledged.</summary>
/// <param name="store">Thread journal.</param>
/// <param name="list">Lists the account's threads for <c>thread/list</c>.</param>
/// <param name="defaults">Default settings for new threads.</param>
/// <param name="execute">Runs a turn and returns the final thread document.</param>
/// <param name="notify">Sends an App Server notification.</param>
/// <param name="validateOptions">Rejects resolved options the host does not allow.</param>
/// <param name="validateInput">Rejects input the host does not allow.</param>
/// <param name="maximumConcurrentTurns">Most turns running at once.</param>
/// <param name="tools">Tools advertised to every turn.</param>
/// <param name="configurationSource">Resolves configuration layers, for example <see cref="CodexFileConfigurationSource.LoadAsync"/>.</param>
public sealed partial class CodexThreadRpc(
    CodexThreadStore store,
    Func<CancellationToken, Task<IReadOnlyList<CodexThreadDocument>>> list,
    JsonElement defaults,
    Func<CodexThreadRun, Func<CodexThreadDocument, Task>, CancellationToken, Task<CodexThreadDocument>> execute,
    Func<string, JsonElement, Task> notify,
    Action<CodexResponseOptions>? validateOptions = null,
    Action<IReadOnlyList<JsonElement>>? validateInput = null,
    int maximumConcurrentTurns = 4,
    IReadOnlyList<JsonElement>? tools = null,
    Func<CodexThreadConfigurationContext, CancellationToken, Task<CodexThreadConfigurationSnapshot>>? configurationSource = null)
{
    private readonly ConcurrentDictionary<Guid, byte> loaded = new();
    private readonly ConcurrentDictionary<Guid, Running> active = new();
    private readonly SemaphoreSlim admission = new(1, 1);
    private bool stopping;
    /// <summary>Returns <see langword="true"/> for the thread and turn methods this host serves.</summary>
    public static bool Handles(string method) => method is "collaborationMode/list" or "threadSection/list" or "threadSection/create" or "threadSection/update" or "threadSection/delete" or "thread/section/move"
        or "project/list" or "project/read" or "project/move" or "project/update"
        or "project/create" or "project/import" or "project/delete"
        or "thread/start" or "thread/resume" or "thread/fork"
        or "thread/list" or "thread/loaded/list" or "thread/read" or "thread/turns/list" or "thread/search" or "thread/timeline/list" or "thread/searchOccurrences" or "thread/metadata/list" or "thread/items/list" or "thread/items/read" or "thread/name/set" or "thread/metadata/update" or "thread/revert" or "thread/archive" or "thread/unarchive" or "thread/delete" or "thread/readState/update"
        or "thread/queue/add" or "thread/queue/list" or "thread/queue/update" or "thread/queue/delete" or "thread/queue/reorder" or "thread/queue/start"
        or "thread/goal/set" or "thread/goal/get" or "thread/goal/clear"
        or "thread/attachment/add" or "thread/attachment/list" or "thread/attachment/remove" or "thread/attachmentOwner/list"
        or "turn/start" or "turn/steer" or "turn/interrupt" or "turn/settings/update"
        or "thread/realtime/start" or "thread/realtime/stop" or "thread/realtime/list" or "thread/realtime/listVoices"
        or "thread/realtime/appendAudio" or "thread/realtime/appendText" or "thread/realtime/appendSpeech";

    /// <summary>Serves one App Server thread or turn request.</summary>
    /// <param name="method">Method, for example <c>thread/start</c> or <c>turn/start</c>.</param>
    /// <param name="parameters">Request parameters.</param>
    /// <param name="ct">Cancels the request; a started turn keeps running.</param>
    /// <exception cref="CodexThreadRpcException">The request failed.</exception>
    public async Task<JsonElement> InvokeAsync(string method, JsonElement? parameters, CancellationToken ct = default)
    {
        if (Volatile.Read(ref stopping) && method is not ("thread/list" or "thread/loaded/list" or "thread/read" or "thread/turns/list" or "thread/search" or "thread/timeline/list" or "thread/searchOccurrences" or "thread/metadata/list" or "thread/items/list" or "thread/items/read" or "thread/attachment/list" or "thread/attachmentOwner/list"))
            throw new CodexThreadRpcException(-32010, "Native thread host is draining.");
        var p = parameters is { ValueKind: JsonValueKind.Object } value ? value : parameters is null
            ? Json("{}") : throw Invalid("RPC parameters must be an object.");
        if (System.Text.Encoding.UTF8.GetByteCount(p.GetRawText()) > 1_048_576) throw Invalid("Native RPC parameters exceed their bound.");
        try
        {
            return method switch
            {
                "threadSection/list" or "threadSection/create" or "threadSection/update" or "threadSection/delete" or "thread/section/move"
                    => await SectionAsync(method, p, ct).ConfigureAwait(false),
                "project/list" or "project/read" or "project/move" or "project/update" => await ProjectDirectoryAsync(method, p, ct).ConfigureAwait(false),
                "project/create" or "project/import" or "project/delete" => await ChangeProjectAsync(method, p, ct).ConfigureAwait(false),
                "collaborationMode/list" => CollaborationModes(p),
                "thread/start" => await CreateAsync(p, ct).ConfigureAwait(false),
                "thread/resume" => await ResumeAsync(p, ct).ConfigureAwait(false),
                "thread/fork" => await ForkAsync(p, ct).ConfigureAwait(false),
                "thread/list" => await ListAsync(p, false, ct).ConfigureAwait(false),
                "thread/loaded/list" => await ListAsync(p, true, ct).ConfigureAwait(false),
                "thread/read" => await ReadAsync(p, ct).ConfigureAwait(false),
                "thread/turns/list" => await HistoryAsync(p, false, ct).ConfigureAwait(false),
                "thread/search" => await SearchAsync(p, null, ct).ConfigureAwait(false),
                "thread/timeline/list" => await TimelineAsync(p, ct).ConfigureAwait(false),
                "thread/searchOccurrences" => await OccurrencesAsync(p, ct).ConfigureAwait(false),
                "thread/metadata/list" => await ListTurnMetadataAsync(p, ct).ConfigureAwait(false),
                "thread/items/list" => await HistoryAsync(p, true, ct).ConfigureAwait(false),
                "thread/items/read" => await ReadItemsAsync(p, ct).ConfigureAwait(false),
                "thread/name/set" => await SetNameAsync(p, ct).ConfigureAwait(false),
                "thread/metadata/update" => await UpdateMetadataAsync(p, ct).ConfigureAwait(false),
                "thread/revert" => await TransitionAsync(p, null, ct).ConfigureAwait(false),
                "thread/archive" => await TransitionAsync(p, true, ct).ConfigureAwait(false),
                "thread/unarchive" => await TransitionAsync(p, false, ct).ConfigureAwait(false),
                "thread/delete" => await DeleteThreadAsync(p, ct).ConfigureAwait(false),
                "thread/readState/update" => await UpdateReadStateAsync(p, ct).ConfigureAwait(false),
                "thread/queue/add" or "thread/queue/list" or "thread/queue/update" or "thread/queue/delete" or "thread/queue/reorder" or "thread/queue/start"
                    => await QueueAsync(method, p, ct).ConfigureAwait(false),
                "thread/goal/set" or "thread/goal/get" or "thread/goal/clear" => await GoalAsync(method, p, ct).ConfigureAwait(false),
                "thread/attachment/add" => await AddAttachmentAsync(p, ct).ConfigureAwait(false),
                "thread/attachment/list" => await ListAttachmentsAsync(p, ct).ConfigureAwait(false),
                "thread/attachment/remove" => await RemoveAttachmentAsync(p, ct).ConfigureAwait(false),
                "thread/attachmentOwner/list" => await ListAttachmentOwnersAsync(p, ct).ConfigureAwait(false),
                "turn/start" => await StartAsync(p, ct).ConfigureAwait(false),
                "turn/steer" => await SteerAsync(p, ct).ConfigureAwait(false),
                "turn/interrupt" => await InterruptAsync(p, ct).ConfigureAwait(false),
                "turn/settings/update" => Update(p),
                "thread/realtime/start" => await StartRealtimeAsync(p, ct).ConfigureAwait(false),
                "thread/realtime/stop" => await StopRealtimeAsync(p, ct).ConfigureAwait(false),
                "thread/realtime/list" => await ListRealtimeAsync(p, ct).ConfigureAwait(false),
                "thread/realtime/listVoices" => ListRealtimeVoices(p),
                "thread/realtime/appendAudio" => AppendRealtimeAudio(p),
                "thread/realtime/appendText" => AppendRealtimeText(p, false),
                "thread/realtime/appendSpeech" => AppendRealtimeText(p, true),
                _ => throw new CodexThreadRpcException(-32601, "Native method not found.")
            };
        }
        catch (KeyNotFoundException) { throw new CodexThreadRpcException(-32001, "Native thread or turn not found in this account."); }
        catch (CodexThreadConflictException) { throw new CodexThreadRpcException(-32009, "Native thread revision changed; re-read, do not replay."); }
        catch (ArgumentException error) { throw Invalid(error.Message); }
        catch (InvalidOperationException error) { throw new CodexThreadRpcException(-32000, error.Message); }
    }

    /// <summary>Stops accepting turns and interrupts the running ones.</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        Running[] pending;
        await admission.WaitAsync(ct).ConfigureAwait(false);
        try { Volatile.Write(ref stopping, true); pending = active.Values.ToArray(); }
        finally { admission.Release(); }
        try
        {
            await DrainRealtimeAsync(ct).ConfigureAwait(false);
            foreach (var running in pending) running.Control.Interrupt();
            await Task.WhenAll(pending.Select(r => r.Completion)).WaitAsync(ct).ConfigureAwait(false);
        }
        finally { await StopGoalProgressAsync(ct).ConfigureAwait(false); }
    }

    private async Task<JsonElement> CreateAsync(JsonElement p, CancellationToken ct)
    {
        var settings = Object(await ResolveLifecycleAsync("thread/start", p, defaults, ["model", "modelProvider", "cwd", "baseInstructions", "developerInstructions", "approvalPolicy", "sandbox", "approvalsReviewer", "serviceTier", "personality", "config", "ephemeral", "serviceName", "sessionStartSource", "threadSource", "projectId", "daybreakEnabled"], null, ct).ConfigureAwait(false));
        var id = Guid.CreateVersion7();
        settings["nativeSessionId"] = id.ToString();
        await admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref stopping)) throw new CodexThreadRpcException(-32010, "Native thread host is draining.");
            var thread = await store.CreateInProjectAsync(id, Element(settings), Text(p, "projectId"), ct,
                p.TryGetProperty("daybreakEnabled", out var preference) && preference.ValueKind != JsonValueKind.Null
                    ? Flag(p, "daybreakEnabled") : null).ConfigureAwait(false);
            loaded.TryAdd(thread.Id, 0);
            return Lifecycle(thread, false);
        }
        finally { admission.Release(); }
    }

    private async Task<JsonElement> ResumeAsync(JsonElement p, CancellationToken ct)
    {
        string[] fields = ["threadId", "excludeTurns", "model", "modelProvider", "cwd", "baseInstructions", "developerInstructions", "approvalPolicy", "sandbox", "approvalsReviewer", "serviceTier", "personality", "config"];
        ValidateFields(p, fields);
        var thread = CodexThreadStore.RequireUnarchived(await store.ReadAsync(Id(p, "threadId"), ct).ConfigureAwait(false));
        if (Flag(thread.Settings, "ephemeral") && !Flag(p, "excludeTurns")) throw Invalid("Ephemeral resume requires excludeTurns.");
        var rejoin = active.ContainsKey(thread.Id);
        var settings = rejoin ? Resolve(p, thread.Settings, fields)
            : await ResolveLifecycleAsync("thread/resume", p, thread.Settings, fields, thread.Id, ct).ConfigureAwait(false);
        // Source I/O never holds the turn admission gate. Recheck identity/state before CAS.
        JsonElement response;
        await admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref stopping)) throw new CodexThreadRpcException(-32010, "Native thread host is draining.");
            RequireNoArchiveTransition(thread.Id);
            var current = CodexThreadStore.RequireUnarchived(await store.ReadAsync(thread.Id, ct).ConfigureAwait(false));
            if (current.Turns.LastOrDefault()?.Status == "inProgress" && !active.ContainsKey(thread.Id))
                throw new CodexThreadRpcException(-32010, "Recorded execution owner is not this host; explicit owner reconciliation is required.");
            if (!rejoin && !active.ContainsKey(thread.Id))
            {
                if (current.Revision != thread.Revision) throw new CodexThreadConflictException();
                if (!JsonElement.DeepEquals(settings, current.Settings))
                    current = await store.UpdateSettingsAsync(current.Id, current.Revision, settings, ct).ConfigureAwait(false);
            }
            loaded.TryAdd(current.Id, 0);
            response = Lifecycle(current, !Flag(p, "excludeTurns"));
        }
        finally { admission.Release(); }
        await TryWakeQueueAsync(thread.Id).ConfigureAwait(false);
        await TryWakeGoalAsync(thread.Id, "threadResume").ConfigureAwait(false);
        return response;
    }

    private async Task<JsonElement> ForkAsync(JsonElement p, CancellationToken ct)
    {
        string[] fields = ["threadId", "lastTurnId", "beforeTurnId", "excludeTurns", "model", "modelProvider", "cwd",
            "baseInstructions", "developerInstructions", "approvalPolicy", "sandbox", "approvalsReviewer", "serviceTier", "config", "ephemeral", "threadSource", "deferGoalContinuation"];
        ValidateFields(p, fields);
        if (p.TryGetProperty("ephemeral", out var transient) && transient.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Invalid("Fork ephemeral must be a boolean when present.");
        var source = await store.ReadAsync(Id(p, "threadId"), ct).ConfigureAwait(false);
        if (Flag(source.Settings, "ephemeral")) throw Invalid("Ephemeral threads have no stored fork source.");
        var deferGoal = Flag(p, "deferGoalContinuation");
        if (deferGoal && Flag(p, "ephemeral")) throw Invalid("deferGoalContinuation cannot be combined with ephemeral.");
        var settingsNode = Object(await ResolveLifecycleAsync("thread/fork", p, source.Settings, fields, source.Id, ct).ConfigureAwait(false));
        settingsNode["ephemeral"] = Flag(p, "ephemeral");
        var settings = Element(settingsNode);
        JsonElement response;
        Guid destination;
        await admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref stopping)) throw new CodexThreadRpcException(-32010, "Native thread host is draining.");
            RequireNoArchiveTransition(source.Id);
            var next = await store.ForkAsync(source.Id, source.Revision, Guid.CreateVersion7(),
                OptionalId(p, "lastTurnId"), OptionalId(p, "beforeTurnId"), ct, settings, deferGoal).ConfigureAwait(false);
            loaded.TryAdd(next.Id, 0);
            destination = next.Id;
            response = Lifecycle(next, !Flag(p, "excludeTurns"));
        }
        finally { admission.Release(); }
        await TryWakeGoalAsync(destination, "threadFork").ConfigureAwait(false);
        return response;
    }

    private JsonElement Lifecycle(CodexThreadDocument thread, bool includeTurns)
    {
        var settings = Object(thread.Settings);
        return Element(new JsonObject
        {
            ["thread"] = Thread(thread, includeTurns), ["model"] = settings["model"]?.DeepClone(),
            ["modelProvider"] = settings["modelProvider"]?.DeepClone(), ["cwd"] = settings["cwd"]?.DeepClone(),
            ["approvalPolicy"] = settings["approvalPolicy"]?.DeepClone(), ["sandbox"] = new JsonObject { ["type"] = "readOnly" },
            ["approvalsReviewer"] = settings["approvalsReviewer"]?.DeepClone(), ["instructionSources"] = new JsonArray(),
            ["reasoningEffort"] = settings["effort"]?.DeepClone(), ["serviceTier"] = settings["serviceTier"]?.DeepClone()
        });
    }

    private static JsonElement Resolve(JsonElement p, JsonElement baseline, string[] allowed)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(p.GetRawText()) > 1_048_576) throw Invalid("Thread settings exceed their bound.");
        ValidateFields(p, allowed);
        var settings = Object(baseline);
        ApplyConfig(settings, p);
        foreach (var name in new[] { "model", "modelProvider", "cwd", "baseInstructions", "developerInstructions", "approvalPolicy", "sandbox", "approvalsReviewer", "serviceTier", "personality" })
            if (p.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null)
            {
                if (v.ValueKind != JsonValueKind.String) throw Invalid("Unsupported settings value: " + name);
                settings[name] = JsonNode.Parse(v.GetRawText());
            }
        // Nullable serviceTier distinguishes an omitted override from explicitly clearing it.
        if (p.TryGetProperty("serviceTier", out var tier) && tier.ValueKind == JsonValueKind.Null) settings["serviceTier"] = null;
        foreach (var field in new[] { "serviceName", "sessionStartSource", "threadSource" })
            if (Text(p, field) is { } metadata)
            {
                if (string.IsNullOrWhiteSpace(metadata) || metadata.Length > 512 || metadata.Any(char.IsControl)) throw Invalid("Invalid thread metadata: " + field);
                if (field == "sessionStartSource" && metadata is not ("startup" or "clear")) throw Invalid("Invalid sessionStartSource.");
                settings[field] = metadata;
            }
        if (p.TryGetProperty("ephemeral", out var ephemeral) && ephemeral.ValueKind != JsonValueKind.Null)
            settings["ephemeral"] = Flag(p, "ephemeral");
        if (settings["modelProvider"]?.GetValue<string>() != "openai" || settings["sandbox"]?.GetValue<string>() != "read-only"
            || settings["approvalPolicy"]?.GetValue<string>() != "never" || settings["approvalsReviewer"]?.GetValue<string>() != "user")
            throw Invalid("This native host exposes a read-only policy; unsupported execution policies require explicit host integration.");
        foreach (var name in new[] { "model", "cwd" })
            if (settings[name] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text) || text.Length > 4096 || text.Any(char.IsControl))
                throw Invalid("Resolved model/cwd must be bounded nonempty strings.");
        if (Text(Element(settings), "personality") is { } personality && personality is not ("none" or "friendly" or "pragmatic"))
            throw Invalid("Invalid deprecated personality value.");
        // The pinned protocol retains this setting but explicitly no longer selects a style.
        var cwd = settings["cwd"] is JsonValue cwdValue && cwdValue.TryGetValue<string>(out var cwdText)
            ? cwdText : throw Invalid("Missing cwd.");
        if (!Path.IsPathFullyQualified(cwd)) throw Invalid("Native cwd must be absolute.");
        // Validate the resolved config and typed RPC layers together before CAS.
        _ = Apply(new CodexResponseOptions(Text(Element(settings), "model") ?? "validation", "validation"), Element(settings));
        if (Text(Element(settings), "verbosity") is { } verbosity && verbosity is not ("low" or "medium" or "high"))
            throw Invalid("Invalid response verbosity.");
        return Element(settings);
    }

    private static void ValidateFields(JsonElement p, string[] names)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in p.EnumerateObject())
            if (!found.Add(field.Name) || !names.Contains(field.Name, StringComparer.Ordinal))
                throw Invalid("Unknown or unsupported native field: " + field.Name);
    }
    private static Guid Id(JsonElement p, string name) => OptionalId(p, name) ?? throw Invalid("Required identity: " + name);
    private static Guid? OptionalId(JsonElement p, string name) => Text(p, name) is { } text
        ? Guid.TryParse(text, out var id) && id != Guid.Empty ? id : throw Invalid("Invalid identity: " + name) : null;
    private static string? Text(JsonElement p, string name) => p.TryGetProperty(name, out var v)
        ? v.ValueKind == JsonValueKind.Null ? null : v.ValueKind == JsonValueKind.String ? v.GetString() : throw Invalid("Expected string: " + name) : null;
    private static bool Flag(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
        ? v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw Invalid("Expected boolean: " + name) : false;
    private static JsonObject Object(JsonElement value) => JsonNode.Parse(value.GetRawText()) as JsonObject ?? throw Invalid("Expected object.");
    private static JsonElement Element(JsonNode node) { using var d = JsonDocument.Parse(node.ToJsonString()); return d.RootElement.Clone(); }
    private static JsonElement Json(string text) { using var d = JsonDocument.Parse(text); return d.RootElement.Clone(); }
    private static CodexThreadRpcException Invalid(string message) => new(-32602, message);
}
