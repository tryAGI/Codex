using System.Diagnostics;

namespace tryAGI.Codex;

/// <summary>Host-selected registration for one explicit catalog startup. RequiredByTurn
/// includes directly requested servers and enabled servers of explicitly selected plugins.</summary>
public sealed record CodexMcpStartupRequest(CodexMcpRegistration Registration,
    bool Required = false, bool RequiredByTurn = false);

/// <summary>One scoped outcome. Pending indicates that shared discovery continues after the
/// optional grace period. No catalog returned here conveys permission to call a tool.</summary>
public sealed record CodexMcpStartupResult(CodexMcpRegistration Registration,
    CodexMcpRuntimeStatus RuntimeStatus, CodexMcpToolCatalog? Catalog, bool Pending, bool DiscoveryFailed)
{
    /// <inheritdoc/>
    public override string ToString() => $"MCP startup {RuntimeStatus}, pending={Pending}, discoveryFailed={DiscoveryFailed}";
}

public sealed partial class CodexMcpConnectionPool
{
    /// <summary>Explicitly start the exact host-authorized servers of one thread. Share startup
    /// and tool discovery across concurrent waiters. Optional servers use a single one-second
    /// grace period by default. Zero waits for the factory's own timeouts. A new waiter cannot
    /// extend the original wait of an existing generation. Caller cancellation abandons only
    /// that wait. Retiring the registration cancels underlying operations.</summary>
    public async Task<IReadOnlyList<CodexMcpStartupResult>> StartCatalogAsync(string accountId,
        string connectionId, string? threadId, IReadOnlyList<CodexMcpStartupRequest> servers,
        TimeSpan? optionalGrace = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentNullException.ThrowIfNull(servers);
        var grace = optionalGrace ?? TimeSpan.FromSeconds(1);
        if (grace < TimeSpan.Zero || grace > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(optionalGrace));
        var requested = servers.Take(257).ToArray();
        if (requested.Length > 256) throw new ArgumentException("MCP startup limit exceeded.", nameof(servers));
        var scopes = new HashSet<CodexMcpConnectionScope>();
        var selected = new List<(Entry Entry, CodexMcpStartupRequest Request)>();
        var starts = new List<(Entry Entry, TaskCompletionSource<CodexMcpStartupResult> Completion)>();
        var waits = new List<Task<CodexMcpStartupResult>>();
        lock (gate)
        {
            EnsureUsable();
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var request in requested)
            {
                ArgumentNullException.ThrowIfNull(request);
                Validate(request.Registration);
                var scope = request.Registration.Scope;
                if (scope.AccountId != accountId || scope.ConnectionId != connectionId || scope.ThreadId != threadId ||
                    !scopes.Add(scope) || !entries.TryGetValue(scope, out var entry) ||
                    entry.Registration != request.Registration || !entry.Registration.Enabled)
                    throw new UnauthorizedAccessException("Invalid MCP startup scope or generation.");
                selected.Add((entry, request));
            }
            var now = Stopwatch.GetTimestamp();
            foreach (var (entry, request) in selected)
            {
                var client = entry.Client;
                if (client is { IsToolCatalogCurrent: true, ToolCatalog: { } cached })
                {
                    waits.Add(Task.FromResult(new CodexMcpStartupResult(entry.Registration,
                        CodexMcpRuntimeStatus.Connected, cached, false, false)));
                    continue;
                }
                if (entry.CatalogStartup is not { IsCompleted: false })
                {
                    var completion = new TaskCompletionSource<CodexMcpStartupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    entry.CatalogStartup = completion.Task;
                    starts.Add((entry, completion));
                }
                var required = request.Required || request.RequiredByTurn ||
                    entry.Registration.Scope.ServerName == "codex_apps" || grace == TimeSpan.Zero;
                entry.OptionalStartupAt ??= now;
                waits.Add(WaitForCatalogAsync(entry.Registration, entry.CatalogStartup,
                    required ? null : entry.OptionalStartupAt, grace, cancellationToken));
            }
        }
        foreach (var (entry, completion) in starts) _ = DiscoverAsync(entry, completion);
        var results = await Task.WhenAll(waits).ConfigureAwait(false);
        lock (gate)
        {
            EnsureUsable();
            cancellationToken.ThrowIfCancellationRequested();
            for (var i = 0; i < selected.Count; i++)
            {
                var (entry, request) = selected[i];
                var result = results[i];
                if (!IsCurrent(entry) ||
                    (result.RuntimeStatus == CodexMcpRuntimeStatus.Connected && entry.Client?.State != CodexMcpState.Ready) ||
                    result.Catalog is { } catalog &&
                    (entry.Client?.IsToolCatalogCurrent != true || !ReferenceEquals(catalog, entry.Client.ToolCatalog)))
                    throw new InvalidOperationException("MCP generation changed during catalog startup.");
                if ((request.Required || request.RequiredByTurn) && result.DiscoveryFailed)
                    throw new IOException("Required MCP server did not start.");
            }
        }
        return Array.AsReadOnly(results);
    }

    private static async Task<CodexMcpStartupResult> WaitForCatalogAsync(CodexMcpRegistration registration,
        Task<CodexMcpStartupResult> task, long? started, TimeSpan grace, CancellationToken ct)
    {
        if (started is null || task.IsCompleted) return await task.WaitAsync(ct).ConfigureAwait(false);
        var remaining = grace - Stopwatch.GetElapsedTime(started.Value);
        if (remaining > TimeSpan.Zero)
        {
            try { return await task.WaitAsync(remaining, ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        ct.ThrowIfCancellationRequested();
        return task.IsCompleted ? await task.ConfigureAwait(false) :
            new(registration, CodexMcpRuntimeStatus.Starting, null, true, false);
    }

    private async Task DiscoverAsync(Entry entry, TaskCompletionSource<CodexMcpStartupResult> completion)
    {
        try
        {
            // Give all registrations a chance to start even with synchronous host factories.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            var client = await OpenAsync(entry.Registration.Scope, entry.Registration.Revision,
                entry.Token).ConfigureAwait(false);
            CodexMcpToolCatalog? tools = null;
            if (client.ServerInfo is { } info && info.Capabilities.TryGetProperty("tools", out _))
                tools = client.IsToolCatalogCurrent ? client.ToolCatalog :
                    await client.RefreshToolsAsync(cancellationToken: entry.Token).ConfigureAwait(false);
            completion.TrySetResult(new(entry.Registration, CodexMcpRuntimeStatus.Connected, tools, false, false));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (gate)
                completion.TrySetResult(new(entry.Registration, IsCurrent(entry) ? Snapshot(entry).RuntimeStatus :
                    CodexMcpRuntimeStatus.Cancelled, null, false, true));
        }
        catch (OutOfMemoryException error) { completion.TrySetException(error); }
    }
}
