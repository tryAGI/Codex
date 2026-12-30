using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

// Typed client contracts only. Filesystem and process authority stays with the connected App Server.
// Stream and match labels remain strings so newer variants can round-trip unchanged.

/// <summary>Process OutputBytesCap. Default inherits the server limit. Construct with null to disable it.</summary>
[JsonConverter(typeof(CodexAppServerProcessOutputBytesCapConverter))]
public readonly record struct CodexAppServerProcessOutputBytesCap
{
    /// <summary>Set an explicit limit, or null to disable it.</summary>
    public CodexAppServerProcessOutputBytesCap(ulong? value) => (IsSet, Value) = (true, value);

    /// <summary>Whether the request includes this property.</summary>
    public bool IsSet { get; }

    /// <summary>Explicit limit, if any.</summary>
    public ulong? Value { get; }
}

/// <summary>Preserves explicit null and rejects non-integer process limits.</summary>
public sealed class CodexAppServerProcessOutputBytesCapConverter : JsonConverter<CodexAppServerProcessOutputBytesCap>
{
    /// <inheritdoc />
    public override CodexAppServerProcessOutputBytesCap Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => new(null),
            JsonTokenType.Number => new(reader.GetUInt64()),
            _ => throw new JsonException("Expected a numeric process limit or null."),
        };

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, CodexAppServerProcessOutputBytesCap value, JsonSerializerOptions options)
    {
        if (!value.IsSet) throw new JsonException("An omitted limit has no standalone representation.");
        if (value.Value is { } limit) writer.WriteNumberValue(limit);
        else writer.WriteNullValue();
    }
}

/// <summary>Process TimeoutMs. Default inherits the server limit. Construct with null to disable it.</summary>
[JsonConverter(typeof(CodexAppServerProcessTimeoutMsConverter))]
public readonly record struct CodexAppServerProcessTimeoutMs
{
    /// <summary>Set an explicit limit, or null to disable it.</summary>
    public CodexAppServerProcessTimeoutMs(long? value) => (IsSet, Value) = (true, value);

    /// <summary>Whether the request includes this property.</summary>
    public bool IsSet { get; }

    /// <summary>Explicit limit, if any.</summary>
    public long? Value { get; }
}

/// <summary>Preserves explicit null and rejects non-integer process limits.</summary>
public sealed class CodexAppServerProcessTimeoutMsConverter : JsonConverter<CodexAppServerProcessTimeoutMs>
{
    /// <inheritdoc />
    public override CodexAppServerProcessTimeoutMs Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => new(null),
            JsonTokenType.Number => new(reader.GetInt64()),
            _ => throw new JsonException("Expected a numeric process limit or null."),
        };

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, CodexAppServerProcessTimeoutMs value, JsonSerializerOptions options)
    {
        if (!value.IsSet) throw new JsonException("An omitted limit has no standalone representation.");
        if (value.Value is { } limit) writer.WriteNumberValue(limit);
        else writer.WriteNullValue();
    }
}

/// <summary>App Server <c>FsReadFileParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsReadFileParams(
    [property: JsonRequired] string Path) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsReadFileParams [redacted]";
}

/// <summary>App Server <c>FsReadFileResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsReadFileResponse(
    [property: JsonRequired] string DataBase64) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsReadFileResponse [redacted]";
}

/// <summary>App Server <c>FsWriteFileParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsWriteFileParams(
    [property: JsonRequired] string DataBase64,
    [property: JsonRequired] string Path) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsWriteFileParams [redacted]";
}

/// <summary>App Server <c>FsWriteFileResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsWriteFileResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsWriteFileResponse [redacted]";
}

/// <summary>App Server <c>FsCreateDirectoryParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsCreateDirectoryParams(
    [property: JsonRequired] string Path,
    bool? Recursive = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsCreateDirectoryParams [redacted]";
}

/// <summary>App Server <c>FsCreateDirectoryResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsCreateDirectoryResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsCreateDirectoryResponse [redacted]";
}

