using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexClient
{
    /// <summary>Explicitly save a voice preference for the expected ChatGPT account.
    /// Does not modify a running realtime call or retry an uncertain update.</summary>
    public async Task SetAccountVoiceAsync(string expectedAccountId, string voice, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(voice);
        if (voice.Length > 256 || voice.Any(char.IsControl)) throw new ArgumentException("Invalid voice.", nameof(voice));
        ValidateChatGptCallDestination(options.BackendBaseUri);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.RequestTimeout);
        var ct = deadline.Token;
        var auth = await credentials.GetCredentialsAsync(ct).ConfigureAwait(false);
        if (auth.AccountId != expectedAccountId) throw new UnauthorizedAccessException("Voice account changed.");
        var uri = new Uri(new Uri(options.BackendBaseUri.AbsoluteUri.TrimEnd('/') + "/"),
            "../settings/account_user_setting?feature=voice_name&value=" + Uri.EscapeDataString(voice));
        using var request = new HttpRequestMessage(HttpMethod.Patch, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        request.Headers.Add("ChatGPT-Account-Id", auth.AccountId);
        request.Headers.Add("originator", options.Originator);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        EnsureSuccess(response);
    }
}

/// <summary>Native account voice endpoints for one authenticated connection. Writes require
/// a separate explicit authorization callback and are absent by default.</summary>
public sealed class CodexAccountVoiceRpc
{
    private readonly CodexClient client;
    private readonly string account;
    private readonly Func<string, CancellationToken, ValueTask<bool>> read;
    private readonly Func<string, string, CancellationToken, ValueTask<bool>>? write;

    /// <summary>Bind the expected account and host admission checks.</summary>
    public CodexAccountVoiceRpc(CodexClient client, string account,
        Func<string, CancellationToken, ValueTask<bool>> read,
        Func<string, string, CancellationToken, ValueTask<bool>>? write = null)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        this.account = account;
        this.read = read ?? throw new ArgumentNullException(nameof(read));
        this.write = write;
        var routes = new List<CodexNativeRpcRoute> { new("account/voiceSettings/read", ReadAsync) };
        if (write is not null) routes.Add(new("account/voiceSettings/write", WriteAsync));
        Routes = routes.AsReadOnly();
    }

    /// <summary>Register on the connection's native dispatcher.</summary>
    public IReadOnlyList<CodexNativeRpcRoute> Routes { get; }

    private async Task<JsonElement> ReadAsync(JsonElement? value, CancellationToken ct)
    {
        var wire = CodexAppServerContractsJson.Default;
        var args = CodexInventoryParams.Read(value, wire.CodexAppServerAccountVoiceSettingsReadParams);
        if (!await read(account, ct).ConfigureAwait(false)) throw Denied();
        var settings = await client.ReadAccountVoicesAsync(args.SpokenLanguage, account, ct).ConfigureAwait(false);
        if (!await read(account, ct).ConfigureAwait(false)) throw Denied();
        return JsonSerializer.SerializeToElement(new CodexAppServerAccountVoiceSettingsReadResponse
        {
            Selected = settings.Selected,
            Voices = settings.Voices.Select(Project).ToArray(),
        }, wire.CodexAppServerAccountVoiceSettingsReadResponse);
    }

    private static JsonElement Project(CodexAccountVoiceOption option)
    {
        var obj = new JsonObject
        {
            ["name"] = option.Name, ["voice"] = option.Voice, ["description"] = option.Description,
            ["accent"] = option.Accent, ["previewUrl"] = option.PreviewUrl,
        };
        using var doc = JsonDocument.Parse(obj.ToJsonString());
        return doc.RootElement.Clone();
    }

    private async Task<JsonElement> WriteAsync(JsonElement? value, CancellationToken ct)
    {
        var wire = CodexAppServerContractsJson.Default;
        var args = CodexInventoryParams.Read(value, wire.CodexAppServerAccountVoiceSettingsWriteParams);
        if (string.IsNullOrWhiteSpace(args.Voice) || args.Voice.Length > 256 || args.Voice.Any(char.IsControl))
            throw new CodexThreadRpcException(-32602, "Invalid account voice.");
        if (write is null || !await write(account, args.Voice, ct).ConfigureAwait(false)) throw Denied();
        await client.SetAccountVoiceAsync(account, args.Voice, ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(new CodexAppServerAccountVoiceSettingsWriteResponse(),
            wire.CodexAppServerAccountVoiceSettingsWriteResponse);
    }

    private static CodexThreadRpcException Denied() => new(-32000, "Account voice operation denied.");
}
