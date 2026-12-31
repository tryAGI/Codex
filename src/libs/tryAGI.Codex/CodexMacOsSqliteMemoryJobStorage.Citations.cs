namespace tryAGI.Codex;

public sealed partial class CodexMacOsSqliteMemoryJobStorage
{
    /// <summary>Immutable evidence for accounting only. Does not grant access to memory.
    /// Capture before preparing the turn and discard when the turn ends.</summary>
    public sealed class CitationScope
    {
        internal CitationScope(CodexMacOsSqliteMemoryJobStorage storage, Guid threadId, long mode,
            string artifact, long epoch, IReadOnlyList<CodexMemorySelectedSnapshot> sources)
        {
            Owner = storage;
            ThreadId = threadId;
            ModeRevision = mode;
            Artifact = artifact;
            Epoch = epoch;
            Sources = sources;
        }

        internal CodexMacOsSqliteMemoryJobStorage Owner { get; }
        internal Guid ThreadId { get; }
        internal long ModeRevision { get; }
        internal string Artifact { get; }
        internal long Epoch { get; }
        internal IReadOnlyList<CodexMemorySelectedSnapshot> Sources { get; }
        /// <inheritdoc/>
        public override string ToString() => "Memory citation scope [redacted]";
    }

    /// <summary>Capture only the eligible consolidation identities, with no extraction content.
    /// Use for non-ephemeral threads explicitly authorized for memory retrieval.</summary>
    public async Task<CitationScope?> CaptureCitationScopeAsync(Guid threadId,
        CancellationToken cancellationToken = default)
    {
        var key = new CodexMemoryJobKey(scope, threadId);
        CheckKey(key);
        await AuthorizeAsync(new(key, "capture_memory_citations"), cancellationToken).ConfigureAwait(false);
        return await RunAsync(() => Transaction(database, false, cancellationToken, () =>
        {
            var mode = ReadMemoryMode(database, "main", threadId.ToByteArray());
            if (!mode.Enabled) return null;
            using var pointer = Prepare(database, """
                SELECT p.artifact,e.generation FROM progress p CROSS JOIN memory_epoch e
                WHERE p.id=1 AND e.id=1 AND p.artifact IS NOT NULL;
                """);
            if (!pointer.Next()) return null;
            var artifact = Utf8.GetString(pointer.Blob(0));
            var epoch = pointer.Number(1);
            pointer.Done();
            var sources = new List<CodexMemorySelectedSnapshot>();
            using var selected = Prepare(database, """
                SELECT k.thread,k.watermark FROM selected k
                JOIN extraction x ON x.thread=k.thread AND x.watermark=k.watermark
                JOIN source s ON s.thread=k.thread AND s.enabled=1 AND s.watermark>=k.watermark
                WHERE NOT EXISTS(SELECT 1 FROM memory_mode m WHERE m.thread=k.thread AND m.enabled=0)
                ORDER BY k.thread LIMIT 10001;
                """);
            while (selected.Next())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sources.Count >= 10000) throw new InvalidDataException("Memory selection exceeds its limit.");
                sources.Add(new(new Guid(selected.Blob(0)), selected.Number(1)));
            }
            return new CitationScope(this, threadId, mode.Revision, artifact, epoch, sources.AsReadOnly());
        }), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Account for cited rollout identities only. Never follow model-supplied paths.
    /// Reuse the same operation ID on receipt recovery. An expired artifact cannot update retention.</summary>
    public async Task<int> RecordCitationsAsync(CitationScope captured, CodexThreadAgentResult result,
        Guid operationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ArgumentNullException.ThrowIfNull(result);
        if (operationId == Guid.Empty) throw new ArgumentException("Missing citation operation.", nameof(operationId));
        if (!ReferenceEquals(captured.Owner, this) || result.Thread.AccountId != scope.AccountId ||
            result.Thread.Id != captured.ThreadId)
            throw new UnauthorizedAccessException("Memory citation scope mismatch.");
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Result.MemoryCitation is not { } citation) return 0;
        var ids = new HashSet<Guid>();
        foreach (var raw in citation.RolloutIds)
        {
            if (Guid.TryParseExact(raw, "D", out var id) && id != Guid.Empty) ids.Add(id);
            if (ids.Count > 1000) throw new InvalidDataException("Too many cited memory sources.");
        }
        var matches = captured.Sources.Where(s => ids.Contains(s.ThreadId)).ToArray();
        if (matches.Length == 0) return 0;
        var key = new CodexMemoryJobKey(scope, captured.ThreadId);
        await AuthorizeAsync(new(key, "record_memory_citations"), cancellationToken).ConfigureAwait(false);
        return await RecordUsageCoreAsync(new(operationId, captured.Artifact, captured.Epoch, matches),
            captured, cancellationToken).ConfigureAwait(false);
    }
}
