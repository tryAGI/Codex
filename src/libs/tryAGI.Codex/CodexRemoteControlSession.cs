namespace tryAGI.Codex;

/// <summary>Account-scoped native remote control processor. The host supplies authenticated
/// transport transitions, a durable preference writer, and the serialized status notification
/// sink. No callback may reenter a transition. The host owns all transports and their lifetimes.</summary>
public sealed class CodexRemoteControlSession
{
    private readonly string environment;
    private readonly CancellationToken grant;
    private readonly Func<string, CancellationToken, ValueTask<bool>> authorize;
    private readonly Func<bool, CancellationToken, ValueTask> persist;
    private readonly Func<bool, long, CancellationToken, ValueTask> transition;
    private readonly Func<CodexRemoteControlStatus, CancellationToken, ValueTask> notify;
    private readonly SemaphoreSlim serial = new(1, 1);
    private CodexRemoteControlStatus status;
    private long generation;
    private bool acceptTransportEvents;

    /// <summary>Bind an initially stopped service. Authorize must check the current account
    /// and this exact installation. Transition returns after accepting a start or finishing a stop.
    /// Pass the supplied generation to ReportAsync from the independent transport observer.
    /// Cancel the grant and close the host transport on revocation.</summary>
    public CodexRemoteControlSession(string environmentId, string serverName, string installationId,
        CancellationToken grant, Func<string, CancellationToken, ValueTask<bool>> authorize,
        Func<bool, CancellationToken, ValueTask> persist,
        Func<bool, long, CancellationToken, ValueTask> transition,
        Func<CodexRemoteControlStatus, CancellationToken, ValueTask> notify,
        CodexRemoteControlPairing pairing, CodexRemoteControlClients clients)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        ArgumentNullException.ThrowIfNull(pairing);
        ArgumentNullException.ThrowIfNull(clients);
        if (!grant.CanBeCanceled) throw new ArgumentException("A revocable grant is required.", nameof(grant));
        this.grant = grant;
        this.authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        this.persist = persist ?? throw new ArgumentNullException(nameof(persist));
        this.transition = transition ?? throw new ArgumentNullException(nameof(transition));
        this.notify = notify ?? throw new ArgumentNullException(nameof(notify));
        environment = environmentId;
        status = new("disabled", serverName, installationId);
        Rpc = new(new Adapter(this, pairing, clients));
    }

    /// <summary>Register as the remote control service for the authorized App Server connection.</summary>
    public CodexRemoteControlRpc Rpc { get; }

    private async ValueTask<string?> AuthorizeAsync(string method, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(grant, ct);
        linked.Token.ThrowIfCancellationRequested();
        var allowed = await authorize(method, linked.Token).ConfigureAwait(false);
        linked.Token.ThrowIfCancellationRequested();
        return allowed ? environment : null;
    }

    private async ValueTask PublishAsync(string next, CancellationToken ct)
    {
        var previous = status;
        var updated = new CodexRemoteControlStatus(next, previous.ServerName, previous.InstallationId,
            next == "disabled" ? null : environment);
        if (previous.Status == next && previous.EnvironmentId == updated.EnvironmentId) return;
        Volatile.Write(ref status, updated);
        await notify(updated with { AdditionalProperties = null }, ct).ConfigureAwait(false);
    }

    private async ValueTask<CodexRemoteControlStatus> ChangeAsync(bool enabled, bool ephemeral, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(grant, ct);
        var token = linked.Token;
        await serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var method = enabled ? "remoteControl/enable" : "remoteControl/disable";
            if (await AuthorizeAsync(method, token).ConfigureAwait(false) is null) throw new UnauthorizedAccessException();
            if (!ephemeral) await persist(enabled, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (enabled ? status.Status is "connecting" or "connected" : status.Status == "disabled")
                return Snapshot();
            generation = checked(generation + 1);
            acceptTransportEvents = false;
            try { await transition(enabled, generation, token).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // A failed start or stop does not prove the previous transport is still live.
                Volatile.Write(ref status, new("errored", status.ServerName, status.InstallationId, environment));
                throw;
            }
            acceptTransportEvents = enabled;
            await PublishAsync(enabled ? "connecting" : "disabled", token).ConfigureAwait(false);
            return Snapshot();
        }
        finally { serial.Release(); }
    }

    /// <summary>Accept only events for the current transition. Late receipts after stop or
    /// replacement are ignored. An error never grants permission to start a new connection.</summary>
    public async ValueTask<bool> ReportAsync(long observedGeneration, string state,
        CancellationToken cancellationToken = default)
    {
        if (state is not ("connecting" or "connected" or "errored" or "disabled"))
            throw new ArgumentOutOfRangeException(nameof(state));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(grant, cancellationToken);
        var ct = linked.Token;
        await serial.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!acceptTransportEvents || observedGeneration != generation || status.Status == "disabled") return false;
            if (await AuthorizeAsync("remoteControl/status/read", ct).ConfigureAwait(false) is null)
                throw new UnauthorizedAccessException();
            if (state == "disabled") acceptTransportEvents = false;
            await PublishAsync(state, ct).ConfigureAwait(false);
            return true;
        }
        finally { serial.Release(); }
    }

    private CodexRemoteControlStatus Snapshot() => Volatile.Read(ref status) with { AdditionalProperties = null };

    private sealed class Adapter(CodexRemoteControlSession owner, CodexRemoteControlPairing pairing,
        CodexRemoteControlClients clients) : ICodexRemoteControlSession
    {
        public ValueTask<string?> AuthorizeAsync(string method, CancellationToken ct) => owner.AuthorizeAsync(method, ct);

        public ValueTask<CodexRemoteControlStatus> ReadStatusAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            owner.grant.ThrowIfCancellationRequested();
            return ValueTask.FromResult(owner.Snapshot());
        }

        public ValueTask<CodexRemoteControlStatus> SetEnabledAsync(bool enabled, bool ephemeral, CancellationToken ct)
            => owner.ChangeAsync(enabled, ephemeral, ct);

        public async ValueTask<CodexRemoteControlPairingStartResponse> StartPairingAsync(bool manualCode, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.grant, ct);
            return await pairing.StartAsync(owner.environment, manualCode, linked.Token).ConfigureAwait(false);
        }

        public async ValueTask<bool> IsClaimedAsync(string code, bool manual, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.grant, ct);
            return await pairing.ClaimedAsync(owner.environment, code, manual, linked.Token).ConfigureAwait(false);
        }

        public async ValueTask<CodexRemoteControlClientsListResponse> ListClientsAsync(
            CodexRemoteControlClientsListParams page, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.grant, ct);
            return await clients.ListAsync(page, linked.Token).ConfigureAwait(false);
        }

        public async ValueTask RevokeAsync(string environmentId, string clientId, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.grant, ct);
            await clients.RevokeAsync(environmentId, clientId, linked.Token).ConfigureAwait(false);
        }
    }
}
