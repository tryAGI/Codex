using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

/// <summary>Immutable host request after explicit lifecycle authorization.</summary>
public sealed record CodexBrowserLoginRequest(Guid LoginId, CodexAccountLifecycleOperation Operation,
    CodexAccountLifecycleTarget Target, bool Streamlined, bool HostedSuccessPage, string? AppBrand)
{
    /// <inheritdoc/>
    public override string ToString() => "Browser login [redacted]";
}

/// <summary>Host-owned OAuth browser transaction. Pin issuer, redirect and client, verify state,
/// PKCE and identity, never open the browser implicitly. Completion only returns verified tokens,
/// never installs them. Cancel and release any listener on cancellation or disposal.</summary>
public interface ICodexBrowserLoginAttempt : IAsyncDisposable
{
    /// <summary>Exact HTTPS issuer URL for the authenticated caller.</summary>
    Uri AuthorizationUrl { get; }
    /// <summary>One-shot authorization deadline.</summary>
    DateTimeOffset ExpiresAt { get; }
    /// <summary>Wait for the correlated response once, after the client received the URL.</summary>
    ValueTask<CodexOAuthTokens> CompleteAsync(CancellationToken cancellationToken);
}

/// <summary>Separate admission for browser login, adding an account, and switching to it.</summary>
public interface ICodexBrowserLoginAuthority : ICodexAccountLifecycleAuthority
{
    /// <summary>Reauthorize the exact operation and atomically commit only the captured generation.</summary>
    Task<bool> TryCommitBrowserAsync(CodexAccountLifecycleOperation operation, CodexAccountLifecycleTarget target,
        Guid loginId, CodexOAuthTokens tokens, CancellationToken cancellationToken);
}

public sealed partial class CodexDeviceLoginRpc
{
    /// <summary>Opt-in browser transaction factory. Requires a browser-capable lifecycle authority.</summary>
    public Func<CodexBrowserLoginRequest, CancellationToken, ValueTask<ICodexBrowserLoginAttempt>>? BeginBrowser { get; init; }

    private async Task<JsonElement> StartBrowserAsync(string method, JsonElement input, CancellationToken ct)
    {
        var add = method == "accountSession/add";
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in input.EnumerateObject())
        {
            if (!names.Add(property.Name) || (add ? property.Name != "switchToAddedAccount" :
                property.Name is not ("type" or "codexStreamlinedLogin" or "useHostedLoginSuccessPage" or "appBrand")))
                throw Invalid("Unknown or duplicate browser login parameter.");
        }
        bool Flag(string name)
        {
            if (!input.TryGetProperty(name, out var value)) return false;
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid("Expected a browser login flag.");
            return value.GetBoolean();
        }
        string? brand = null;
        if (input.TryGetProperty("appBrand", out var field) && field.ValueKind != JsonValueKind.Null)
        {
            if (field.ValueKind != JsonValueKind.String || field.GetString() is not ("codex" or "chatgpt"))
                throw Invalid("Unknown browser login brand.");
            brand = field.GetString();
        }
        var operation = !add ? CodexAccountLifecycleOperation.BrowserLogin :
            Flag("switchToAddedAccount") ? CodexAccountLifecycleOperation.AddAndSwitchSession :
                CodexAccountLifecycleOperation.AddSession;
        var streamlined = Flag("codexStreamlinedLogin");
        var hosted = Flag("useHostedLoginSuccessPage");
        if (BeginBrowser is not { } begin || authority is not ICodexBrowserLoginAuthority)
            throw new CodexThreadRpcException(-32601, "Browser login is not registered.");
        await gate.WaitAsync(ct).ConfigureAwait(false);
        Attempt? previous = null;
        ICodexBrowserLoginAttempt? pending = null;
        try
        {
            var target = await authority.AuthorizeAsync(operation, ct).ConfigureAwait(false);
            Validate(target);
            ct.ThrowIfCancellationRequested();
            var id = Guid.NewGuid();
            pending = await begin(new(id, operation, target, streamlined, hosted, brand), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var url = pending.AuthorizationUrl;
            var expiry = pending.ExpiresAt;
            var now = time.GetUtcNow();
            if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 ||
                url.Fragment.Length != 0 || url.AbsoluteUri.Length > 16384 || expiry <= now || expiry > now.AddHours(1))
                throw new CodexProtocolException("Invalid browser challenge.");
            var response = new JsonObject { ["loginId"] = id.ToString("D"), ["authUrl"] = url.AbsoluteUri };
            if (!add) response["type"] = "chatgpt";
            var result = Element(response);
            var next = new Attempt(id, target, null) { Browser = pending, Operation = operation, ExpiresAt = expiry };
            previous = TakeActive();
            active = next;
            pending = null;
            return result;
        }
        finally
        {
            gate.Release();
            if (pending is not null) await ReleaseBrowserAsync(pending).ConfigureAwait(false);
            if (previous is not null) await RetiredAsync(previous).ConfigureAwait(false);
        }
    }

    private async Task ReleaseBrowserAsync(ICodexBrowserLoginAttempt browser)
    {
        try { await browser.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { Interlocked.Increment(ref cleanupFailures); }
    }

    private long cleanupFailures;
    /// <summary>Count of failed listener disposal or cancellation callbacks. No provider details retained.</summary>
    public long CleanupFailures => Interlocked.Read(ref cleanupFailures);

    private async Task RetiredAsync(Attempt attempt)
    {
        try { await attempt.Stop.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { Interlocked.Increment(ref cleanupFailures); }
        finally { attempt.Stop.Dispose(); }
        if (!attempt.Running && attempt.Browser is { } browser) await ReleaseBrowserAsync(browser).ConfigureAwait(false);
        await CompletedAsync(attempt.Id, false, "Login was not completed.").ConfigureAwait(false);
    }
}
