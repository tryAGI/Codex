using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace tryAGI.Codex;

public sealed partial class CodexThreadRpc
{
    private readonly ConcurrentDictionary<Guid, byte> archivePending = new();

    private void RequireNoArchiveTransition(Guid id)
    {
        if (archivePending.ContainsKey(id))
            throw new CodexThreadRpcException(-32010, "Thread archive transition is in progress.");
    }

    private async Task<JsonElement> TransitionAsync(JsonElement p, bool? archived, CancellationToken ct)
    {
        ValidateFields(p, archived is null ? ["threadId", "beforeTurnId"] : ["threadId"]);
        Guid? cutoff = archived is null ? Id(p, "beforeTurnId") : null;
        var retired = false;
        var id = Id(p, "threadId");
        if (archived is bool archive && store.SupportsSpawnGraph)
            return await TransitionGraphAsync(id, archive, ct).ConfigureAwait(false);
        if (!archivePending.TryAdd(id, 0)) throw new CodexThreadConflictException();
        try
        {
            Running? running;
            await realtimeAdmission.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await admission.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref stopping)) throw new CodexThreadRpcException(-32010, "Native thread host is draining.");
                    var before = await store.ReadAsync(id, ct).ConfigureAwait(false);
                    CodexThreadStore.RequireDurableThread(before);
                    if (cutoff is { } target)
                    {
                        CodexThreadStore.RequireQueueInputThread(before);
                        if (!before.Turns.Any(turn => turn.Id == target)) throw Invalid("Unknown revert turn.");
                    }
                    if (archived == (before.ArchivedAt is not null))
                        throw Invalid(archived == true ? "Thread is already archived." : "Thread is not archived.");
                    EnsureArchiveVoiceSettled(before);
                    active.TryGetValue(id, out running);
                    if (archived == false && running is not null)
                        throw new CodexThreadConflictException();
                    if (before.Turns.LastOrDefault() is { Status: "inProgress" } live && running?.Id != live.Id)
                        throw new CodexThreadRpcException(-32010, "Thread has a foreign or unreconciled execution owner.");
                }
                finally { admission.Release(); }
            }
            finally { realtimeAdmission.Release(); }

            // Never hold admission while a worker drains its tools or delivers notifications.
            if (running is not null)
            {
                ct.ThrowIfCancellationRequested();
                running.Control.Interrupt();
                try { await running.Completion.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); }
                catch (TimeoutException) { throw new CodexThreadRpcException(-32010, "Thread shutdown is unconfirmed; transition was not committed."); }
            }

            CodexThreadDocument updated;
            await realtimeAdmission.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await admission.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref stopping)) throw new CodexThreadRpcException(-32010, "Native thread host is draining.");
                    var current = await store.ReadAsync(id, ct).ConfigureAwait(false);
                    EnsureArchiveVoiceSettled(current);
                    if (active.ContainsKey(id) || current.Turns.LastOrDefault()?.Status == "inProgress")
                        throw new CodexThreadRpcException(-32010, "Thread execution has not settled; transition was not committed.");
                    if (cutoff is { } target)
                    {
                        updated = await store.RevertAsync(id, current.Revision, target, ct).ConfigureAwait(false);
                        retired = current.ReadReceipt?.Revision != updated.ReadReceipt?.Revision;
                        loaded.TryAdd(id, 0);
                    }
                    else
                    {
                        updated = archived == true
                            ? await store.ArchiveAsync(id, current.Revision, ct).ConfigureAwait(false)
                            : await store.UnarchiveAsync(id, current.Revision, ct).ConfigureAwait(false);
                        loaded.TryRemove(id, out _);
                    }
                }
                finally { admission.Release(); }
            }
            finally { realtimeAdmission.Release(); }

            if (cutoff is not null)
            {
                if (retired && updated.ReadReceipt?.LastPublishedTurnId is { } last)
                    await NotifyTerminalReadStateAsync(updated, last).ConfigureAwait(false);
                await EmitAsync("thread/reverted", new JsonObject { ["threadId"] = id.ToString() }).ConfigureAwait(false);
                return RevertedThread(updated);
            }
            await EmitAsync(archived == true ? "thread/archived" : "thread/unarchived",
                new JsonObject { ["threadId"] = id.ToString() }).ConfigureAwait(false);
            return archived == true ? Json("{}") : Element(new JsonObject { ["thread"] = Thread(updated, false) });
        }
        finally { archivePending.TryRemove(id, out _); }
    }

    private long archiveChildFailures;

    /// <summary>Descendant reads or transitions skipped after recoverable storage failures on this host.</summary>
    public long ArchiveChildFailures => Interlocked.Read(ref archiveChildFailures);

    private async Task<JsonElement> TransitionGraphAsync(Guid root, bool archive, CancellationToken ct)
    {
        var claimed = new List<Guid>();
        var committed = new List<CodexThreadDocument>();
        try
        {
            var (children, lease) = await store.BeginArchiveAsync(root, ct).ConfigureAwait(false);
            await using (lease)
            {
                foreach (var id in (archive ? children.Reverse() : children.AsEnumerable()).Prepend(root))
                {
                    if (!archivePending.TryAdd(id, 0)) throw new CodexThreadConflictException();
                    claimed.Add(id);
                }

                var workers = new List<Running>();
                var pending = new List<Guid>();
                await realtimeAdmission.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await admission.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (Volatile.Read(ref stopping)) throw new CodexThreadRpcException(-32010, "Native thread host is draining.");
                        foreach (var id in claimed)
                        {
                            active.TryGetValue(id, out var worker);
                            CodexThreadDocument row;
                            try { row = await store.ReadAsync(id, ct).ConfigureAwait(false); }
                            catch (KeyNotFoundException) when (id != root && worker is null && !realtime.ContainsKey(id))
                            {
                                continue;
                            }
                            catch (IOException) when (id != root && lease is not null && worker is null && !realtime.ContainsKey(id))
                            {
                                Interlocked.Increment(ref archiveChildFailures);
                                continue;
                            }
                            CodexThreadStore.RequireDurableThread(row);
                            EnsureArchiveVoiceSettled(row);
                            if (row.Turns.LastOrDefault() is { Status: "inProgress" } live && worker?.Id != live.Id)
                                throw new CodexThreadRpcException(-32010, "Unsettled archive subtree writer.");
                            if (worker is not null)
                            {
                                if (!archive) throw new CodexThreadConflictException();
                                workers.Add(worker);
                            }
                            if (archive != (row.ArchivedAt is not null)) pending.Add(id);
                            else if (id == root) throw Invalid(archive ? "Thread is already archived." : "Thread is not archived.");
                        }
                    }
                    finally { admission.Release(); }
                }
                finally { realtimeAdmission.Release(); }

                ct.ThrowIfCancellationRequested();
                foreach (var worker in workers) worker.Control.Interrupt();
                try
                {
                    await Task.WhenAll(workers.Select(w => w.Completion)).WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                }
                catch (TimeoutException) { throw new CodexThreadRpcException(-32010, "Subtree shutdown is unconfirmed."); }

                foreach (var id in pending)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var row = await store.ReadAsync(id, ct).ConfigureAwait(false);
                        EnsureArchiveVoiceSettled(row);
                        if (active.ContainsKey(id)) throw new CodexThreadConflictException();
                        committed.Add(archive
                            ? await store.ArchiveAsync(id, row.Revision, ct).ConfigureAwait(false)
                            : await store.UnarchiveAsync(id, row.Revision, ct).ConfigureAwait(false));
                        loaded.TryRemove(id, out _);
                    }
                    catch (Exception error) when (id != root && error is IOException or KeyNotFoundException or CodexThreadConflictException)
                    {
                        // A lost acknowledgement is not proof of commit. Do not replay or emit a receipt.
                        Interlocked.Increment(ref archiveChildFailures);
                    }
                }
            }
        }
        finally
        {
            foreach (var id in claimed) archivePending.TryRemove(id, out _);
            foreach (var row in committed)
                await EmitAsync(archive ? "thread/archived" : "thread/unarchived",
                    new JsonObject { ["threadId"] = row.Id.ToString() }).ConfigureAwait(false);
        }
        return archive ? Json("{}") : Element(new JsonObject { ["thread"] = Thread(committed[0], false) });
    }

    private JsonElement RevertedThread(CodexThreadDocument thread)
    {
        // Use the same inclusive reverse anchors and filter scope as the history lists.
        var query = Element(new JsonObject { ["threadId"] = thread.Id.ToString(), ["sortDirection"] = "asc" });
        string? Cursor(string method, string? anchor) => anchor is null ? null :
            Page(method, query, [(anchor, null)]).GetProperty("backwardsCursor").GetString();
        string? lastItem = null;
        foreach (var turn in thread.Turns.Reverse())
        {
            if (Items(turn).LastOrDefault()?["id"] is not JsonValue identity) continue;
            lastItem = turn.Id + ":" + identity.GetValue<string>();
            break;
        }
        return Element(new JsonObject
        {
            ["thread"] = Thread(thread, false),
            ["turnsBackwardsCursor"] = Cursor("turns:" + thread.Id, thread.Turns.LastOrDefault()?.Id.ToString()),
            ["itemsBackwardsCursor"] = Cursor("items:" + thread.Id + ":", lastItem)
        });
    }

    private void EnsureArchiveVoiceSettled(CodexThreadDocument thread)
    {
        if (realtime.ContainsKey(thread.Id) || CodexThreadStore.HasOpenRealtime(thread))
            throw new CodexThreadRpcException(-32010, "Stop the realtime session and settle its journal before archiving.");
    }
}
