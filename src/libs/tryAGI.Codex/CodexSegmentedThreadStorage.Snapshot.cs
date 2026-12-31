using System.Text;
using System.Text.Json;

namespace tryAGI.Codex;

/// <summary>Observed state only. No outcome authorizes replay or proves which writer committed.</summary>
public enum CodexJournalCommitObservation
{
    /// <summary>Missing or older root. An in-flight write could still publish.</summary>
    Unobserved,
    /// <summary>Exact candidate bytes verified at the expected revision.</summary>
    Visible,
    /// <summary>A different document is committed at this revision.</summary>
    Conflict,
    /// <summary>A later revision exists. The candidate's historical status is unknown.</summary>
    Superseded,
}

public sealed partial class CodexSegmentedThreadStorage
{
    /// <summary>Read-only view of one root. The host must retain referenced pages for the
    /// entire lifetime of this view and enforce read authority for the caller.</summary>
    public sealed partial class HistorySnapshot
    {
        private readonly CodexSegmentedThreadStorage owner;
        private readonly JsonElement root;
        private readonly Guid id;

        internal HistorySnapshot(CodexSegmentedThreadStorage owner, Guid id, JsonElement root)
        {
            this.owner = owner;
            this.id = id;
            this.root = root.Clone();
            var header = owner.ReadRoot(id, this.root);
            Revision = header.Revision;
            DocumentSha256 = header.Manifest?.DocumentSha256 ?? Digest(Encoding.UTF8.GetBytes(this.root.GetRawText()));
        }

        /// <summary>Captured revision.</summary>
        public long Revision { get; }

        /// <summary>Declared digest. Verify the complete document before using it as commit evidence.</summary>
        public string DocumentSha256 { get; }

        /// <summary>Read a bounded collection range from the captured root without tracking later writes.</summary>
        public Task<CodexThreadHistoryPage> ReadAsync(CodexThreadHistoryCollection collection,
            string? sessionId = null, int startOrdinal = 0, int pageSize = 64, CancellationToken cancellationToken = default) =>
            owner.ReadPageAsync(id, collection, sessionId, pageSize,
                new(id, Revision, DocumentSha256, collection, sessionId, startOrdinal), root, cancellationToken);

        /// <summary>Read one turn's inputs, outputs or dispatch receipts from this snapshot.</summary>
        public Task<CodexThreadHistoryPage> ReadTurnItemsAsync(Guid turnId, CodexThreadHistoryCollection collection,
            int startOrdinal = 0, int pageSize = 64, CancellationToken cancellationToken = default)
        {
            if (!IsTurnCollection(collection)) throw new ArgumentException("Expected a turn collection.", nameof(collection));
            return ReadAsync(collection, turnId.ToString("D"), startOrdinal, pageSize, cancellationToken);
        }

        /// <summary>Stream an indexed collection from this revision, reading each selected
        /// block once. The caller supplies an item limit and a cumulative encoded block budget.
        /// Each emitted page carries the next ordinal even when the item limit ends this stream.
        /// Missing indexes and exhausted byte budgets fail explicitly, without materializing
        /// the document. Pages describe history only and never authorize dispatch.</summary>
        public async IAsyncEnumerable<CodexThreadHistoryPage> StreamIndexedAsync(
            CodexThreadHistoryCollection collection, string? sessionId, int startOrdinal,
            int maximumItems, long maximumBlockBytes,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (!ValidCollection(collection, sessionId))
                throw new ArgumentException("Invalid native history collection scope.");
            if (startOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(startOrdinal));
            if (maximumItems <= 0) throw new ArgumentOutOfRangeException(nameof(maximumItems));
            if (maximumBlockBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBlockBytes));
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = owner.ReadRoot(id, root).Manifest
                ?? throw new NotSupportedException("Inline history has no selective index.");
            if (manifest.Version < 5 && collection == CodexThreadHistoryCollection.InheritedAgentHistory)
                throw new NotSupportedException("Inherited agent history requires a v5 index.");
            var index = (IsTurnCollection(collection) ? manifest.TurnItems : manifest.HistoryIndex)
                ?? throw new NotSupportedException("This snapshot lacks the requested history index.");
            var entry = index.SingleOrDefault(e => e.Collection == collection && e.SessionId == sessionId);
            if (startOrdinal > (entry?.Count ?? 0))
                throw new ArgumentOutOfRangeException(nameof(startOrdinal));
            if (entry is null || startOrdinal == entry.Count) yield break;
            var position = startOrdinal;
            foreach (var block in entry.Blocks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (position >= checked(block.FirstOrdinal + block.Count)) continue;
                if (position < block.FirstOrdinal)
                    throw new InvalidDataException("Discontinuous history index.");
                if (block.Length > MaximumHistoryReadBytes || block.Length > maximumBlockBytes)
                    throw new InvalidOperationException("Selective history block budget exceeded.");
                maximumBlockBytes -= block.Length;
                var bytes = await owner.ReadHistoryRangeAsync(id, manifest, block, cancellationToken).ConfigureAwait(false);
                JsonElement[] items;
                using (var parsed = ParseHistoryRange(bytes, block.Count))
                {
                    var offset = position - block.FirstOrdinal;
                    items = SelectItems(parsed.RootElement, offset, Math.Min(maximumItems, block.Count - offset));
                }
                cancellationToken.ThrowIfCancellationRequested();
                var next = checked(position + items.Length);
                if (next <= position || next > entry.Count)
                    throw new InvalidDataException("Invalid history block extent.");
                yield return new CodexThreadHistoryPage(Revision, position, entry.Count, items,
                    next == entry.Count ? null : new(id, Revision, DocumentSha256, collection, sessionId, next), true);
                position = next;
                maximumItems -= items.Length;
                if (maximumItems == 0 || position == entry.Count) yield break;
            }
            throw new InvalidDataException("Truncated history index.");
        }

