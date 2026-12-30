using System.Buffers.Binary;
using System.Buffers.Text;

namespace tryAGI.Codex;

/// <summary>A bounded board page. Cursors are offsets into the current visible results.</summary>
public sealed record CodexBoardPage<T>(IReadOnlyList<T> Results, string? NextCursor);

/// <summary>Channel creation details are absent on older snapshots.</summary>
public sealed record CodexBoardChannel(string Name, string? Description, string? CreatedBy,
    DateTimeOffset? CreatedAt, int MessageCount, Guid? LastMessageId);

/// <summary>Discussion activity with bounded previews.</summary>
public sealed record CodexBoardThread(CodexBoardContent RootPost, int ReplyCount,
    DateTimeOffset LastActivityAt, CodexBoardContent? LatestReply);

/// <summary>Root plus a page of replies, newest first.</summary>
public sealed record CodexBoardDiscussion(CodexBoardContent RootPost, CodexBoardPage<CodexBoardContent> Replies);

internal sealed record BoardOrigin(string Author, DateTimeOffset Time);

public sealed partial class CodexInMemoryAgentBoard
{
    private readonly Dictionary<string, BoardOrigin> origins = new(StringComparer.Ordinal);

    private static (T[] Items, string? Next) Page<T>(IEnumerable<T> source, string? cursor, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        limit = Math.Min(50, limit);
        uint offset = 0;
        if (cursor is not null)
        {
            if (cursor.Length != 6 || !Base64Url.IsValid(cursor)) throw new ArgumentException("Invalid cursor.", nameof(cursor));
            var bytes = new byte[4];
            if (!Base64Url.TryDecodeFromChars(cursor, bytes, out var written) || written != 4)
                throw new ArgumentException("Invalid cursor.", nameof(cursor));
            if (Base64Url.EncodeToString(bytes) != cursor)
                throw new ArgumentException("Invalid cursor.", nameof(cursor));
            offset = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        }
        var items = source.Skip((int)Math.Min(offset, (uint)int.MaxValue)).Take(limit + 1).ToArray();
        if (items.Length <= limit) return (items, null);
        Span<byte> next = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(next, checked(offset + (uint)limit));
        return (items[..limit], Base64Url.EncodeToString(next));
    }

    private async Task<T> QueryAsync<T>(Guid caller, Func<CodexNamedAgentIdentity, T> query, CancellationToken ct)
    {
        var actor = (await store.ReadAgentIdentitiesAsync(root, ct).ConfigureAwait(false)).GetActive(caller);
        lock (gate)
        {
            Check(ct);
            var result = query(actor);
            Check(ct);
            return result;
        }
    }

    private static long Micros(DateTimeOffset date) => date.UtcTicks / 10;

    /// <summary>Discover readable channels by activity, including empty channels.</summary>
    public Task<CodexBoardPage<CodexBoardChannel>> ListChannelsAsync(Guid caller, string? query = null,
        bool newestFirst = true, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default)
        => QueryAsync<CodexBoardPage<CodexBoardChannel>>(caller, actor =>
        {
            var index = posts.Values.ToLookup(p => p.Metadata.ChannelName, StringComparer.Ordinal);
            var sorted = channels.Where(c => c.Key.Contains(query ?? "", StringComparison.OrdinalIgnoreCase)
                    && rights(actor, c.Key).Read)
                .Select(c =>
                {
                    var origin = origins.GetValueOrDefault(c.Key);
                    var group = index[c.Key];
                    var last = group.LastOrDefault()?.Metadata;
                    return (Activity: Micros(last?.CreatedAt ?? origin?.Time ?? DateTimeOffset.MinValue),
                        Channel: new CodexBoardChannel(c.Key, c.Value, origin?.Author, origin?.Time,
                            group.Count(), last?.MessageId));
                }).OrderBy(c => c.Activity).ThenBy(c => c.Channel.Name, StringComparer.Ordinal);
            var page = Page(newestFirst ? sorted.Reverse() : sorted, cursor, limit);
            return new(page.Items.Select(c => c.Channel).ToArray(), page.Next);
        }, cancellationToken);

