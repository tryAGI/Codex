using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>App Server <c>ModelProviderListParams</c> payload.</summary>
public sealed record CodexAppServerModelProviderListParams() : CodexAppServerPayload;

/// <summary>App Server <c>ModelProviderListResponse</c> payload.</summary>
public sealed record CodexAppServerModelProviderListResponse(
    [property: JsonRequired] bool CanChangeDefault,
    [property: JsonRequired] CodexAppServerModelProviderSummary[] Data,
    [property: JsonRequired] string DefaultProviderId) : CodexAppServerPayload;

/// <summary>App Server <c>ModelProviderSummary</c> payload.</summary>
public sealed record CodexAppServerModelProviderSummary(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Name,
    [property: JsonRequired] bool CanEdit,
    [property: JsonRequired] CodexAppServerProviderSettings Settings,
    string? BaseUrl = null) : CodexAppServerPayload;

/// <summary>App Server <c>ModelProviderConfigWriteParams</c> payload.</summary>
public sealed record CodexAppServerModelProviderConfigWriteParams(
    [property: JsonRequired] CodexAppServerProviderSettingsPatch Settings) : CodexAppServerPayload;

/// <summary>App Server <c>ModelProviderConfigWriteResponse</c> payload.</summary>
public sealed record CodexAppServerModelProviderConfigWriteResponse(
    [property: JsonRequired] CodexAppServerModelProviderSummary Provider) : CodexAppServerPayload;

/// <summary>App Server <c>ModelProviderDefaultSetParams</c> payload.</summary>
public sealed record CodexAppServerModelProviderDefaultSetParams(
    [property: JsonRequired] string ProviderId) : CodexAppServerPayload;

/// <summary>App Server <c>ConfigWriteResponse</c> payload.</summary>
public sealed record CodexAppServerConfigWriteResponse(
    [property: JsonRequired] string FilePath,
    [property: JsonRequired] string Status,
    [property: JsonRequired] string Version,
    JsonElement? OverriddenMetadata = null) : CodexAppServerPayload;

/// <summary>App Server <c>AccountSecuritySetupAction</c> payload.</summary>
public sealed record CodexAppServerAccountSecuritySetupAction(
    [property: JsonRequired] string Label,
    [property: JsonRequired] string Url) : CodexAppServerPayload;

/// <summary>App Server <c>AccountSecuritySetupNotice</c> payload.</summary>
public sealed record CodexAppServerAccountSecuritySetupNotice(
    [property: JsonRequired] string AccountId,
    [property: JsonRequired] CodexAppServerAccountSecuritySetupAction Action,
    [property: JsonRequired] string Description,
    [property: JsonRequired] string Title,
    [property: JsonRequired] string UserId) : CodexAppServerPayload;

/// <summary>App Server <c>GetAccountSecuritySetupResponse</c> payload.</summary>
public sealed record CodexAppServerGetAccountSecuritySetupResponse(
    CodexAppServerAccountSecuritySetupNotice? Notice = null) : CodexAppServerPayload;

/// <summary>App Server <c>FeedbackSaveParams</c> payload.</summary>
public sealed record CodexAppServerFeedbackSaveParams(
    [property: JsonRequired] string Classification,
    [property: JsonRequired] string SavePath,
    bool? IncludeLogs = null,
    string[]? ExtraLogFiles = null,
    string? Reason = null,
    Dictionary<string, string>? Tags = null,
    string? ThreadId = null) : CodexAppServerPayload;

/// <summary>App Server <c>FeedbackSaveResponse</c> payload.</summary>
public sealed record CodexAppServerFeedbackSaveResponse(
    [property: JsonRequired] string SavedPath,
    [property: JsonRequired] string ThreadId,
    string? PromptHash = null) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadAttachmentOwnerListParams</c> payload.</summary>
public sealed record CodexAppServerThreadAttachmentOwnerListParams(
    [property: JsonRequired] string AttachmentType,
    [property: JsonRequired] string IdentityKey,
    bool? Archived = null,
    string? Cursor = null,
    uint? Limit = null) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadAttachmentOwnerListResponse</c> payload.</summary>
public sealed record CodexAppServerThreadAttachmentOwnerListResponse(
    [property: JsonRequired] CodexAppServerThreadAttachmentOwner[] Data,
    string? NextCursor = null) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadAttachmentOwner</c> payload.</summary>