        /// <summary>Read an observation suffix pinned to this snapshot. The prefix may come
        /// from an earlier revision only if all consumed records still match.</summary>
        public Task<CodexRealtimeObservationDelta> ReadRealtimeObservationDeltaAsync(string sessionId,
            CodexRealtimeObservationPrefix? checkpoint = null, int pageSize = 64,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateObservationDeltaRequest(id, sessionId, checkpoint, pageSize);
            return owner.ReadCapturedObservationDeltaAsync(id, sessionId, checkpoint, pageSize, Revision,
                owner.ReadRoot(id, root).Manifest, cancellationToken);
        }

        /// <summary>Reduce at most maximumRecords from one retained revision without advancing
        /// a shared cache. Resume with the returned checkpoint if HasMore is true. Failed reads
        /// leave the caller's checkpoint untouched. No effects or admissions are replayed.</summary>
        public async Task<CodexRealtimeProjectionRead> RecoverRealtimeAsync(string sessionId, int maximumRecords,
            CodexRealtimeProjectionCheckpoint? checkpoint = null, CancellationToken cancellationToken = default)
        {
            if (maximumRecords <= 0) throw new ArgumentOutOfRangeException(nameof(maximumRecords));
            cancellationToken.ThrowIfCancellationRequested();
            var prior = checkpoint is null ? null : CodexRealtimeProjectionCodec.Decode(checkpoint);
            var start = prior?.Prefix.NextOrdinal ?? 0;
            var remaining = maximumRecords;
            while (true)
            {
                var page = await owner.ReadRealtimeProjectionCoreAsync(id, sessionId, prior,
                    Math.Min(remaining, 256), cancellationToken, root).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var advanced = page.ProcessedRecords - (prior?.Prefix.NextOrdinal ?? 0);
                if (page.Revision != Revision || advanced < 0 || advanced > remaining ||
                    advanced != page.AppliedRecords || (page.HasMore && advanced == 0))
                    throw new InvalidDataException("Inconsistent realtime journal progress.");
                remaining -= advanced;
                if (!page.HasMore || remaining == 0)
                    return page with { AppliedRecords = page.ProcessedRecords - start };
                prior = CodexRealtimeProjectionCodec.Decode(page.Checkpoint);
            }
        }

