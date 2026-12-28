using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class AgentRestoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private sealed class Storage : ICodexAgentIdentityStorage
    {
        internal CodexAgentIdentitySnapshot Snapshot { get; set; } = new(
            new("account", Id(1), "revision", []), []);
        internal int Reads { get; private set; }

        private readonly Dictionary<Guid, JsonElement> documents = [];
        public Task<JsonElement?> ReadAsync(Guid threadId, CancellationToken cancellationToken)
            => Task.FromResult<JsonElement?>(documents.TryGetValue(threadId, out var value) ? value : null);

        public Task<bool> CompareExchangeAsync(Guid threadId, long? expectedRevision, JsonElement document,
            CancellationToken cancellationToken) => Task.FromResult(expectedRevision is null && documents.TryAdd(threadId, document.Clone()));

        public Task<CodexThreadSpawnGraph> ReadSpawnGraphAsync(string accountId, Guid rootThreadId,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Snapshot must contain graph and metadata together.");

        public Task<bool> CompareExchangeSpawnEdgeAsync(string accountId, Guid rootThreadId, string expectedGraphRevision,
            CodexThreadSpawnEdge edge, CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected write.");

        public Task<CodexAgentIdentitySnapshot> ReadAgentIdentitySnapshotAsync(string accountId, Guid rootThreadId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            return Task.FromResult(Snapshot);
        }
    }

    private static CodexThreadSpawnEdge Edge(int parent, int child, bool closed = false)
        => new(Id(parent), Id(child), closed ? CodexThreadSpawnEdgeStatus.Closed : CodexThreadSpawnEdgeStatus.Open);

    private static CodexNamedAgentIdentity Child(int parent, int child, string path, string? role = null)
        => new(Id(child), Id(parent), Id(1), path, role);

    [Fact]
    public async Task ColdLoadBindsEachActualParentAndCannotBroadenAuthority()
    {
        var storage = new Storage
        {
            Snapshot = new(new("account", Id(1), "v1", [Edge(2, 3), Edge(1, 4), Edge(1, 2)]),
                [Child(2, 3, "/root/p/c"), Child(1, 4, "/root/s"), Child(1, 2, "/root/p")])
        };
        var store = new CodexThreadStore(storage, "account");
        using var settings = JsonDocument.Parse("{}");
        foreach (var i in new[] { 1, 2, 3 }) await store.CreateAsync(Id(i), settings.RootElement, Ct);
        var order = new List<Guid>();
        var blocked = Id(2);
        var restored = await new CodexThreadStore(storage, "account").RestoreNamedAgentAsync(Id(1), Id(3),
            (parent, identity, thread, _) =>
            {
                Assert.Equal(identity.ParentThreadId, parent?.Thread.Id);
                order.Add(thread.Id);
                return Task.FromResult<Func<CodexToolCall, CancellationToken, Task<bool>>>(
                    (_, _) => Task.FromResult(thread.Id != blocked));
            }, Ct);
        Assert.Equal(new[] { Id(1), Id(2), Id(3) }, order);
        Assert.Equal(Id(3), restored.Thread.Id);
        var effects = 0;
        var execute = restored.BindExecutor((_, _) =>
        {
            effects++;
            return Task.FromResult(new CodexToolOutput("ok"));
        });
        var call = new CodexToolCall("id", "test", "{}", CodexToolCallKind.Function);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => execute(call, Ct));
        Assert.Equal(0, effects);
        blocked = Guid.Empty;
        Assert.Equal("ok", (await execute(call, Ct)).Text);
        storage.Snapshot = storage.Snapshot with { Graph = storage.Snapshot.Graph with { Revision = "v2" } };
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => execute(call, Ct));
        Assert.Equal(1, effects);
    }
}
