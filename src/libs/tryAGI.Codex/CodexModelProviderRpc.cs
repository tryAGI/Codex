using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>Read the effective provider's capabilities without contacting the provider.</summary>
public sealed record CodexAppServerModelProviderCapabilitiesReadParams() : CodexAppServerPayload;

/// <summary>Provider support alone never grants permission to use a tool.</summary>
public sealed record CodexAppServerModelProviderCapabilitiesReadResponse(
    [property: JsonRequired] bool ImageGeneration,
    [property: JsonRequired] bool WebSearch) : CodexAppServerPayload;

public static partial class CodexAppServerMethods
{
    /// <summary><c>modelProvider/capabilities/read</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerModelProviderCapabilitiesReadParams,
        CodexAppServerModelProviderCapabilitiesReadResponse> ModelProviderCapabilitiesRead { get; } =
        new("modelProvider/capabilities/read", CodexAppServerJson.Default.CodexAppServerModelProviderCapabilitiesReadParams,
            CodexAppServerJson.Default.CodexAppServerModelProviderCapabilitiesReadResponse);
}

/// <summary>One atomic, caller-scoped view of configured providers and the effective route.
/// The default can be an unlisted provider. Capability values come from trusted host policy.</summary>
public sealed record CodexModelProviderSnapshot(string Revision, CodexAppServerModelProviderListResponse Providers,
    CodexAppServerModelProviderCapabilitiesReadResponse Capabilities);

/// <summary>Implementations must recheck authority and compare the expected revision atomically.
/// Edits preserve unmentioned settings and never imply provider selection, authentication or inference.</summary>
public interface ICodexModelProviderSettings
{
    /// <summary>Read one authorized snapshot. Only include display-safe settings.</summary>
    Task<CodexModelProviderSnapshot> ReadAsync(CancellationToken cancellationToken);
    /// <summary>Change only the default. Reject stale revisions and unauthorized targets.</summary>
    Task<CodexAppServerConfigWriteResponse> SetDefaultAsync(string expectedRevision, string providerId,
        CancellationToken cancellationToken);
    /// <summary>Validate and commit an exact edit. The host controls creation, paths, endpoint policy and credential references.</summary>
    Task<CodexAppServerModelProviderSummary> WriteAsync(string expectedRevision,
        CodexAppServerProviderSettingsPatch patch, CancellationToken cancellationToken);
}

/// <summary>Explicit model choice and checked capabilities, without any assertion about actual inference.</summary>
public sealed record CodexModelSelection(CodexModelCatalogEntry RequestedModel, string? RequestedEffort,
    string? EffectiveEffort, string? ConfirmedModel = null);

/// <summary>Native provider RPCs using the host's revisioned settings and no ambient credentials.</summary>
public sealed class CodexModelProviderRpc(ICodexModelProviderSettings settings)
{
    private readonly ICodexModelProviderSettings host = settings ?? throw new ArgumentNullException(nameof(settings));

    /// <summary>Validate a requested model without replacing unsupported explicit choices or guessing entitlement.</summary>
    public static CodexModelSelection Select(CodexModelCatalogSnapshot catalog, string model, string? effort = null,
        string? inputModality = null, bool requireApiSupport = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var entry = catalog.Find(model) ?? throw Invalid("Unknown model.");
        var effective = effort ?? entry.DefaultReasoningEffort;
        if (requireApiSupport && entry.SupportedInApi != true ||
            inputModality is not null && entry.InputModalities?.Contains(inputModality, StringComparer.Ordinal) != true ||
            effort is not null && entry.SupportsReasoningEffort(effort) != true ||
            effective is not null && entry.SupportsReasoningEffort(effective) == false)
            throw Invalid("Unsupported or unverified model capability.");
        return new(entry, effort, effective);
    }