public sealed record CodexAppServerThreadAttachmentOwner(
    [property: JsonRequired] bool Archived,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadReadState</c> payload.</summary>
public sealed record CodexAppServerThreadReadState(
    [property: JsonRequired] string Revision,
    CodexAppServerThreadUnreadPosition? FirstUnread = null) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadReadStateChangedNotification</c> payload.</summary>
public sealed record CodexAppServerThreadReadStateChangedNotification(
    [property: JsonRequired] CodexAppServerThreadReadState ReadState,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadPredictionUpdatedNotification</c> payload.</summary>
public sealed record CodexAppServerThreadPredictionUpdatedNotification(
    [property: JsonRequired] CodexAppServerThreadPredictionResult Result,
    [property: JsonRequired] string SourceTurnId,
    [property: JsonRequired] string ThreadId) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadSectionChangedNotification</c> payload.</summary>
public sealed record CodexAppServerThreadSectionChangedNotification(
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? SectionId) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadSampleTextDeltaNotification</c> payload.</summary>
public sealed record CodexAppServerThreadSampleTextDeltaNotification(
    [property: JsonRequired] string Delta,
    [property: JsonRequired] JsonElement RequestId) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadSearchPartialNotification</c> payload.</summary>
public sealed record CodexAppServerThreadSearchPartialNotification(
    [property: JsonRequired] CodexAppServerThreadSearchResult[] Data,
    [property: JsonRequired] JsonElement RequestId) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadSearchResult</c> payload.</summary>
public sealed record CodexAppServerThreadSearchResult(
    [property: JsonRequired] string Snippet,
    [property: JsonRequired] CodexAppServerThread Thread) : CodexAppServerPayload;

/// <summary>App Server <c>ProviderSettings</c> payload.</summary>
public sealed record CodexAppServerProviderSettings(
    [property: JsonRequired] string Type,
    CodexAppServerGatewayAuth? Auth = null,
    string? Profile = null,
    string? Region = null,
    string? CredentialFile = null,
    string? Location = null,
    string? ProjectId = null) : CodexAppServerPayload;

/// <summary>App Server <c>GatewayAuth</c> payload.</summary>
public sealed record CodexAppServerGatewayAuth(
    [property: JsonRequired] string Mode,
    string? EnvKey = null) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadUnreadPosition</c> payload.</summary>
public sealed record CodexAppServerThreadUnreadPosition(
    [property: JsonRequired] string Type,
    string? TurnId = null) : CodexAppServerPayload;

/// <summary>App Server <c>ThreadPredictionResult</c> payload.</summary>
public sealed record CodexAppServerThreadPredictionResult(
    [property: JsonRequired] string Type,
    string? Text = null) : CodexAppServerPayload;

/// <summary>Provider edits preserve omitted fields. Pass a null string to clear a nullable setting.</summary>
[JsonConverter(typeof(CodexAppServerSettingConverter))]
public readonly record struct CodexAppServerSetting
{
    /// <summary>Explicitly replace or clear the setting.</summary>
    public CodexAppServerSetting(string? value) => (IsSet, Value) = (true, value);

    /// <summary>Whether the patch includes the field.</summary>
    public bool IsSet { get; }

    /// <summary>New value, or null to clear.</summary>
    public string? Value { get; }
}

/// <summary>Preserves explicit nulls in provider edits.</summary>
public sealed class CodexAppServerSettingConverter : JsonConverter<CodexAppServerSetting>
{
    /// <inheritdoc/>
    public override CodexAppServerSetting Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType is JsonTokenType.String or JsonTokenType.Null ? new(reader.GetString()) : throw new JsonException();

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, CodexAppServerSetting value, JsonSerializerOptions options)
    {
        if (!value.IsSet) throw new JsonException("An omitted setting must not be serialized.");
        writer.WriteStringValue(value.Value);
    }
}

/// <summary>Provider-specific configuration edits. Credentials are referenced by name or path.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(CodexAppServerGatewayPatch), "customGateway")]
[JsonDerivedType(typeof(CodexAppServerBedrockPatch), "bedrock")]
[JsonDerivedType(typeof(CodexAppServerGcpPatch), "gcp")]
public abstract record CodexAppServerProviderSettingsPatch;

/// <summary>Gateway provider settings.</summary>
public sealed record CodexAppServerGatewayPatch(string? ProviderId = null, string? Name = null) : CodexAppServerProviderSettingsPatch
{
    /// <summary>Optional BaseUrl edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CodexAppServerSetting BaseUrl { get; init; }

    /// <summary>Optional EnvKey edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CodexAppServerSetting EnvKey { get; init; }
}

/// <summary>Bedrock provider settings.</summary>
public sealed record CodexAppServerBedrockPatch : CodexAppServerProviderSettingsPatch
{
    /// <summary>Target an installed Bedrock provider.</summary>
    public CodexAppServerBedrockPatch(string providerId) => ProviderId =
        providerId is "amazon-bedrock" or "amazon-bedrock-runtime" ? providerId :
            throw new ArgumentException("Unknown Bedrock provider.", nameof(providerId));

    /// <summary>Bedrock provider identifier.</summary>
    public string ProviderId { get; }

    /// <summary>Optional Profile edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CodexAppServerSetting Profile { get; init; }

    /// <summary>Optional Region edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CodexAppServerSetting Region { get; init; }
}

/// <summary>Gcp provider settings.</summary>
public sealed record CodexAppServerGcpPatch() : CodexAppServerProviderSettingsPatch
{
    /// <summary>Fixed provider identifier.</summary>
    public string ProviderId => "gcp";

    /// <summary>Optional CredentialFile edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CodexAppServerSetting CredentialFile { get; init; }

    /// <summary>Optional Location edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CodexAppServerSetting Location { get; init; }

    /// <summary>Optional ProjectId edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CodexAppServerSetting ProjectId { get; init; }
}

/// <summary>Null parameters for requests with no input.</summary>
[JsonConverter(typeof(CodexAppServerNoParamsConverter))]
public readonly record struct CodexAppServerNoParams;

/// <summary>Serializes the App Server null parameter type.</summary>
public sealed class CodexAppServerNoParamsConverter : JsonConverter<CodexAppServerNoParams>
{
    /// <inheritdoc/>
    public override CodexAppServerNoParams Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? default : throw new JsonException();

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, CodexAppServerNoParams value, JsonSerializerOptions options) =>
        writer.WriteNullValue();
}

