using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex;

/// <summary>Typed server callback metadata. Parsing a request confers no authority to act on it.</summary>
public sealed record CodexAppServerCallback<TParams, TResult>(
    string Method, JsonTypeInfo<TParams> ParamsType, JsonTypeInfo<TResult> ResultType)
    where TParams : CodexAppServerPayload
    where TResult : CodexAppServerPayload
{
    /// <summary>Match the exact wire method and parse its parameters. The original request owns the RPC ID.</summary>
    public bool TryRead(CodexAppServerRequest request,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TParams? parameters)
    {
        ArgumentNullException.ThrowIfNull(request);
        parameters = null;
        if (!string.Equals(request.Method, Method, StringComparison.Ordinal)) return false;
        if (request.Params is not { ValueKind: JsonValueKind.Object } body)
            throw new JsonException("Expected a server request object.");
        parameters = body.Deserialize(ParamsType) ?? throw new JsonException("Missing server request body.");
        return true;
    }

    /// <summary>Serialize the host's explicit result for ServerRequestHandler without adding an RPC envelope.</summary>
    public JsonElement WriteResult(TResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return JsonSerializer.SerializeToElement(result, ResultType);
    }
}

/// <summary>App Server requests handled by the host. No callback is automatically accepted.</summary>
public static class CodexAppServerRequests
{
    /// <summary><c>item/commandExecution/requestApproval</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerCommandExecutionRequestApprovalParams, CodexAppServerCommandExecutionRequestApprovalResponse> CommandExecutionRequestApproval { get; } =
        new("item/commandExecution/requestApproval", CodexAppServerJson.Default.CodexAppServerCommandExecutionRequestApprovalParams,
            CodexAppServerJson.Default.CodexAppServerCommandExecutionRequestApprovalResponse);

    /// <summary><c>item/fileChange/requestApproval</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerFileChangeRequestApprovalParams, CodexAppServerFileChangeRequestApprovalResponse> FileChangeRequestApproval { get; } =
        new("item/fileChange/requestApproval", CodexAppServerJson.Default.CodexAppServerFileChangeRequestApprovalParams,
            CodexAppServerJson.Default.CodexAppServerFileChangeRequestApprovalResponse);

    /// <summary><c>item/tool/requestUserInput</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerToolRequestUserInputParams, CodexAppServerToolRequestUserInputResponse> ToolRequestUserInput { get; } =
        new("item/tool/requestUserInput", CodexAppServerJson.Default.CodexAppServerToolRequestUserInputParams,
            CodexAppServerJson.Default.CodexAppServerToolRequestUserInputResponse);

    /// <summary><c>mcpServer/elicitation/request</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerMcpServerElicitationRequestParams, CodexAppServerMcpServerElicitationRequestResponse> McpServerElicitationRequest { get; } =
        new("mcpServer/elicitation/request", CodexAppServerJson.Default.CodexAppServerMcpServerElicitationRequestParams,
            CodexAppServerJson.Default.CodexAppServerMcpServerElicitationRequestResponse);

    /// <summary><c>item/permissions/requestApproval</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerPermissionsRequestApprovalParams, CodexAppServerPermissionsRequestApprovalResponse> PermissionsRequestApproval { get; } =
        new("item/permissions/requestApproval", CodexAppServerJson.Default.CodexAppServerPermissionsRequestApprovalParams,
            CodexAppServerJson.Default.CodexAppServerPermissionsRequestApprovalResponse);

    /// <summary><c>item/tool/call</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerDynamicToolCallParams, CodexAppServerDynamicToolCallResponse> DynamicToolCall { get; } =
        new("item/tool/call", CodexAppServerJson.Default.CodexAppServerDynamicToolCallParams,
            CodexAppServerJson.Default.CodexAppServerDynamicToolCallResponse);

    /// <summary><c>account/chatgptAuthTokens/refresh</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerChatgptAuthTokensRefreshParams, CodexAppServerChatgptAuthTokensRefreshResponse> ChatgptAuthTokensRefresh { get; } =
        new("account/chatgptAuthTokens/refresh", CodexAppServerJson.Default.CodexAppServerChatgptAuthTokensRefreshParams,
            CodexAppServerJson.Default.CodexAppServerChatgptAuthTokensRefreshResponse);

    /// <summary><c>attestation/generate</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerAttestationGenerateParams, CodexAppServerAttestationGenerateResponse> AttestationGenerate { get; } =
        new("attestation/generate", CodexAppServerJson.Default.CodexAppServerAttestationGenerateParams,
            CodexAppServerJson.Default.CodexAppServerAttestationGenerateResponse);

    /// <summary><c>applyPatchApproval</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerApplyPatchApprovalParams, CodexAppServerApplyPatchApprovalResponse> ApplyPatchApproval { get; } =
        new("applyPatchApproval", CodexAppServerJson.Default.CodexAppServerApplyPatchApprovalParams,
            CodexAppServerJson.Default.CodexAppServerApplyPatchApprovalResponse);