/// <summary>App Server <c>FsCreateUniqueDirectoryParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsCreateUniqueDirectoryParams(
    [property: JsonRequired] string Path,
    string? ResolveSymlinksThrough = null,
    IReadOnlyList<string>? Subdirectories = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsCreateUniqueDirectoryParams [redacted]";
}

/// <summary>App Server <c>FsCreateUniqueDirectoryResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsCreateUniqueDirectoryResponse(
    [property: JsonRequired] string Path,
    [property: JsonRequired] bool SubdirectoriesCreated) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsCreateUniqueDirectoryResponse [redacted]";
}

/// <summary>App Server <c>FsGetMetadataParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsGetMetadataParams(
    [property: JsonRequired] string Path) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsGetMetadataParams [redacted]";
}

/// <summary>App Server <c>FsGetMetadataResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsGetMetadataResponse(
    [property: JsonRequired] long CreatedAtMs,
    [property: JsonRequired] bool IsDirectory,
    [property: JsonRequired] bool IsFile,
    [property: JsonRequired] bool IsSymlink,
    [property: JsonRequired] long ModifiedAtMs,
    ulong? SizeBytes = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsGetMetadataResponse [redacted]";
}

/// <summary>App Server <c>FsReadDirectoryParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsReadDirectoryParams(
    [property: JsonRequired] string Path) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsReadDirectoryParams [redacted]";
}

/// <summary>App Server <c>FsReadDirectoryResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsReadDirectoryResponse(
    [property: JsonRequired] IReadOnlyList<CodexAppServerFsReadDirectoryEntry> Entries) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsReadDirectoryResponse [redacted]";
}

/// <summary>App Server <c>FsRemoveParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsRemoveParams(
    [property: JsonRequired] string Path,
    bool? Force = null,
    bool? Recursive = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsRemoveParams [redacted]";
}

/// <summary>App Server <c>FsRemoveResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsRemoveResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsRemoveResponse [redacted]";
}

/// <summary>App Server <c>FsCopyParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsCopyParams(
    [property: JsonRequired] string DestinationPath,
    [property: JsonRequired] string SourcePath,
    bool? Recursive = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsCopyParams [redacted]";
}

/// <summary>App Server <c>FsCopyResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsCopyResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsCopyResponse [redacted]";
}

/// <summary>App Server <c>FsWatchParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsWatchParams(
    [property: JsonRequired] string Path,
    [property: JsonRequired] string WatchId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsWatchParams [redacted]";
}

/// <summary>App Server <c>FsWatchResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsWatchResponse(
    [property: JsonRequired] string Path) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsWatchResponse [redacted]";
}

/// <summary>App Server <c>FsUnwatchParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsUnwatchParams(
    [property: JsonRequired] string WatchId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsUnwatchParams [redacted]";
}

/// <summary>App Server <c>FsUnwatchResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsUnwatchResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsUnwatchResponse [redacted]";
}

/// <summary>App Server <c>CommandExecParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecParams(
    [property: JsonRequired] IReadOnlyList<string> Command,
    string? Cwd = null,
    bool? DisableOutputCap = null,
    bool? DisableTimeout = null,
    IReadOnlyDictionary<string, string?>? Env = null,
    ulong? OutputBytesCap = null,
    string? PermissionProfile = null,
    string? ProcessId = null,
    JsonElement? SandboxPolicy = null,
    CodexAppServerCommandExecTerminalSize? Size = null,
    bool? StreamStdin = null,
    bool? StreamStdoutStderr = null,
    long? TimeoutMs = null,
    bool? Tty = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecParams [redacted]";
}

/// <summary>App Server <c>CommandExecResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecResponse(
    [property: JsonRequired] int ExitCode,
    [property: JsonRequired] string Stderr,
    [property: JsonRequired] string Stdout) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecResponse [redacted]";
}

/// <summary>App Server <c>CommandExecWriteParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecWriteParams(
    [property: JsonRequired] string ProcessId,
    bool? CloseStdin = null,
    string? DeltaBase64 = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecWriteParams [redacted]";
}

