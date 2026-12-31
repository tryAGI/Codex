using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;

namespace tryAGI.Codex;

/// <summary>Command-backed Vertex access for one authorized owner, route and credential generation.
/// Use a dedicated secret-safe command adapter that enforces the host sandbox, validates the exact
/// executable, cwd and network permit, and never records output. Invalidate on an account change.</summary>
public sealed class CodexVertexCredentials : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Refresh = TimeSpan.FromMinutes(50);
    private readonly ICodexCommandAdapter adapter;
    private readonly CodexCommandRequest command;
    private readonly CodexProviderNetworkPolicy policy;
    private readonly CodexProviderRoute route;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationToken revoked;
    private readonly CancellationTokenRegistration clearOnRevocation;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly TimeProvider clock;
    private CodexProviderAccess? cached;
    private int disposed;

    /// <summary>Use trusted absolute paths only. Grant must cover the ADC source and authorized
    /// destinations. The adapter must reject unsupported policy, path replacement or interactive login.</summary>
    public CodexVertexCredentials(CodexProviderRoute route, CodexProviderNetworkPolicy policy,
        ICodexCommandAdapter adapter, string connectionId, string executable, string cwd, string permissionProfile,
        CancellationToken grant, string? credentialFile = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionProfile);
        if (!grant.CanBeCanceled || route.AuthMode != CodexProviderAuthMode.GoogleCloud ||
            route.BaseUri.IdnHost != "aiplatform.googleapis.com" || !route.BaseUri.IsDefaultPort ||
            route.BaseUri.AbsolutePath.Split('/') is not ["", "v1", "projects", _, "locations", _, "publishers", "openai", "v1", ""])
            throw new CodexProviderRouteException(CodexProviderRouteFailure.DestinationDenied);
        CodexProviderRouting.ValidateDestination(route, route.BaseUri);
        policy.Validate(route.BaseUri);
        if (!Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(cwd) ||
            credentialFile is not null && !Path.IsPathFullyQualified(credentialFile) ||
            Path.GetFileName(executable) != (OperatingSystem.IsWindows() ? "gcloud.cmd" : "gcloud"))
            throw new ArgumentException("Expected a pinned gcloud command and authorized absolute paths.");
        this.route = route;
        this.adapter = adapter;
        this.policy = policy;
        this.clock = clock ?? TimeProvider.System;
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["CLOUDSDK_CORE_DISABLE_PROMPTS"] = "1",
        };
        if (credentialFile is not null) environment["GOOGLE_APPLICATION_CREDENTIALS"] = credentialFile;
        command = new(Guid.Empty, null, connectionId,
            Array.AsReadOnly(new[] { executable, "auth", "application-default", "print-access-token" }),
            cwd, new ReadOnlyDictionary<string, string?>(environment), false, false, false, null, null,
            permissionProfile, 32769, Timeout);
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(grant, policy.RevocationToken);
        revoked = lifetime.Token;
        clearOnRevocation = revoked.UnsafeRegister(static state =>
        {
            if (state is CodexVertexCredentials owner) Volatile.Write(ref owner.cached, null);
        }, this);
    }

    /// <summary>Use as the exact route's credential resolver. Concurrent callers share the refreshed
    /// result. Failure never reuses an expired token or falls back to another provider.</summary>
    public async ValueTask<CodexProviderAccess> ResolveAsync(CodexProviderRoute requested, CancellationToken ct)
    {
        if (requested != route) throw new CodexProviderRouteException(CodexProviderRouteFailure.AuthenticationMismatch);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        policy.Validate(route.BaseUri);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, revoked);
        var cancel = linked.Token;
        var acquired = false;
        try
        {
            await gate.WaitAsync(cancel).ConfigureAwait(false);
            acquired = true;
            cancel.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            if (Volatile.Read(ref cached) is { } valid && valid.ExpiresAt > now)
            {
                policy.Validate(route.BaseUri);
                cancel.ThrowIfCancellationRequested();
                return valid;
            }
            Volatile.Write(ref cached, null);
            linked.CancelAfter(Timeout);
            var access = new CodexProviderAccess(route, await ReadTokenAsync(cancel).ConfigureAwait(false), now + Refresh);
            policy.Validate(route.BaseUri);
            Volatile.Write(ref cached, access);
            if (cancel.IsCancellationRequested)
            {
                Volatile.Write(ref cached, null);
                cancel.ThrowIfCancellationRequested();
            }
            return access;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && cancel.IsCancellationRequested)
        {
            // Prefer the policy denial when both the grant and its network route expired.
            policy.Validate(route.BaseUri);
            throw Unavailable();
        }
        finally
        {
            if (acquired) gate.Release();
        }
    }

    private async Task<string> ReadTokenAsync(CancellationToken ct)
    {
        var buffer = new byte[command.OutputBytesCap];
        var count = 0;
        var sync = new Lock();
        ValueTask Capture(CodexCommandStream stream, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (stream != CodexCommandStream.Stdout) return ValueTask.CompletedTask;
            lock (sync)
            {
                if (bytes.Length > buffer.Length - count) throw Unavailable();
                bytes.Span.CopyTo(buffer.AsSpan(count));
                count += bytes.Length;
            }
            return ValueTask.CompletedTask;
        }
        try
        {
            await using var process = await adapter.StartAsync(command with { ExecutionId = Guid.NewGuid() },
                Capture, ct).ConfigureAwait(false);
            if (await process.Completion.WaitAsync(ct).ConfigureAwait(false) != 0 || count == buffer.Length)
                throw Unavailable();
            while (count > 0 && buffer[count - 1] is 10 or 13) count--;
            if (count == 0) throw Unavailable();
            for (var i = 0; i < count; i++)
                if (buffer[i] is < 33 or > 126) throw Unavailable();
            return Encoding.ASCII.GetString(buffer, 0, count);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            throw Unavailable();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static CodexProviderRouteException Unavailable() => new(CodexProviderRouteFailure.CredentialUnavailable);

    /// <summary>Cancel in-flight credential work and retire this owner binding.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { lifetime.Cancel(); }
        finally
        {
            Volatile.Write(ref cached, null);
            clearOnRevocation.Dispose();
            lifetime.Dispose();
        }
    }
}
