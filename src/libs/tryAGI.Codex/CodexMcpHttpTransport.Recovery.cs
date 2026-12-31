using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Exact MCP operation rejected by a bearer challenge. Authorize at most one
/// new attempt and only if the host knows the rejected operation did not execute.</summary>
public sealed record CodexMcpRejectedRequest(string Method, string PayloadSha256)
{
    /// <inheritdoc/>
    public override string ToString() => "MCP authentication challenge [redacted]";
}

internal sealed record CodexMcpGeneration(Guid Login, string Version)
{
    public override string ToString() => "MCP generation [redacted]";
}

/// <summary>One proposed idempotent MCP retry. No URL, content or credentials are retained.</summary>
public sealed record CodexMcpHttpRetry(string Method, int RetryNumber, HttpStatusCode? Status, TimeSpan Delay);

public sealed partial class CodexMcpHttpTransport
{
    /// <summary>Optional explicit retry admission. Each retry uses a fresh request through the
    /// original approved sender. Does not apply to tool calls, authentication challenges or session loss.</summary>
    public Func<CodexMcpHttpRetry, CancellationToken, ValueTask<bool>>? AuthorizeRetry { get; init; }

    /// <summary>Optional policy for disclosing untrusted WWW-Authenticate challenge metadata
    /// to the calling client. Without it the tool error contains only a generic message.</summary>
    public Func<string, bool>? AllowChallengeDisclosure { get; init; }

    internal static readonly HttpRequestOptionsKey<CodexMcpGeneration> GenerationKey =
        new("tryagi.mcp.credential-generation");

    internal Func<CodexMcpRejectedRequest, CodexMcpGeneration, CancellationToken,
        ValueTask<CodexMcpGeneration?>>? RefreshRejected { get; set; }

    private async Task<HttpResponseMessage> SendPostAsync(HttpRequestMessage first, string? method,
        JsonElement message, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var response = await SendWithBackoffAsync(first, method, message, payload, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || RefreshRejected is not { } refresh ||
            method is not ("initialize" or "server/discover" or "tools/list" or "tools/call" or
                "resources/list" or "resources/templates/list" or "resources/read" or "prompts/list" or
                "prompts/get" or "tasks/get" or "tasks/result")) return response;
        try
        {
            ValidateDestination(response);
            if (response.Headers.Contains("Proxy-Authenticate") || response.Headers.Contains(SessionHeader) ||
                !HasBearerChallenge(response, false) || HasBearerChallenge(response, true) ||
                response.RequestMessage is not { } sent ||
                !sent.Options.TryGetValue(GenerationKey, out var rejected)) return response;
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload.Span));
            var next = await refresh(new(method, digest), rejected, ct).ConfigureAwait(false);
            if (next is null || next.Login != rejected.Login || next.Version == rejected.Version)
                return response;
            ct.ThrowIfCancellationRequested();
            using var retry = CreateRequest(HttpMethod.Post, method == "initialize", method, message);
            retry.Options.Set(GenerationKey, next);
            retry.Content = new ByteArrayContent(payload.ToArray());
            retry.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            response.Dispose();
            // Exactly one dispatch, outside the transient retry loop. The caller
            // validates the final destination and processes any remaining challenge.
            return await sender(retry, ct).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendWithBackoffAsync(HttpRequestMessage first, string? method,
        JsonElement message, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (AuthorizeRetry is not { } authorize || method is not
            ("initialize" or "notifications/initialized" or "server/discover" or "tools/list"))
            return await sender(first, ct).ConfigureAwait(false);
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var retry = attempt == 0 ? null : CreateRequest(HttpMethod.Post, method == "initialize", method, message);
            if (retry is not null)
            {
                retry.Content = new ByteArrayContent(payload.ToArray());
                retry.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            var delay = TimeSpan.FromMilliseconds(attempt == 0 ? 250 : 1000);
            HttpResponseMessage response;
            try { response = await sender(retry ?? first, ct).ConfigureAwait(false); }
            catch (HttpRequestException error) when (attempt < 2 && error.StatusCode is null &&
                error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded)
            {
                if (!await authorize(new(method, attempt + 1, null, delay), ct).ConfigureAwait(false)) throw;
                await Task.Delay(delay, ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                ValidateDestination(response);
                if (attempt >= 2 || (int)response.StatusCode is not (408 or 429 or 500 or 502 or 503 or 504) ||
                    response.Headers.Contains("WWW-Authenticate") || response.Headers.Contains("Proxy-Authenticate") ||
                    response.Headers.Contains(SessionHeader)) return response;
                var hint = response.Headers.RetryAfter;
                var minimum = hint?.Delta ?? (hint?.Date - DateTimeOffset.UtcNow);
                if (minimum > TimeSpan.FromMinutes(1)) return response;
                if (minimum is { } wait && wait > delay) delay = wait;
                if (!await authorize(new(method, attempt + 1, response.StatusCode, delay), ct).ConfigureAwait(false))
                    return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
            response.Dispose();
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private static bool HasBearerChallenge(HttpResponseMessage response, bool insufficient)
    {
        foreach (var challenge in response.Headers.WwwAuthenticate)
        {
            if (!challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) continue;
            if (!insufficient) return true;
            if (challenge.Parameter is not { Length: > 0 and <= 8192 } parameters) continue;
            var quoted = false;
            var start = 0;
            for (var i = 0; i <= parameters.Length; i++)
            {
                if (i < parameters.Length)
                {
                    if (quoted && parameters[i] == '\\') { i++; continue; }
                    if (parameters[i] == '"') quoted = !quoted;
                    if (quoted || parameters[i] != ',') continue;
                }
                if (!quoted && NameValueHeaderValue.TryParse(parameters[start..i], out var pair) &&
                    pair.Name.Equals("error", StringComparison.OrdinalIgnoreCase) &&
                    pair.Value is "insufficient_scope" or "\"insufficient_scope\"") return true;
                start = i + 1;
            }
        }
        return false;
    }

    private JsonElement AuthenticationRequired(JsonElement id, HttpResponseMessage response)
    {
        var result = new JsonObject
        {
            ["isError"] = true,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Authentication required" }),
        };
        if (AllowChallengeDisclosure is { } allow)
        {
            var challenge = string.Join(", ", response.Headers.WwwAuthenticate);
            if (challenge.Length is > 0 and <= 8192 && !challenge.Any(char.IsControl) && allow(challenge))
                result["_meta"] = new JsonObject { ["mcp/www_authenticate"] = new JsonArray(JsonValue.Create(challenge)) };
        }
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()), ["result"] = result,
        };
        using var document = JsonDocument.Parse(envelope.ToJsonString());
        if (System.Text.Encoding.UTF8.GetByteCount(document.RootElement.GetRawText()) > maximumMessageBytes)
            throw new CodexProtocolException("MCP authentication response exceeds the configured limit.");
        return document.RootElement.Clone();
    }
}