/// <summary>App Server <c>CommandExecWriteResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecWriteResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecWriteResponse [redacted]";
}

/// <summary>App Server <c>CommandExecTerminateParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecTerminateParams(
    [property: JsonRequired] string ProcessId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecTerminateParams [redacted]";
}

/// <summary>App Server <c>CommandExecTerminateResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecTerminateResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecTerminateResponse [redacted]";
}

/// <summary>App Server <c>CommandExecResizeParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecResizeParams(
    [property: JsonRequired] string ProcessId,
    [property: JsonRequired] CodexAppServerCommandExecTerminalSize Size) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecResizeParams [redacted]";
}

/// <summary>App Server <c>CommandExecResizeResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecResizeResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecResizeResponse [redacted]";
}

/// <summary>App Server <c>ProcessSpawnParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessSpawnParams(
    [property: JsonRequired] IReadOnlyList<string> Command,
    [property: JsonRequired] string Cwd,
    [property: JsonRequired] string ProcessHandle,
    IReadOnlyDictionary<string, string?>? Env = null,
    CodexAppServerProcessTerminalSize? Size = null,
    bool? StreamStdin = null,
    bool? StreamStdoutStderr = null,
    bool? Tty = null) : CodexAppServerPayload
{
    /// <summary>Omit for the server default. An explicit null disables the limit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CodexAppServerProcessOutputBytesCap OutputBytesCap { get; init; }

    /// <summary>Omit for the server default. An explicit null disables the limit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CodexAppServerProcessTimeoutMs TimeoutMs { get; init; }

    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessSpawnParams [redacted]";
}

/// <summary>App Server <c>ProcessSpawnResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessSpawnResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessSpawnResponse [redacted]";
}

/// <summary>App Server <c>ProcessWriteStdinParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessWriteStdinParams(
    [property: JsonRequired] string ProcessHandle,
    bool? CloseStdin = null,
    string? DeltaBase64 = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessWriteStdinParams [redacted]";
}

/// <summary>App Server <c>ProcessWriteStdinResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessWriteStdinResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessWriteStdinResponse [redacted]";
}

/// <summary>App Server <c>ProcessKillParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessKillParams(
    [property: JsonRequired] string ProcessHandle) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessKillParams [redacted]";
}

/// <summary>App Server <c>ProcessKillResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessKillResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessKillResponse [redacted]";
}

/// <summary>App Server <c>ProcessResizePtyParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessResizePtyParams(
    [property: JsonRequired] string ProcessHandle,
    [property: JsonRequired] CodexAppServerProcessTerminalSize Size) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessResizePtyParams [redacted]";
}

