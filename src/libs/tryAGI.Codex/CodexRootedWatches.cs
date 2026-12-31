using System.Text.Json;

namespace tryAGI.Codex;

internal interface ICodexRootedWatches : IAsyncDisposable
{
    IReadOnlyList<CodexNativeRpcRoute> Routes { get; }
    Task RefreshAsync(CancellationToken cancellationToken = default);
}

internal sealed class CodexRootedWatches<T> : ICodexRootedWatches where T : struct
{
    private sealed record Watch(string Path, Dictionary<string, T> Entries);
    private readonly string connectionId;
    private readonly Func<CodexFileSystemAccess, CancellationToken, ValueTask> authorize;
    private readonly Func<string, CancellationToken, Task<Dictionary<string, T>>> snapshot;
    private readonly Func<T, T, bool, bool> changed;
    private static CodexFileSystemException Invalid(string message) => new(-32600, message);
    private readonly Func<string, CodexFsChanged, CancellationToken, ValueTask> send;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, Watch> registrations = new(StringComparer.Ordinal);
    private bool closed;

    internal CodexRootedWatches(string connectionId,
        Func<CodexFileSystemAccess, CancellationToken, ValueTask> authorize,
        Func<string, CancellationToken, Task<Dictionary<string, T>>> snapshot,
        Func<T, T, bool, bool> changed,
        Func<string, CodexFsChanged, CancellationToken, ValueTask> send)
    {
        this.connectionId = connectionId;
        this.authorize = authorize;
        this.snapshot = snapshot;
        this.changed = changed;
        this.send = send;
        Routes = new CodexNativeRpcRoute[] { new("fs/watch", WatchAsync), new("fs/unwatch", UnwatchAsync) };
    }

    /// <summary>Read-only watcher state for one connection. Never route unrecognized methods to unrestricted handlers.</summary>
    public IReadOnlyList<CodexNativeRpcRoute> Routes { get; }

    private static void ValidateWatchId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl))
            throw Invalid("Invalid filesystem watch identity.");
    }

    private async Task<JsonElement> WatchAsync(JsonElement? parameters, CancellationToken ct)
    {
        var json = CodexFileSystemJson.Default;
        var request = CodexInventoryParams.Read(parameters, json.CodexFsWatch);
        ValidateWatchId(request.WatchId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (registrations.Count >= 128 || registrations.ContainsKey(request.WatchId))
                throw Invalid("Duplicate watch identity or connection watch limit reached.");
            var entries = await snapshot(request.Path, ct).ConfigureAwait(false);
            if (registrations.Values.Sum(w => w.Entries.Count) + entries.Count > 50000)
                throw Invalid("Connection watch entry limit reached.");
            registrations.Add(request.WatchId, new(request.Path, entries));
            return JsonSerializer.SerializeToElement(new CodexFsPath(request.Path), json.CodexFsPath);
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> UnwatchAsync(JsonElement? parameters, CancellationToken ct)
    {
        var json = CodexFileSystemJson.Default;
        var request = CodexInventoryParams.Read(parameters, json.CodexFsUnwatch);
        ValidateWatchId(request.WatchId);
        await authorize(new(connectionId, "fs/unwatch", [], []), ct).ConfigureAwait(false);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            registrations.Remove(request.WatchId);
            return JsonSerializer.SerializeToElement(new CodexFsEmpty(), json.CodexFsEmpty);
        }
        finally { gate.Release(); }
    }

    /// <summary>Process one host signal. The delivery callback must not synchronously reenter
    /// this watch set. Revocation or uncertain delivery evicts the affected watch.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var total = registrations.Values.Sum(w => w.Entries.Count);
            foreach (var (id, watch) in registrations.ToArray())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var next = await snapshot(watch.Path, ct).ConfigureAwait(false);
                    total += next.Count - watch.Entries.Count;
                    if (total > 50000) throw Invalid("Connection watch entry limit reached.");
                    var paths = watch.Entries.Keys.Union(next.Keys, StringComparer.Ordinal)
                        .Where(path => !watch.Entries.TryGetValue(path, out var old) || !next.TryGetValue(path, out var current)
                            || changed(old, current, path == watch.Path))
                        .Order(CodexFileSystemWatches.PathOrder).ToArray();
                    if (paths.Length == 0) continue;
                    await authorize(new(connectionId, "fs/watch", paths.ToArray(), []), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    await send(connectionId, new(id, paths), ct).ConfigureAwait(false);
                    registrations[id] = new(watch.Path, next);
                }
                catch
                {
                    registrations.Remove(id);
                    throw;
                }
            }
        }
        finally { gate.Release(); }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { closed = true; registrations.Clear(); }
        finally { gate.Release(); }
    }
}
