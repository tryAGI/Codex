using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

internal sealed record WorkspaceMessagesBody
{
    public WorkspaceMessageBody[] Messages { get; init; } = [];
}

internal sealed record WorkspaceMessageBody
{
    public required string MessageId { get; init; }
    public required string MessageType { get; init; }
    public required string MessageBody { get; init; }
    public string? CreatedAt { get; init; }
    public string? ArchivedAt { get; init; }

    public override string ToString() => "Workspace message [redacted]";
}

internal sealed record WorkspaceMessageView(string MessageId, string MessageType, string MessageBody,
    long? CreatedAt, long? ArchivedAt)
{
    public override string ToString() => "Workspace message [redacted]";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(WorkspaceMessagesBody))]
internal partial class WorkspaceMessagesBackendJson : JsonSerializerContext { }

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WorkspaceMessageView))]
internal partial class WorkspaceMessagesRpcJson : JsonSerializerContext { }

public sealed partial class CodexClient
{
    /// <summary>Read messages for an exact ChatGPT account without caching. Only an HTTP 404
    /// represents a disabled feature. Other failures propagate without disclosing message bodies.</summary>
    public async Task<CodexAppServerGetWorkspaceMessagesResponse> GetWorkspaceMessagesAsync(string expectedAccountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountId);
        ValidateChatGptCallDestination(options.BackendBaseUri);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.RequestTimeout);
        var ct = deadline.Token;
        var auth = await credentials.GetCredentialsAsync(ct).ConfigureAwait(false);
        if (auth.AccountId != expectedAccountId) throw new UnauthorizedAccessException("Workspace account changed.");
        var uri = new Uri(new Uri(options.BackendBaseUri.AbsoluteUri.TrimEnd('/') + "/"), "../wham/workspace-messages");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        request.Headers.Add("ChatGPT-Account-Id", auth.AccountId);
        request.Headers.Add("originator", options.Originator);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new() { FeatureEnabled = false, Messages = Array.Empty<JsonElement>() };
        EnsureSuccess(response);
        var bytes = await ReadBoundedAsync(response.Content, options.MaximumMessageBytes, ct).ConfigureAwait(false);
        try
        {
            var data = JsonSerializer.Deserialize(bytes, WorkspaceMessagesBackendJson.Default.WorkspaceMessagesBody);
            if (data?.Messages is null) throw new JsonException();
            var messages = new List<JsonElement>();
            foreach (var message in data.Messages)
            {
                ct.ThrowIfCancellationRequested();
                if (message?.MessageId is null || message.MessageBody is null || message.MessageType is null) throw new JsonException();
                var kind = message.MessageType is "headline" or "announcement" ? message.MessageType : "unknown";
                messages.Add(JsonSerializer.SerializeToElement(new WorkspaceMessageView(message.MessageId, kind,
                    message.MessageBody, WorkspaceTimestamp(message.CreatedAt), WorkspaceTimestamp(message.ArchivedAt)),
                    WorkspaceMessagesRpcJson.Default.WorkspaceMessageView));
            }
            return new() { FeatureEnabled = true, Messages = messages.ToArray() };
        }
        catch (JsonException)
        {
            throw new CodexProtocolException("Invalid workspace message response; body omitted.");
        }
    }

    internal static long? WorkspaceTimestamp(string? value)
    {
        if (value is null) return null;
        if (value.Length < 20 || value[10] is not ('T' or 't') ||
            !(value[^1] is 'Z' or 'z' || value[^6] is '+' or '-' && value[^3] == ':') ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
            throw new JsonException();
        return timestamp.ToUnixTimeSeconds();
    }
}

/// <summary>Connection-specific workspace announcement routing. A configured gateway is exclusive.
/// Gateway failure never causes an implicit ChatGPT request.</summary>
public sealed class CodexWorkspaceMessagesRpc
{
    /// <summary>Bind a policy check and exactly one account or gateway source.</summary>
    public CodexWorkspaceMessagesRpc(string account, Func<string, CancellationToken, ValueTask<bool>> authorize,
        CodexClient? client = null,
        Func<string, CancellationToken, Task<CodexAppServerGetWorkspaceMessagesResponse>>? gateway = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentNullException.ThrowIfNull(authorize);
        if ((client is null) == (gateway is null)) throw new ArgumentException("Select exactly one workspace source.");
        Route = new("account/workspaceMessages/read", async (args, ct) =>
        {
            if (args is { } body && body.ValueKind != JsonValueKind.Null &&
                (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any()))
                throw new CodexThreadRpcException(-32602, "Unexpected workspace message parameters.");
            if (!await authorize(account, ct).ConfigureAwait(false)) throw Denied();
            var response = client is not null
                ? await client.GetWorkspaceMessagesAsync(account, ct).ConfigureAwait(false)
                : await (gateway ?? throw Denied())(account, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!await authorize(account, ct).ConfigureAwait(false)) throw Denied();
            return JsonSerializer.SerializeToElement(response, CodexAppServerContractsJson.Default.CodexAppServerGetWorkspaceMessagesResponse);
        });
    }

    /// <summary>Register on the authenticated dispatcher.</summary>
    public CodexNativeRpcRoute Route { get; }

    private static CodexThreadRpcException Denied() => new(-32000, "Workspace messages unavailable.");
}