/// <summary>App Server <c>ProcessResizePtyResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessResizePtyResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessResizePtyResponse [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchParams(
    [property: JsonRequired] string Query,
    [property: JsonRequired] IReadOnlyList<string> Roots,
    string? CancellationToken = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchParams [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchResponse(
    [property: JsonRequired] IReadOnlyList<CodexAppServerFuzzyFileSearchResult> Files) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchResponse [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchSessionStartParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchSessionStartParams(
    [property: JsonRequired] IReadOnlyList<string> Roots,
    [property: JsonRequired] string SessionId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchSessionStartParams [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchSessionStartResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchSessionStartResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchSessionStartResponse [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchSessionUpdateParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchSessionUpdateParams(
    [property: JsonRequired] string Query,
    [property: JsonRequired] string SessionId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchSessionUpdateParams [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchSessionUpdateResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchSessionUpdateResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchSessionUpdateResponse [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchSessionStopParams</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchSessionStopParams(
    [property: JsonRequired] string SessionId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchSessionStopParams [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchSessionStopResponse</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchSessionStopResponse : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchSessionStopResponse [redacted]";
}

/// <summary>App Server <c>CommandExecOutputDeltaNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecOutputDeltaNotification(
    [property: JsonRequired] bool CapReached,
    [property: JsonRequired] string DeltaBase64,
    [property: JsonRequired] string ProcessId,
    [property: JsonRequired] string Stream) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecOutputDeltaNotification [redacted]";
}

/// <summary>App Server <c>ProcessOutputDeltaNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessOutputDeltaNotification(
    [property: JsonRequired] bool CapReached,
    [property: JsonRequired] string DeltaBase64,
    [property: JsonRequired] string ProcessHandle,
    [property: JsonRequired] string Stream) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessOutputDeltaNotification [redacted]";
}

/// <summary>App Server <c>ProcessExitedNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessExitedNotification(
    [property: JsonRequired] int ExitCode,
    [property: JsonRequired] string ProcessHandle,
    [property: JsonRequired] string Stderr,
    [property: JsonRequired] bool StderrCapReached,
    [property: JsonRequired] string Stdout,
    [property: JsonRequired] bool StdoutCapReached,
    bool? OutputDrainTimedOut = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessExitedNotification [redacted]";
}

/// <summary>App Server <c>FsChangedNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsChangedNotification(
    [property: JsonRequired] IReadOnlyList<string> ChangedPaths,
    [property: JsonRequired] string WatchId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsChangedNotification [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchSessionUpdatedNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchSessionUpdatedNotification(
    [property: JsonRequired] IReadOnlyList<CodexAppServerFuzzyFileSearchResult> Files,
    [property: JsonRequired] string Query,
    [property: JsonRequired] string SessionId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchSessionUpdatedNotification [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchSessionCompletedNotification</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchSessionCompletedNotification(
    [property: JsonRequired] string SessionId) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchSessionCompletedNotification [redacted]";
}

/// <summary>App Server <c>FsReadDirectoryEntry</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFsReadDirectoryEntry(
    [property: JsonRequired] string FileName,
    [property: JsonRequired] bool IsDirectory,
    [property: JsonRequired] bool IsFile) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFsReadDirectoryEntry [redacted]";
}

/// <summary>App Server <c>CommandExecTerminalSize</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerCommandExecTerminalSize(
    [property: JsonRequired] ushort Cols,
    [property: JsonRequired] ushort Rows) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerCommandExecTerminalSize [redacted]";
}

/// <summary>App Server <c>ProcessTerminalSize</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerProcessTerminalSize(
    [property: JsonRequired] ushort Cols,
    [property: JsonRequired] ushort Rows) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerProcessTerminalSize [redacted]";
}

/// <summary>App Server <c>FuzzyFileSearchResult</c>. Unknown fields are retained.</summary>
public sealed record CodexAppServerFuzzyFileSearchResult(
    [property: JsonRequired, JsonPropertyName("file_name")] string FileName,
    [property: JsonRequired, JsonPropertyName("match_type")] string MatchType,
    [property: JsonRequired] string Path,
    [property: JsonRequired] string Root,
    [property: JsonRequired] uint Score,
    IReadOnlyList<uint>? Indices = null) : CodexAppServerPayload
{
    /// <inheritdoc />
    public override string ToString() => "CodexAppServerFuzzyFileSearchResult [redacted]";
}

public static partial class CodexAppServerMethods
{
    /// <summary><c>fs/readFile</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsReadFileParams, CodexAppServerFsReadFileResponse> FsReadFile { get; } =
        new("fs/readFile", CodexAppServerJson.Default.CodexAppServerFsReadFileParams,
            CodexAppServerJson.Default.CodexAppServerFsReadFileResponse);

    /// <summary><c>fs/writeFile</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsWriteFileParams, CodexAppServerFsWriteFileResponse> FsWriteFile { get; } =
        new("fs/writeFile", CodexAppServerJson.Default.CodexAppServerFsWriteFileParams,
            CodexAppServerJson.Default.CodexAppServerFsWriteFileResponse);

    /// <summary><c>fs/createDirectory</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsCreateDirectoryParams, CodexAppServerFsCreateDirectoryResponse> FsCreateDirectory { get; } =
        new("fs/createDirectory", CodexAppServerJson.Default.CodexAppServerFsCreateDirectoryParams,
            CodexAppServerJson.Default.CodexAppServerFsCreateDirectoryResponse);