        /// <summary>Copy one indexed history block to an authorized staging stream without
        /// materializing large turns. The stream receives a JSON array. Start at a block boundary
        /// and advance by the returned count. The encoded budget includes array brackets.
        /// Publish the staging stream only on success, discarding partial output on failure.
        /// Caller retains stream ownership. This is raw history, never dispatch authority.</summary>
        public async Task<int> CopyIndexedBlockAsync(CodexThreadHistoryCollection collection,
            string? sessionId, int startOrdinal, Stream destination, long maximumBytes,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (!destination.CanWrite) throw new ArgumentException("Expected a writable stream.", nameof(destination));
            if (maximumBytes < 2) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
            if (startOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(startOrdinal));
            if (!ValidCollection(collection, sessionId)) throw new ArgumentException("Invalid history scope.");
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = owner.ReadRoot(id, root).Manifest
                ?? throw new NotSupportedException("Inline history has no selective index.");
            if (manifest.Version < 5 && collection == CodexThreadHistoryCollection.InheritedAgentHistory)
                throw new NotSupportedException("Inherited agent history requires a v5 index.");
            var index = (IsTurnCollection(collection) ? manifest.TurnItems : manifest.HistoryIndex)
                ?? throw new NotSupportedException("Missing history index.");
            var entry = index.SingleOrDefault(e => e.Collection == collection && e.SessionId == sessionId);
            var count = entry?.Count ?? 0;
            if (startOrdinal > count) throw new ArgumentOutOfRangeException(nameof(startOrdinal));
            if (startOrdinal == count)
            {
                await destination.WriteAsync("[]"u8.ToArray(), cancellationToken).ConfigureAwait(false);
                return 0;
            }
            var block = entry?.Blocks.SingleOrDefault(item => item.FirstOrdinal == startOrdinal)
                ?? throw new ArgumentException("Expected a history block boundary.", nameof(startOrdinal));
            if (block.Length > maximumBytes - 2)
                throw new InvalidOperationException("Encoded history block exceeds the supplied budget.");

            // Authenticate the complete range first. Recheck each immutable page on the
            // second pass so a changed host buffer cannot reach the staging stream.
            using (var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.SHA256))
            {
                await VisitAsync(hash).ConfigureAwait(false);
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != block.Sha256)
                    throw new InvalidDataException("History block digest mismatch.");
            }
            await destination.WriteAsync("["u8.ToArray(), cancellationToken).ConfigureAwait(false);
            await VisitAsync(null).ConfigureAwait(false);
            await destination.WriteAsync("]"u8.ToArray(), cancellationToken).ConfigureAwait(false);
            return block.Count;

            async Task VisitAsync(System.Security.Cryptography.IncrementalHash? digest)
            {
                var offset = 0;
                var end = checked(block.Offset + block.Length);
                var visited = 0;
                foreach (var page in manifest.Pages)
                {
                    if (offset >= end) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    var next = checked(offset + page.Length);
                    if (next > block.Offset)
                    {
                        var stored = await owner.pages.ReadSegmentAsync(id, page.Sha256, cancellationToken)
                            .ConfigureAwait(false);
                        if (stored is not { } data || data.Length != page.Length)
                            throw new InvalidDataException("Missing history segment or invalid length.");
                        var buffer = data.ToArray();
                        if (Digest(buffer) != page.Sha256)
                            throw new InvalidDataException("History segment digest mismatch.");
                        var start = Math.Max(offset, block.Offset);
                        var size = Math.Min(next, end) - start;
                        if (digest is not null) digest.AppendData(buffer, start - offset, size);
                        else await destination.WriteAsync(buffer.AsMemory(start - offset, size), cancellationToken)
                            .ConfigureAwait(false);
                        visited = checked(visited + size);
                    }
                    offset = next;
                }
                if (visited != block.Length) throw new InvalidDataException("Incomplete history range.");
            }
        }

        /// <summary>Reconstruct and verify the complete captured revision within the existing document limit.</summary>
        public Task<JsonElement> MaterializeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return owner.ReadCapturedDocumentAsync(id, root, owner.ReadRoot(id, root).Manifest, cancellationToken);
        }
    }

    /// <summary>Capture the current root once. No leases, writes or dispatches are initiated.</summary>
    public async Task<HistorySnapshot?> OpenHistorySnapshotAsync(Guid threadId, CancellationToken cancellationToken = default)
    {
        RequireThreadId(threadId);
        cancellationToken.ThrowIfCancellationRequested();
        var value = await roots.ReadAsync(threadId, cancellationToken).ConfigureAwait(false);
        return value is { } root ? new HistorySnapshot(this, threadId, root) : null;
    }

    /// <summary>Reconcile an uncertain CAS using a fresh read token. Never reissue the CAS.</summary>
    public async Task<CodexJournalCommitObservation> ObserveCommitAsync(Guid threadId, JsonElement candidate,
        CancellationToken cancellationToken = default)
    {
        RequireThreadId(threadId);
        cancellationToken.ThrowIfCancellationRequested();
        var frozen = candidate.Clone();
        var revision = ReadDocumentRevision(threadId, frozen);
        var snapshot = await OpenHistorySnapshotAsync(threadId, cancellationToken).ConfigureAwait(false);
        if (snapshot is null || snapshot.Revision < revision) return CodexJournalCommitObservation.Unobserved;
        if (snapshot.Revision > revision) return CodexJournalCommitObservation.Superseded;
        var current = await snapshot.MaterializeAsync(cancellationToken).ConfigureAwait(false);
        return current.GetRawText() == frozen.GetRawText()
            ? CodexJournalCommitObservation.Visible : CodexJournalCommitObservation.Conflict;
    }
}
