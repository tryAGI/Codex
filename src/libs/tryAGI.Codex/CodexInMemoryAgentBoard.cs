using System.Text;
using System.Threading.Channels;

namespace tryAGI.Codex;

/// <summary>Host-computed permissions for this caller and channel. None are implied by membership.</summary>
public sealed record CodexBoardRights(bool Read = false, bool Post = false, bool Reply = false,
    bool CreateChannel = false, bool ManagePermissions = false, bool EditMetadata = false);

/// <summary>Committed discussion metadata. The first message is also the thread identifier.</summary>
public sealed record CodexBoardPost(Guid MessageId, Guid ThreadId, string ChannelName, string Author, DateTimeOffset CreatedAt)
{
    /// <inheritdoc />
    public override string ToString() => "Board post [redacted]";
}

/// <summary>Offsets count Unicode scalars.</summary>
public sealed record CodexBoardContent(CodexBoardPost Post, string Text, int Characters, int NextOffset)
{
    /// <inheritdoc />
    public override string ToString() => "Board content [redacted]";
}

/// <summary>Best-effort preview addressed to a single active turn.</summary>
public sealed record CodexBoardPreview(Guid Root, Guid Recipient, string TurnId, CodexBoardContent Content)
{
    /// <inheritdoc />
    public override string ToString() => "Board preview [redacted]";
}

/// <summary>Ephemeral Rust-style discussion board. Own one instance per authenticated store and tree.
/// The trusted host supplies caller IDs from admitted dispatches, and a current policy evaluator.
/// No mailbox, model execution, durable storage or remote fallback is implicit.</summary>
public sealed partial class CodexInMemoryAgentBoard : IDisposable
{
    private readonly CodexThreadStore store;
    private readonly Guid root;
    private readonly Func<CodexNamedAgentIdentity, string, CodexBoardRights> rights;
    private readonly TimeProvider clock;
    private readonly Lock gate = new();
    private readonly Dictionary<string, string?> channels = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Entry> posts = [];
    private readonly Dictionary<(Guid, string), Entry> requests = [];
    private readonly Dictionary<(string, Guid?), Dictionary<Guid, bool>> subscriptions = [];
    private readonly Dictionary<Guid, Watch> watches = [];
    private bool disposed;
    private int retainedBytes;

    private sealed record Entry(CodexBoardPost Metadata, string Text, string[] Notify, bool CreatedChannel, bool Silent, int Characters);
    private sealed record Watch(string TurnId, Channel<CodexBoardPreview> Queue);