    /// <summary><c>fs/createUniqueDirectory</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsCreateUniqueDirectoryParams, CodexAppServerFsCreateUniqueDirectoryResponse> FsCreateUniqueDirectory { get; } =
        new("fs/createUniqueDirectory", CodexAppServerJson.Default.CodexAppServerFsCreateUniqueDirectoryParams,
            CodexAppServerJson.Default.CodexAppServerFsCreateUniqueDirectoryResponse);

    /// <summary><c>fs/getMetadata</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsGetMetadataParams, CodexAppServerFsGetMetadataResponse> FsGetMetadata { get; } =
        new("fs/getMetadata", CodexAppServerJson.Default.CodexAppServerFsGetMetadataParams,
            CodexAppServerJson.Default.CodexAppServerFsGetMetadataResponse);

    /// <summary><c>fs/readDirectory</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsReadDirectoryParams, CodexAppServerFsReadDirectoryResponse> FsReadDirectory { get; } =
        new("fs/readDirectory", CodexAppServerJson.Default.CodexAppServerFsReadDirectoryParams,
            CodexAppServerJson.Default.CodexAppServerFsReadDirectoryResponse);

    /// <summary><c>fs/remove</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsRemoveParams, CodexAppServerFsRemoveResponse> FsRemove { get; } =
        new("fs/remove", CodexAppServerJson.Default.CodexAppServerFsRemoveParams,
            CodexAppServerJson.Default.CodexAppServerFsRemoveResponse);

    /// <summary><c>fs/copy</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsCopyParams, CodexAppServerFsCopyResponse> FsCopy { get; } =
        new("fs/copy", CodexAppServerJson.Default.CodexAppServerFsCopyParams,
            CodexAppServerJson.Default.CodexAppServerFsCopyResponse);

    /// <summary><c>fs/watch</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsWatchParams, CodexAppServerFsWatchResponse> FsWatch { get; } =
        new("fs/watch", CodexAppServerJson.Default.CodexAppServerFsWatchParams,
            CodexAppServerJson.Default.CodexAppServerFsWatchResponse);

    /// <summary><c>fs/unwatch</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFsUnwatchParams, CodexAppServerFsUnwatchResponse> FsUnwatch { get; } =
        new("fs/unwatch", CodexAppServerJson.Default.CodexAppServerFsUnwatchParams,
            CodexAppServerJson.Default.CodexAppServerFsUnwatchResponse);

    /// <summary><c>command/exec</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerCommandExecParams, CodexAppServerCommandExecResponse> CommandExec { get; } =
        new("command/exec", CodexAppServerJson.Default.CodexAppServerCommandExecParams,
            CodexAppServerJson.Default.CodexAppServerCommandExecResponse);

    /// <summary><c>command/exec/write</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerCommandExecWriteParams, CodexAppServerCommandExecWriteResponse> CommandExecWrite { get; } =
        new("command/exec/write", CodexAppServerJson.Default.CodexAppServerCommandExecWriteParams,
            CodexAppServerJson.Default.CodexAppServerCommandExecWriteResponse);

    /// <summary><c>command/exec/terminate</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerCommandExecTerminateParams, CodexAppServerCommandExecTerminateResponse> CommandExecTerminate { get; } =
        new("command/exec/terminate", CodexAppServerJson.Default.CodexAppServerCommandExecTerminateParams,
            CodexAppServerJson.Default.CodexAppServerCommandExecTerminateResponse);

    /// <summary><c>command/exec/resize</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerCommandExecResizeParams, CodexAppServerCommandExecResizeResponse> CommandExecResize { get; } =
        new("command/exec/resize", CodexAppServerJson.Default.CodexAppServerCommandExecResizeParams,
            CodexAppServerJson.Default.CodexAppServerCommandExecResizeResponse);

    /// <summary><c>process/spawn</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerProcessSpawnParams, CodexAppServerProcessSpawnResponse> ProcessSpawn { get; } =
        new("process/spawn", CodexAppServerJson.Default.CodexAppServerProcessSpawnParams,
            CodexAppServerJson.Default.CodexAppServerProcessSpawnResponse);

