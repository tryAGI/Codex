using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;

public sealed partial class CodexDeviceAuthorization
{
    private const int MaximumCheckpointCharacters = 16384;

    /// <summary>Exports a pending sign-in for host-managed persistence. The result contains a private
    /// device handle: encrypt it at rest, never log or return it to clients, and delete it after completion.
    /// This does not extend expiry, grant approval, or permit overlapping polls.</summary>
    public string ExportCheckpoint(CodexDeviceCode code)
    {
        ArgumentNullException.ThrowIfNull(code);
        ValidatePendingCode(code);
        if (!string.Equals(code.OAuthClientId, clientId, StringComparison.Ordinal))
            throw new ArgumentException("The pending sign-in belongs to another OAuth client.", nameof(code));
        var checkpoint = JsonSerializer.Serialize(new CodexDeviceCodeCheckpoint(1, clientId, code.DeviceAuthId,
            code.UserCode, code.ExpiresAt, code.PollInterval.TotalSeconds),
            CodexDeviceCheckpointJson.Default.CodexDeviceCodeCheckpoint);
        if (checkpoint.Length > MaximumCheckpointCharacters)
            throw new ArgumentException("Pending sign-in checkpoint exceeds its size bound.", nameof(code));
        return checkpoint;
    }

    /// <summary>Restores a checkpoint decrypted and integrity-checked by the host. Validate and serialize
    /// access in durable storage before polling. No issuer request is made by this method.</summary>
    public CodexDeviceCode RestoreCheckpoint(string checkpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint);
        if (checkpoint.Length > MaximumCheckpointCharacters)
            throw new ArgumentException("Pending sign-in checkpoint exceeds its size bound.", nameof(checkpoint));
        CodexDeviceCodeCheckpoint? state;
        try
        {
            state = JsonSerializer.Deserialize(checkpoint, CodexDeviceCheckpointJson.Default.CodexDeviceCodeCheckpoint);
        }
        catch (JsonException)
        {
            throw new ArgumentException("Invalid pending sign-in checkpoint.", nameof(checkpoint));
        }
        if (state is null || state.Version != 1 || !string.Equals(state.ClientId, clientId, StringComparison.Ordinal) ||
            !double.IsFinite(state.PollIntervalSeconds) || state.PollIntervalSeconds is < 1 or > 60)
            throw new ArgumentException("Unsupported pending sign-in checkpoint.", nameof(checkpoint));
        var code = new CodexDeviceCode
        {
            VerificationUri = new Uri("https://auth.openai.com/codex/device"),
            DeviceAuthId = state.DeviceAuthId, UserCode = state.UserCode, ExpiresAt = state.ExpiresAt,
            PollInterval = TimeSpan.FromSeconds(state.PollIntervalSeconds), OAuthClientId = clientId,
        };
        ValidatePendingCode(code);
        return code;
    }

    private void ValidatePendingCode(CodexDeviceCode code)
    {
        var now = time.GetUtcNow();
        if (code.ExpiresAt <= now) throw new CodexProtocolException("Device authorization expired.");
        if (code.ExpiresAt > now.AddMinutes(15) || code.VerificationUri != new Uri("https://auth.openai.com/codex/device") ||
            !ValidCheckpointField(clientId, 256) || !ValidCheckpointField(code.DeviceAuthId, 4096) ||
            !ValidCheckpointField(code.UserCode, 128) || code.PollInterval < TimeSpan.FromSeconds(1) ||
            code.PollInterval > TimeSpan.FromSeconds(60))
            throw new ArgumentException("Invalid pending sign-in checkpoint.");
    }

    private static bool ValidCheckpointField(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);
}

internal sealed record CodexDeviceCodeCheckpoint(int Version, string ClientId, string DeviceAuthId,
    string UserCode, DateTimeOffset ExpiresAt, double PollIntervalSeconds)
{
    public override string ToString() => "CodexDeviceCodeCheckpoint [redacted]";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 8)]
[JsonSerializable(typeof(CodexDeviceCodeCheckpoint))]
internal sealed partial class CodexDeviceCheckpointJson : JsonSerializerContext;