    private static int PreviewBudget(int requested, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requested);
        return Math.Min(requested, 20000 / Math.Max(count, 1));
    }

    private IEnumerable<(Entry Post, int Sequence)> OrderedPosts() =>
        posts.Values.Select((p, i) => (p, i));

    /// <summary>Read a discussion and newest replies under one shared preview budget.</summary>
    public Task<CodexBoardDiscussion> ReadThreadAsync(Guid caller, Guid thread, string? cursor = null,
        int limit = 50, int maxChars = 150, CancellationToken cancellationToken = default)
        => QueryAsync<CodexBoardDiscussion>(caller, actor =>
        {
            if (!posts.TryGetValue(thread, out var first) || !rights(actor, first.Metadata.ChannelName).Read)
                throw new UnauthorizedAccessException();
            RequireTarget(first.Metadata.ChannelName, thread);
            var replies = OrderedPosts().Where(p => p.Post.Metadata.ThreadId == thread && p.Post != first)
                .OrderByDescending(p => Micros(p.Post.Metadata.CreatedAt)).ThenByDescending(p => p.Sequence);
            var page = Page(replies, cursor, limit);
            var chars = PreviewBudget(maxChars, page.Items.Length + 1);
            return new(Slice(first, 0, chars), new(page.Items.Select(p => Slice(p.Post, 0, chars)).ToArray(), page.Next));
        }, cancellationToken);

    /// <summary>List roots by creation or activity. Equal timestamps use insertion order.</summary>
    public Task<CodexBoardPage<CodexBoardThread>> ListThreadsAsync(Guid caller, string name, bool byActivity = true,
        bool newestFirst = true, string? cursor = null, int limit = 50, int maxChars = 150,
        CancellationToken cancellationToken = default)
        => QueryAsync<CodexBoardPage<CodexBoardThread>>(caller, actor =>
        {
            if (!rights(actor, name).Read) throw new UnauthorizedAccessException();
            RequireTarget(name, null);
            var sorted = OrderedPosts().Where(p => p.Post.Metadata.ChannelName == name)
                .GroupBy(p => p.Post.Metadata.ThreadId).Select(g =>
                {
                    var first = g.First();
                    var last = g.Last();
                    return (Root: first.Post, first.Sequence, Count: g.Count() - 1, Last: last.Post,
                        Activity: last.Post.Metadata.CreatedAt > first.Post.Metadata.CreatedAt
                            ? last.Post.Metadata.CreatedAt : first.Post.Metadata.CreatedAt);
                }).OrderBy(t => Micros(byActivity ? t.Activity : t.Root.Metadata.CreatedAt)).ThenBy(t => t.Sequence);
            var page = Page(newestFirst ? sorted.Reverse() : sorted, cursor, limit);
            var chars = PreviewBudget(maxChars, 2 * Math.Max(page.Items.Length, 1));
            return new(page.Items.Select(t => new CodexBoardThread(Slice(t.Root, 0, chars), t.Count,
                t.Activity, t.Count == 0 ? null : Slice(t.Last, 0, chars))).ToArray(), page.Next);
        }, cancellationToken);

    /// <summary>Search readable posts by ordinal case-insensitive substring, exact channel and author.</summary>
    public Task<CodexBoardPage<CodexBoardContent>> SearchPostsAsync(Guid caller, string? query = null,
        string? name = null, string? author = null, Guid? after = null, string? cursor = null, int limit = 50,
        int maxChars = 150, CancellationToken cancellationToken = default)
        => QueryAsync<CodexBoardPage<CodexBoardContent>>(caller, actor =>
        {
            var visible = channels.Keys.Where(c => rights(actor, c).Read).ToHashSet(StringComparer.Ordinal);
            var ordered = OrderedPosts().Where(p => visible.Contains(p.Post.Metadata.ChannelName))
                .OrderByDescending(p => Micros(p.Post.Metadata.CreatedAt)).ThenByDescending(p => p.Sequence);
            if (after is { } id && (!posts.TryGetValue(id, out var anchor) || !visible.Contains(anchor.Metadata.ChannelName)))
                throw new UnauthorizedAccessException();
            var matches = ordered.TakeWhile(p => p.Post.Metadata.MessageId != after)
                .Where(p => (name is null || name == p.Post.Metadata.ChannelName)
                    && (author is null || author == p.Post.Metadata.Author)
                    && (query is null || p.Post.Text.Contains(query, StringComparison.OrdinalIgnoreCase)));
            var page = Page(matches, cursor, limit);
            var chars = PreviewBudget(maxChars, page.Items.Length);
            return new(page.Items.Select(p => Slice(p.Post, 0, chars)).ToArray(), page.Next);
        }, cancellationToken);
}

public sealed partial class CodexPersistentAgentBoard
{
    /// <summary>Discover readable channels by activity, including empty channels.</summary>
    public Task<CodexBoardPage<CodexBoardChannel>> ListChannelsAsync(string? query = null,
        bool newestFirst = true, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default)
        => RunAsync(board => board.ListChannelsAsync(caller, query, newestFirst, cursor, limit, cancellationToken),
            false, cancellationToken);

    /// <summary>Read a discussion and newest replies under one shared preview budget.</summary>
    public Task<CodexBoardDiscussion> ReadThreadAsync(Guid thread, string? cursor = null,
        int limit = 50, int maxChars = 150, CancellationToken cancellationToken = default)
        => RunAsync(board => board.ReadThreadAsync(caller, thread, cursor, limit, maxChars, cancellationToken),
            false, cancellationToken);

    /// <summary>List roots by creation or activity. Equal timestamps use insertion order.</summary>
    public Task<CodexBoardPage<CodexBoardThread>> ListThreadsAsync(string name, bool byActivity = true,
        bool newestFirst = true, string? cursor = null, int limit = 50, int maxChars = 150,
        CancellationToken cancellationToken = default)
        => RunAsync(board => board.ListThreadsAsync(caller, name, byActivity, newestFirst, cursor, limit, maxChars, cancellationToken),
            false, cancellationToken);

    /// <summary>Search readable posts by ordinal case-insensitive substring, exact channel and author.</summary>
    public Task<CodexBoardPage<CodexBoardContent>> SearchPostsAsync(string? query = null,
        string? name = null, string? author = null, Guid? after = null, string? cursor = null, int limit = 50,
        int maxChars = 150, CancellationToken cancellationToken = default)
        => RunAsync(board => board.SearchPostsAsync(caller, query, name, author, after, cursor, limit, maxChars, cancellationToken),
            false, cancellationToken);
}
