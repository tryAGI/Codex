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
        // A full mode replaces the prior choice even when the model should choose its effort.
        resolved["effort"] = effort;
        var overrides = Object(parameters);
        overrides["model"] = model;
        overrides["effort"] = effort;
        parameters = Element(overrides);
        return Element(resolved);
    }

    /// <summary>Resolve a trusted catalog entry for the current thread and effective model.
    /// Only attach a resolver scoped to the provider and account authorized for this thread.</summary>
    public Func<CodexThreadDocument, string, CodexModelCatalogEntry?>? CollaborationModel { get; init; }

    /// <summary>Host configuration for including collaboration guidance. Mode and effort still apply when disabled.</summary>
    public bool IncludeCollaborationModeInstructions { get; init; } = true;

    private string CollaborationInstructions(CodexThreadDocument thread, string model, JsonElement settings)
    {
        var baseline = ThreadInstructions(settings);
        if (!IncludeCollaborationModeInstructions ||
            (settings.TryGetProperty("includeCollaborationModeInstructions", out var include) && include.ValueKind == JsonValueKind.False))
            return baseline;
        var selected = settings.TryGetProperty("collaborationMode", out var mode) && mode.ValueKind == JsonValueKind.Object;
        var name = selected ? Text(mode, "mode") : "initial";
        if (name is not ("initial" or "plan" or "default")) return baseline;
        string? guidance = null;
        if (CollaborationModel?.Invoke(thread, model) is { } entry)
        {
            if (entry.Model != model) throw Invalid("Collaboration catalog model mismatch.");
            if (entry.Raw.ValueKind == JsonValueKind.Object && entry.Raw.TryGetProperty("model_messages", out var messages)
                && messages.ValueKind == JsonValueKind.Object && messages.TryGetProperty("collaboration_modes", out var modes)
                && modes.ValueKind == JsonValueKind.Object)
                guidance = Text(modes, name);
        }
        // Empty catalog entries intentionally suppress fallback. Initial guidance is catalog-only.
        var text = guidance ?? (selected ? Text(mode, "developer_instructions") : "") ?? BuiltinGuidance(name);
        if (System.Text.Encoding.UTF8.GetByteCount(text) > 65536) throw Invalid("Collaboration guidance exceeds its bound.");
        return text.Length == 0 ? baseline : baseline + "\n<collaboration_mode>\n" + text + "\n</collaboration_mode>";
    }

    private string BuiltinGuidance(string name)
    {
        bool Advertises(string tool) => tools?.Any(item => item.ValueKind == JsonValueKind.Object &&
            Text(item, "type") == "function" && Text(item, "name") == tool) == true;
        var questions = Advertises("request_user_input")
            ? " Ask about important unresolved choices with request_user_input. If unanswered, state reasonable assumptions. Never use it to grant permissions."
            : " Ask directly only about choices that materially affect the outcome. State any assumptions.";
        if (name == "default")
            return "Default mode is active. Previous planning constraints have ended. Carry out the requested work within the current permissions." + questions;
        var checklist = Advertises(CodexTurnPlan.ToolName)
            ? " Do not call update_plan here. That checklist does not switch collaboration modes."
            : string.Empty;
        return "Plan mode is active. Investigate without making changes. Inspect available evidence before asking questions." +
            " Clarify the desired result, constraints, approach and acceptance tests. Do not execute the plan." +
            checklist + questions +
            " Once decisions are settled, present one complete proposal inside <proposed_plan> tags. Replace it in full when revising.";
    }
}
