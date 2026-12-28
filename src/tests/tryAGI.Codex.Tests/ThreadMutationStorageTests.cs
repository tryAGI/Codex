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

    internal sealed class Storage : ICodexThreadMutationStorage
    {
        private JsonElement? body;
        private int version;
        public int ReadCount { get; private set; }
        public int MutationReadCount { get; private set; }
        public int OrdinaryWriteCount { get; private set; }
        public int MutationWriteCount { get; private set; }
        public Func<CancellationToken, Task>? BeforeCommit { get; set; }
        public bool LoseReply { get; set; }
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
            return Task.FromResult<CodexThreadMutationSnapshot?>(new(observed.Clone(), async (document, token) =>
            {
                var pause = BeforeCommit;
                BeforeCommit = null;
                if (pause is not null) await pause(token);
                token.ThrowIfCancellationRequested();
                MutationWriteCount++;
                if (expectedVersion != version) return false;
                body = document.Clone();
                version++;
                if (LoseReply) { LoseReply = false; throw new IOException("Commit reply lost."); }
                return true;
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

    [Fact]
    public async Task SuspendedWriterCannotAdoptACompetitorsPhysicalVersion()
    {
        var storage = new Storage();
        var first = new CodexThreadStore(storage, "account");
        var second = new CodexThreadStore(storage, "account");
        var doc = await first.CreateAsync(Guid.NewGuid(), Json("{}"), Ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.BeforeCommit = token => release.Task.WaitAsync(token);
        var delayed = first.StartTurnAsync(doc.Id, doc.Revision, Guid.NewGuid(), "first", [], cancellationToken: Ct);
        Assert.False(delayed.IsCompleted);
        var winner = Guid.NewGuid();
        try { await second.StartTurnAsync(doc.Id, doc.Revision, winner, "second", [], cancellationToken: Ct); }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => delayed);
        Assert.Equal(winner, Assert.Single((await first.ReadAsync(doc.Id, Ct)).Turns).Id);
        Assert.Equal(2, storage.MutationReadCount);
        Assert.Equal(2, storage.MutationWriteCount);
        Assert.Equal(1, storage.OrdinaryWriteCount);
    }

    [Fact]
    public async Task CancellationAfterObservationDoesNotCommitOrRetry()
    {
        var storage = new Storage();
        var store = new CodexThreadStore(storage, "account");
        var doc = await store.CreateAsync(Guid.NewGuid(), Json("{}"), Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        storage.BeforeCommit = _ => cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.StartTurnAsync(doc.Id, doc.Revision, Guid.NewGuid(), "runner", [], cancellationToken: cancel.Token));
        Assert.Empty((await store.ReadAsync(doc.Id, Ct)).Turns);
        Assert.Equal(1, storage.MutationReadCount);
        Assert.Equal(0, storage.MutationWriteCount);
    }

    [Fact]
    public async Task ArtifactCommitReplyLossIsReconciledWithoutDuplicateOrFallback()
    {
        var storage = new Storage();
        var store = new CodexThreadStore(storage, "account");
        var doc = await store.CreateAsync(Guid.NewGuid(), Json("{}"), Ct);
        var turn = Guid.NewGuid();
        doc = await store.StartTurnAsync(doc.Id, doc.Revision, turn, "runner", [], cancellationToken: Ct);
        doc = (await store.AdmitAsync(doc.Id, doc.Revision, turn, "runner", "request", "inference", Json("{}"), Ct)).Thread;
        var item = Json("""{"type":"imageGeneration","id":"image","status":"completed","fileId":"fixture"}""");
        storage.LoseReply = true;
        await Assert.ThrowsAsync<IOException>(() => store.ObserveNativeBackingArtifactAsync(doc.Id, doc.Revision,
            turn, "runner", "request", CodexNativeArtifactStage.Completed, item, Ct));
        Assert.Equal(3, storage.MutationReadCount);
        Assert.Equal(3, storage.MutationWriteCount);
        var cold = new CodexThreadStore(storage, "account");
        var persisted = await cold.ReadAsync(doc.Id, Ct);
        Assert.Single(Assert.Single(persisted.Turns).NativeBackingArtifacts ?? []);
        var replay = await cold.ObserveNativeBackingArtifactAsync(doc.Id, persisted.Revision, turn, "runner",
            "request", CodexNativeArtifactStage.Completed, item, Ct);
        Assert.False(replay.Admitted);
        Assert.Equal(3, storage.MutationWriteCount);
        Assert.Equal(1, storage.OrdinaryWriteCount);
    }

    [Fact]
    public async Task DetachedReceiptCannotRefreshAnInvalidatedCapability()
    {
        var storage = new Storage();
        var store = new CodexThreadStore(storage, "account");
        var doc = await store.CreateAsync(Guid.NewGuid(), Json("{}"), Ct);
        var terminal = Json("""{"id":"compact-response","usage":{"input_tokens":15,"output_tokens":6}}""");
        var binding = new CodexStoredInferenceAccounting(doc.Id, Guid.NewGuid(), "account", new string('a', 64),
            "model", CodexRetainedJournalMetadata.ItemHash(terminal)) { RequestKind = "compaction" };
        var receipt = new CodexStoredDetachedCompactionReceipt("compact", new string('b', 64),
            "compact-response", doc.Revision, binding, terminal);
        storage.InvalidateNextSnapshot = true;
        await Assert.ThrowsAsync<CodexThreadConflictException>(() =>
            store.RecordDetachedCompactionAccountingAsync(doc.Id, receipt, Ct));
        Assert.Equal(1, storage.MutationReadCount);
        Assert.Equal(1, storage.MutationWriteCount);
        var committed = await store.RecordDetachedCompactionAccountingAsync(doc.Id, receipt, Ct);
        Assert.Equal(receipt.RequestId, Assert.Single(committed.DetachedCompactionReceipts ?? []).RequestId);
        Assert.Equal(2, storage.MutationReadCount);
        Assert.Equal(2, storage.MutationWriteCount);
        Assert.Equal(0, storage.ReadCount);
    }
}
