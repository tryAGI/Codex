using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Host-owned durable key. Strict review persists across connection changes.</summary>
public sealed record CodexGuardianTurn(string AccountId, string ThreadId, string TurnId);

/// <summary>One immutable, host-identified event. Payloads are private and require protected storage.</summary>
public sealed record CodexGuardianNotice(Guid Id, string Method, JsonElement Payload, bool Confirmed)
{
    /// <inheritdoc/>
    public override string ToString() => Method;
}

/// <summary>Append-only turn history. Confirmation never removes a strict-review requirement.</summary>
public sealed record CodexGuardianTurnState(CodexGuardianTurn Turn, long Revision, IReadOnlyList<CodexGuardianNotice> Notices)
{
    /// <summary>Whether any strict-review event has been committed.</summary>
    public bool Strict => Notices.Any(x => x.Method == CodexGuardianTurnPolicy.StrictMethod);
}

/// <summary>Trusted, durable per-turn CAS. The host must compare the same revision at actual effect admission.</summary>
public interface ICodexGuardianTurnStorage
{
    /// <summary>Reads the exact partition or returns null for a new turn.</summary>
    ValueTask<CodexGuardianTurnState?> ReadAsync(CodexGuardianTurn turn, CancellationToken cancellationToken);
    /// <summary>Atomically replaces the previous revision. Zero denotes creation.</summary>
    ValueTask<bool> CompareExchangeAsync(CodexGuardianTurnState next, long previous, CancellationToken cancellationToken);
}

/// <summary>Authenticated Guardian notifications and one-shot exact-action dispatch for one turn.
/// Only trusted host events may be submitted. Notification delivery is independent of policy activation.</summary>
public sealed class CodexGuardianTurnPolicy
{
    internal const string StrictMethod = "autoApprovalReview/strictReviewRequired";
    private const string WarningMethod = "guardianWarning";
    private readonly CodexGuardianTurn key;
    private readonly ICodexGuardianTurnStorage storage;
    private readonly CodexApprovalStore approvals;
    private readonly string connection;
    private readonly Func<CodexGuardianTurn, CancellationToken, ValueTask> authorize;
    private readonly Func<CodexGuardianNotice, CancellationToken, ValueTask> publish;

