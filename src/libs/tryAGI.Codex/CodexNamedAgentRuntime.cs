using System.Runtime.CompilerServices;

namespace tryAGI.Codex;

/// <summary>One trusted host's local named-agent execution registry for an account and root.
/// Runs only the existing CodexThreadAgent. Idle agents have no resident runner to evict.
/// Local capacity and status subscriptions are in-process; durable storage arbitrates each
/// recipient across hosts. Share one instance per root within a host. This is not an external
/// scheduler, distributed worker lease manager, or automatic permission grant.</summary>
public sealed class CodexNamedAgentRuntime
{
    private readonly CodexThreadStore store;
    private readonly ICodexNamedAgentLifecycleStorage storage;
    private readonly Guid root;
    private readonly int maximumConcurrentExecutions;
    /// <summary>Optional cross-host commit feed. Without a feed, nonlocal observations are snapshots.</summary>
    public ICodexAgentRevisionSource? RemoteRevisions { get; init; }

    private readonly object gate = new();
    private readonly Dictionary<Guid, Invocation> running = [];
    private readonly HashSet<Guid> closing = [];

    /// <summary>Bind an existing thread store and one named graph root.</summary>
    public CodexNamedAgentRuntime(CodexThreadStore store, Guid rootThreadId, int maximumConcurrentExecutions)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (rootThreadId == Guid.Empty) throw new ArgumentException("Agent tree root is required.", nameof(rootThreadId));
        if (maximumConcurrentExecutions is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrentExecutions));
        this.store = store;
        storage = store.RequireNamedAgentLifecycleStorage();
        root = rootThreadId;
        this.maximumConcurrentExecutions = maximumConcurrentExecutions;
    }

    internal CodexThreadStore Store => store;
    internal Guid Root => root;
    internal IReadOnlyDictionary<Guid, CodexNamedAgentExecutionSnapshot> LocalInvocations()
    {
        lock (gate) return running.ToDictionary(entry => entry.Key, entry => entry.Value.Current);
    }

    /// <summary>Number of locally reserved or running invocations. A reservation is held until
    /// its existing native runner and terminal observation have both settled.</summary>
    public int ActiveExecutions { get { lock (gate) return running.Count; } }

    /// <summary>Run one host-authorized idle follow-up through the native runner. The caller retains
    /// the exact claim/turn IDs. Capacity rejection has no durable effect. Queue-only mail is
    /// not a wake. A definitely acquired grant is reconciled when its own invocation returns;
    /// uncertain grant acquisition is surfaced for explicit reconciliation. This method never
    /// retries a model call or automatically assumes owner loss.</summary>
    public async Task<CodexThreadAgentResult?> RunWakeAsync(CodexNamedAgentWakeRequest request,
        CodexThreadAgent agent, Func<CodexToolCall, CancellationToken, Task<CodexToolOutput>> execute,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(execute);
        ArgumentNullException.ThrowIfNull(request.Options);
        if (request.ThreadId == Guid.Empty || request.ThreadId == root || request.ClaimId == Guid.Empty ||
            request.TurnId == Guid.Empty || string.IsNullOrWhiteSpace(request.OwnerId) ||
            request.OwnerId.Length > 512 || request.OwnerId.Any(char.IsControl) ||
            request.ExpectedMailboxRevision < 0 || request.ExpectedThreadRevision < 1 ||
            request.MaximumRequests is < 1 or > 32 || !agent.IsBoundTo(store))
            throw new ArgumentException("Invalid named-agent wake invocation.", nameof(request));
        cancellationToken.ThrowIfCancellationRequested();

        var invocation = new Invocation(request);
        lock (gate)
        {
            if (running.Count >= maximumConcurrentExecutions || running.ContainsKey(request.ThreadId) ||
                closing.Contains(request.ThreadId))
            {
                invocation.Control.Dispose();
                throw new InvalidOperationException("Local named-agent execution capacity is unavailable.");
            }
            running.Add(request.ThreadId, invocation);
        }

        var attempted = false;
        var grantConfirmed = false;
        var final = invocation.Current with { Status = CodexNamedAgentExecutionStatus.Unconfirmed, IsLocal = false };
        try
        {
            // Use the existing graceful interruption control. Its token is cancelled only
            // after already admitted tool callbacks finish, so a wait/interrupt does not
            // tear down an in-flight side effect prematurely.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, invocation.Control.Token);
            var ct = linked.Token;
            var mailbox = await store.ReadAgentMailboxAsync(root, request.ThreadId, ct).ConfigureAwait(false);
            if (mailbox.Revision != request.ExpectedMailboxRevision) throw new CodexThreadConflictException();
            if (mailbox.Claim is not null) throw new InvalidOperationException("An unsettled wake claim already exists.");
            if (!mailbox.HasWakeRequest)
            {
                final = final with { Status = CodexNamedAgentExecutionStatus.NotAdmitted };
                return null;
            }
            ct.ThrowIfCancellationRequested();
            attempted = true;
            var granted = storage is ICodexAgentCapacityStorage shared
                ? await shared.TryReserveWakeAsync(root, request.ThreadId, request.ClaimId, request.TurnId,
                    request.OwnerId, maximumConcurrentExecutions, ct).ConfigureAwait(false)
                : await storage.AuthorizeWakeAsync(root, request.ThreadId, request.ClaimId, request.TurnId,
                    request.OwnerId, ct).ConfigureAwait(false);
            if (!granted)
                throw new CodexThreadConflictException();
            grantConfirmed = true;

            var result = await store.RunControlledAgentMailboxWakeAsync(agent, root, request.ThreadId,
                request.ExpectedMailboxRevision, request.ExpectedThreadRevision, request.ClaimId, request.TurnId,
                request.OwnerId, request.Options, execute, request.MaximumRequests, invocation.Control,
                admitted => invocation.Publish(FromDocument(admitted, request.TurnId, true)), ct).ConfigureAwait(false);
            if (result is not null)
                final = FromDocument(result.Thread, request.TurnId, false);
            return result;
        }
        finally
        {
            // The runner returned or threw. The journal, not the exception type, determines
            // terminal status. No automatic model replay or owner-loss recovery is performed.
            if (final.Status == CodexNamedAgentExecutionStatus.Unconfirmed)
            {
                try
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    // Only a definitely acquired grant owned by this now-returned invocation
                    // can be reconciled automatically. An uncertain grant is left untouched.
                    var grant = grantConfirmed
                        ? await ReconcileStoppedWakeCoreAsync(request, deadline.Token).ConfigureAwait(false)
                        : null;
                    var observed = await ReadRecordedAsync(request.ThreadId, request.TurnId, deadline.Token).ConfigureAwait(false);
                    final = observed.Status is CodexNamedAgentExecutionStatus.Running ||
                            attempted && grant != CodexAgentWakeGrantState.Fenced &&
                            observed.Status == CodexNamedAgentExecutionStatus.NotAdmitted
                        ? final with { ThreadRevision = observed.ThreadRevision }
                        : observed;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // Keep unconfirmed evidence; never replace an original runner exception.
                }
            }
            lock (gate)
            {
                invocation.Publish(final);
                running.Remove(request.ThreadId);
            }
            invocation.Control.Dispose();
        }
    }

    /// <summary>Reserve the ordered mail prefix through the first follow-up for an existing local
    /// turn. Never starts an idle runner. A reservation is not admission. After any uncertain
    /// outcome inspect the original mailbox claim and receipts before taking further action.</summary>
    public async Task<CodexAgentMailbox> SteerMailboxAsync(Guid threadId, Guid turnId, Guid claimId,
        long expectedMailboxRevision, CancellationToken cancellationToken = default)
    {
        var invocation = Find(threadId, turnId);
        if (invocation?.Current is not { IsLocal: true, Status: CodexNamedAgentExecutionStatus.Running,
                OwnerId: { } owner })
            throw new InvalidOperationException("No matching local active invocation.");
        return await store.ReserveSteeringAsync(root, threadId, expectedMailboxRevision, claimId, turnId,
            owner, invocation.Control, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Observe one exact turn. A nonlocal running observation is not a proof of
    /// residency or a reason to recover a lost owner.</summary>
    public async Task<CodexNamedAgentExecutionSnapshot> InspectAsync(Guid callerThreadId, Guid threadId,
        Guid turnId, CancellationToken cancellationToken = default)
    {
        await RequireTargetAsync(callerThreadId, threadId, turnId, cancellationToken).ConfigureAwait(false);
        var local = Find(threadId, turnId);
        if (local is not null) return local.Current;
        return await ReadRecordedAsync(threadId, turnId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Wait for this exact locally registered invocation to end, without polling.
    /// Cancellation cancels only the wait. An unloaded or externally owned turn is returned
    /// as one durable observation unless RemoteRevisions follows a recorded running turn.</summary>
    public async Task<CodexNamedAgentExecutionSnapshot> WaitAsync(Guid callerThreadId, Guid threadId,
        Guid turnId, CancellationToken cancellationToken = default)
    {
        await RequireTargetAsync(callerThreadId, threadId, turnId, cancellationToken).ConfigureAwait(false);
        var local = Find(threadId, turnId);
        if (local is not null) return await local.Settled.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        CodexNamedAgentExecutionSnapshot? last = null;
        await foreach (var observed in WatchRecordedAsync(callerThreadId, threadId, turnId, cancellationToken)
            .ConfigureAwait(false)) last = observed;
        return last ?? throw new InvalidDataException("Missing durable turn observation.");
    }

    /// <summary>Observe one V2 task on behalf of its immediate parent. Queue its verified
    /// result without waking the parent and project completion onto the initiating dispatch.
    /// Cancellation stops observation only. After cancellation, conflict or lost acknowledgement
    /// repeat with the same IDs to reconcile the two independent commits. Never reruns a tool or
    /// model. Do not use for V3 workers, which report successful results themselves.</summary>
    public async Task<CodexAgentV2Delivery> WaitAndDeliverV2Async(Guid parentThreadId, Guid childThreadId,
        Guid turnId, CancellationToken cancellationToken = default)
    {
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        var child = directory.GetRecorded(childThreadId);
        if (child.ParentThreadId != parentThreadId || child.SpawnOrigin is null)
            throw new InvalidOperationException("Delivery requires the recorded named child and its immediate parent.");
        var snapshot = await WaitAsync(parentThreadId, childThreadId, turnId, cancellationToken).ConfigureAwait(false);
        if (snapshot.Status is not (CodexNamedAgentExecutionStatus.Completed or
            CodexNamedAgentExecutionStatus.Interrupted or CodexNamedAgentExecutionStatus.Failed))
            return new(snapshot, null, null);

        var document = await store.ReadAsync(childThreadId, cancellationToken).ConfigureAwait(false);
        var turn = document.Turns.SingleOrDefault(item => item.Id == turnId);
        if (turn is null || turn.OwnerId != snapshot.OwnerId ||
            FromDocument(document, turnId, false).Status != snapshot.Status)
            throw new CodexThreadConflictException();
        if (turn.Status != "completed" && turn.AgentStop is null)
            return new(snapshot, null, null);

        var parent = await store.ReadAgentMailboxAsync(root, parentThreadId, cancellationToken).ConfigureAwait(false);
        if (turn.Status != "completed")
        {
            var notice = await store.DeliverNamedAgentStopAsync(root, childThreadId, turnId,
                document.Revision, parent.Revision, cancellationToken).ConfigureAwait(false);
            return new(snapshot, notice?.Revision, null);
        }

        var queued = await store.DeliverNamedAgentCompletedResultAsync(root, childThreadId, turnId,
            document.Revision, parent.Revision, cancellationToken).ConfigureAwait(false);
        // Mail and activity have different destinations. Only durable wake evidence can select
        // a follow-up initiator. Steering mail during the same turn does not replace it.
        var initial = document.Turns[0].Id == turnId;
        var issuer = parentThreadId;
        if (!initial)
        {
            var box = await store.ReadAgentMailboxAsync(root, childThreadId, cancellationToken).ConfigureAwait(false);
            var receipt = box.Receipts.SingleOrDefault(item => item.Steering is null &&
                item.Followup?.TargetTurnId == turnId);
            if (receipt?.Followup is not { } task) return new(snapshot, queued.Revision, null);
            issuer = task.Origin.ThreadId;
        }
        var source = await store.ReadAsync(issuer, cancellationToken).ConfigureAwait(false);
        var activity = initial
            ? await store.ObserveNamedAgentInitialCompletionAsync(root, childThreadId, turnId,
                document.Revision, source.Revision, cancellationToken).ConfigureAwait(false)
            : await store.ObserveNamedAgentFollowupCompletionAsync(root, childThreadId, turnId,
                document.Revision, source.Revision, cancellationToken).ConfigureAwait(false);
        return new(snapshot, queued.Revision, activity.Thread.Id);
    }

    /// <summary>Watch an exact local invocation: initial snapshot followed by coalesced changes.
    /// A completed invocation ends the stream; it never follows a replacement turn. If it is
    /// nonlocal, follow running turns only with RemoteRevisions. Subscribe and capture state atomically.</summary>
    public async IAsyncEnumerable<CodexNamedAgentExecutionSnapshot> WatchAsync(Guid callerThreadId, Guid threadId,
        Guid turnId, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await RequireTargetAsync(callerThreadId, threadId, turnId, cancellationToken).ConfigureAwait(false);
        var local = Find(threadId, turnId);
        if (local is null)
        {
            await foreach (var observed in WatchRecordedAsync(callerThreadId, threadId, turnId, cancellationToken)
                .ConfigureAwait(false)) yield return observed;
            yield break;
        }
        CodexNamedAgentExecutionSnapshot? last = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (snapshot, changed) = local.Capture();
            if (snapshot != last)
            {
                last = snapshot;
                yield return snapshot;
            }
            if (!snapshot.IsLocal) yield break;
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Request graceful interruption of the exact local invocation; root and self
    /// targets are forbidden. An unloaded or remote invocation is not started or cancelled.
    /// Requested does not mean the turn has settled; use WaitAsync for that evidence.</summary>
    public async Task<CodexNamedAgentInterruptResult> InterruptAsync(Guid callerThreadId, Guid threadId,
        Guid turnId, CancellationToken cancellationToken = default)
    {
        if (threadId == root || threadId == callerThreadId)
            throw new ArgumentException("An agent cannot interrupt itself or the root.");
        await RequireTargetAsync(callerThreadId, threadId, turnId, cancellationToken).ConfigureAwait(false);
        var local = Find(threadId, turnId);
        if (local is null) return new(await ReadRecordedAsync(threadId, turnId, cancellationToken).ConfigureAwait(false), false);
        var before = local.Current;
        cancellationToken.ThrowIfCancellationRequested();
        if (!before.IsLocal) return new(before, false);
        local.Control.Interrupt();
        return new(before, true);
    }

    internal async Task<bool> CloseLocalBranchAsync(CodexAgentCloseRequest request,
        CodexAgentIdentityDirectory directory, CodexAgentCloseInterruptPolicy policy, CancellationToken ct)
    {
        var target = directory.GetActive(request.TargetThreadId);
        var prefix = target.Path + "/";
        var branch = directory.RestorableDescendants
            .Where(agent => agent.Path.StartsWith(prefix, StringComparison.Ordinal))
            .Select(agent => agent.ThreadId).Append(target.ThreadId).ToHashSet();
        if (branch.Contains(root) || branch.Contains(request.CallerThreadId) ||
            directory.Graph.Revision != request.GraphRevision)
            throw new CodexThreadConflictException();

        Invocation[] captured;
        lock (gate)
        {
            if (closing.Overlaps(branch)) throw new CodexThreadConflictException();
            captured = running.Where(entry => branch.Contains(entry.Key)).Select(entry => entry.Value).ToArray();
        }
        var snapshots = captured.Select(entry => entry.Current).ToArray();
        if (snapshots.Length != 0 &&
            !await policy(request, Array.AsReadOnly(snapshots), ct).ConfigureAwait(false)) return false;

        var latest = await store.ReadAgentIdentitiesAsync(root, ct).ConfigureAwait(false);
        if (latest.Graph.Revision != request.GraphRevision) throw new CodexThreadConflictException();
        _ = latest.GetActive(request.CallerThreadId);
        _ = latest.GetActive(request.TargetThreadId);
        lock (gate)
        {
            if (closing.Overlaps(branch) || running.Keys.Count(branch.Contains) != captured.Length)
                throw new CodexThreadConflictException();
            for (var i = 0; i < captured.Length; i++)
                if (!ReferenceEquals(running.GetValueOrDefault(snapshots[i].ThreadId), captured[i]) ||
                    captured[i].Current != snapshots[i])
                    throw new CodexThreadConflictException();
            closing.UnionWith(branch);
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            foreach (var invocation in captured) invocation.Control.Interrupt();
            // Never wait indefinitely on mutually dependent tool callbacks. A timeout
            // leaves ownership intact and cannot authorize replay or forced deletion.
            if (captured.Length != 0)
            {
                CodexNamedAgentExecutionSnapshot[] settled;
                try
                {
                    settled = await Task.WhenAll(captured.Select(entry => entry.Settled.Task))
                        .WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                }
                catch (TimeoutException) { throw new CodexThreadConflictException(); }
                if (settled.Any(entry => entry.IsLocal || entry.Status is CodexNamedAgentExecutionStatus.Unconfirmed
                    or CodexNamedAgentExecutionStatus.Running or CodexNamedAgentExecutionStatus.PendingAdmission))
                    throw new CodexThreadConflictException();
            }
            await CloseSettledSubtreeAsync(request.CallerThreadId, target.ThreadId, request.GraphRevision, ct)
                .ConfigureAwait(false);
            return true;
        }
        finally { lock (gate) closing.ExceptWith(branch); }
    }

    /// <summary>Close a settled subtree in one graph transaction. Does not interrupt live
    /// work implicitly, erase history, discard queued mail, or change execution ownership.
    /// Interrupt and wait for local work, or reconcile externally owned turns, before closing.
    /// A caller cannot close itself, the root, or an ancestor containing its own execution.</summary>
    public async Task CloseSettledSubtreeAsync(Guid callerThreadId, Guid childThreadId, string expectedGraphRevision,
        CancellationToken cancellationToken = default)
    {
        if (childThreadId == root || childThreadId == callerThreadId || childThreadId == Guid.Empty)
            throw new ArgumentException("Cannot close the root or the caller's own agent.");
        var directory = await store.ReadAgentIdentitiesAsync(root, cancellationToken).ConfigureAwait(false);
        _ = directory.GetActive(callerThreadId);
        _ = directory.GetRecorded(childThreadId);
        if (directory.RestoreChain(callerThreadId).Any(ancestor => ancestor.ThreadId == childThreadId))
            throw new ArgumentException("Cannot close an ancestor containing the caller.");
        if (directory.Graph.Revision != expectedGraphRevision) throw new CodexThreadConflictException();
        if (!await storage.CompareCloseNamedAgentSubtreeAsync(directory.Graph.AccountId, root, childThreadId,
                expectedGraphRevision, cancellationToken).ConfigureAwait(false))
            throw new CodexThreadConflictException();
    }

    /// <summary>Reconcile the original wake grant after the trusted host has positively
    /// established that its old invocation has stopped and cannot continue. The original
    /// claim/turn/owner identities are mandatory. A committed turn is acknowledged, not
    /// replayed; a proven unadmitted grant is fenced before its prefix is released.
    /// Does not recover a running turn, execute work, or infer owner loss from a timeout.</summary>
    public async Task<CodexAgentWakeGrantState?> ReconcileStoppedWakeAsync(CodexNamedAgentWakeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (gate)
            if (running.ContainsKey(request.ThreadId))
                throw new InvalidOperationException("Local invocation is still active.");
        return await ReconcileStoppedWakeCoreAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CodexAgentWakeGrantState?> ReconcileStoppedWakeCoreAsync(CodexNamedAgentWakeRequest request,
        CancellationToken ct)
    {
        var grant = await storage.ReadWakeAuthorizationAsync(root, request.ThreadId, request.ClaimId,
            request.TurnId, request.OwnerId, ct).ConfigureAwait(false);
        if (grant is null or CodexAgentWakeGrantState.Consumed) return grant;
        var box = await store.ReadAgentMailboxAsync(root, request.ThreadId, ct).ConfigureAwait(false);
        bool Owns(CodexAgentMailClaim claim) => claim.Id == request.ClaimId &&
            claim.TurnId == request.TurnId && claim.OwnerId == request.OwnerId;
        if (grant == CodexAgentWakeGrantState.Granted)
        {
            if (box.Claim is { } reserved)
            {
                if (!Owns(reserved)) throw new InvalidOperationException("Another wake claim is outstanding.");
                if (await store.ReconcileAgentMailboxWakeAsync(root, request.ThreadId, box.Revision,
                        request.ClaimId, request.OwnerId, ct).ConfigureAwait(false))
                    return CodexAgentWakeGrantState.Consumed;
            }
            if (!await storage.FenceUnadmittedWakeAsync(root, request.ThreadId, request.ClaimId,
                    request.TurnId, request.OwnerId, ct).ConfigureAwait(false))
                throw new CodexThreadConflictException();
            box = await store.ReadAgentMailboxAsync(root, request.ThreadId, ct).ConfigureAwait(false);
        }
        if (box.Claim is { } claim && Owns(claim))
            await store.ReleaseAgentMailAsync(root, request.ThreadId, box.Revision, request.ClaimId,
                request.OwnerId, ct).ConfigureAwait(false);
        return CodexAgentWakeGrantState.Fenced;
    }

    private async Task RequireTargetAsync(Guid callerThreadId, Guid threadId, Guid turnId, CancellationToken ct)
    {
        if (turnId == Guid.Empty) throw new ArgumentException("Exact turn identity is required.", nameof(turnId));
        var directory = await store.ReadAgentIdentitiesAsync(root, ct).ConfigureAwait(false);
        _ = directory.GetActive(callerThreadId);
        _ = directory.GetRecorded(threadId);
    }

    private Invocation? Find(Guid threadId, Guid turnId)
    {
        lock (gate)
            return running.TryGetValue(threadId, out var invocation) && invocation.Current.TurnId == turnId ? invocation : null;
    }

    private async IAsyncEnumerable<CodexNamedAgentExecutionSnapshot> WatchRecordedAsync(Guid caller, Guid thread,
        Guid turn, [EnumeratorCancellation] CancellationToken ct)
    {
        var snapshot = await ReadRecordedAsync(thread, turn, ct).ConfigureAwait(false);
        yield return snapshot;
        while (RemoteRevisions is { } feed && snapshot.Status == CodexNamedAgentExecutionStatus.Running &&
               snapshot.ThreadRevision is { } cursor)
        {
            var revision = await feed.WaitForCommitAsync(root, thread, cursor, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (revision is null)
            {
                yield return snapshot with { Status = CodexNamedAgentExecutionStatus.Unconfirmed };
                yield break;
            }
            if (revision <= cursor) throw new InvalidDataException("Agent feed did not advance.");
            await RequireTargetAsync(caller, thread, turn, ct).ConfigureAwait(false);
            var next = await ReadRecordedAsync(thread, turn, ct).ConfigureAwait(false);
            if (next.ThreadRevision is not { } actual || actual < revision.Value ||
                next.Status == CodexNamedAgentExecutionStatus.NotAdmitted || next.OwnerId != snapshot.OwnerId)
            {
                yield return snapshot with { Status = CodexNamedAgentExecutionStatus.Unconfirmed };
                yield break;
            }
            snapshot = next;
            yield return snapshot;
        }
    }

    private async Task<CodexNamedAgentExecutionSnapshot> ReadRecordedAsync(Guid threadId, Guid turnId, CancellationToken ct)
    {
        var document = await store.ReadAsync(threadId, ct).ConfigureAwait(false);
        return FromDocument(document, turnId, false);
    }

    private static CodexNamedAgentExecutionSnapshot FromDocument(CodexThreadDocument document, Guid turnId, bool local)
    {
        var turn = document.Turns.SingleOrDefault(item => item.Id == turnId);
        var status = turn?.Status switch
        {
            "inProgress" => CodexNamedAgentExecutionStatus.Running,
            "completed" => CodexNamedAgentExecutionStatus.Completed,
            "interrupted" => CodexNamedAgentExecutionStatus.Interrupted,
            "failed" => CodexNamedAgentExecutionStatus.Failed,
            null => CodexNamedAgentExecutionStatus.NotAdmitted,
            _ => CodexNamedAgentExecutionStatus.Unconfirmed,
        };
        return new(document.Id, turnId, turn?.OwnerId, status, local, document.Revision);
    }

    private sealed class Invocation(CodexNamedAgentWakeRequest request)
    {
        private readonly object sync = new();
        private CodexNamedAgentExecutionSnapshot current = new(request.ThreadId, request.TurnId, request.OwnerId,
            CodexNamedAgentExecutionStatus.PendingAdmission, true);
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CodexAgentControl Control { get; } = new();
        internal TaskCompletionSource<CodexNamedAgentExecutionSnapshot> Settled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CodexNamedAgentExecutionSnapshot Current { get { lock (sync) return current; } }
        internal (CodexNamedAgentExecutionSnapshot Snapshot, Task Changed) Capture()
        {
            lock (sync) return (current, changed.Task);
        }
        internal void Publish(CodexNamedAgentExecutionSnapshot snapshot)
        {
            lock (sync)
            {
                current = snapshot;
                var previous = changed;
                changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                previous.TrySetResult();
                if (!snapshot.IsLocal) Settled.TrySetResult(snapshot);
            }
        }
    }
}

/// <summary>Observed V2 task and confirmed effects, including prior idempotent commits.</summary>
/// <param name="Observation">Exact invocation observed, possibly still running.</param>
/// <param name="ParentMailboxRevision">Mailbox revision confirming delivery, not consumption.
/// Null when there is no verified model-visible result.</param>
/// <param name="ActivityThreadId">Initiating thread with a verified completion artifact, if any.</param>
public sealed record CodexAgentV2Delivery(CodexNamedAgentExecutionSnapshot Observation,
    long? ParentMailboxRevision, Guid? ActivityThreadId);