public static partial class CodexAppServerMethods
{
    /// <summary><c>modelProvider/list</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerModelProviderListParams, CodexAppServerModelProviderListResponse> ModelProviderList { get; } =
        new("modelProvider/list", CodexAppServerJson.Default.CodexAppServerModelProviderListParams, CodexAppServerJson.Default.CodexAppServerModelProviderListResponse);

    /// <summary><c>modelProvider/config/write</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerModelProviderConfigWriteParams, CodexAppServerModelProviderConfigWriteResponse> ModelProviderConfigWrite { get; } =
        new("modelProvider/config/write", CodexAppServerJson.Default.CodexAppServerModelProviderConfigWriteParams, CodexAppServerJson.Default.CodexAppServerModelProviderConfigWriteResponse);

    /// <summary><c>modelProvider/default/set</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerModelProviderDefaultSetParams, CodexAppServerConfigWriteResponse> ModelProviderDefaultSet { get; } =
        new("modelProvider/default/set", CodexAppServerJson.Default.CodexAppServerModelProviderDefaultSetParams, CodexAppServerJson.Default.CodexAppServerConfigWriteResponse);

    /// <summary><c>feedback/save</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFeedbackSaveParams, CodexAppServerFeedbackSaveResponse> FeedbackSave { get; } =
        new("feedback/save", CodexAppServerJson.Default.CodexAppServerFeedbackSaveParams, CodexAppServerJson.Default.CodexAppServerFeedbackSaveResponse);

    /// <summary><c>thread/attachmentOwner/list</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerThreadAttachmentOwnerListParams, CodexAppServerThreadAttachmentOwnerListResponse> ThreadAttachmentOwnerList { get; } =
        new("thread/attachmentOwner/list", CodexAppServerJson.Default.CodexAppServerThreadAttachmentOwnerListParams, CodexAppServerJson.Default.CodexAppServerThreadAttachmentOwnerListResponse);

    /// <summary><c>account/securitySetup/read</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerNoParams, CodexAppServerGetAccountSecuritySetupResponse> GetAccountSecuritySetup { get; } =
        new("account/securitySetup/read", CodexAppServerJson.Default.CodexAppServerNoParams, CodexAppServerJson.Default.CodexAppServerGetAccountSecuritySetupResponse);
}

public static partial class CodexAppServerNotifications
{
    /// <summary><c>thread/readState/changed</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadReadStateChangedNotification> ThreadReadStateChanged { get; } =
        new("thread/readState/changed", CodexAppServerJson.Default.CodexAppServerThreadReadStateChangedNotification);

    /// <summary><c>thread/prediction/updated</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadPredictionUpdatedNotification> ThreadPredictionUpdated { get; } =
        new("thread/prediction/updated", CodexAppServerJson.Default.CodexAppServerThreadPredictionUpdatedNotification);

    /// <summary><c>thread/section/changed</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadSectionChangedNotification> ThreadSectionChanged { get; } =
        new("thread/section/changed", CodexAppServerJson.Default.CodexAppServerThreadSectionChangedNotification);

    /// <summary><c>thread/sample/textDelta</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadSampleTextDeltaNotification> ThreadSampleTextDelta { get; } =
        new("thread/sample/textDelta", CodexAppServerJson.Default.CodexAppServerThreadSampleTextDeltaNotification);

    /// <summary><c>thread/search/partial</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerThreadSearchPartialNotification> ThreadSearchPartial { get; } =
        new("thread/search/partial", CodexAppServerJson.Default.CodexAppServerThreadSearchPartialNotification);
}
