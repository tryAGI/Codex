using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class ThreadMutationStorageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static JsonElement Json(string value)
    {
        using var doc = JsonDocument.Parse(value);
        return doc.RootElement.Clone();
    }

    private sealed class Storage : ICodexThreadMutationStorage
    {
        private JsonElement? body;
        private int version;
        public int ReadCount { get; private set; }
        public int MutationReadCount { get; private set; }
        public int OrdinaryWriteCount { get; private set; }
        public int MutationWriteCount { get; private set; }
        public bool InvalidateNextSnapshot { get; set; }

        public Task<JsonElement?> ReadAsync(Guid id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ReadCount++;
            return Task.FromResult(body?.Clone());
        }

        public Task<bool> CompareExchangeAsync(Guid id, long? expectedRevision, JsonElement document, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            OrdinaryWriteCount++;
            if (expectedRevision is not null || body is not null)
                throw new InvalidOperationException("Existing durable writes must use the observed storage version.");
            body = document.Clone();
            version++;
            return Task.FromResult(true);
        }

        public Task<CodexThreadMutationSnapshot?> ReadForMutationAsync(Guid id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            MutationReadCount++;
            if (body is not { } observed) return Task.FromResult<CodexThreadMutationSnapshot?>(null);
            var expectedVersion = version;
            if (InvalidateNextSnapshot) { version++; InvalidateNextSnapshot = false; }
            return Task.FromResult<CodexThreadMutationSnapshot?>(new(observed.Clone(), (document, token) =>
            {
                token.ThrowIfCancellationRequested();
                MutationWriteCount++;
                if (expectedVersion != version) return Task.FromResult(false);
                body = document.Clone();
                version++;
                return Task.FromResult(true);
            }));
        }
    }

    [Fact]
    public async Task ExistingWritesUseExactSnapshotWhileReadsAndCreationKeepTheirContracts()
    {
        var storage = new Storage();
        var store = new CodexThreadStore(storage, "account");
        var threadId = Guid.NewGuid();
        var created = await store.CreateAsync(threadId, Json("{}"), Ct);
        var read = await store.ReadAsync(threadId, Ct);
        Assert.Equal(created.Revision, read.Revision);
        Assert.Equal(0, storage.MutationReadCount);
        var started = await store.StartTurnAsync(threadId, created.Revision, Guid.NewGuid(), "owner", [Json("""{"role":"user","content":"fixture"}""")], cancellationToken: Ct);
        Assert.Equal(2, started.Revision);
        Assert.Equal(1, storage.OrdinaryWriteCount);
        Assert.Equal(1, storage.MutationReadCount);
        Assert.Equal(1, storage.MutationWriteCount);
    }

    [Fact]
    public async Task SameRevisionReplacementDoesNotAuthorizeMutationOrFallback()
    {
        var storage = new Storage();
        var store = new CodexThreadStore(storage, "account");
        var threadId = Guid.NewGuid();
        var created = await store.CreateAsync(threadId, Json("{}"), Ct);
        storage.InvalidateNextSnapshot = true;
        await Assert.ThrowsAsync<CodexThreadConflictException>(() =>
            store.StartTurnAsync(threadId, created.Revision, Guid.NewGuid(), "owner", [Json("""{"role":"user","content":"fixture"}""")], cancellationToken: Ct));
        Assert.Equal(1, storage.OrdinaryWriteCount);
        Assert.Equal(1, storage.MutationReadCount);
        Assert.Equal(1, storage.MutationWriteCount);
        Assert.Equal(created.Revision, (await store.ReadAsync(threadId, Ct)).Revision);
    }
}
