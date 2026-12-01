using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class RuntimeObservationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private sealed class Storage : ICodexThreadStorage
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, JsonElement> rows = [];
        public Task<JsonElement?> ReadAsync(Guid id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate) return Task.FromResult(rows.TryGetValue(id, out var row) ? (JsonElement?)row.Clone() : null);
        }

        public Task<bool> CompareExchangeAsync(Guid id, long? revision, JsonElement body, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                long? before = rows.TryGetValue(id, out var row) ? row.GetProperty("revision").GetInt64() : null;
                if (before != revision) return Task.FromResult(false);
                rows[id] = body.Clone();
                return Task.FromResult(true);
            }
        }
    }

    private static List<CodexRuntimeObservation> Drain(CodexRuntimeObservationSubscription subscription)
    {
        var items = new List<CodexRuntimeObservation>();
        while (subscription.Reader.TryRead(out var item)) items.Add(item);
        return items;
    }

    [Fact]
    public async Task CommittedTurnAndDispatchReceiptsAreTypedPrivateAndNotReplayed()
    {
        var store = new CodexThreadStore(new Storage(), "account");
        var id = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        using var subscription = store.SubscribeRuntimeObservations(id);
        using var other = store.SubscribeRuntimeObservations(Guid.NewGuid());
        var thread = await store.CreateAsync(id, Json("{}"), Ct);
        thread = await store.StartTurnAsync(id, thread.Revision, turnId, "owner", [], cancellationToken: Ct);
        var input = Json("{\"secret\":\"private-tool-argument\"}");
        var admission = await store.AdmitAsync(id, thread.Revision, turnId, "owner", "call", "tool", input, Ct);
        thread = admission.Thread;
        var retry = await store.AdmitAsync(id, thread.Revision, turnId, "owner", "call", "tool", input, Ct);
        Assert.False(retry.Admitted);
        thread = await store.SettleAsync(id, thread.Revision, turnId, "owner", "call", "failed", cancellationToken: Ct);
        thread = await store.CompleteAsync(id, thread.Revision, turnId, "owner", "failed", [], Ct);
        await store.ReadAsync(id, Ct);
        var items = Drain(subscription);
        Assert.Equal(new[] { "registered", "inProgress", "dispatching", "failed", "failed" }, items.Select(item => item.State).ToArray());
        Assert.Equal(new[] { 1L, 2L, 3L, 4L, 5L }, items.Select(item => item.Sequence).ToArray());
        Assert.Equal(items.Count, items.Select(item => item.EventId).Distinct().Count());
        Assert.Equal(CodexRuntimeObservationKind.DispatchStateChanged, items[2].Kind);
        Assert.Equal("call", items[2].DispatchId);
        Assert.Equal(turnId, items[2].TurnId);
        Assert.All(items, item => Assert.True(item.IsDurable));
        Assert.Empty(Drain(other));
        Assert.DoesNotContain("private-tool-argument", string.Join(";", items));
        using var late = store.SubscribeRuntimeObservations(id);
        await store.ReadAsync(id, Ct);
        Assert.Empty(Drain(late));
    }

    [Fact]
    public async Task SlowReaderHasExplicitGapWithoutBlockingAndCanUnsubscribe()
    {
        var store = new CodexThreadStore(new Storage(), "account");
        var id = Guid.NewGuid();
        using var slow = store.SubscribeRuntimeObservations(id, 1);
        using var fast = store.SubscribeRuntimeObservations(id, 8);
        var thread = await store.CreateAsync(id, Json("{}"), Ct);
        var turn = Guid.NewGuid();
        thread = await store.StartTurnAsync(id, thread.Revision, turn, "owner", [], cancellationToken: Ct);
        Assert.Equal(1L, slow.DroppedCount);
        Assert.Equal(2L, slow.LastSequence);
        Assert.Equal(1L, Assert.Single(Drain(slow)).Sequence);
        thread = await store.CompleteAsync(id, thread.Revision, turn, "owner", "interrupted", [], Ct);
        Assert.Equal(3L, Assert.Single(Drain(slow)).Sequence);
        Assert.Equal(3, Drain(fast).Count);
        slow.Dispose();
        await slow.Reader.Completion.WaitAsync(Ct);
        thread = await store.ArchiveAsync(id, thread.Revision, Ct);
        Assert.Equal(3L, slow.LastSequence);
        Assert.Equal("archived", Assert.Single(Drain(fast)).State);
    }

    [Fact]
    public async Task FailedCompareExchangeDoesNotEmitAndEphemeralIsExplicit()
    {
        var storage = new Storage();
        var store = new CodexThreadStore(storage, "account");
        using var subscription = store.SubscribeRuntimeObservations();
        var id = Guid.NewGuid();
        await store.CreateAsync(id, Json("{}"), Ct);
        await Assert.ThrowsAsync<CodexThreadConflictException>(() => store.CreateAsync(id, Json("{}"), Ct));
        await store.CreateAsync(Guid.NewGuid(), Json("{\"ephemeral\":true}"), Ct);
        var items = Drain(subscription);
        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsDurable);
        Assert.False(items[1].IsDurable);
    }

    [Fact]
    public async Task RealtimeStateChangesAreJournalReceiptsNotTransportAcknowledgements()
    {
        var store = new CodexThreadStore(new Storage(), "account");
        var id = Guid.NewGuid();
        var thread = await store.CreateAsync(id, Json("{}"), Ct);
        using var subscription = store.SubscribeRuntimeObservations(id);
        thread = await store.CreateRealtimeSessionAsync(id, thread.Revision, "session", "call", "v3", "owner", Ct);
        var attachment = Guid.NewGuid();
        thread = await store.AttachRealtimeSessionAsync(id, thread.Revision, "session", "owner", attachment, Ct);
        thread = await store.DetachRealtimeSessionAsync(id, thread.Revision, "session", "owner", attachment, Ct);
        var items = Drain(subscription);
        Assert.Equal(new[] { "detached", "attached", "detached" }, items.Select(item => item.State).ToArray());
        Assert.All(items, item => Assert.Equal("session", item.SessionId));
        Assert.DoesNotContain(attachment.ToString(), string.Join(";", items));
    }
}