    /// <summary><c>execCommandApproval</c>.</summary>
    public static CodexAppServerCallback<CodexAppServerExecCommandApprovalParams, CodexAppServerExecCommandApprovalResponse> ExecCommandApproval { get; } =
        new("execCommandApproval", CodexAppServerJson.Default.CodexAppServerExecCommandApprovalParams,
            CodexAppServerJson.Default.CodexAppServerExecCommandApprovalResponse);
}

/// <summary>App Server <c>CommandExecutionRequestApprovalParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecutionRequestApprovalParams(
    [property: JsonRequired] string ItemId,
    [property: JsonRequired] long StartedAtMs,
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string TurnId,
    CodexAppServerAdditionalPermissionProfile? AdditionalPermissions = null,
    string? ApprovalId = null,
    IReadOnlyList<JsonElement>? AvailableDecisions = null,
    string? Command = null,
    IReadOnlyList<JsonElement>? CommandActions = null,
    string? Cwd = null,
    string? EnvironmentId = null,
    string? Kind = null,
    CodexAppServerNetworkApprovalContext? NetworkApprovalContext = null,
    IReadOnlyList<string>? ProposedExecpolicyAmendment = null,
    IReadOnlyList<CodexAppServerNetworkPolicyAmendment>? ProposedNetworkPolicyAmendments = null,
    string? Reason = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecutionRequestApprovalParams [redacted]";
}

/// <summary>App Server <c>CommandExecutionRequestApprovalResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecutionRequestApprovalResponse(
    [property: JsonRequired] JsonElement Decision) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecutionRequestApprovalResponse [redacted]";
}

/// <summary>App Server <c>FileChangeRequestApprovalParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFileChangeRequestApprovalParams(
    [property: JsonRequired] string ItemId,
    [property: JsonRequired] long StartedAtMs,
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string TurnId,
    string? GrantRoot = null,
    string? Reason = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFileChangeRequestApprovalParams [redacted]";
}

/// <summary>App Server <c>FileChangeRequestApprovalResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFileChangeRequestApprovalResponse(
    [property: JsonRequired] JsonElement Decision) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFileChangeRequestApprovalResponse [redacted]";
}

/// <summary>App Server <c>ToolRequestUserInputParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerToolRequestUserInputParams(
    [property: JsonRequired] bool IsBlocking,
    [property: JsonRequired] string ItemId,
    [property: JsonRequired] IReadOnlyList<CodexAppServerToolRequestUserInputQuestion> Questions,
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string TurnId,
    ulong? AutoResolutionMs = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerToolRequestUserInputParams [redacted]";
}

/// <summary>App Server <c>ToolRequestUserInputResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerToolRequestUserInputResponse(
    [property: JsonRequired] IReadOnlyDictionary<string, CodexAppServerToolRequestUserInputAnswer> Answers) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerToolRequestUserInputResponse [redacted]";
}

/// <summary>App Server <c>McpServerElicitationRequestParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerMcpServerElicitationRequestParams(
    [property: JsonRequired] string ServerName,
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string Mode,
    string? EnvironmentId = null,
    string? TurnId = null,
    [property: JsonPropertyName("_meta")] JsonElement? Meta = null,
    string? Challenge = null,
    string? Description = null,
    string? Title = null,
    string? Message = null,
    JsonElement? RequestedSchema = null,
    string? ElicitationId = null,
    string? Url = null) : CodexAppServerPayload, IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        var missing = Mode switch
        {
            "url" => Message is null || ElicitationId is null || Url is null,
            "form" => Message is null || RequestedSchema is not { ValueKind: JsonValueKind.Object },
            "openai/userVerification" => Challenge is null || Title is null || Description is null,
            null or "" => true,
            _ => false,
        };
        if (missing) throw new JsonException("Missing elicitation fields.");
    }

    /// <inheritdoc />
    public override string ToString() => "CodexAppServerMcpServerElicitationRequestParams [redacted]";
}

/// <summary>App Server <c>McpServerElicitationRequestResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerMcpServerElicitationRequestResponse(
    [property: JsonRequired] string Action,
    [property: JsonPropertyName("_meta")] JsonElement? Meta = null,
    JsonElement? Content = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerMcpServerElicitationRequestResponse [redacted]";
}

/// <summary>App Server <c>PermissionsRequestApprovalParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerPermissionsRequestApprovalParams(
    [property: JsonRequired] string Cwd,
    [property: JsonRequired] string ItemId,
    [property: JsonRequired] CodexAppServerRequestPermissionProfile Permissions,
    [property: JsonRequired] long StartedAtMs,
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string TurnId,
    string? EnvironmentId = null,
    string? Reason = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerPermissionsRequestApprovalParams [redacted]";
}

/// <summary>App Server <c>PermissionsRequestApprovalResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerPermissionsRequestApprovalResponse(
    [property: JsonRequired] CodexAppServerGrantedPermissionProfile Permissions,
    string? Scope = null,
    bool? StrictAutoReview = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerPermissionsRequestApprovalResponse [redacted]";
}

/// <summary>App Server <c>DynamicToolCallParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerDynamicToolCallParams(
    [property: JsonRequired] JsonElement Arguments,
    [property: JsonRequired] string CallId,
    [property: JsonRequired] string ThreadId,
    [property: JsonRequired] string Tool,
    [property: JsonRequired] string TurnId,
    string? Namespace = null,
    string? SupportedResultFormat = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerDynamicToolCallParams [redacted]";
}

