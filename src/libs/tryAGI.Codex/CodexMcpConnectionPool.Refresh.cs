namespace tryAGI.Codex;

/// <summary>Full authorized inventory for one connection across all thread and environment scopes.
/// Advance Revision for each change. Give changed and added registrations that same revision.
/// Preserve exact registrations for unchanged servers to reuse their clients.</summary>
public sealed record CodexMcpConfigurationSnapshot(long Revision, IReadOnlyList<CodexMcpRegistration> Servers)
{
    /// <inheritdoc/>
    public override string ToString() => "MCP configuration [redacted]";
}

public sealed partial class CodexMcpConnectionPool
{
    private sealed record Generation(long Revision, Task<bool> Retired);
    private readonly Dictionary<(string Account, string Connection), Generation> snapshots = [];

    /// <summary>Atomically replace the complete connection inventory without connecting any server.
    /// Omitted scopes are revoked. A partition switches to snapshot-only updates on first use.
    /// Once admitted, cancellation cannot strand cleanup. A failed cleanup prevents new opens.</summary>
    public async Task RefreshAsync(string accountId, string connectionId, CodexMcpConfigurationSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.Servers);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(snapshot.Revision);
        var next = new Dictionary<CodexMcpConnectionScope, CodexMcpRegistration>();
        foreach (var server in snapshot.Servers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Validate(server);
            if (server.Scope.AccountId != accountId || server.Scope.ConnectionId != connectionId)
                throw new UnauthorizedAccessException("MCP snapshot belongs to another account or connection.");
            if (server.Revision > snapshot.Revision || !next.TryAdd(server.Scope, server) || next.Count > 4096)
                throw new ArgumentException("Invalid MCP snapshot registration.", nameof(snapshot));
        }

        var partition = (accountId, connectionId);
        var retired = new List<Entry>();
        var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> previous;
        var join = false;
        lock (gate)
        {
            EnsureUsable();
            cancellationToken.ThrowIfCancellationRequested();
            snapshots.TryGetValue(partition, out var last);
            var existing = entries.Values.Where(e => e.Registration.Scope.AccountId == accountId &&
                e.Registration.Scope.ConnectionId == connectionId).ToArray();
            if (last is not null && snapshot.Revision < last.Revision ||
                last is null && existing.Any(e => e.Registration.Revision >= snapshot.Revision))
                throw new InvalidOperationException("Stale MCP snapshot.");
            previous = last?.Retired ?? Task.FromResult(true);
            foreach (var entry in existing)
            {
                if (next.TryGetValue(entry.Registration.Scope, out var desired) && desired == entry.Registration)
                    next.Remove(entry.Registration.Scope);
                else retired.Add(entry);
            }
            if (last?.Revision == snapshot.Revision)
            {
                if (retired.Count != 0 || next.Count != 0)
                    throw new InvalidOperationException("Conflicting MCP snapshot.");
                join = true;
            }
            else
            {
                if (next.Values.Any(r => r.Revision != snapshot.Revision))
                    throw new InvalidOperationException("New MCP registrations require the snapshot revision.");
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var entry in retired) entries.Remove(entry.Registration.Scope);
                foreach (var registration in next.Values)
                    entries.Add(registration.Scope, new Entry(registration, barrier.Task));
                snapshots[partition] = new Generation(snapshot.Revision, barrier.Task);
            }
        }
        if (join)
        {
            if (!await previous.WaitAsync(cancellationToken).ConfigureAwait(false))
                throw new IOException("MCP snapshot cleanup failed.");
            return;
        }
        var confirmed = false;
        try
        {
            var cleanup = Task.WhenAll(retired.Select(RetireAsync));
            await Task.WhenAll(cleanup, previous).ConfigureAwait(false);
            if (!await previous.ConfigureAwait(false)) throw new IOException("Earlier MCP snapshot cleanup failed.");
            confirmed = true;
        }
        finally { barrier.TrySetResult(confirmed); }
    }
}
