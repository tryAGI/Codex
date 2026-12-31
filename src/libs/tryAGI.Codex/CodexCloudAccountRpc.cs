using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex;

/// <summary>A display-safe AWS profile. Never include keys or credential file contents.</summary>
public sealed record CodexCloudProfile(string Name, string? Region);

/// <summary>Presence flags and profile metadata from the authorized environment only.</summary>
public sealed record CodexBedrockDiscovery(IReadOnlyList<CodexCloudProfile> Profiles, string? Region,
    bool HasAccessKeyId, bool HasSecretAccessKey, bool HasBedrockApiKey, bool HasManagedCredentials);

/// <summary>Effective configuration and requirements for the host's current account.</summary>
public sealed record CodexCloudAccountState(string Revision, string ProviderId, string? Region, Uri? Endpoint,
    IReadOnlyList<string>? AllowedLoginMethods, bool NetworkEnabled, IReadOnlyList<string>? AllowedDomains);

/// <summary>Normalized setup candidate. CredentialFile is a host-validated reference, never its contents.</summary>
public sealed record CodexCloudSetup(string ProviderId, string Region, string? Profile = null,
    string? ProjectId = null, string? CredentialFile = null)
{
    /// <inheritdoc/>
    public override string ToString() => "Cloud provider setup [redacted]";
}

/// <summary>Authenticated provider configuration boundary. All operations must stay on the same account.
/// Check login restrictions before discovery. Reject changes in authority, configuration or credential
/// generation at commit. Never persist supplied credential material in the settings document.</summary>
public interface ICodexCloudAccountHost
{
    /// <summary>Authorize the specific RPC and load effective state, including resolved region.</summary>
    ValueTask<CodexCloudAccountState> AuthorizeAsync(string method, CancellationToken ct);
    /// <summary>Return only authorized profiles and environment presence metadata.</summary>
    ValueTask<CodexBedrockDiscovery> DiscoverAsync(string revision, CancellationToken ct);
    /// <summary>Validate credentials using the host network permit and path policy. For GCP,
    /// validate the ADC file if configured and refresh the credential once. Do not mutate settings.</summary>
    ValueTask VerifyAsync(string revision, CodexCloudSetup setup, CancellationToken ct);
    /// <summary>Cancel pending login, commit the verified candidate using revision CAS, clear
    /// stale endpoint overrides and invalidate the model catalog before returning.</summary>
    ValueTask CommitAsync(string revision, CodexCloudSetup setup, CancellationToken ct);
}

internal sealed record CloudEnvironmentCredential(string Type, string? Region);
internal sealed record CloudDiscoveryResult(CodexCloudProfile[] Profiles, CloudEnvironmentCredential[] EnvironmentCredentials);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CloudDiscoveryResult))]
[JsonSerializable(typeof(CodexAppServerBedrockSetupParams))]
[JsonSerializable(typeof(CodexAppServerGcpSetupParams))]
[JsonSerializable(typeof(CodexAppServerBedrockCheckGovCloudRequirementsResponse))]
[JsonSerializable(typeof(CodexAppServerEmpty))]
internal partial class CloudAccountJson : JsonSerializerContext { }

/// <summary>Native Bedrock and Google Cloud setup and read-only discovery. No implicit login,
/// inference, process launch, credential search, or fallback on a failed setup.</summary>
public sealed class CodexCloudAccountRpc(ICodexCloudAccountHost host)
{
    private readonly ICodexCloudAccountHost authority = host ?? throw new ArgumentNullException(nameof(host));
    private const string Discover = "account/bedrock/discover";
    private const string GovCloud = "account/bedrock/checkGovCloudRequirements";
    private const string Bedrock = "account/bedrock/setup";
    private const string Google = "account/gcp/setup";
    private const string Mantle = "amazon-bedrock";
    private const string Runtime = "amazon-bedrock-runtime";

    internal IEnumerable<CodexNativeRpcRoute> Routes(bool allowSetup)
    {
        yield return new(Discover, (args, ct) => InvokeAsync(Discover, args, ct));
        yield return new(GovCloud, (args, ct) => InvokeAsync(GovCloud, args, ct));
        if (!allowSetup) yield break;
        yield return new(Bedrock, (args, ct) => InvokeAsync(Bedrock, args, ct));
        yield return new(Google, (args, ct) => InvokeAsync(Google, args, ct));
    }

    private static CodexAppServerException Invalid() => new(-32600, "Invalid cloud account configuration.");