    /// <summary>Use the store's validated identity directory. The rights callback must be synchronous and side-effect free.</summary>
    public CodexInMemoryAgentBoard(CodexThreadStore store, Guid root,
        Func<CodexNamedAgentIdentity, string, CodexBoardRights> rights, TimeProvider? clock = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        if (root == Guid.Empty) throw new ArgumentException("Missing agent root.", nameof(root));
        this.root = root;
        this.rights = rights ?? throw new ArgumentNullException(nameof(rights));
        this.clock = clock ?? TimeProvider.System;
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Trim() != name || name.Any(char.IsControl) || Encoding.UTF8.GetByteCount(name) > 512)
            throw new ArgumentException("Invalid board channel.", nameof(name));
    }

    private void Check(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    private void Create(string name, string? description, BoardOrigin? origin)
    {
        if (channels.Count >= 4096 || !channels.TryAdd(name, description))
            throw new InvalidOperationException("Channel already exists or board is full.");
        if (origin is not null) origins.Add(name, origin);
    }

    private Dictionary<Guid, bool> Subscribers(string name, Guid? thread)
    {
        if (!subscriptions.TryGetValue((name, thread), out var entries))
            subscriptions.Add((name, thread), entries = []);
        return entries;
    }

    /// <summary>Create an exact, case-sensitive channel, optionally subscribing the creator.</summary>
    public async Task CreateChannelAsync(Guid caller, string name, string? description = null, bool subscribe = false,
        CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        if (description is not null && Encoding.UTF8.GetByteCount(description) > 1600)
            throw new ArgumentException("Channel description too large.", nameof(description));
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        var actor = directory.GetActive(caller);
        lock (gate)
        {
            Check(cancellationToken);
            var grant = rights(actor, name);
            if (!grant.CreateChannel || subscribe && !grant.Read) throw new UnauthorizedAccessException();
            Create(name, description, new(actor.Path, clock.GetUtcNow()));
            if (subscribe) Subscribers(name, null).Add(caller, true);
        }
    }

    private void RequireTarget(string name, Guid? thread)
    {
        if (!channels.ContainsKey(name) || thread is { } id &&
            (!posts.TryGetValue(id, out var entry) || entry.Metadata.ThreadId != id || entry.Metadata.ChannelName != name))
            throw new KeyNotFoundException("Unknown board target.");
    }

    /// <summary>Change an explicit channel or thread subscription. An explicit opt-out survives later replies.</summary>
    public async Task SetSubscriptionAsync(Guid caller, string name, Guid? thread, bool enabled,
        Guid? target = null, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        var actor = directory.GetActive(caller);
        var recipient = directory.GetActive(target ?? caller);
        lock (gate)
        {
            Check(cancellationToken);
            var grant = rights(actor, name);
            if (!grant.Read || caller != recipient.ThreadId && !grant.ManagePermissions ||
                enabled && !rights(recipient, name).Read) throw new UnauthorizedAccessException();
            RequireTarget(name, thread);
            Subscribers(name, thread)[recipient.ThreadId] = enabled;
        }
    }

    /// <summary>Commit once per caller and host dispatch ID. Replies must name a root post.
    /// Local limits are 65,536 posts and 64 MiB of retained request data per board.</summary>
    public Task<CodexBoardPost> PostAsync(Guid caller, string dispatchId, string name, string text,
        Guid? thread = null, bool createChannel = false, IReadOnlyList<string>? notify = null,
        CancellationToken cancellationToken = default)
        => WriteAsync(caller, dispatchId, name, text, thread, createChannel, notify, false, cancellationToken);

    /// <summary>Record a post without notifying subscribers or subscribing the writer.</summary>
    public Task<CodexBoardPost> AppendAsync(Guid caller, string dispatchId, string name, string text,
        Guid? thread = null, bool createChannel = false, CancellationToken cancellationToken = default)
        => WriteAsync(caller, dispatchId, name, text, thread, createChannel, null, true, cancellationToken);

    private async Task<CodexBoardPost> WriteAsync(Guid caller, string dispatchId, string name, string text,
        Guid? thread, bool createChannel, IReadOnlyList<string>? notify, bool silent, CancellationToken cancellationToken)
    {
        ValidateName(name);
        if (string.IsNullOrEmpty(text) || Encoding.UTF8.GetByteCount(text) > 65536 ||
            string.IsNullOrEmpty(dispatchId) || Encoding.UTF8.GetByteCount(dispatchId) > 512 ||
            notify?.Count > 256 || createChannel && thread.HasValue)
            throw new ArgumentException("Invalid board post.");
        var paths = notify?.ToArray() ?? [];
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        var actor = directory.GetActive(caller);
        lock (gate)
        {
            Check(cancellationToken);
            var grant = rights(actor, name);
            if (createChannel && !grant.CreateChannel || !(thread.HasValue ? grant.Reply : grant.Post))
                throw new UnauthorizedAccessException();
            if (requests.TryGetValue((caller, dispatchId), out var old))
            {
                if (old.Silent != silent || old.Metadata.ChannelName != name || old.Text != text || old.CreatedChannel != createChannel ||
                    old.Metadata.ThreadId != (thread ?? old.Metadata.MessageId) ||
                    thread.HasValue && thread == old.Metadata.MessageId || !old.Notify.SequenceEqual(paths))
                    throw new InvalidOperationException("Conflicting board dispatch.");
                return old.Metadata;
            }
            var recipients = new HashSet<Guid>();
            var bytes = Encoding.UTF8.GetByteCount(text) + Encoding.UTF8.GetByteCount(dispatchId) + Encoding.UTF8.GetByteCount(name);
            foreach (var path in paths)
            {
                recipients.Add(directory.Resolve(caller, CodexAgentPath.Parse(path)).ThreadId);
                bytes += Encoding.UTF8.GetByteCount(path);
            }
            if (posts.Count >= 65536 || bytes > 64 * 1024 * 1024 - retainedBytes)
                throw new InvalidOperationException("Board capacity exhausted.");
            if (!createChannel) RequireTarget(name, thread);
            if (!silent && subscriptions.TryGetValue((name, thread), out var subscribers))
                foreach (var (recipient, enabled) in subscribers)
                    if (enabled) recipients.Add(recipient);
            recipients.Remove(caller);
            var deliveries = new List<(Guid Recipient, Watch Watch)>();
            foreach (var recipient in recipients)
            {
                if (!watches.TryGetValue(recipient, out var watch)) continue;
                CodexNamedAgentIdentity identity;
                try { identity = directory.GetActive(recipient); }
                catch (KeyNotFoundException) { continue; }
                if (rights(identity, name).Read) deliveries.Add((recipient, watch));
            }
            var now = clock.GetUtcNow();
            var id = Guid.CreateVersion7(now);
            var metadata = new CodexBoardPost(id, thread ?? id, name, actor.Path, now);
            var entry = new Entry(metadata, text, paths, createChannel, silent, text.EnumerateRunes().Count());
            Check(cancellationToken);
            if (createChannel)
            {
                Create(name, null, new(actor.Path, now));
                if (!silent && grant.Read) Subscribers(name, null).TryAdd(caller, true);
            }
            posts.Add(id, entry);
            requests.Add((caller, dispatchId), entry);
            retainedBytes += bytes;
            if (!silent && grant.Read) Subscribers(name, metadata.ThreadId).TryAdd(caller, true);
            if (deliveries.Count != 0)
            {
                var preview = Slice(entry, 0, 150);
                foreach (var (recipient, watch) in deliveries)
                    watch.Queue.Writer.TryWrite(new(root, recipient, watch.TurnId, preview));
            }
            return metadata;
        }
    }

    private static CodexBoardContent Slice(Entry entry, int offset, int limit)
    {
        var result = new StringBuilder();
        var index = 0;
        foreach (var rune in entry.Text.EnumerateRunes())
        {
            if (index >= offset && index - offset >= limit) break;
            if (index++ >= offset) result.Append(rune.ToString());
        }
        return new(entry.Metadata, result.ToString(), entry.Characters, index);
    }

    /// <summary>Read a bounded slice of a post using scalar offsets.</summary>
    public async Task<CodexBoardContent> ReadPostAsync(Guid caller, Guid message, int offset, int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        var actor = directory.GetActive(caller);
        lock (gate)
        {
            Check(cancellationToken);
            if (!posts.TryGetValue(message, out var entry) || !rights(actor, entry.Metadata.ChannelName).Read)
                throw new UnauthorizedAccessException();
            return Slice(entry, offset, Math.Min(limit, 20000));
        }
    }

    /// <summary>Watch one active turn. Start enumeration before publishing. A full 64-preview queue
    /// drops the newest preview. The post remains readable. Cancel enumeration on stop or abort.</summary>
    public async IAsyncEnumerable<CodexBoardPreview> WatchAsync(Guid caller, string turnId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
        var tree = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        _ = tree.GetActive(caller);
        var watch = new Watch(turnId, Channel.CreateBounded<CodexBoardPreview>(64));
        lock (gate)
        {
            Check(cancellationToken);
            if (!watches.TryAdd(caller, watch)) throw new InvalidOperationException("Agent already watching.");
        }
        try
        {
            await foreach (var notice in watch.Queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                tree = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
                var actor = tree.GetActive(caller);
                lock (gate)
                {
                    if (disposed) yield break;
                    if (!rights(actor, notice.Content.Post.ChannelName).Read) continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                yield return notice;
            }
        }
        finally
        {
            lock (gate) watches.Remove(caller);
        }
    }

    /// <summary>End all watches and discard the ephemeral board.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var watch in watches.Values) watch.Queue.Writer.TryComplete();
            watches.Clear();
            subscriptions.Clear();
            requests.Clear();
            channels.Clear();
            origins.Clear();
            posts.Clear();
        }
    }
}
