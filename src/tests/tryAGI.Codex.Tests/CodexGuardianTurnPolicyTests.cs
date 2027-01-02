namespace tryAGI.Codex.Tests;

public sealed partial class CodexGuardianReviewJournalTests
{
    private sealed class TurnStorage : ICodexGuardianTurnStorage
    {
        internal CodexGuardianTurnState? State { get; private set; }
        public ValueTask<CodexGuardianTurnState?> ReadAsync(CodexGuardianTurn turn, CancellationToken cancellationToken) =>
            ValueTask.FromResult(State);
        public ValueTask<bool> CompareExchangeAsync(CodexGuardianTurnState next, long previous,
            CancellationToken cancellationToken)
        {
            if ((State?.Revision ?? 0) != previous) return ValueTask.FromResult(false);
            State = next;
            return ValueTask.FromResult(true);
        }
    }

    private static CodexGuardianTurnPolicy Policy(Fixture f, ICodexGuardianTurnStorage storage,
        Func<CodexGuardianNotice, CancellationToken, ValueTask>? notify = null) =>
        new(new("account", f.Thread.ToString(), "turn"), "connection", storage, f.Approvals,
            (_, _) => ValueTask.CompletedTask, notify ?? ((_, _) => ValueTask.CompletedTask));

    private static CodexAppServerStrictReviewRequiredNotification Strict(Fixture f) =>
        new() { ThreadId = f.Thread.ToString(), TurnId = "turn", StartedAtMs = 100 };