    private static T Parse<T>(JsonElement? args, JsonTypeInfo<T> info) where T : CodexAppServerPayload
    {
        if (args is not { ValueKind: JsonValueKind.Object } json) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in json.EnumerateObject())
            if (!names.Add(field.Name)) throw Invalid();
        try
        {
            var value = json.Deserialize(info) ?? throw Invalid();
            return value.AdditionalProperties is { Count: > 0 } ? throw Invalid() : value;
        }
        catch (JsonException) { throw Invalid(); }
    }

    private static bool Gov(string? region) => region is "us-gov-east-1" or "us-gov-west-1";

    internal static bool Supported(string region) => Gov(region) || region is "us-east-2" or "us-east-1" or
        "us-west-2" or "ap-southeast-3" or "ap-south-1" or "ap-northeast-1" or "eu-central-1" or
        "eu-west-1" or "eu-west-2" or "eu-south-1" or "eu-north-1" or "sa-east-1";

    private static JsonElement Requirements(CodexCloudAccountState state)
    {
        bool gov = false, warn = false;
        if (state.ProviderId is Mantle or Runtime)
        {
            if (state.Endpoint is { } uri && (!uri.IsAbsoluteUri || string.IsNullOrEmpty(uri.Host))) throw Invalid();
            var domain = state.Endpoint?.IdnHost.TrimEnd('.');
            var region = domain?.Split('.') switch
            {
                ["bedrock-mantle", var r, "api", "aws"] when r.Length != 0 => r,
                ["bedrock-runtime" or "bedrock-runtime-fips", var r, "amazonaws", "com"] when r.Length != 0 => r,
                _ => state.Region?.Trim(),
            };
            if (string.IsNullOrWhiteSpace(region)) throw Invalid();
            gov = Gov(region);
            if (gov)
            {
                domain ??= state.ProviderId == Runtime ? $"bedrock-runtime.{region}.amazonaws.com" :
                    $"bedrock-mantle.{region}.api.aws";
                warn = state.AllowedLoginMethods is not { Count: > 0 } methods || !methods.All(m => m == "api") ||
                    !state.NetworkEnabled || state.AllowedDomains?.Contains(domain, StringComparer.Ordinal) != true;
            }
        }
        return JsonSerializer.SerializeToElement(new CodexAppServerBedrockCheckGovCloudRequirementsResponse
        {
            IsGovCloud = gov, ShouldWarn = warn,
        }, CloudAccountJson.Default.CodexAppServerBedrockCheckGovCloudRequirementsResponse);
    }

    private static CloudEnvironmentCredential[] Credentials(CodexBedrockDiscovery snapshot)
    {
        var result = new List<CloudEnvironmentCredential>();
        var region = string.IsNullOrWhiteSpace(snapshot.Region) ? null : snapshot.Region.Trim();
        if (snapshot.HasAccessKeyId && snapshot.HasSecretAccessKey) result.Add(new("accessKeys", region));
        if (snapshot.HasBedrockApiKey) result.Add(new("bedrockApiKey", region));
        return result.ToArray();
    }

    /// <summary>Invoke one authorized request. A failed or uncertain commit is never replayed.</summary>
    public async Task<JsonElement> InvokeAsync(string method, JsonElement? args, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (method is not (Discover or GovCloud or Bedrock or Google))
            throw new CodexAppServerException(CodexAppServerException.MethodNotFoundCode, "Unknown cloud account method.");
        var state = await authority.AuthorizeAsync(method, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(state.Revision)) throw new UnauthorizedAccessException();
        ct.ThrowIfCancellationRequested();
        var json = CloudAccountJson.Default;
        if (method is Discover or GovCloud)
        {
            if (args is { } value && value.ValueKind != JsonValueKind.Null &&
                (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any())) throw Invalid();
            if (method == GovCloud) return Requirements(state);
            var discovery = await authority.DiscoverAsync(state.Revision, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return JsonSerializer.SerializeToElement(new CloudDiscoveryResult(discovery.Profiles.ToArray(),
                Credentials(discovery)), json.CloudDiscoveryResult);
        }
        CodexCloudSetup candidate;
        if (method == Bedrock)
        {
            var request = Parse(args, json.CodexAppServerBedrockSetupParams);
            var provider = request.ProviderId ?? Mantle;
            var region = request.Region?.Trim();
            var profile = request.Profile?.Trim();
            if (provider is not (Mantle or Runtime) || region is null || !Supported(region) ||
                request.Type is not ("profile" or "environment")) throw Invalid();
            if (request.Type == "environment")
            {
                if (profile is not null) throw Invalid();
                var environment = await authority.DiscoverAsync(state.Revision, ct).ConfigureAwait(false);
                if (environment.HasManagedCredentials || Credentials(environment).Length == 0) throw Invalid();
            }
            else if (string.IsNullOrEmpty(profile) || profile.Any(char.IsControl)) throw Invalid();
            candidate = new(provider, region, profile);
        }
        else
        {
            var request = Parse(args, json.CodexAppServerGcpSetupParams);
            var project = request.ProjectId?.Trim();
            var location = (request.Location ?? "global").Trim();
            if (string.IsNullOrEmpty(project) || request.CredentialFile?.Any(char.IsControl) == true) throw Invalid();
            try { _ = CodexResponsesProvider.Vertex("gcp", project, location); }
            catch (ArgumentException) { throw Invalid(); }
            candidate = new("gcp", location, ProjectId: project, CredentialFile: request.CredentialFile);
        }
        ct.ThrowIfCancellationRequested();
        await authority.VerifyAsync(state.Revision, candidate, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await authority.CommitAsync(state.Revision, candidate, ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(new CodexAppServerEmpty(), json.CodexAppServerEmpty);
    }
}