    /// <summary><c>process/writeStdin</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerProcessWriteStdinParams, CodexAppServerProcessWriteStdinResponse> ProcessWriteStdin { get; } =
        new("process/writeStdin", CodexAppServerJson.Default.CodexAppServerProcessWriteStdinParams,
            CodexAppServerJson.Default.CodexAppServerProcessWriteStdinResponse);

    /// <summary><c>process/kill</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerProcessKillParams, CodexAppServerProcessKillResponse> ProcessKill { get; } =
        new("process/kill", CodexAppServerJson.Default.CodexAppServerProcessKillParams,
            CodexAppServerJson.Default.CodexAppServerProcessKillResponse);

    /// <summary><c>process/resizePty</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerProcessResizePtyParams, CodexAppServerProcessResizePtyResponse> ProcessResizePty { get; } =
        new("process/resizePty", CodexAppServerJson.Default.CodexAppServerProcessResizePtyParams,
            CodexAppServerJson.Default.CodexAppServerProcessResizePtyResponse);

    /// <summary><c>fuzzyFileSearch</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFuzzyFileSearchParams, CodexAppServerFuzzyFileSearchResponse> FuzzyFileSearch { get; } =
        new("fuzzyFileSearch", CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchParams,
            CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchResponse);

    /// <summary><c>fuzzyFileSearch/sessionStart</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFuzzyFileSearchSessionStartParams, CodexAppServerFuzzyFileSearchSessionStartResponse> FuzzyFileSearchSessionStart { get; } =
        new("fuzzyFileSearch/sessionStart", CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchSessionStartParams,
            CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchSessionStartResponse);

    /// <summary><c>fuzzyFileSearch/sessionUpdate</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFuzzyFileSearchSessionUpdateParams, CodexAppServerFuzzyFileSearchSessionUpdateResponse> FuzzyFileSearchSessionUpdate { get; } =
        new("fuzzyFileSearch/sessionUpdate", CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchSessionUpdateParams,
            CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchSessionUpdateResponse);

    /// <summary><c>fuzzyFileSearch/sessionStop</c>.</summary>
    public static CodexAppServerMethod<CodexAppServerFuzzyFileSearchSessionStopParams, CodexAppServerFuzzyFileSearchSessionStopResponse> FuzzyFileSearchSessionStop { get; } =
        new("fuzzyFileSearch/sessionStop", CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchSessionStopParams,
            CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchSessionStopResponse);
}

public static partial class CodexAppServerNotifications
{
    /// <summary><c>command/exec/outputDelta</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerCommandExecOutputDeltaNotification> CommandExecOutputDelta { get; } =
        new("command/exec/outputDelta", CodexAppServerJson.Default.CodexAppServerCommandExecOutputDeltaNotification);

    /// <summary><c>process/outputDelta</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerProcessOutputDeltaNotification> ProcessOutputDelta { get; } =
        new("process/outputDelta", CodexAppServerJson.Default.CodexAppServerProcessOutputDeltaNotification);

    /// <summary><c>process/exited</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerProcessExitedNotification> ProcessExited { get; } =
        new("process/exited", CodexAppServerJson.Default.CodexAppServerProcessExitedNotification);

    /// <summary><c>fs/changed</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerFsChangedNotification> FsChanged { get; } =
        new("fs/changed", CodexAppServerJson.Default.CodexAppServerFsChangedNotification);

    /// <summary><c>fuzzyFileSearch/sessionUpdated</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerFuzzyFileSearchSessionUpdatedNotification> FuzzyFileSearchSessionUpdated { get; } =
        new("fuzzyFileSearch/sessionUpdated", CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchSessionUpdatedNotification);

    /// <summary><c>fuzzyFileSearch/sessionCompleted</c>.</summary>
    public static CodexAppServerNotificationType<CodexAppServerFuzzyFileSearchSessionCompletedNotification> FuzzyFileSearchSessionCompleted { get; } =
        new("fuzzyFileSearch/sessionCompleted", CodexAppServerJson.Default.CodexAppServerFuzzyFileSearchSessionCompletedNotification);
}
