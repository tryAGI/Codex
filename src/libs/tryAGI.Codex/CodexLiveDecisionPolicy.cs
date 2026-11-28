using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Local, host-approved disposition of a correlated Live decision; not tool authorization.</summary>
public enum CodexLiveDecisionRoute
{
    /// <summary>Do not start a new action.</summary>
    None,
    /// <summary>The host may admit its normal backing reasoning path.</summary>
    Reasoning,
    /// <summary>The host may admit its normal speech path.</summary>
    Speech,
}

/// <summary>Immutable, explicit policy for one provider-confirmed input transcript trigger.
/// Provider answers select only routes that the host has configured. No action is dispatched by this policy.</summary>
public sealed class CodexLiveDecisionPolicy
{
    private readonly Dictionary<string, HashSet<string>> questions;
    private readonly Dictionary<string, CodexLiveDecisionRoute> routes;
    private readonly string triggerId;
    private readonly string sourceType;
    private readonly string routeQuestion;

    /// <summary>Create a policy from the exact configured questions and the observed provider trigger identity.
    /// Output transcript decisions remain diagnostic, to avoid feedback-driven action loops.</summary>
    public CodexLiveDecisionPolicy(string triggerId, CodexLiveDecisionTrigger trigger,
        string routeQuestion, IReadOnlyDictionary<string, CodexLiveDecisionRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(routes);
        if (!CodexLiveFeatures.Identifier(triggerId) || trigger.EventType != "session.input_transcript.delta")
            throw new ArgumentException("Decision routing requires an explicit input transcript trigger identity.");
        _ = CodexLiveFeatures.Triggers([trigger]);
        questions = trigger.Questions.ToDictionary(q => q.Name,
            q => q.Choices.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        if (!questions.TryGetValue(routeQuestion, out var choices) ||
            !choices.SetEquals(routes.Keys) || routes.Values.Any(r => !Enum.IsDefined(r)))
            throw new ArgumentException("Every configured routing choice must have an explicit host disposition.");
        this.routes = new(routes, StringComparer.Ordinal);
        this.triggerId = triggerId;
        this.routeQuestion = routeQuestion;
        sourceType = trigger.EventType;
    }

    internal CodexLiveDecisionSelection? Select(CodexRealtimeEvent source, CodexRealtimeEvent completed)
    {
        if (source.Protocol != "v3" || completed.Protocol != "v3" ||
            source.Type != sourceType || !CodexLiveFeatures.UniqueObject(source.Payload) ||
            CodexRealtimeProtocol.Text(source.Payload, "type") != sourceType ||
            CodexRealtimeProtocol.Text(source.Payload, "event_id") is not { } sourceId ||
            !CodexLiveFeatures.Identifier(sourceId) ||
            completed.Decision is not { } decision || decision.SourceEventId != sourceId ||
            decision.SourceEventType != sourceType || decision.TriggerId != triggerId ||
            decision.Answers.Count != questions.Count ||
            decision.Answers.Any(a => !questions.TryGetValue(a.Name, out var allowed) || !allowed.Contains(a.Choice)))
            return null;

        // Bind the exact observed source and normalized answer set. Do not persist arbitrary
        // provider text or let a changed answer under the same identity authorize another action.
        var sourceText = source.Payload.GetRawText();
        if (Encoding.UTF8.GetByteCount(sourceText) > 64 * 1024) return null;
        var answer = decision.Answers.Single(a => a.Name == routeQuestion);
        var canonical = new JsonArray(decision.Answers.OrderBy(a => a.Name, StringComparer.Ordinal)
            .Select(a => (JsonNode)new JsonObject { ["name"] = a.Name, ["choice"] = a.Choice,
                ["confidence"] = a.Confidence }).ToArray());
        var route = routes[answer.Choice];
        return new(sourceId, sourceType, triggerId, route,
            Digest(sourceText), Digest(canonical.ToJsonString()));
    }

    private static string Digest(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

internal sealed record CodexLiveDecisionSelection(string SourceEventId, string SourceEventType,
    string TriggerId, CodexLiveDecisionRoute Route, string SourceSha256, string DecisionSha256);