    /// <summary>Dispatches provider operations. No mutation is retried after an uncertain outcome.</summary>
    public async Task<JsonElement> InvokeAsync(string method, JsonElement? parameters = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = parameters ?? JsonSerializer.SerializeToElement(new CodexAppServerModelProviderListParams(),
            CodexAppServerMethods.ModelProviderList.ParamsType);
        if (input.ValueKind != JsonValueKind.Object) throw Invalid("Expected provider parameters.");
        switch (method)
        {
            case "modelProvider/list":
            case "modelProvider/capabilities/read":
                Fields(input);
                break;
            case "modelProvider/default/set":
                Fields(input, "providerId");
                break;
            case "modelProvider/config/write":
                Fields(input, "settings");
                break;
            default: throw new CodexThreadRpcException(-32601, "Unknown model provider method.");
        }
        var snapshot = await host.ReadAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var list = snapshot.Providers;
        if (string.IsNullOrWhiteSpace(snapshot.Revision) || string.IsNullOrWhiteSpace(list.DefaultProviderId) ||
            list.Data.Any(p => string.IsNullOrWhiteSpace(p.Id)) ||
            list.Data.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != list.Data.Length)
            throw Invalid("Invalid provider configuration.");
        if (method == "modelProvider/capabilities/read")
            return JsonSerializer.SerializeToElement(snapshot.Capabilities, CodexAppServerMethods.ModelProviderCapabilitiesRead.ResultType);
        if (method == "modelProvider/list")
        {
            var data = new JsonArray();
            foreach (var item in list.Data.OrderBy(item => item.Id, StringComparer.Ordinal)) data.Add((JsonNode)Summary(item));
            return JsonSerializer.SerializeToElement(new JsonObject { ["data"] = data, ["defaultProviderId"] = list.DefaultProviderId,
                ["canChangeDefault"] = list.CanChangeDefault }, ProviderJson.Default.JsonObject);
        }
        if (method == "modelProvider/default/set")
        {
            var id = Text(input, "providerId");
            if (!list.CanChangeDefault || !list.Data.Any(p => p.Id == id))
                throw Invalid("Changing to this provider is not allowed.");
            var result = await host.SetDefaultAsync(snapshot.Revision, id, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(result, CodexAppServerMethods.ModelProviderDefaultSet.ResultType);
        }
        if (!input.TryGetProperty("settings", out var edits) || edits.ValueKind != JsonValueKind.Object)
            throw Invalid("Expected provider settings.");
        var type = Text(edits, "type");
        string? target = null;
        if (type != "customGateway" || edits.TryGetProperty("providerId", out var supplied) && supplied.ValueKind != JsonValueKind.Null)
            target = Text(edits, "providerId");
        if (target is not null && !list.Data.Any(p => p.Id == target && p.CanEdit && p.Settings.Type == type))
            throw Invalid("Provider is not editable.");
        CodexAppServerSetting Edit(string name) => !edits.TryGetProperty(name, out var v) ? default :
            new(v.ValueKind == JsonValueKind.Null ? null : Text(edits, name));
        CodexAppServerProviderSettingsPatch patch;
        switch (type)
        {
            case "customGateway":
                Fields(edits, "type", "providerId", "name", "envKey", "baseUrl");
                var name = Edit("name").Value;
                var url = Edit("baseUrl");
                if (target is null && (name is null || url.Value is null) || url.Value is not null && SafeUrl(url.Value) is null)
                    throw Invalid("Invalid custom gateway.");
                patch = new CodexAppServerGatewayPatch(target, name) { EnvKey = Edit("envKey"), BaseUrl = url };
                break;
            case "bedrock" when target is "amazon-bedrock" or "amazon-bedrock-runtime":
                Fields(edits, "type", "providerId", "profile", "region");
                patch = new CodexAppServerBedrockPatch(target) { Profile = Edit("profile"), Region = Edit("region") };
                break;
            case "gcp" when target == "gcp":
                Fields(edits, "type", "providerId", "projectId", "location", "credentialFile");
                patch = new CodexAppServerGcpPatch { ProjectId = Edit("projectId"), Location = Edit("location"),
                    CredentialFile = Edit("credentialFile") };
                break;
            default: throw Invalid("Invalid provider settings type.");
        }
        var updated = await host.WriteAsync(snapshot.Revision, patch, cancellationToken).ConfigureAwait(false);
        if (target is not null && updated.Id != target || updated.Settings.Type != type)
            throw new CodexProtocolException("Unexpected provider update receipt.");
        return JsonSerializer.SerializeToElement(new JsonObject { ["provider"] = Summary(updated) }, ProviderJson.Default.JsonObject);
    }

    private static JsonObject Summary(CodexAppServerModelProviderSummary item)
    {
        var value = JsonSerializer.SerializeToNode(item with { BaseUrl = null },
            CodexAppServerJson.Default.CodexAppServerModelProviderSummary)?.AsObject() ?? throw Invalid("Invalid provider.");
        value["baseUrl"] = SafeUrl(item.BaseUrl);
        var config = value["settings"]?.AsObject() ?? throw Invalid("Missing provider settings.");
        if (item.Settings.Type == "bedrock")
        {
            config["profile"] = item.Settings.Profile;
            config["region"] = item.Settings.Region;
        }
        if (item.Settings.Type == "gcp")
        {
            config["projectId"] = item.Settings.ProjectId;
            config["location"] = item.Settings.Location;
            config["credentialFile"] = item.Settings.CredentialFile;
        }
        if (item.Settings.Auth is { Mode: "externallyConfigured" } auth && config["auth"] is JsonObject obj)
            obj["envKey"] = auth.EnvKey;
        return value;
    }

    private static string? SafeUrl(string? raw) => Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.Host.Length != 0 && !raw.Any(char.IsControl) &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? raw : null;

    private static string Text(JsonElement input, string field) => input.TryGetProperty(field, out var value)
        && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 4096 } s &&
        !string.IsNullOrWhiteSpace(s) && !s.Any(char.IsControl) ? s : throw Invalid("Invalid provider field.");

    private static void Fields(JsonElement value, params string[] allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!seen.Add(property.Name) || !allowed.Contains(property.Name, StringComparer.Ordinal))
                throw Invalid("Unexpected or duplicate provider field.");
    }

    private static CodexThreadRpcException Invalid(string message) => new(-32600, message);
}

[JsonSerializable(typeof(JsonObject))]
internal partial class ProviderJson : JsonSerializerContext;
