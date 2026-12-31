namespace tryAGI.Codex;

public sealed partial class CodexHandleRootedFileSystem
{
    internal ICodexRootedWatches CreateWatches(string connectionId,
        Func<string, CodexFsChanged, CancellationToken, ValueTask> send)
    {
        if (connection != connectionId) throw new UnauthorizedAccessException("Connection mismatch.");
        return new CodexRootedWatches<Metadata>(connection, authorize, SnapshotAsync,
            static (old, current, top) => !old.Same(current) ||
                (!(top && current.IsDirectory) && (old.Size != current.Size || old.Modified != current.Modified ||
                    old.ModifiedNs != current.ModifiedNs || old.Mode != current.Mode)), send);
    }

    private Task<Dictionary<string, Metadata>> SnapshotAsync(string path, CancellationToken ct)
    {
        var relative = Relative(path, true);
        return ExecuteAsync(new(connection, "fs/watch", [path], []), ct, async () =>
        {
            var entries = new Dictionary<string, Metadata>(StringComparer.Ordinal);
            if (Lookup(relative) is not { } entry) return entries;
            entries.Add(path, entry);
            if (!entry.IsDirectory) return entries;
            using var directory = Reopen(relative, entry);
            foreach (var name in Names(directory, MaxEntries, ct))
            {
                var child = path + Path.DirectorySeparatorChar + name;
                var sub = Relative(child);
                await authorize(new(connection, "fs/watch", [child], []), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (Lookup(sub) is { } metadata) entries.Add(child, metadata);
            }
            return entries;
        });
    }
}
