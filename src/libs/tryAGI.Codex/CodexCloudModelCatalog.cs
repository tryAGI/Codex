using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexResponsesProvider
{
    private static readonly (string Slug, string Label)[] BedrockModels =
    [
        ("gpt-6.3-astra", "GPT-6.3 Astra"), ("gpt-6.2-sol", "GPT-6.2 Sol"),
        ("gpt-6.2-astra", "GPT-6.2 Astra"), ("gpt-6.1-terra", "GPT-6.1 Terra"),
        ("gpt-6.1-sol", "GPT-6.1 Sol"), ("gpt-6-astra", "GPT-6-Astra"),
        ("gpt-6-sol", "GPT-6 Sol"), ("gpt-6-luna", "GPT-6 Luna"),
        ("gpt-5.6-sol", "GPT-5.6 Sol"), ("gpt-5.6-terra", "GPT-5.6 Terra"),
        ("gpt-5.6-luna", "GPT-5.6 Luna"), ("gpt-5.5", "GPT-5.5"),
    ];

    private static bool VertexModel(string slug) => slug is "gpt-6-astra" or "gpt-6-luna" or
        "gpt-6.1-sol" or "gpt-6.1-terra" or "gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-6.3-astra";

    private static bool AstraWithoutAudio(string slug) => slug is "gpt-6.3-astra" or "openai.gpt-6.3-astra" or
        "global.openai.gpt-6.3-astra" or "us.openai.gpt-6.3-astra";

    /// <summary>Build the native model/list source for this provider from the pinned OpenAI
    /// bundle or an explicit provider catalog. Static availability never proves entitlement.</summary>
    public CodexModelCatalogSource CreateCloudCatalog(string version, JsonElement catalog, CodexModelCatalogOrigin origin)
    {
        if (origin is not (CodexModelCatalogOrigin.Bundled or CodexModelCatalogOrigin.ExplicitConfig))
            throw new ArgumentException("Expected a static catalog.", nameof(origin));
        if (Route.AuthMode is not (CodexProviderAuthMode.GoogleCloud or CodexProviderAuthMode.AmazonBedrock))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.UnsupportedOperation);
        if (Encoding.UTF8.GetByteCount(catalog.GetRawText()) > 16_777_216)
            throw new ArgumentException("Catalog is too large.", nameof(catalog));
        var entries = CodexClient.ParseModelCatalog(catalog);
        var result = new JsonArray();
        bool vertex = Route.AuthMode == CodexProviderAuthMode.GoogleCloud;
        if (origin == CodexModelCatalogOrigin.ExplicitConfig || vertex)
        {
            foreach (var entry in entries)
            {
                if (vertex && origin == CodexModelCatalogOrigin.Bundled && !VertexModel(entry.Model)) continue;
                result.Add((JsonNode)CloudEntry(entry, vertex));
            }
        }
        else
        {
            var byName = entries.ToDictionary(e => e.Model, StringComparer.Ordinal);
            var runtime = IsRuntime(Route.BaseUri);
            var gov = !runtime && Route.BaseUri.IdnHost.StartsWith("bedrock-mantle.us-gov-", StringComparison.Ordinal);
            for (var zone = 0; zone < (runtime ? 2 : 1); zone++)
            {
                for (var i = 0; i < BedrockModels.Length; i++)
                {
                    var (slug, label) = BedrockModels[i];
                    if (runtime && slug == "gpt-5.5" || gov && slug is not ("gpt-5.6-terra" or "gpt-5.6-luna")) continue;
                    if (!byName.TryGetValue(slug, out var entry))
                        throw new CodexProtocolException("Incomplete bundled Bedrock model inventory.");
                    var item = CloudEntry(entry, false);
                    var prefix = !runtime ? "" : zone == 0 ? "global." : "us.";
                    item["slug"] = prefix + "openai." + slug;
                    item["display_name"] = label + (!runtime ? "" : zone == 0 ? " (Global)" : " (US cross-region)");
                    item["priority"] = i + zone * (BedrockModels.Length - 1);
                    item["visibility"] = "list";
                    item["upgrade"] = null;
                    item["availability_nux"] = null;
                    if (gov) item["tool_mode"] = null;
                    if (slug == "gpt-5.5")
                    {
                        item["context_window"] = 272000;
                        item["max_context_window"] = 272000;
                    }
                    else item["use_responses_lite"] = runtime;
                    item["additional_speed_tiers"] = new JsonArray();
                    item["default_service_tier"] = null;
                    var tiers = new JsonArray();
                    if (slug is "gpt-6-astra" or "gpt-6.1-sol" or "gpt-6.2-astra")
                        tiers.Add((JsonNode)new JsonObject { ["id"] = "ultrafast", ["name"] = "Ultrafast",
                            ["description"] = "The fastest available responses for latency-sensitive work." });
                    item["service_tiers"] = tiers;
                    result.Add((JsonNode)item);
                }
            }
        }
        var envelope = new JsonObject { ["models"] = result };
        using var document = JsonDocument.Parse(envelope.ToJsonString());
        return CodexModelCatalogSource.ForStatic(Route.Id, Route.AuthMode, version, document.RootElement, origin);
    }

    private static JsonObject CloudEntry(CodexModelCatalogEntry entry, bool vertex)
    {
        var item = JsonNode.Parse(entry.Raw.GetRawText()) as JsonObject ??
            throw new CodexProtocolException("Invalid cloud model.");
        void Remove(string property, Func<JsonNode?, bool> discard)
        {
            if (item[property] is not JsonArray values) return;
            for (var i = values.Count - 1; i >= 0; i--)
                if (discard(values[i])) values.RemoveAt(i);
        }
        Remove("supported_reasoning_levels", value => value?["effort"]?.GetValue<string>() == "persistent");
        if (entry.DefaultReasoningEffort == "persistent") item["default_reasoning_level"] = null;
        if (AstraWithoutAudio(entry.Model))
            Remove("input_modalities", value => value?.GetValue<string>() == "audio");
        if (vertex)
        {
            Remove("additional_speed_tiers", value => value?.GetValue<string>() is "fast" or "priority");
            Remove("service_tiers", value => value?["id"]?.GetValue<string>() is "fast" or "priority");
            if (item["default_service_tier"]?.GetValue<string>() is "fast" or "priority")
                item["default_service_tier"] = null;
            item["apply_patch_tool_type"] = null;
            item["supports_reasoning_summary_parameter"] = false;
        }
        else item["web_search_tool_type"] = "text";
        return item;
    }

    internal void CheckCloudRequest(CodexResponseOptions settings, IReadOnlyList<JsonElement> input)
    {
        if (Route.AuthMode is not (CodexProviderAuthMode.GoogleCloud or CodexProviderAuthMode.AmazonBedrock)) return;
        var vertex = Route.AuthMode == CodexProviderAuthMode.GoogleCloud;
        if (settings.ReasoningEffort == "persistent" || vertex && (settings.ServiceTier is "fast" or "priority" ||
            settings.ReasoningSummary is not (null or "none")))
            throw new CodexProviderRouteException(CodexProviderRouteFailure.UnsupportedOperation);
        foreach (var tool in settings.Tools)
        {
            var type = CodexRealtimeProtocol.Text(tool, "type");
            if (type == "image_generation" || vertex && type is "function" or "custom" &&
                CodexRealtimeProtocol.Text(tool, "name") == "apply_patch" ||
                type is "web_search" or "web_search_preview" && (vertex || IsRuntime(Route.BaseUri) ||
                    !tool.TryGetProperty("external_web_access", out var external) || external.ValueKind != JsonValueKind.False))
                throw new CodexProviderRouteException(CodexProviderRouteFailure.UnsupportedOperation);
        }
        if (!AstraWithoutAudio(settings.Model)) return;
        foreach (var item in input)
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (CodexRealtimeProtocol.Text(item, "type") == "input_audio" ||
                item.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array &&
                parts.EnumerateArray().Any(part => part.ValueKind == JsonValueKind.Object &&
                    CodexRealtimeProtocol.Text(part, "type") == "input_audio"))
                throw new CodexProviderRouteException(CodexProviderRouteFailure.UnsupportedOperation);
        }
    }
}
