using System.Runtime.CompilerServices;

namespace tryAGI.Codex;

/// <summary>Host lease covering topology, ignore files and disclosure authority. Revision must
/// change on every change to these inputs. The lease protects the snapshot until released.</summary>
public interface ICodexSearchSnapshotLease : IAsyncDisposable
{
    /// <summary>Non-reusable revision within this connection and root.</summary>
    string Revision { get; }
    /// <summary>Check for revocation without traversing the filesystem.</summary>
    bool IsCurrent { get; }
}

/// <summary>Bounded cache for an enforcing search source. An incomplete or revoked scan
/// never enters the cache. Acquires fresh authority even on hits.</summary>
public sealed class CodexSearchSnapshotSource : ICodexFileSearchSource
{
    private sealed record Snapshot(string Revision, CodexFileSearchEntry[] Entries);
    private readonly object gate = new();
    private readonly Dictionary<CodexFileSearchRoot, Snapshot> cache = [];
    private readonly ICodexFileSearchSource source;
    private readonly Func<CodexFileSearchRoot, CancellationToken, ValueTask<ICodexSearchSnapshotLease>> acquire;
    private readonly int maxEntries;
    private readonly int maxCharacters;
    private long epoch;

    /// <summary>Bind to a host lease provider. The inner source must permit nested read leases.</summary>
    public CodexSearchSnapshotSource(ICodexFileSearchSource source,
        Func<CodexFileSearchRoot, CancellationToken, ValueTask<ICodexSearchSnapshotLease>> acquire,
        int maxEntries = 100000, int maxCharacters = 8388608)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        this.acquire = acquire ?? throw new ArgumentNullException(nameof(acquire));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCharacters);
        this.maxEntries = maxEntries;
        this.maxCharacters = maxCharacters;
    }

    /// <summary>Evict a changed root or all roots on disconnect. Fence in-flight scans.</summary>
    public void Invalidate(CodexFileSearchRoot? root = null)
    {
        lock (gate)
        {
            epoch++;
            if (root is null) cache.Clear();
            else cache.Remove(root);
        }
    }

    /// <inheritdoc/>
    public async ValueTask AuthorizeAsync(CodexFileSearchRoot root, CancellationToken cancellationToken)
    {
        await source.AuthorizeAsync(root, cancellationToken).ConfigureAwait(false);
        await using var lease = await acquire(root, cancellationToken).ConfigureAwait(false);
        Require(lease, lease.Revision, cancellationToken);
    }

    private static void Require(ICodexSearchSnapshotLease lease, string revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!lease.IsCurrent || string.IsNullOrWhiteSpace(revision) || revision != lease.Revision)
            throw new UnauthorizedAccessException("Search snapshot is no longer authorized.");
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<CodexFileSearchEntry> EnumerateAsync(CodexFileSearchRoot root,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        await source.AuthorizeAsync(root, ct).ConfigureAwait(false);
        await using var lease = await acquire(root, ct).ConfigureAwait(false);
        var revision = lease.Revision;
        Require(lease, revision, ct);
        long generation;
        Snapshot? snapshot;
        lock (gate)
        {
            generation = epoch;
            cache.TryGetValue(root, out snapshot);
        }
        void Check()
        {
            Require(lease, revision, ct);
            if (Volatile.Read(ref epoch) != generation) throw new IOException("Search snapshot invalidated.");
        }
        if (snapshot?.Revision == revision)
        {
            foreach (var entry in snapshot.Entries)
            {
                Check();
                yield return entry;
            }
            Check();
            yield break;
        }

        var entries = new List<CodexFileSearchEntry>();
        var remaining = maxCharacters;
        var cacheable = true;
        await foreach (var entry in source.EnumerateAsync(root, ct).ConfigureAwait(false))
        {
            Check();
            if (cacheable)
            {
                if (entries.Count >= maxEntries || entry.Path.Length > remaining)
                {
                    cacheable = false;
                    entries.Clear();
                }
                else
                {
                    entries.Add(entry);
                    remaining -= entry.Path.Length;
                }
            }
            yield return entry;
        }
        Check();
        if (!cacheable) yield break;
        var completed = new Snapshot(revision, entries.ToArray());
        lock (gate)
        {
            if (generation != epoch) throw new IOException("Search snapshot invalidated.");
            cache.Remove(root);
            if (cache.Count >= 16 || cache.Values.Sum(x => (long)x.Entries.Length) + entries.Count > maxEntries ||
                cache.Values.Sum(x => x.Entries.Sum(e => (long)e.Path.Length)) > remaining)
                cache.Clear();
            cache[root] = completed;
        }
    }
}
