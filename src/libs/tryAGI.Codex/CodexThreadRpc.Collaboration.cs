using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Client-visible collaboration preset. A null setting leaves that choice to the caller.</summary>
/// <param name="Name">Display name.</param>
/// <param name="Mode">Wire mode.</param>
/// <param name="Model">Optional model override.</param>
/// <param name="ReasoningEffort">Optional reasoning effort override.</param>
public sealed record CodexCollaborationModeMask(string Name, string Mode, string? Model,
    [property: JsonPropertyName("reasoning_effort")] string? ReasoningEffort);

/// <summary>Native collaborationMode/list response in upstream preset order.</summary>
/// <param name="Data">Plan followed by Default.</param>
public sealed record CodexCollaborationModeListResponse(IReadOnlyList<CodexCollaborationModeMask> Data);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CodexCollaborationModeListResponse))]
internal sealed partial class CodexCollaborationJson : JsonSerializerContext;

public sealed partial class CodexThreadRpc
{
    /// <summary>Return the Rust 0.180 preset masks without exposing developer instructions.</summary>
    public static CodexCollaborationModeListResponse ListCollaborationModes() =>
        new([new("Plan", "plan", null, "medium"), new("Default", "default", null, null)]);

    private static JsonElement CollaborationModes(JsonElement parameters)
    {
        ValidateFields(parameters, []);
        return JsonSerializer.SerializeToElement(ListCollaborationModes(),
            CodexCollaborationJson.Default.CodexCollaborationModeListResponse);
    }

    /// <summary>Host approval for caller-authored instructions and mode changes on threads with goals.
    /// A supplied callback may also refuse any other explicit mode change.</summary>
    public Func<CodexThreadDocument, string, string?, bool>? AuthorizeCollaborationMode { get; init; }

    // Rust step settings replace the full mode before considering legacy model/effort.
    // Persist model and effort only in the existing configuration slots so future
    // account refreshes and explicit turn overrides cannot diverge from the mode.
    private JsonElement ResolveCollaboration(ref JsonElement parameters, JsonElement baseline, CodexThreadDocument thread)
    {
        if (!parameters.TryGetProperty("collaborationMode", out var mode) || mode.ValueKind == JsonValueKind.Null)
            return baseline;
        if (mode.ValueKind != JsonValueKind.Object) throw Invalid("Expected a collaboration mode.");
        ValidateFields(mode, ["mode", "settings"]);
        var name = Text(mode, "mode") switch
        {
            "plan" => "plan",
            "default" or "code" or "pair_programming" or "execute" or "custom" => "default",
            _ => throw Invalid("Unsupported collaboration mode.")
        };
        if (!mode.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Object)
            throw Invalid("Missing collaboration settings.");
        ValidateFields(settings, ["model", "reasoning_effort", "developer_instructions"]);
        var model = Text(settings, "model") ?? throw Invalid("Missing collaboration model.");
        var effort = Text(settings, "reasoning_effort");
        if (effort is not (null or "none" or "minimal" or "low" or "medium" or "high" or "xhigh"))
            throw Invalid("Invalid collaboration reasoning effort.");
        var instructions = Text(settings, "developer_instructions");
        if (instructions is not null && System.Text.Encoding.UTF8.GetByteCount(instructions) > 65536)
            throw Invalid("Collaboration instructions exceed their bound.");
        var authorized = AuthorizeCollaborationMode?.Invoke(thread, name, instructions)
            ?? (instructions is null && thread.Goal is null);
        if (!authorized) throw Invalid("Collaboration override requires host authorization.");
        var resolved = Object(baseline);
        resolved["collaborationMode"] = new JsonObject { ["mode"] = name, ["developer_instructions"] = instructions };
        var overrides = Object(parameters);
        overrides["model"] = model;
        overrides["effort"] = effort;
        parameters = Element(overrides);
        return Element(resolved);
    }

    private static string CollaborationInstructions(JsonElement settings)
    {
        var baseline = ThreadInstructions(settings);
        if (!settings.TryGetProperty("collaborationMode", out var mode) || mode.ValueKind != JsonValueKind.Object)
            return baseline;
        var name = Text(mode, "mode");
        if (name is not ("plan" or "default")) return baseline;
        var text = Text(mode, "developer_instructions") ?? (name == "plan"
            ? "Plan mode is active. Investigate without making changes. Resolve material uncertainties and present a decision-complete plan inside <proposed_plan> tags. Do not execute the plan."
            : "Default mode is active. Previous planning constraints have ended. Carry out the requested work within the current permissions. Use request_user_input only when available and needed for clarification.");
        return text.Length == 0 ? baseline : baseline + "\n<collaboration_mode>\n" + text + "\n</collaboration_mode>";
    }
}
