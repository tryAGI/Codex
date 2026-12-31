using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

/// <summary>The current ChatGPT account's selected voice and provider-returned catalog.</summary>
/// <param name="Selected">Account preference; not evidence of the voice rendered by a running call.</param>
/// <param name="Voices">Available voices returned by the account endpoint.</param>
public sealed record CodexAccountVoiceSettings(string Selected, IReadOnlyList<CodexAccountVoiceOption> Voices);

/// <summary>One available account voice.</summary>
/// <param name="Voice">Provider identifier; independent of the SDK's reviewed session catalog.</param>
/// <param name="Name">Provider display name, or the identifier when no name was returned.</param>
public sealed record CodexAccountVoiceOption(string Voice, string Name)
{
    /// <summary>Localized description from the account endpoint.</summary>
    public string? Description { get; init; }
    /// <summary>Provider accent label.</summary>
    public string? Accent { get; init; }
    /// <summary>Optional provider URL. No preview is automatically fetched.</summary>
    public string? PreviewUrl { get; init; }
    /// <inheritdoc/>
    public override string ToString() => "Voice option [redacted]";
}

public sealed partial class CodexClient
{
    /// <summary>Read ChatGPT account voice settings without changing the account or a running session.
    /// Mirrors Rust v0.180 account/voiceSettings/read; requires ChatGPT OAuth, not an API key.</summary>
    public Task<CodexAccountVoiceSettings> GetAccountVoiceSettingsAsync(CancellationToken cancellationToken = default)
        => ReadAccountVoicesAsync(null, null, cancellationToken);

    /// <summary>Request a localized voice catalog without changing account settings.</summary>
    public Task<CodexAccountVoiceSettings> GetLocalizedAccountVoiceSettingsAsync(string spokenLanguage,
        CancellationToken cancellationToken = default) => ReadAccountVoicesAsync(spokenLanguage, null, cancellationToken);

    internal async Task<CodexAccountVoiceSettings> ReadAccountVoicesAsync(string? language, string? account,
        CancellationToken cancellationToken)
    {
        ValidateChatGptCallDestination(options.BackendBaseUri);
        if (language is not null && (language.Length > 128 || language.Any(char.IsControl)))
            throw new ArgumentException("Invalid spoken language.", nameof(language));
        var suffix = language is null ? "" : "&spoken_language=" + Uri.EscapeDataString(language);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.RequestTimeout);
        var token = deadline.Token;
        var auth = await credentials.GetCredentialsAsync(token).ConfigureAwait(false);
        if (account is not null && auth.AccountId != account) throw new UnauthorizedAccessException("Voice account changed.");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(new Uri(options.BackendBaseUri.AbsoluteUri.TrimEnd('/') + "/"), "../settings/voices?voice_mode=wingman" + suffix));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        request.Headers.Add("ChatGPT-Account-Id", auth.AccountId);
        request.Headers.Add("originator", options.Originator);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        EnsureSuccess(response);
        var body = await ReadBoundedAsync(response.Content, options.MaximumMessageBytes, token).ConfigureAwait(false);
        AccountVoiceSettingsWire wire;
        try
        {
            wire = JsonSerializer.Deserialize(body, AccountVoiceSettingsJson.Default.AccountVoiceSettingsWire)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new CodexProtocolException("Invalid account voice settings response; body omitted.");
        }
        if (string.IsNullOrWhiteSpace(wire.Selected) || wire.Voices is null ||
            wire.Voices.Any(v => v is null || string.IsNullOrWhiteSpace(v.Voice)))
            throw new CodexProtocolException("Incomplete account voice settings response; body omitted.");
        var current = await credentials.GetCredentialsAsync(token).ConfigureAwait(false);
        if (!string.Equals(auth.AccountId, current.AccountId, StringComparison.Ordinal) ||
            !string.Equals(auth.ChatGptUserId, current.ChatGptUserId, StringComparison.Ordinal))
            throw new CodexProtocolException("Account changed while reading voice settings; result discarded.");
        return new(wire.Selected, wire.Voices.Select(v => new CodexAccountVoiceOption(v.Voice, v.Name ?? v.Voice)
        {
            Description = v.Description, Accent = v.Accent,
            PreviewUrl = string.IsNullOrEmpty(v.PreviewUrl) ? null : v.PreviewUrl,
        }).ToArray());
    }
}

internal sealed record AccountVoiceSettingsWire
{
    [JsonPropertyName("selected")] public required string Selected { get; init; }
    [JsonPropertyName("voices")] public required AccountVoiceOptionWire[] Voices { get; init; }
}

internal sealed record AccountVoiceOptionWire
{
    [JsonPropertyName("voice")] public required string Voice { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("accent")] public string? Accent { get; init; }
    [JsonPropertyName("preview_url")] public string? PreviewUrl { get; init; }
}

[JsonSerializable(typeof(AccountVoiceSettingsWire))]
internal sealed partial class AccountVoiceSettingsJson : JsonSerializerContext;