    /// <summary>Binds a trusted host, connection and approval partition to the turn.</summary>
    public CodexGuardianTurnPolicy(CodexGuardianTurn turn, string connectionId,
        ICodexGuardianTurnStorage storage, CodexApprovalStore approvals,
        Func<CodexGuardianTurn, CancellationToken, ValueTask> authorize,
        Func<CodexGuardianNotice, CancellationToken, ValueTask> publish)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentException.ThrowIfNullOrWhiteSpace(turn.ThreadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(turn.TurnId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        this.approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        if (turn.AccountId != approvals.AccountId) throw new UnauthorizedAccessException();
        key = turn;
        connection = connectionId;
        this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
        this.authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        this.publish = publish ?? throw new ArgumentNullException(nameof(publish));
    }

    /// <summary>Commits the strict requirement before publishing its notification.</summary>
    public Task<CodexGuardianNotice> RequireStrictAsync(Guid id, CodexAppServerStrictReviewRequiredNotification notification,
        CancellationToken cancellationToken = default) =>
        AppendAsync(new(id, StrictMethod, JsonSerializer.SerializeToElement(notification,
            CodexAppServerContractsJson.Default.CodexAppServerStrictReviewRequiredNotification), false), cancellationToken);

    /// <summary>Commits one warning. Its stable identity comes from the host, never the message text.</summary>
    public Task<CodexGuardianNotice> WarnAsync(Guid id, CodexAppServerGuardianWarningNotification warning,
        CancellationToken cancellationToken = default) =>
        AppendAsync(new(id, WarningMethod, JsonSerializer.SerializeToElement(warning,
            CodexAppServerContractsJson.Default.CodexAppServerGuardianWarningNotification), false), cancellationToken);

    private void Validate(CodexGuardianNotice notice)
    {
        var body = notice.Payload;
        if (notice.Id == Guid.Empty || body.ValueKind != JsonValueKind.Object ||
            body.GetRawText().Length > 65536 || !body.TryGetProperty("threadId", out var thread) ||
            thread.ValueKind != JsonValueKind.String || thread.GetString() != key.ThreadId) throw new InvalidDataException("Invalid Guardian event.");
        CodexCommandExecution.EnsureUniqueFields(body);
        if (notice.Method == StrictMethod)
        {
            if (!body.TryGetProperty("turnId", out var turn) || turn.ValueKind != JsonValueKind.String || turn.GetString() != key.TurnId ||
                !body.TryGetProperty("startedAtMs", out var time) || time.ValueKind != JsonValueKind.Number || !time.TryGetInt64(out var ms) || ms < 0)
                throw new InvalidDataException("Invalid strict-review event.");
        }
        else if (notice.Method != WarningMethod || !body.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(message.GetString())) throw new InvalidDataException("Invalid Guardian warning.");
    }

    /// <summary>Reads a validated immutable snapshot, including attempted but unconfirmed publications.</summary>
    public async ValueTask<CodexGuardianTurnState> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await authorize(key, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var state = await storage.ReadAsync(key, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (state is null) return new(key, 0, []);
        if (state.Turn != key || state.Notices is not { Count: > 0 } || state.Notices.Any(n => n is null) ||
            state.Revision != state.Notices.Count + (long)state.Notices.Count(n => n.Confirmed) ||
            state.Notices.Select(n => n.Id).Distinct().Count() != state.Notices.Count)
            throw new InvalidDataException("Invalid Guardian turn revision.");
        var items = state.Notices.Select(n =>
        {
            Validate(n);
            return n with { Payload = n.Payload.Clone() };
        }).ToArray();
        return state with { Notices = Array.AsReadOnly(items) };
    }

    private async Task<CodexGuardianNotice> AppendAsync(CodexGuardianNotice notice, CancellationToken ct)
    {
        Validate(notice);
        for (var retry = 0; retry < 8; retry++)
        {
            var state = await ReadAsync(ct).ConfigureAwait(false);
            var prior = state.Notices.SingleOrDefault(n => n.Id == notice.Id);
            if (prior is not null)
            {
                Match(prior, notice);
                return prior;
            }
            var next = new CodexGuardianTurnState(key, checked(state.Revision + 1),
                Array.AsReadOnly(state.Notices.Append(notice).ToArray()));
            ct.ThrowIfCancellationRequested();
            if (!await storage.CompareExchangeAsync(next, state.Revision, ct).ConfigureAwait(false)) continue;
            ct.ThrowIfCancellationRequested();
            // The durable write can outlive the original connection's authority.
            // Leave a pending receipt if delivery is no longer authorized.
            await authorize(key, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await publish(notice, ct).ConfigureAwait(false);
            return await ConfirmAsync(notice, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("Concurrent Guardian turn updates.");
    }

    /// <summary>Checks independent evidence of delivery without retrying an uncertain publication.</summary>
    public async Task<CodexGuardianNotice> ReconcileAsync(Guid id,
        Func<CodexGuardianNotice, CancellationToken, ValueTask<bool>> verify, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verify);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var notice = state.Notices.Single(n => n.Id == id);
        if (notice.Confirmed) return notice;
        var delivered = await verify(notice, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!delivered) return notice;
        return await ConfirmAsync(notice, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CodexGuardianNotice> ConfirmAsync(CodexGuardianNotice notice, CancellationToken ct)
    {
        for (var retry = 0; retry < 8; retry++)
        {
            var state = await ReadAsync(ct).ConfigureAwait(false);
            var records = state.Notices.ToArray();
            var index = Array.FindIndex(records, n => n.Id == notice.Id);
            if (index < 0) throw new InvalidDataException("Guardian event disappeared.");
            Match(records[index], notice);
            if (records[index].Confirmed) return records[index];
            records[index] = notice with { Confirmed = true };
            var next = new CodexGuardianTurnState(key, checked(state.Revision + 1), Array.AsReadOnly(records));
            ct.ThrowIfCancellationRequested();
            if (!await storage.CompareExchangeAsync(next, state.Revision, ct).ConfigureAwait(false)) continue;
            ct.ThrowIfCancellationRequested();
            return records[index];
        }
        throw new InvalidOperationException("Concurrent Guardian confirmations.");
    }

    private static void Match(CodexGuardianNotice a, CodexGuardianNotice b)
    {
        if (a.Method != b.Method || a.Payload.GetRawText() != b.Payload.GetRawText())
            throw new InvalidOperationException("Guardian event identity conflict.");
    }

    /// <summary>Checks host policy before and after one-shot approval consumption. Strict mode requires a
    /// completed, exact trusted review. The effect adapter must atomically check revision and expiry at dispatch.</summary>
    public async Task<TResult> DispatchAsync<TResult>(Guid approvalId, CodexApprovalAction action,
        CodexGuardianReviewJournal journal, string? reviewId,
        Func<CodexApprovalAction, CancellationToken, ValueTask> authorizeDispatch,
        Func<CodexGuardianTurnState, CodexApprovalRecord, CancellationToken, Task<TResult>> dispatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(authorizeDispatch);
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentNullException.ThrowIfNull(action);
        if (action.ConnectionId != connection || action.ThreadId != key.ThreadId || action.TurnId != key.TurnId)
            throw new UnauthorizedAccessException();
        var initial = await ReadAsync(cancellationToken).ConfigureAwait(false);
        async ValueTask Check(CodexApprovalAction exact, CancellationToken ct)
        {
            await authorizeDispatch(exact, ct).ConfigureAwait(false);
            if (initial.Strict || reviewId is not null)
            {
                var review = await journal.ReadAsync(reviewId ?? throw new UnauthorizedAccessException(), ct).ConfigureAwait(false);
                if (review is not { Status: "approved", Completed: not null } ||
                    review.Scope.AccountId != key.AccountId || review.Scope.ConnectionId != connection ||
                    review.Scope.ThreadId != key.ThreadId || review.Scope.TurnId != key.TurnId ||
                    review.Scope.Action != exact) throw new UnauthorizedAccessException();
            }
            if ((await ReadAsync(ct).ConfigureAwait(false)).Revision != initial.Revision)
                throw new UnauthorizedAccessException("Guardian policy changed.");
        }
        return await new CodexApprovalDispatcher(approvals, Check).DispatchAsync(approvalId, action,
            (record, ct) => dispatch(initial, record, ct), cancellationToken).ConfigureAwait(false);
    }
}