/// <summary>App Server <c>DynamicToolCallResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerDynamicToolCallResponse(
    [property: JsonRequired] bool Success,
    IReadOnlyList<JsonElement>? ContentItems = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement StructuredContent = default,
    string? ErrorMessage = null) : CodexAppServerPayload, IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        var fields = (ContentItems is null ? 0 : 1) + (StructuredContent.ValueKind != JsonValueKind.Undefined ? 1 : 0) +
            (ErrorMessage is null ? 0 : 1);
        if (fields != 1 || ErrorMessage is not null && Success)
            throw new JsonException("Expected one tool result. Errors require success=false.");
    }

    /// <inheritdoc />
    public override string ToString() => "CodexAppServerDynamicToolCallResponse [redacted]";
}

/// <summary>App Server <c>ChatgptAuthTokensRefreshParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerChatgptAuthTokensRefreshParams(
    [property: JsonRequired] string Reason,
    string? PreviousAccountId = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerChatgptAuthTokensRefreshParams [redacted]";
}

/// <summary>App Server <c>ChatgptAuthTokensRefreshResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerChatgptAuthTokensRefreshResponse(
    [property: JsonRequired] string AccessToken,
    [property: JsonRequired] string ChatgptAccountId,
    string? ChatgptPlanType = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerChatgptAuthTokensRefreshResponse [redacted]";
}

/// <summary>App Server <c>AttestationGenerateParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerAttestationGenerateParams : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerAttestationGenerateParams [redacted]";
}

/// <summary>App Server <c>AttestationGenerateResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerAttestationGenerateResponse(
    [property: JsonRequired] string Token) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerAttestationGenerateResponse [redacted]";
}

/// <summary>App Server <c>ApplyPatchApprovalParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerApplyPatchApprovalParams(
    [property: JsonRequired] string CallId,
    [property: JsonRequired] string ConversationId,
    [property: JsonRequired] IReadOnlyDictionary<string, JsonElement> FileChanges,
    string? GrantRoot = null,
    string? Reason = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerApplyPatchApprovalParams [redacted]";
}

/// <summary>App Server <c>ApplyPatchApprovalResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerApplyPatchApprovalResponse(
    [property: JsonRequired] JsonElement Decision) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerApplyPatchApprovalResponse [redacted]";
}

/// <summary>App Server <c>ExecCommandApprovalParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerExecCommandApprovalParams(
    [property: JsonRequired] string CallId,
    [property: JsonRequired] IReadOnlyList<string> Command,
    [property: JsonRequired] string ConversationId,
    [property: JsonRequired] string Cwd,
    [property: JsonRequired] IReadOnlyList<JsonElement> ParsedCmd,
    string? ApprovalId = null,
    string? Reason = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerExecCommandApprovalParams [redacted]";
}

/// <summary>App Server <c>ExecCommandApprovalResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerExecCommandApprovalResponse(
    [property: JsonRequired] JsonElement Decision) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerExecCommandApprovalResponse [redacted]";
}

/// <summary>App Server <c>ToolRequestUserInputAnswer</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerToolRequestUserInputAnswer(
    [property: JsonRequired] IReadOnlyList<string> Answers) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerToolRequestUserInputAnswer [redacted]";
}

/// <summary>App Server <c>ToolRequestUserInputQuestion</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerToolRequestUserInputQuestion(
    [property: JsonRequired] string Header,
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Question,
    bool? IsOther = null,
    bool? IsSecret = null,
    IReadOnlyList<CodexAppServerToolRequestUserInputOption>? Options = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerToolRequestUserInputQuestion [redacted]";
}

/// <summary>App Server <c>ToolRequestUserInputOption</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerToolRequestUserInputOption(
    [property: JsonRequired] string Description,
    [property: JsonRequired] string Label) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerToolRequestUserInputOption [redacted]";
}

/// <summary>App Server <c>NetworkApprovalContext</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerNetworkApprovalContext(
    [property: JsonRequired] string Host,
    [property: JsonRequired] string Protocol) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerNetworkApprovalContext [redacted]";
}

/// <summary>App Server <c>NetworkPolicyAmendment</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerNetworkPolicyAmendment(
    [property: JsonRequired] string Action,
    [property: JsonRequired] string Host) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerNetworkPolicyAmendment [redacted]";
}

/// <summary>App Server <c>GrantedPermissionProfile</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerGrantedPermissionProfile(
    JsonElement? FileSystem = null,
    JsonElement? Network = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerGrantedPermissionProfile [redacted]";
}

/// <summary>App Server <c>AdditionalPermissionProfile</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerAdditionalPermissionProfile(
    JsonElement? FileSystem = null,
    JsonElement? Network = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerAdditionalPermissionProfile [redacted]";
}

/// <summary>App Server <c>RequestPermissionProfile</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerRequestPermissionProfile(
    JsonElement? FileSystem = null,
    JsonElement? Network = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerRequestPermissionProfile [redacted]";
}

