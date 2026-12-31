using System.Text.Json;

namespace tryAGI.Codex;

public sealed partial class CodexMacOsRootedFileSystem
{
    /// <summary>Build a connection-specific watch set. A trusted host must signal RefreshAsync
    /// from a shared change source. External notification paths never grant read authority.</summary>
    public RootedWatches CreateWatches(string connection, Func<string, CodexFsChanged, CancellationToken, ValueTask> send)
    {
        if (connection != connectionId) throw new UnauthorizedAccessException("Filesystem connection mismatch.");
        ArgumentNullException.ThrowIfNull(send);
        return new(this, send);
    }

    /// <summary>Connection-bound snapshots coalesced between host invalidations.</summary>
    public sealed class RootedWatches : IAsyncDisposable
    {
        internal ICodexRootedWatches Watches { get; }

        internal RootedWatches(CodexMacOsRootedFileSystem owner, Func<string, CodexFsChanged, CancellationToken, ValueTask> send)
        {
            Watches = new CodexRootedWatches<EntryStat>(owner.connectionId, owner.authorize, owner.SnapshotWatchAsync,
                static (old, current, top) => top && old.Kind == CodexFileSystemNative.DirectoryKind &&
                    current.Kind == CodexFileSystemNative.DirectoryKind
                    ? old.Inode != current.Inode || old.Device != current.Device : old != current, send);
        }

        /// <summary>Watch and unwatch registration handlers.</summary>
        public IReadOnlyList<CodexNativeRpcRoute> Routes => Watches.Routes;

        /// <summary>Refresh after a host change signal. Delivery must not reenter this set.</summary>
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Watches.RefreshAsync(cancellationToken);

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => Watches.DisposeAsync();
    }

    private async Task<Dictionary<string, EntryStat>> SnapshotWatchAsync(string path, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ValidateAbsolute(path);
            if (path != root) _ = RelativeTarget(path);
            await authorize(new(connectionId, "fs/watch", [path], []), ct).ConfigureAwait(false);
            RequireRootIdentity();
            var entries = new Dictionary<string, EntryStat>(StringComparer.Ordinal);
            var relative = path == root ? "." : RelativeTarget(path);
            var parent = Path.GetDirectoryName(relative);
            using var directory = OpenCheckedParent(string.IsNullOrEmpty(parent) ? "." : parent, true, ct);
            if (directory is null) return entries;
            var name = Path.GetFileName(relative);
            var entry = StatRelative(checked((int)directory.DangerousGetHandle()), name);
            if (entry is null) return entries;
            RequireAllowed(entry.Value);
            entries.Add(path, entry.Value);
            if (entry.Value.Kind != CodexFileSystemNative.DirectoryKind) return entries;
            using var opened = OpenRelative(directory, name, DirectoryOnly);
            var actual = Stat(opened);
            if (actual.Device != entry.Value.Device || actual.Inode != entry.Value.Inode)
                throw new UnauthorizedAccessException("Watch directory changed.");
            foreach (var child in DirectoryEntries(opened, ct, true))
            {
                ct.ThrowIfCancellationRequested();
                if (StatRelative(checked((int)opened.DangerousGetHandle()), child.FileName) is not { } stat) continue;
                RequireAllowed(stat);
                var absolute = path + "/" + child.FileName;
                await authorize(new(connectionId, "fs/watch", [absolute], []), ct).ConfigureAwait(false);
                entries.Add(absolute, stat);
            }
            return entries;
        }
        finally { lifecycle.Release(); }
    }
}