    [Fact]
    public async Task LostStrictPublicationStillFencesDispatchAndDoesNotRepeat()
    {
        var f = new Fixture();
        var storage = new TurnStorage();
        var id = Guid.NewGuid();
        var delivery = 0;
        var policy = Policy(f, storage, (_, _) => { delivery++; throw new IOException(); });
        await Assert.ThrowsAsync<IOException>(() => policy.RequireStrictAsync(id, Strict(f), Ct));
        Assert.False((await policy.RequireStrictAsync(id, Strict(f), Ct)).Confirmed);
        Assert.Equal(1, delivery);
        var reopened = Policy(f, storage);
        Assert.True((await reopened.ReadAsync(Ct)).Strict);
        Assert.False((await reopened.ReconcileAsync(id, (_, _) => ValueTask.FromResult(false), Ct)).Confirmed);
        Assert.True((await reopened.ReconcileAsync(id, (n, _) =>
            ValueTask.FromResult(n.Id == id && n.Method == "autoApprovalReview/strictReviewRequired"), Ct)).Confirmed);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.RequireStrictAsync(id, Strict(f) with { StartedAtMs = 101 }, Ct));
        Assert.Equal(2, (await reopened.ReadAsync(Ct)).Revision);
    }

    [Fact]
    public async Task WarningsRetainIdentityAndNeverGrantStrictApproval()
    {
        var f = new Fixture();
        var storage = new TurnStorage();
        var policy = Policy(f, storage);
        var warning = new CodexAppServerGuardianWarningNotification { ThreadId = f.Thread.ToString(), Message = "private" };
        var first = await policy.WarnAsync(Guid.NewGuid(), warning, Ct);
        Assert.True(first.Confirmed);
        Assert.DoesNotContain("private", first.ToString());
        await policy.WarnAsync(Guid.NewGuid(), warning, Ct);
        var state = await policy.ReadAsync(Ct);
        Assert.False(state.Strict);
        Assert.Equal(2, state.Notices.Count);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            policy.WarnAsync(Guid.NewGuid(), warning with { ThreadId = "other" }, Ct));
    }

    [Fact]
    public async Task StrictDispatchRequiresBothExactReviewAndSeparateOneTimeApproval()
    {
        var f = new Fixture();
        var storage = new TurnStorage();
        var policy = Policy(f, storage);
        await policy.RequireStrictAsync(Guid.NewGuid(), Strict(f), Ct);
        var id = Guid.NewGuid();
        var executions = 0;
        Task<int> Run(string? review) => policy.DispatchAsync(id, f.Action, f.Journal, review,
            (_, _) => ValueTask.CompletedTask, (state, record, _) =>
            {
                Assert.Equal(storage.State?.Revision, state.Revision);
                Assert.Equal(CodexApprovalState.Consumed, record.State);
                return Task.FromResult(++executions);
            }, Ct);
        await f.Journal.StartAsync(f.Payload("inProgress"), f.Action, Ct);
        await f.Journal.CompleteAsync(f.Payload("approved"), f.Action, cancellationToken: Ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run("review"));
        var pending = await f.Approvals.RequestAsync(id, f.Action, DateTimeOffset.UtcNow.AddMinutes(2), Ct);
        await f.Approvals.DecideAsync(id, f.Action, pending.Revision, true, "reviewer", Ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run(null));
        Assert.Equal(1, await Run("review"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run("review"));
        Assert.Equal(1, executions);
    }

    [Fact]
    public async Task NewStrictRequirementAfterConsumptionBurnsGrantWithoutDispatch()
    {
        var f = new Fixture();
        var policy = Policy(f, new TurnStorage());
        var id = Guid.NewGuid();
        var pending = await f.Approvals.RequestAsync(id, f.Action, DateTimeOffset.UtcNow.AddMinutes(2), Ct);
        await f.Approvals.DecideAsync(id, f.Action, pending.Revision, true, "reviewer", Ct);
        var checks = 0;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            policy.DispatchAsync<int>(id, f.Action, f.Journal, null, async (_, token) =>
            {
                if (++checks == 2) await policy.RequireStrictAsync(Guid.NewGuid(), Strict(f), token);
            }, (_, _, _) => throw new InvalidOperationException(), Ct));
        Assert.Equal(CodexApprovalState.Consumed, (await f.Approvals.ReadAsync(id, Ct))?.State);
    }

    [Fact]
    public async Task RevokedPublicationLeavesStrictRequirementAndCancellationDoesNotConfirm()
    {
        var f = new Fixture();
        var storage = new TurnStorage();
        var id = Guid.NewGuid();
        var published = 0;
        var policy = new CodexGuardianTurnPolicy(new("account", f.Thread.ToString(), "turn"), "connection",
            storage, f.Approvals, (_, _) => storage.State is null ? ValueTask.CompletedTask :
                throw new UnauthorizedAccessException(), (_, _) => { published++; return ValueTask.CompletedTask; });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => policy.RequireStrictAsync(id, Strict(f), Ct));
        Assert.Equal(0, published);
        var reopened = Policy(f, storage);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reopened.ReconcileAsync(id, (_, _) =>
        {
            cancel.Cancel();
            return ValueTask.FromResult(false);
        }, cancel.Token));
        var state = await reopened.ReadAsync(Ct);
        Assert.True(state.Strict);
        Assert.False(Assert.Single(state.Notices).Confirmed);
    }

    [Fact]
    public async Task SqliteGuardianRecoversStrictAndWarningWithoutReplayingUncertainDelivery()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Requires the macOS SQLite adapter.");
        var directory = CodexFileSystem.Canonical(Directory.CreateTempSubdirectory("guardian-turn-").FullName);
        try
        {
            var path = Path.Combine(directory, "guardian.sqlite");
            var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var f = new Fixture();
            var strictId = Guid.NewGuid();
            var warningId = Guid.NewGuid();
            var warning = new CodexAppServerGuardianWarningNotification { ThreadId = f.Thread.ToString(), Message = "notice" };
            await using (var db = await CodexMacOsSqliteGuardianStorage.OpenAsync(path, "account", key, true, Ct))
            {
                var policy = Policy(f, db, (_, _) => throw new IOException());
                await Assert.ThrowsAsync<IOException>(() => policy.RequireStrictAsync(strictId, Strict(f), Ct));
                await Assert.ThrowsAsync<IOException>(() => policy.WarnAsync(warningId, warning, Ct));
            }
            await using (var db = await CodexMacOsSqliteGuardianStorage.OpenAsync(path, "account", key, false, Ct))
            {
                var policy = Policy(f, db, (_, _) => throw new InvalidOperationException("Duplicate publication."));
                Assert.True((await policy.ReadAsync(Ct)).Strict);
                Assert.False((await policy.RequireStrictAsync(strictId, Strict(f), Ct)).Confirmed);
                Assert.False((await policy.WarnAsync(warningId, warning, Ct)).Confirmed);
                foreach (var id in new[] { strictId, warningId })
                    Assert.True((await policy.ReconcileAsync(id, (notice, _) =>
                        ValueTask.FromResult(notice.Id == id), Ct)).Confirmed);
            }
            await using var final = await CodexMacOsSqliteGuardianStorage.OpenAsync(path, "account", key, false, Ct);
            var restored = await Policy(f, final).ReadAsync(Ct);
            Assert.True(restored.Strict);
            Assert.Equal(4, restored.Revision);
            Assert.All(restored.Notices, n => Assert.True(n.Confirmed));
            Assert.Empty(f.ApprovalStorage.Records);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
